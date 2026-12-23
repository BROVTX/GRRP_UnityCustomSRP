using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RendererUtils;

namespace GRRP
{
    sealed class ShadowRenderer : IDisposable
    {
        const int kMaxCascades = 4;
#if UNITY_EDITOR
        const VirtualPagePool kEditorSceneViewMaxVirtualPages = VirtualPagePool._1024;
#endif

        readonly GRRPAsset m_Asset;
        RenderTexture m_Atlas;
        readonly Matrix4x4[] m_Matrices = new Matrix4x4[kMaxCascades];
        readonly Vector4[] m_Spheres = new Vector4[kMaxCascades];
        readonly Vector4[] m_CascadeData = new Vector4[kMaxCascades];
        readonly bool[] m_Cached = new bool[kMaxCascades];
        readonly Vector3[] m_CachedCenter = new Vector3[kMaxCascades];
        readonly float[] m_CachedRadius = new float[kMaxCascades];
        Vector4 m_CachedKey;
        int m_CachedLayout;
        int m_CachedGeometry, m_CachedTerrain;
        long m_TrackedCasterChanges;
        readonly List<Vector4> m_DirtyCasters = new();
        int m_CachedRasterSettings;
        bool m_HasLegacyCasters;
        bool m_CascadesActive;
        VirtualShadowMap m_Virtual;
        GraphicsBuffer m_EmptyPageTable;
        RenderTexture m_EmptyPool;
        static readonly ShaderTagId s_ShadowTag = new ShaderTagId("ShadowCaster");

        public ShadowRenderer(GRRPAsset asset)
        {
            m_Asset = asset;
        }

        public RenderTexture Atlas => m_CascadesActive ? m_Atlas : null;
        public VirtualShadowMap Virtual => m_Virtual;
        public bool VirtualActive { get; private set; }
        internal bool TessellatedCasters { get; private set; }

        void BindVirtualDefaults(CommandBuffer cmd)
        {
            if (m_EmptyPageTable == null)
            {
                m_EmptyPageTable = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 4) { name = "GRRP VSM Empty Page Table" };
                m_EmptyPageTable.SetData(new uint[1]);
                var desc = new RenderTextureDescriptor(1, 1, GraphicsFormat.R32_UInt, GraphicsFormat.None, 1) { enableRandomWrite = true, msaaSamples = 1 };
                m_EmptyPool = new RenderTexture(desc) { name = "GRRP VSM Empty Pool", hideFlags = HideFlags.HideAndDontSave };
                m_EmptyPool.Create();
            }
            cmd.SetGlobalBuffer(ShaderIDs.VsmPageTable, m_EmptyPageTable);
            cmd.SetGlobalTexture(ShaderIDs.VsmPool, m_EmptyPool);
            cmd.SetGlobalVector(ShaderIDs.VsmParams, Vector4.zero);
        }

