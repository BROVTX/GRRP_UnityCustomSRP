using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed class LocalShadowAtlas : IDisposable
    {
        const int kFaceCount = 6, kMaxLights = 8, kTileSize = 128, kInvalidationBudget = 4096;
        static readonly int s_Atlas = Shader.PropertyToID("_GRRPLocalShadowAtlas");
        static readonly int s_Faces = Shader.PropertyToID("_GRRPLocalShadowFaces");
        static readonly int s_Filter = Shader.PropertyToID("_GRRPLocalShadowFilter");
        static readonly int s_Bias = Shader.PropertyToID("_GRRPLocalShadowBias");
        static readonly ProfilingSampler s_Sampler = new("GRRP Local Shadow Atlas");

        // Same face order as Unity's CubemapFace.
        static readonly Vector3[] s_Forward = { Vector3.right, Vector3.left, Vector3.up, Vector3.down, Vector3.forward, Vector3.back };
        static readonly Vector3[] s_Up = { Vector3.up, Vector3.up, Vector3.back, Vector3.forward, Vector3.up, Vector3.up };

        [StructLayout(LayoutKind.Sequential)]
        internal struct Face
        {
            public Matrix4x4 viewProjection;
            public Vector4 rect; // origin in texels, resolution, validity
            public Vector4 depth; // device depth = x + y / axial depth, shadow strength, depth scale
        }

        struct Candidate
        {
            public int index, resolution;
            public float priority;
        }

        sealed class CachedLight
        {
            public Vector3 position;
            public float near, far;
            public int mask;
            public int historySlot = -1;
            public float historyRadius, historyStrength;
            public readonly RectInt[] tiles = new RectInt[kFaceCount];
            public readonly Face[] faces = new Face[kFaceCount];
        }

        readonly GRRPAsset m_Asset;
        readonly GpuBuffer m_Gpu = new("GRRP Local Shadow Faces", GraphicsBuffer.Target.Structured, Marshal.SizeOf<Face>(), kMaxLights * kFaceCount);
        readonly Face[] m_Faces = new Face[kMaxLights * kFaceCount];
        readonly RectInt[] m_Tiles = new RectInt[kFaceCount];
        readonly List<Candidate> m_Candidates = new();
        readonly List<Vector4> m_DirtyCasters = new();
        Dictionary<Light, CachedLight> m_Previous = new(), m_Current = new();
        RenderTexture m_Atlas;
        Material m_Clear;
        const int kIdleAtlasReleaseFrames = 60;
        int m_ClearPass, m_Size, m_Grid, m_EmptyFrames;
        int m_GeometryVersion, m_TerrainVersion, m_RasterKey, m_HistorySettings;
        public bool HasPcssHistoryLights { get; private set; }
        public bool HasRayTracedLights { get; private set; }
        public uint HistoryMap { get; private set; }
        long m_CasterVersion;
        bool[] m_Occupied = Array.Empty<bool>();

        public LocalShadowAtlas(GRRPAsset asset) => m_Asset = asset;

        public void Render(ScriptableRenderContext context, CommandBuffer cmd, GRRPWorld world, Camera camera, ref CullingResults culling,
            bool clusters, uint frameIndex, float windingSign, RectInt restore)
        {
            LocalShadowSettings settings = m_Asset.LocalShadows;
            LightingSetup lights = world.Lighting;
            bool usePcss = settings.filter == LocalShadowFilter.PCSS || (settings.filter == LocalShadowFilter.RayTraced && !RayTracingScene.Supported);
            bool accumulate = usePcss && settings.pcssTemporalAccumulation;
            int historySettings = HashCode.Combine(usePcss, settings.blockerSamples, settings.filterSamples,
                settings.maxFilterRadius, settings.penumbraOffset, settings.depthBias, settings.normalBias);
            bool reuseHistory = accumulate && historySettings == m_HistorySettings;
            m_HistorySettings = historySettings;
            HasPcssHistoryLights = false;
            HasRayTracedLights = false;
            HistoryMap = 0u;
            m_Candidates.Clear();
            if (settings.enabled)
                for (int i = 0; i < lights.PunctualCount; i++)
                {
                    LocalLightSource source = lights.Source(i);
                    Light light = source.light;
                    GpuPunctualLight data = lights.Data(i);
                    if (light.shadows == LightShadows.None || light.shadowStrength <= 0f)
                        continue;
                    if (settings.UsesRayTracing(source.settings, out LocalShadowRayTracingMode rtMode))
                    {
                        float rtRadius = light.shadows == LightShadows.Soft
                            ? GRRPLocalLight.ShadowRadius(source.settings, data.sourceRadius, settings) : 0f;
                        lights.SetRayTracedShadow(i, rtMode, rtRadius, light.shadowStrength);
                        HasRayTracedLights = true;
                        continue;
                    }
                    if (light.type != LightType.Point && (data.flags & PunctualLightFlags.ShapeMask) == 0u)
                        continue;
                    bool point = source.visibleIndex >= 0 && light.type == LightType.Point;
                    if (!point && !clusters)
                        continue;
                    int resolution = GRRPLocalLight.FaceResolution(light, source.settings, settings);
                    float distance = (data.position - camera.transform.position).sqrMagnitude;
                    float power = Mathf.Max(data.color.x, Mathf.Max(data.color.y, data.color.z));
                    m_Candidates.Add(new Candidate { index = i, resolution = resolution,
                        priority = power * data.range * data.range / Mathf.Max(distance, 1f) });
                }

            int faces = 0;
            if (m_Candidates.Count != 0)
            {
                m_EmptyFrames = 0;
                using (new ProfilingScope(cmd, s_Sampler))
                {
                    EnsureAtlas((int)settings.atlasSize);
                    Array.Clear(m_Occupied, 0, m_Occupied.Length);
                    m_Candidates.Sort((a, b) =>
                    {
                        int order = b.priority.CompareTo(a.priority);
                        return order != 0 ? order : lights.Source(a.index).light.GetHashCode().CompareTo(lights.Source(b.index).light.GetHashCode());
                    });
                    int cap = m_Atlas.IsCreated() ? Mathf.Clamp(settings.maxShadowedLights, 1, kMaxLights) : 0;
                    UpdateInvalidations(world, clusters);
                    foreach (Candidate candidate in m_Candidates)
                    {
                        if (faces / kFaceCount == cap)
                            break;
                        int resolution = candidate.resolution;
                        m_Previous.TryGetValue(lights.Source(candidate.index).light, out CachedLight previous);
                        while (resolution >= kTileSize && !ReuseCube(previous, resolution) && !ReserveCube(resolution))
                            resolution /= 2;
                        if (resolution < kTileSize)
                            break;
                        RenderLight(context, cmd, world, camera, ref culling, clusters, frameIndex, windingSign, restore,
                            candidate.index, faces, settings, accumulate, reuseHistory);
                        faces += kFaceCount;
                    }
                }
            }
            else if (!settings.enabled)
            {
                ReleaseRuntimeResources();
            }
            else if (m_Atlas != null && ++m_EmptyFrames >= kIdleAtlasReleaseFrames)
            {
                ReleaseRuntimeResources();
            }
            (m_Previous, m_Current) = (m_Current, m_Previous);
            m_Current.Clear();
            if (faces > 0)
                cmd.SetBufferData(m_Gpu.Buffer, m_Faces, 0, 0, faces);
            cmd.SetGlobalBuffer(s_Faces, m_Gpu.Buffer);
            if (m_Atlas != null && m_Atlas.IsCreated())
                cmd.SetGlobalTexture(s_Atlas, m_Atlas, RenderTextureSubElement.Depth);
            else
                cmd.SetGlobalTexture(s_Atlas, Texture2D.blackTexture);
            cmd.SetGlobalVector(s_Filter, new Vector4(faces, usePcss ? Mathf.Clamp(settings.blockerSamples, 4, 24) : 0,
                Mathf.Clamp(settings.filterSamples, 4, 32), Mathf.Clamp(settings.maxFilterRadius, 2f, 32f)));
            cmd.SetGlobalVector(s_Bias, new Vector4(settings.depthBias, settings.normalBias, Mathf.Clamp(settings.pcfBlurRadius, 0f, 8f), Mathf.Max(0f, settings.penumbraOffset)));
        }

        void UpdateInvalidations(GRRPWorld world, bool clusters)
        {
            m_DirtyCasters.Clear();
            int geometry = world.Geometry.ContentVersion, terrain = world.Terrain.ContentVersion;
            int key = HashCode.Combine(clusters, m_Asset.geometry.TrianglePixelError, m_Asset.shadows.lodBias,
                m_Asset.foliage.VoxelPixelError, m_Asset.foliage.PackedCoverage, m_Asset.foliage.voxelFoliage,
                world.Materials.Tessellation.ContentVersion, HashCode.Combine(m_Asset.geometry.TessellationEdgePixels, world.Clusters.TessellateShadows));
            if (key != m_RasterKey || geometry != m_GeometryVersion || terrain != m_TerrainVersion ||
                !world.Scene.GetShadowInvalidations(m_CasterVersion, m_DirtyCasters, kInvalidationBudget))
                m_Previous.Clear();
            m_RasterKey = key;
            m_GeometryVersion = geometry;
            m_TerrainVersion = terrain;
            m_CasterVersion = world.Scene.ShadowInvalidationSequence;
        }

        bool Dirty(Vector3 center, float range)
        {
            foreach (Vector4 caster in m_DirtyCasters)
            {
                float radius = range + caster.w;
                if (((Vector3)caster - center).sqrMagnitude <= radius * radius)
                    return true;
            }
            return false;
        }

        void RenderLight(ScriptableRenderContext context, CommandBuffer cmd, GRRPWorld world, Camera camera, ref CullingResults culling,
            bool clusters, uint frameIndex, float windingSign, RectInt restore, int index, int firstFace,
            LocalShadowSettings settings, bool accumulate, bool reuseHistory)
        {
            var source = world.Lighting.Source(index);
            var data = world.Lighting.Data(index);
            Light light = source.light;
            int mask = camera.cullingMask & light.cullingMask;
            float near = Mathf.Clamp(light.shadowNearPlane, 0.01f, data.range * 0.5f);
            float far = Mathf.Max(near + 0.01f, data.range);
            bool legacy = source.visibleIndex >= 0 && light.type == LightType.Point && culling.GetShadowCasterBounds(source.visibleIndex, out _);
            if (!m_Previous.TryGetValue(light, out CachedLight cache))
                cache = new CachedLight();
            bool dirty = cache.mask != mask || cache.position != data.position || cache.near != near || cache.far != far ||
                Dirty(data.position, far);
            bool redraw = legacy || dirty;
            float triangleError = m_Asset.geometry.TrianglePixelError * m_Asset.shadows.lodBias;
            int resolution = m_Tiles[0].width;
            float radius = light.shadows == LightShadows.Soft
                ? GRRPLocalLight.ShadowRadius(source.settings, data.sourceRadius, settings) : -1f;
            int slot = firstFace / kFaceCount;
            bool canAccumulate = accumulate && radius > 0f;
            if (canAccumulate)
            {
                HasPcssHistoryLights = true;
                if (reuseHistory && !dirty && cache.historySlot >= 0 && cache.tiles[0].width == resolution &&
                    cache.historyRadius == radius && cache.historyStrength == light.shadowStrength)
                    HistoryMap |= (uint)(cache.historySlot + 1) << (4 * slot);
            }
            cache.historySlot = canAccumulate ? slot : -1;
            cache.historyRadius = radius;
            cache.historyStrength = light.shadowStrength;
            // A guard band keeps the bilinear footprint valid at cube seams.
            float fov = 2f * Mathf.Atan(1f + 2f / resolution) * Mathf.Rad2Deg;
            for (int face = 0; face < kFaceCount; face++)
            {
                RectInt tile = m_Tiles[face];
                if (redraw || cache.tiles[face] != tile)
                {
                    Matrix4x4 view = Matrix4x4.TRS(data.position, Quaternion.LookRotation(s_Forward[face], s_Up[face]),
                        new Vector3(1f, 1f, -1f)).inverse;
                    Matrix4x4 projection = Matrix4x4.Perspective(fov, 1f, near, far);
                    ShadowSplitData split = default;
                    bool drawLegacy = legacy && culling.ComputePointShadowMatricesAndCullingPrimitives(source.visibleIndex,
                        (CubemapFace)face, fov - 90f, out _, out _, out split);
                    // Use the same matrices for both geometry paths. Unity's split is used only
                    // for its independent caster lists.
                    Matrix4x4 gpu = GL.GetGPUProjectionMatrix(projection, true);
                    Matrix4x4 gpuView = gpu * view;
                    if (clusters)
                    {
                        var shadowView = new ClusterView
                        {
                            viewProj = gpuView, prevViewProj = gpuView, cullingViewProj = projection * view,
                            position = data.position, lodOrigin = data.position, shadow = true, width = resolution, height = resolution,
                            lodScale = resolution * 0.5f * projection.m11 / triangleError,
                            voxelScale = resolution * 0.5f * projection.m11 / (m_Asset.foliage.VoxelPixelError * m_Asset.shadows.lodBias),
                            voxelCoverage = m_Asset.foliage.PackedCoverage, nearPlane = near, cullingMask = (uint)mask,
                            frameIndex = frameIndex, windingSign = windingSign
                        };
                        world.Clusters.RenderShadowView(cmd, shadowView, m_Atlas, tile, restore, true);
                    }
                    else
                        ClearTile(cmd, tile);

                    if (drawLegacy)
                    {
                        cmd.SetRenderTarget(m_Atlas, RenderBufferLoadAction.Load, RenderBufferStoreAction.Store);
                        cmd.SetViewport(new Rect(tile.x, tile.y, tile.width, tile.height));
                        cmd.SetViewProjectionMatrices(view, projection);
                        cmd.SetGlobalVector(ShaderIDs.ShadowBias, Vector4.zero);
                        cmd.SetGlobalVector(ShaderIDs.ShadowLightDirection, -s_Forward[face]);
                        var drawing = new ShadowDrawingSettings(culling, source.visibleIndex) { splitData = split };
                        cmd.DrawRendererList(context.CreateShadowRendererList(ref drawing));
                    }

                    cache.tiles[face] = tile;
                    cache.faces[face] = new Face
                    {
                        viewProjection = gpuView, rect = new Vector4(tile.x, tile.y, resolution, 1f),
                        depth = new Vector4(-gpu.m22, gpu.m23, 0f, 2f / (projection.m11 * resolution))
                    };
                }
                m_Faces[firstFace + face] = cache.faces[face];
                m_Faces[firstFace + face].depth.z = light.shadowStrength;
            }
            cache.position = data.position;
            cache.near = near;
            cache.far = far;
            cache.mask = mask;
            m_Current.Add(light, cache);
            world.Lighting.SetShadow(index, firstFace, radius);
        }

        void EnsureAtlas(int size)
        {
            size = Mathf.ClosestPowerOfTwo(Mathf.Clamp(size, 1024, 4096));
            if (m_Atlas != null && m_Size == size && m_Atlas.IsCreated())
                return;
            CameraRenderer.Release(ref m_Atlas);
            m_Previous.Clear();
            m_Size = size;
            m_Grid = size / kTileSize;
            m_Occupied = new bool[m_Grid * m_Grid];
            var desc = new RenderTextureDescriptor(size, size, GraphicsFormat.None, GraphicsFormat.D32_SFloat)
                { msaaSamples = 1, shadowSamplingMode = ShadowSamplingMode.RawDepth };
            m_Atlas = new RenderTexture(desc) { name = "GRRP Local Shadow Atlas", filterMode = FilterMode.Point, hideFlags = HideFlags.HideAndDontSave };
            m_Atlas.Create();
        }

        bool ReuseCube(CachedLight previous, int resolution)
        {
            if (previous == null || previous.tiles[0].width != resolution)
                return false;
            int block = resolution / kTileSize;
            foreach (RectInt tile in previous.tiles)
                if (!Free(tile.x / kTileSize, tile.y / kTileSize, block))
                    return false;
            for (int face = 0; face < kFaceCount; face++)
            {
                RectInt tile = previous.tiles[face];
                Fill(tile.x / kTileSize, tile.y / kTileSize, block, true);
                m_Tiles[face] = tile;
            }
            return true;
        }

        bool ReserveCube(int resolution)
        {
            int block = resolution / kTileSize, count = 0;
            for (int y = 0; y <= m_Grid - block && count < kFaceCount; y += block)
                for (int x = 0; x <= m_Grid - block && count < kFaceCount; x += block)
                    if (Free(x, y, block))
                    {
                        Fill(x, y, block, true);
                        m_Tiles[count++] = new RectInt(x * kTileSize, y * kTileSize, resolution, resolution);
                    }
            if (count == kFaceCount)
                return true;
            for (int i = 0; i < count; i++)
                Fill(m_Tiles[i].x / kTileSize, m_Tiles[i].y / kTileSize, block, false);
            return false;
        }

        bool Free(int x, int y, int size)
        {
            for (int dy = 0; dy < size; dy++)
                for (int dx = 0; dx < size; dx++)
                    if (m_Occupied[(y + dy) * m_Grid + x + dx])
                        return false;
            return true;
        }

        void Fill(int x, int y, int size, bool value)
        {
            for (int dy = 0; dy < size; dy++)
                for (int dx = 0; dx < size; dx++)
                    m_Occupied[(y + dy) * m_Grid + x + dx] = value;
        }

        void ClearTile(CommandBuffer cmd, RectInt tile)
        {
            if (m_Clear == null)
            {
                m_Clear = CoreUtils.CreateEngineMaterial(GRRPResources.Utility);
                m_ClearPass = m_Clear.FindPass("ClearDepthTile");
            }
            cmd.SetRenderTarget(m_Atlas, RenderBufferLoadAction.Load, RenderBufferStoreAction.Store);
            cmd.SetViewport(new Rect(tile.x, tile.y, tile.width, tile.height));
            cmd.DrawProcedural(Matrix4x4.identity, m_Clear, m_ClearPass, MeshTopology.Triangles, 3);
        }

        public void ReleaseRuntimeResources()
        {
            CameraRenderer.Release(ref m_Atlas);
            m_Size = 0;
            m_Grid = 0;
            m_EmptyFrames = 0;
            m_Previous.Clear();
            m_Current.Clear();
        }

        public void Disable(CommandBuffer cmd)
        {
            HasPcssHistoryLights = false;
            HasRayTracedLights = false;
            HistoryMap = 0u;
            cmd.SetGlobalBuffer(s_Faces, m_Gpu.Buffer);
            cmd.SetGlobalTexture(s_Atlas, Texture2D.blackTexture);
            cmd.SetGlobalVector(s_Filter, Vector4.zero);
            cmd.SetGlobalVector(s_Bias, Vector4.zero);
        }

        public void Bind(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            cmd.SetComputeBufferParam(shader, kernel, s_Faces, m_Gpu.Buffer);
            if (m_Atlas != null && m_Atlas.IsCreated())
                cmd.SetComputeTextureParam(shader, kernel, s_Atlas, m_Atlas, 0, RenderTextureSubElement.Depth);
            else
                cmd.SetComputeTextureParam(shader, kernel, s_Atlas, Texture2D.blackTexture);
        }

        public void Dispose()
        {
            m_Gpu.Dispose();
            CameraRenderer.Release(ref m_Atlas);
            CoreUtils.Destroy(m_Clear);
        }
    }
}