        bool EnsureAtlas(int size)
        {
            if (m_Atlas != null && m_Atlas.width == size && m_Atlas.IsCreated())
                return true;
            CameraRenderer.Release(ref m_Atlas);
            Array.Clear(m_Cached, 0, m_Cached.Length);
            var desc = new RenderTextureDescriptor(size, size, GraphicsFormat.None, GraphicsFormat.D32_SFloat)
                { msaaSamples = 1, shadowSamplingMode = ShadowSamplingMode.RawDepth };
            m_Atlas = new RenderTexture(desc) { name = "GRRP Shadow Atlas", filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
            return m_Atlas.Create();
        }

        public void Disable(CommandBuffer cmd)
        {
            VirtualActive = false;
            m_CascadesActive = false;
            TessellatedCasters = false;
            BindVirtualDefaults(cmd);
            cmd.SetGlobalVector(ShaderIDs.ShadowParams, Vector4.zero);
            cmd.SetGlobalTexture(ShaderIDs.ShadowAtlas, Texture2D.whiteTexture);
        }

        public void ReleaseRuntimeResources()
        {
            if (m_Atlas != null)
            {
                CameraRenderer.Release(ref m_Atlas);
                Array.Clear(m_Cached, 0, m_Cached.Length);
            }
            if (m_Virtual != null)
            {
                m_Virtual.Dispose();
                m_Virtual = null;
            }
            VirtualActive = false;
            m_CascadesActive = false;
            TessellatedCasters = false;
        }

        public void Render(ScriptableRenderContext context, CommandBuffer cmd, ref CullingResults culling, GRRPWorld world, bool useClusters, Camera camera, uint frameIndex, float windingSign,
            RectInt mainViewport, in VirtualShadowInputs virtualInputs)
        {
            ShadowSettings settings = m_Asset.shadows;
            LightingSetup lighting = world.Lighting;
            ClusterRenderer clusters = world.Clusters;
            // Ray traced shadows keep small camera centered cascades for transparency and fog.
            bool tessellatedCasters = useClusters && clusters.TessellateShadows;
            bool rayTraced = !tessellatedCasters && SoftShadowEffect.UsesRayTracing(settings);
            ShadowTechnique technique = settings.technique == ShadowTechnique.RayTraced && !rayTraced ? ShadowTechnique.VirtualShadowMaps : settings.technique;
            if (technique != ShadowTechnique.VirtualShadowMaps && m_Virtual != null)
            {
                m_Virtual.Dispose();
                m_Virtual = null;
            }
            Light light = lighting.MainLight;
            if (!settings.enabled || lighting.MainLightIndex < 0 || light == null || light.shadows == LightShadows.None || light.shadowStrength <= 0f)
            {
                Disable(cmd);
                ReleaseRuntimeResources();
                return;
            }

            using (new ProfilingScope(cmd, Profiling.Shadows))
            {
                bool hasLegacyCasters = culling.GetShadowCasterBounds(lighting.MainLightIndex, out _);
                VirtualActive = technique == ShadowTechnique.VirtualShadowMaps && useClusters && clusters.UseNative && virtualInputs.depth != null;
                if (VirtualActive)
                {
                    m_Virtual ??= new VirtualShadowMap(m_Asset);
                    int poolPages = (int)settings.virtualPagePool;
#if UNITY_EDITOR
                    if (camera.cameraType == CameraType.SceneView)
                        poolPages = Mathf.Min(poolPages, (int)kEditorSceneViewMaxVirtualPages);
#endif
                    VirtualActive = m_Virtual.EnsurePool(poolPages);
                }

                int count = rayTraced ? 2 : Mathf.Clamp(settings.cascadeCount, 1, kMaxCascades);
                int tile = rayTraced ? 1024 : (int)settings.resolution;
                int atlasSize = count > 1 ? tile * 2 : tile;
                bool hasCascades = (!VirtualActive || hasLegacyCasters || tessellatedCasters) && EnsureAtlas(atlasSize);
                m_CascadesActive = hasCascades;
                TessellatedCasters = hasCascades && tessellatedCasters;
                // Keep all cluster casters in VSM when the cascaded overlay has no depth target.
                bool tessellationOnly = VirtualActive && TessellatedCasters;
                if (VirtualActive)
                    m_Virtual.Render(cmd, world, camera, lighting.MainLightDirection, virtualInputs, frameIndex,
                        windingSign, mainViewport, tessellationOnly);
                else
                    BindVirtualDefaults(cmd);
                if (!hasCascades)
                {
                    if (m_Atlas != null)
                        CameraRenderer.Release(ref m_Atlas);
                    Array.Clear(m_Cached, 0, m_Cached.Length);
                    cmd.SetGlobalTexture(ShaderIDs.ShadowAtlas, Texture2D.whiteTexture);
                    cmd.SetGlobalVector(ShaderIDs.ShadowParams,
                        VirtualActive ? new Vector4(0f, 1f, light.shadowStrength, settings.normalBias) : Vector4.zero);
                    return;
                }

                bool clusterCasters = useClusters && (!VirtualActive || tessellationOnly);

                float triangleError = m_Asset.geometry.TrianglePixelError * settings.lodBias;
                float voxelError = m_Asset.foliage.VoxelPixelError * settings.lodBias;
                int rasterSettings = HashCode.Combine(triangleError, voxelError, m_Asset.foliage.voxelFoliage, m_Asset.foliage.PackedCoverage,
                    camera.cullingMask, settings.normalBias, settings.depthBias,
                    HashCode.Combine(world.Materials.Tessellation.ContentVersion, m_Asset.geometry.TessellationEdgePixels));
                Vector3 ratios = settings.cascadeSplits;
                m_HasLegacyCasters = hasLegacyCasters;

                Vector3 lightForward = -lighting.MainLightDirection.normalized;
                int layout = count | (tile << 4) | (clusterCasters ? 1 << 20 : 0);
                var key = new Vector4(lightForward.x, lightForward.y, lightForward.z, settings.maxDistance + settings.casterExtent * 1000f + settings.lodBias * 1e7f);
                bool centered = (rayTraced || settings.cascadeFit == ShadowCascadeFit.CameraCentered) && !camera.orthographic;
                layout |= centered ? 1 << 21 : 0;
                layout |= tessellationOnly ? 1 << 22 : 0;
                layout |= tessellatedCasters ? 1 << 23 : 0;
                bool stagger = !centered && settings.staggerFarCascades && clusterCasters && count > 2;
                bool reuse = clusterCasters && (centered || stagger) && !m_HasLegacyCasters;
                int geometryVersion = world.Geometry.ContentVersion;
                int terrainVersion = world.Terrain.ContentVersion;
                m_DirtyCasters.Clear();
                bool tracked = !reuse || !centered || world.Scene.GetShadowInvalidations(m_TrackedCasterChanges, m_DirtyCasters);
                m_TrackedCasterChanges = world.Scene.ShadowInvalidationSequence;
                if (!reuse || !tracked || layout != m_CachedLayout || rasterSettings != m_CachedRasterSettings ||
                    Vector4.Distance(key, m_CachedKey) > 1e-4f || (centered && (geometryVersion != m_CachedGeometry || terrainVersion != m_CachedTerrain)))
                    Array.Clear(m_Cached, 0, m_Cached.Length);
                m_CachedLayout = layout;
                m_CachedRasterSettings = rasterSettings;
                m_CachedKey = key;
                m_CachedGeometry = geometryVersion;
                m_CachedTerrain = terrainVersion;

                // Unity maps the clear depth to the platform convention itself: 1 is the far plane.
                if (!clusterCasters)
                {
                    cmd.SetRenderTarget(m_Atlas);
                    cmd.ClearRenderTarget(true, false, Color.clear, 1f);
                }

                Quaternion lightRotation = Quaternion.LookRotation(lightForward, Mathf.Abs(lightForward.y) > 0.99f ? Vector3.forward : Vector3.up);
                Matrix4x4 lightToWorld = Matrix4x4.Rotate(lightRotation);
                Matrix4x4 worldToLight = lightToWorld.transpose;
                float maxDistance = Mathf.Min(settings.maxDistance, camera.farClipPlane);
                float near = camera.nearClipPlane;
                float previousSplit = near;
                for (int i = 0; i < count; i++)
                {
                    float ratio = i < count - 1 ? (i == 0 ? ratios.x : i == 1 ? ratios.y : ratios.z) : 1f;
                    float split = Mathf.Lerp(near, maxDistance, Mathf.Clamp01(ratio));
                    Vector4 sphere = centered ? CenteredSphere(camera.transform.position, split, lightForward) : CascadeSphere(camera, previousSplit, split);
                    previousSplit = split;

                    float radius = sphere.w;
                    float texelWorld = 2f * radius / tile;
                    Vector3 center = sphere;
                    Vector3 centerLS = worldToLight.MultiplyPoint3x4(center);
                    centerLS.x = Mathf.Floor(centerLS.x / texelWorld) * texelWorld;
                    centerLS.y = Mathf.Floor(centerLS.y / texelWorld) * texelWorld;
                    center = lightToWorld.MultiplyPoint3x4(centerLS);

                    float depthRange = radius + settings.casterExtent;
                    Vector3 eye = center - lightForward * depthRange;
                    Matrix4x4 view = Matrix4x4.TRS(eye, lightRotation, new Vector3(1f, 1f, -1f)).inverse;
                    Matrix4x4 proj = Matrix4x4.Ortho(-radius, radius, -radius, radius, 0.01f, depthRange + radius);

                    var viewport = count == 1 ? new RectInt(0, 0, tile, tile) : new RectInt((i & 1) * tile, (i >> 1) * tile, tile, tile);
                    if (centered && m_Cached[i] && Vector3.Distance(m_CachedCenter[i], sphere) < 1e-4f && Mathf.Abs(m_CachedRadius[i] - radius) < 1e-4f &&
                        !DirtyCastersOverlap(worldToLight, centerLS, radius, depthRange, Mathf.Abs(settings.normalBias) * texelWorld))
                        continue;
                    if (stagger && i >= 2 && m_Cached[i] && !DueThisFrame(i, frameIndex)
                        && Vector3.Distance(m_CachedCenter[i], sphere) < radius * 0.2f && Mathf.Abs(m_CachedRadius[i] - radius) < radius * 0.05f)
                        continue;
                    m_Cached[i] = true;
                    m_CachedCenter[i] = sphere;
                    m_CachedRadius[i] = radius;
                    m_Spheres[i] = new Vector4(sphere.x, sphere.y, sphere.z, radius * radius);
                    m_CascadeData[i] = new Vector4(texelWorld, settings.depthBias, 0f, 0f);
                    m_Matrices[i] = ShadowTransform(proj, view, viewport, atlasSize);

                    if (clusterCasters)
                    {
                        Matrix4x4 gpuProj = GL.GetGPUProjectionMatrix(proj, true);
                        var shadowView = new ClusterView
                        {
                            viewProj = gpuProj * view,
                            prevViewProj = gpuProj * view,
                            cullingViewProj = proj * view,
                            position = lighting.MainLightDirection,
                            lodOrigin = camera.transform.position,
                            cameraLodScale = camera.orthographic ? 0f : camera.pixelHeight * 0.5f * camera.projectionMatrix.m11 / triangleError,
                            ortho = true,
                            shadow = true,
                            width = tile,
                            height = tile,
                            lodScale = tile * 0.5f * proj.m11 / triangleError,
                            voxelScale = tile * 0.5f * proj.m11 / voxelError,
                            voxelCoverage = m_Asset.foliage.PackedCoverage,
                            nearPlane = 0.01f,
                            normalBias = settings.normalBias * texelWorld,
                            cullingMask = (uint)camera.cullingMask,
                            frameIndex = frameIndex,
                            windingSign = windingSign
                        };
                        clusters.RenderShadowView(cmd, shadowView, m_Atlas, viewport, mainViewport, true, tessellationOnly);
                    }

                    if (hasLegacyCasters)
                    {
                        cmd.SetRenderTarget(m_Atlas, RenderBufferLoadAction.Load, RenderBufferStoreAction.Store);
                        cmd.SetViewport(new Rect(viewport.x, viewport.y, viewport.width, viewport.height));
                        cmd.SetViewProjectionMatrices(view, proj);
                        cmd.SetGlobalVector(ShaderIDs.ShadowBias, new Vector4(0f, -settings.normalBias * texelWorld, 0f, 0f));
                        cmd.SetGlobalVector(ShaderIDs.ShadowLightDirection, lighting.MainLightDirection);
                        var splitData = new ShadowSplitData { cullingSphere = new Vector4(sphere.x, sphere.y, sphere.z, radius + settings.casterExtent) };
                        var drawing = new ShadowDrawingSettings(culling, lighting.MainLightIndex) { splitData = splitData };
                        cmd.DrawRendererList(context.CreateShadowRendererList(ref drawing));
                    }
                }

                cmd.SetGlobalTexture(ShaderIDs.ShadowAtlas, m_Atlas, RenderTextureSubElement.Depth);
                cmd.SetGlobalMatrixArray(ShaderIDs.ShadowMatrices, m_Matrices);
                cmd.SetGlobalVectorArray(ShaderIDs.CascadeSpheres, m_Spheres);
                cmd.SetGlobalVectorArray(ShaderIDs.CascadeData, m_CascadeData);
                cmd.SetGlobalVector(ShaderIDs.ShadowParams, new Vector4(count, VirtualActive ? 1f : 0f, light.shadowStrength, settings.normalBias));
                cmd.SetGlobalVector(ShaderIDs.ShadowAtlasSize, new Vector4(atlasSize, atlasSize, 1f / atlasSize, 1f / atlasSize));
            }
        }

        bool DirtyCastersOverlap(in Matrix4x4 worldToLight, Vector3 center, float radius, float depthRange, float padding)
        {
            foreach (Vector4 caster in m_DirtyCasters)
            {
                Vector3 offset = worldToLight.MultiplyPoint3x4(caster) - center;
                float extent = caster.w + padding;
                if (Mathf.Abs(offset.x) <= radius + extent && Mathf.Abs(offset.y) <= radius + extent &&
                    offset.z >= -depthRange - extent && offset.z <= radius + extent)
                    return true;
            }
            return false;
        }

        static Vector4 CenteredSphere(Vector3 position, float distance, Vector3 lightForward)
        {
            float step = Mathf.Max(distance * 0.25f, 0.01f);
            Quaternion rotation = Quaternion.LookRotation(lightForward, Mathf.Abs(lightForward.y) > 0.99f ? Vector3.forward : Vector3.up);
            Vector3 local = Quaternion.Inverse(rotation) * position;
            local.x = Mathf.Round(local.x / step) * step;
            local.y = Mathf.Round(local.y / step) * step;
            local.z = Mathf.Round(local.z / step) * step;
            Vector3 center = rotation * local;
            return new Vector4(center.x, center.y, center.z, distance + step * 0.87f);
        }

        static bool DueThisFrame(int cascade, uint frameIndex) => cascade == 2 ? (frameIndex & 1u) == 0u : (frameIndex & 3u) == 1u;

        static Vector4 CascadeSphere(Camera camera, float nearDistance, float farDistance)
        {
            float tanY = Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad);
            float tanX = tanY * camera.aspect;
            float k = Mathf.Sqrt(1f + tanX * tanX + tanY * tanY);
            float centerDepth;
            float radius;
            float kSquared = k * k;
            if (kSquared >= (farDistance - nearDistance) / (farDistance + nearDistance))
            {
                centerDepth = farDistance;
                radius = farDistance * k;
            }
            else
            {
                centerDepth = 0.5f * (farDistance + nearDistance) * kSquared;
                float dn = centerDepth - nearDistance;
                radius = Mathf.Sqrt(dn * dn + nearDistance * nearDistance * (kSquared - 1f));
            }
            if (camera.orthographic)
            {
                centerDepth = 0.5f * (nearDistance + farDistance);
                float h = camera.orthographicSize;
                radius = Mathf.Sqrt(h * h * (1f + camera.aspect * camera.aspect) + 0.25f * (farDistance - nearDistance) * (farDistance - nearDistance));
            }
            Vector3 center = camera.transform.position + camera.transform.forward * centerDepth;
            return new Vector4(center.x, center.y, center.z, radius);
        }

        static Matrix4x4 ShadowTransform(Matrix4x4 proj, Matrix4x4 view, RectInt viewport, int atlasSize)
        {
            if (SystemInfo.usesReversedZBuffer)
            {
                proj.m20 = -proj.m20;
                proj.m21 = -proj.m21;
                proj.m22 = -proj.m22;
                proj.m23 = -proj.m23;
            }
            Matrix4x4 worldToShadow = proj * view;
            var textureScaleAndBias = Matrix4x4.identity;
            textureScaleAndBias.m00 = 0.5f;
            textureScaleAndBias.m11 = 0.5f;
            textureScaleAndBias.m22 = 0.5f;
            textureScaleAndBias.m03 = 0.5f;
            textureScaleAndBias.m13 = 0.5f;
            textureScaleAndBias.m23 = 0.5f;
            worldToShadow = textureScaleAndBias * worldToShadow;

            float scale = (float)viewport.width / atlasSize;
            var slice = Matrix4x4.identity;
            slice.m00 = scale;
            slice.m11 = scale;
            slice.m03 = (float)viewport.x / atlasSize;
            slice.m13 = (float)viewport.y / atlasSize;
            return slice * worldToShadow;
        }

        public void BindVirtualSampling(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            cmd.SetComputeBufferParam(shader, kernel, ShaderIDs.VsmPageTable, VirtualActive ? m_Virtual.PageTable : m_EmptyPageTable);
            cmd.SetComputeTextureParam(shader, kernel, ShaderIDs.VsmPool, VirtualActive ? m_Virtual.Pool : m_EmptyPool);
        }

        public void Dispose()
        {
            CameraRenderer.Release(ref m_Atlas);
            m_Virtual?.Dispose();
            m_EmptyPageTable?.Release();
            if (m_EmptyPool != null)
            {
                m_EmptyPool.Release();
                UnityEngine.Object.DestroyImmediate(m_EmptyPool);
            }
        }
    }
}
