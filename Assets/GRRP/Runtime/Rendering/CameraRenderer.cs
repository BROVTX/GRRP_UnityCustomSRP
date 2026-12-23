using System;
using System.Diagnostics;
using System.Threading;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RendererUtils;

namespace GRRP
{
    sealed class CameraRenderer : IDisposable
    {
        static readonly ShaderTagId s_GBufferTag = new ShaderTagId("GRRPGBuffer");
        static readonly ShaderTagId s_ForwardTag = new ShaderTagId("GRRPForward");
        static readonly ShaderTagId s_UnlitTag = new ShaderTagId("SRPDefaultUnlit");
        static readonly ShaderTagId[] s_PreviewTags = { new ShaderTagId("GRRPPreview"), s_UnlitTag };

        static readonly int s_FrameGenColorInId = Shader.PropertyToID("_GRRPFrameGenColorIn");
        static readonly int s_FrameGenColorOutId = Shader.PropertyToID("_GRRPFrameGenColorOut");
        static readonly int s_FrameGenDepthId = Shader.PropertyToID("_GRRPFrameGenDepth");
        static readonly int s_FrameGenMotionId = Shader.PropertyToID("_GRRPFrameGenMotion");
        static readonly int s_FrameGenSizeId = Shader.PropertyToID("_GRRPFrameGenSize");
        static readonly int s_RRDiffuseAlbedoId = Shader.PropertyToID("_GRRPRRDiffuseAlbedo");
        static readonly int s_RRSpecularAlbedoId = Shader.PropertyToID("_GRRPRRSpecularAlbedo");
        static readonly int s_RRNormalRoughnessId = Shader.PropertyToID("_GRRPRRNormalRoughness");
        static readonly int s_RRSpecularHitDistId = Shader.PropertyToID("_GRRPRRSpecularHitDist");
        static readonly int s_ReflectionHitDistId = Shader.PropertyToID("_GRRPReflectionHitDist");
        static readonly int s_ReflectionHitDistValidId = Shader.PropertyToID("_GRRPReflectionHitDistValid");
        static readonly ProfilingSampler s_BVHDebug = new ProfilingSampler("GRRP BVH Debug");

        readonly GRRPAsset m_Asset;
        readonly Camera m_Camera;
        readonly PostProcessor m_Post;
        readonly CameraReconstruction m_Reconstruction = new CameraReconstruction();
        readonly CameraEffect[] m_Effects;
        readonly StatisticsOverlay m_StatisticsOverlay;
        readonly SoftShadowEffect m_SoftShadows = new SoftShadowEffect();
        readonly LocalRayTracedLightEffect m_LocalRayTracedLights = new LocalRayTracedLightEffect();
        readonly ReflectionsEffect m_Reflections = new ReflectionsEffect();
        readonly VoxelFoliageEffect m_VoxelFoliage = new VoxelFoliageEffect();
        readonly CloudsEffect m_Clouds = new CloudsEffect();
        readonly PathTracingEffect m_PathTracing = new PathTracingEffect();
        readonly ShadowRenderer m_Shadows;
        readonly LocalShadowAtlas m_LocalShadows;
        readonly LocalShadowHistory m_LocalShadowHistory = new();
        readonly VolumetricFog m_VolumetricFog = new();
        readonly ComputeShader m_Lighting;
        readonly ComputeShader m_LocalLighting;
        readonly int kLocalDirect = -1;
        readonly int kDeferred, kDeferredLocalTemporal, kDebug, kDensity, kOverdraw, kTriangleTint, kWriteDeferredRRGuides = -1;
        RenderTexture m_TriangleTint;
        RenderTexture m_Overdraw;
        readonly RenderTargetIdentifier[] m_GBufferTargets = new RenderTargetIdentifier[5];

        RenderTexture m_Visibility;
        RenderTexture m_SoftwareDepth, m_SoftwareVisibility;
        GraphicsBuffer m_SoftwarePacked;
        NativeBindingSource m_SoftwarePackedBinding, m_SoftwareHiZBinding;
        RenderTexture m_Depth;
        RenderTexture m_GBuffer0;
        RenderTexture m_GBuffer1;
        RenderTexture m_GBuffer2;
        RenderTexture m_Color;
        RenderTexture m_LocalDirect;
        RenderTexture m_Velocity;
        RenderTexture m_MaterialMap;
        RenderTexture m_InstanceMap;
        RenderTexture m_HiZ;
        RenderTexture m_TessellationVisibility;
        RenderTexture m_FrameGenScene;
        RenderTexture m_FrameGenColor;
        RenderTexture m_FrameGenDepth;
        RenderTexture m_FrameGenMotion;
        RenderTexture m_RRDiffuseAlbedo;
        RenderTexture m_RRSpecularAlbedo;
        RenderTexture m_RRNormalRoughness;
        RenderTexture m_RRSpecularHitDist;
        const int kRRGuidesIdleReleaseFrames = 2;
        int m_RRGuidesIdleFrames;
        ComputeShader m_FrameGenPrepShader;
        int m_FrameGenPrepKernel = -1;
        bool m_HiZValid;
        int m_Width;
        int m_Height;

        Matrix4x4 m_PrevViewProj, m_PrevRelativeViewProj;
        Vector3 m_PrevCameraOrigin;
        bool m_HasHistory;
        uint m_FrameIndex;
        int m_LastFrame = -1;
        int m_LastNonce = -1;
        float m_LastTime;
        long m_LastPaceTimestamp;

        public CameraRenderer(GRRPAsset asset, Camera camera)
        {
            m_Asset = asset;
            m_Camera = camera;
            m_Post = new PostProcessor();
            m_Effects = new CameraEffect[] { m_SoftShadows, m_LocalRayTracedLights, new GlobalIlluminationEffect(), new AmbientOcclusionEffect(), m_Reflections, m_Clouds, m_VoxelFoliage };
            m_StatisticsOverlay = new StatisticsOverlay();
            m_Shadows = new ShadowRenderer(asset);
            m_LocalShadows = new LocalShadowAtlas(asset);
            m_Lighting = GRRPResources.Lighting;
            m_LocalLighting = GRRPResources.LocalLighting;
            if (m_LocalLighting != null && m_LocalLighting.HasKernel("LocalDirectLighting"))
            {
                kLocalDirect = m_LocalLighting.FindKernel("LocalDirectLighting");
                if (!m_LocalLighting.IsSupported(kLocalDirect))
                    kLocalDirect = -1;
            }
            kDeferred = m_Lighting.FindKernel("DeferredLighting");
            kDeferredLocalTemporal = m_Lighting.HasKernel("DeferredLightingLocalTemporal")
                ? m_Lighting.FindKernel("DeferredLightingLocalTemporal") : -1;
            if (kDeferredLocalTemporal >= 0 && !m_Lighting.IsSupported(kDeferredLocalTemporal))
                kDeferredLocalTemporal = -1;
            kDebug = m_Lighting.FindKernel("DebugView");
            kTriangleTint = m_Lighting.FindKernel("PrepareTriangleTint");
            kDensity = m_Lighting.FindKernel("DebugDensity");
            kOverdraw = m_Lighting.FindKernel("DebugOverdraw");
            kWriteDeferredRRGuides = m_Lighting.HasKernel("WriteDeferredRRGuides")
                ? m_Lighting.FindKernel("WriteDeferredRRGuides") : -1;
            if (kWriteDeferredRRGuides >= 0 && !m_Lighting.IsSupported(kWriteDeferredRRGuides))
                kWriteDeferredRRGuides = -1;
        }

        public Camera Camera => m_Camera;
        internal RenderTexture ColorTarget => m_Color;
        internal RenderTexture ShadowAtlas => m_Shadows.Atlas;
        internal ShadowRenderer Shadows => m_Shadows;
        internal bool HasRayTracedLocalLights => m_LocalShadows.HasRayTracedLights;
        internal GRRPAsset Asset => m_Asset;
        internal uint FrameIndex => m_FrameIndex;
        internal double LastRenderTime { get; private set; }
        internal bool ValidHistory => m_HasHistory;
        internal Matrix4x4 ViewProjection { get; private set; }
        internal Matrix4x4 PrevViewProjection => m_PrevViewProj;
        internal Matrix4x4 RelativeViewProj { get; private set; }
        internal Matrix4x4 RelativeInvViewProj { get; private set; }
        internal Vector3 CameraOrigin { get; private set; }
        internal Vector4 FogParams { get; private set; }
        internal Vector4 FogColor { get; private set; }
        internal Vector4 FogSunParams { get; private set; }
        internal bool UseDlssRayReconstruction { get; private set; }
        internal RayReconstructionGuides RRGuides => UseDlssRayReconstruction
            ? new RayReconstructionGuides(m_RRDiffuseAlbedo, m_RRSpecularAlbedo, m_RRNormalRoughness, m_RRSpecularHitDist)
            : default;
        // Scene tracing service of this camera: distance fields, screen tracing and ray tracing
        // shared by the effects that trace rays.
        internal SceneTracing SceneTracing { get; } = new SceneTracing();
        // Shared ray tracing scene for this frame, or null when no effect traces hardware rays or
        // the device cannot.
        internal RayTracingScene RayTracing => SceneTracing.RayTracing;
        internal Vector2 JitterPixels { get; private set; }
        internal Vector2 VoxelJitterPixels => m_VoxelFoliage.Jitter(m_FrameIndex);
        internal RenderTexture GBuffer2 => m_GBuffer2;
        internal RenderTexture GBuffer0 => m_GBuffer0;
        internal RenderTexture GBuffer1 => m_GBuffer1;
        internal RenderTexture DepthTarget => m_Depth;
        internal RenderTexture VisibilityTarget => m_Visibility;
        internal RenderTexture VelocityTarget => m_Velocity;
        internal PostProcessor Post => m_Post;
        public RenderTexture Visibility => m_Visibility;
        public RenderTexture InstanceMap => m_InstanceMap;
        public int Width => m_Width;
        public int Height => m_Height;
        // Size the camera output is reconstructed to; equals Width and Height without upscaling.
        public int OutputWidth { get; private set; }
        public int OutputHeight { get; private set; }
        public int DisplayWidth { get; private set; }
        public int DisplayHeight { get; private set; }

        internal static RenderTexture Create(string name, int width, int height, GraphicsFormat format, bool uav, bool mips = false)
        {
            var desc = new RenderTextureDescriptor(width, height, format, GraphicsFormat.None, mips ? 0 : 1)
            {
                enableRandomWrite = uav,
                useMipMap = mips,
                autoGenerateMips = false,
                msaaSamples = 1
            };
            var rt = new RenderTexture(desc) { name = name, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
            rt.Create();
            return rt;
        }

        internal static void Release(ref RenderTexture rt)
        {
            if (rt == null)
                return;
            rt.Release();
            UnityEngine.Object.DestroyImmediate(rt);
            rt = null;
        }

        void EnsureTargets(int width, int height, bool instanceMap)
        {
            if (m_Width != width || m_Height != height || m_Color == null)
            {
                ReleaseTargets();
                m_Width = width;
                m_Height = height;
                m_Visibility = Create("GRRP Visibility", width, height, GraphicsFormat.R32_UInt, false);
                var depthDesc = new RenderTextureDescriptor(width, height, GraphicsFormat.None, GraphicsFormat.D32_SFloat) { msaaSamples = 1 };
                m_Depth = new RenderTexture(depthDesc) { name = "GRRP Depth", filterMode = FilterMode.Point, hideFlags = HideFlags.HideAndDontSave };
                m_Depth.Create();
                m_GBuffer0 = Create("GRRP GBuffer0", width, height, GraphicsFormat.R8G8B8A8_SRGB, false);
                m_GBuffer1 = Create("GRRP GBuffer1", width, height, GraphicsFormat.A2B10G10R10_UNormPack32, false);
                m_GBuffer2 = Create("GRRP GBuffer2", width, height, GraphicsFormat.R8G8B8A8_UNorm, false);
                m_Color = Create("GRRP Color", width, height, GraphicsFormat.R16G16B16A16_SFloat, true);
                m_Color.filterMode = FilterMode.Bilinear;
                m_Velocity = Create("GRRP Velocity", width, height, GraphicsFormat.R16G16_SFloat, false);
                m_MaterialMap = Create("GRRP Material Map", width, height, GraphicsFormat.R16_UInt, true);
                m_HiZ = Create("GRRP HiZ", width, height, GraphicsFormat.R32_SFloat, true, true);
                m_HiZValid = false;
                m_HasHistory = false;
                m_Post.InvalidateHistory();
            }
            if (instanceMap && m_InstanceMap == null)
                m_InstanceMap = Create("GRRP Instance Map", width, height, GraphicsFormat.R32_UInt, true);
            else if (!instanceMap && m_InstanceMap != null)
                Release(ref m_InstanceMap);
        }

        void ReleaseTargets()
        {
            Release(ref m_Overdraw);
            Release(ref m_SoftwareDepth);
            Release(ref m_SoftwareVisibility);
            ReleasePackedSoftware();
            m_SoftwareHiZBinding = default;
            Release(ref m_TessellationVisibility);
            Release(ref m_TriangleTint);
            Release(ref m_Visibility);
            Release(ref m_Depth);
            Release(ref m_GBuffer0);
            Release(ref m_GBuffer1);
            Release(ref m_GBuffer2);
            Release(ref m_Color);
            Release(ref m_LocalDirect);
            Release(ref m_Velocity);
            Release(ref m_MaterialMap);
            Release(ref m_InstanceMap);
            Release(ref m_HiZ);
            Release(ref m_FrameGenScene);
            Release(ref m_FrameGenColor);
            Release(ref m_FrameGenDepth);
            Release(ref m_FrameGenMotion);
            ReleaseRRGuides();
        }

        void EnsureRRGuides(int width, int height)
        {
            if (m_RRDiffuseAlbedo != null && m_RRDiffuseAlbedo.width == width && m_RRDiffuseAlbedo.height == height &&
                m_RRDiffuseAlbedo.IsCreated() && m_RRSpecularAlbedo != null && m_RRSpecularAlbedo.IsCreated() &&
                m_RRNormalRoughness != null && m_RRNormalRoughness.IsCreated() &&
                m_RRSpecularHitDist != null && m_RRSpecularHitDist.IsCreated())
                return;

            ReleaseRRGuides();
            // Diffuse and specular albedos are strictly saturated [0, 1] in Lighting.compute and PathTracing.hlsl.
            m_RRDiffuseAlbedo = Create("GRRP RR Diffuse Albedo", width, height, GraphicsFormat.R8G8B8A8_UNorm, true);
            m_RRSpecularAlbedo = Create("GRRP RR Specular Albedo", width, height, GraphicsFormat.R8G8B8A8_UNorm, true);
            m_RRNormalRoughness = Create("GRRP RR Normal Roughness", width, height, GraphicsFormat.R16G16B16A16_SFloat, true);
            m_RRSpecularHitDist = Create("GRRP RR Specular Hit Distance", width, height, GraphicsFormat.R16_SFloat, true);
            m_RRGuidesIdleFrames = 0;
        }

        void ReleaseRRGuides()
        {
            Release(ref m_RRDiffuseAlbedo);
            Release(ref m_RRSpecularAlbedo);
            Release(ref m_RRNormalRoughness);
            Release(ref m_RRSpecularHitDist);
            m_RRGuidesIdleFrames = 0;
        }

        static Matrix4x4 CameraRelativeView(Matrix4x4 view, Vector3 origin)
        {
            // A normal camera view has no translation in these coordinates. Preserve
            // offsets in custom views when they exceed the precision of the world matrix.
            for (int i = 0; i < 3; i++)
            {
                double x = (double)view[i, 0] * origin.x, y = (double)view[i, 1] * origin.y, z = (double)view[i, 2] * origin.z;
                double offset = x + y + z + view[i, 3];
                double uncertainty = 2e-7 * (Math.Abs(x) + Math.Abs(y) + Math.Abs(z) + Math.Abs(view[i, 3]));
                view[i, 3] = Math.Abs(offset) > uncertainty ? (float)offset : 0f;
            }
            return view;
        }

        static Vector2 JitterInPixels(Matrix4x4 jittered, Matrix4x4 reference, int width, int height)
        {
            var point = new Vector4(0f, 0f, -1f, 1f);
            Vector4 a = jittered * point;
            Vector4 b = reference * point;
            Vector2 ndc = new Vector2(a.x / a.w - b.x / b.w, a.y / a.w - b.y / b.w);
            return new Vector2(ndc.x * 0.5f * width, -ndc.y * 0.5f * height);
        }

        static Vector2 Halton(uint index)
        {
            return new Vector2(HaltonSequence(index, 2), HaltonSequence(index, 3));
        }

        static float HaltonSequence(uint index, uint radix)
        {
            float result = 0f;
            float fraction = 1f / radix;
            while (index > 0)
            {
                result += (index % radix) * fraction;
                index /= radix;
                fraction /= radix;
            }
            return result;
        }

        bool SupportsClusters()
        {
            CameraType type = m_Camera.cameraType;
            return type == CameraType.Game || type == CameraType.SceneView || type == CameraType.Reflection;
        }

        // statistics receives the overlay requests of this camera; statisticsCamera marks the
        // camera whose scene statistics are collected.
        public void Render(ScriptableRenderContext context, GRRPWorld world, StatisticsCollector statistics = null, bool statisticsCamera = false)
        {
            LastRenderTime = Time.realtimeSinceStartupAsDouble;
            Camera camera = m_Camera;
#if UNITY_EDITOR
            if (camera.cameraType == CameraType.SceneView)
                ScriptableRenderContext.EmitWorldGeometryForSceneView(camera);
#endif
            if (!camera.TryGetCullingParameters(out ScriptableCullingParameters cullingParameters))
                return;
            bool pathTracing = camera.cameraType != CameraType.Preview && m_PathTracing.IsActive(this);
            cullingParameters.shadowDistance = pathTracing ? 0f : Mathf.Min(m_Asset.shadows.maxDistance, camera.farClipPlane);
            CullingResults culling = context.Cull(ref cullingParameters);
            if (camera.cameraType == CameraType.Preview)
            {
                RenderPreview(context, camera, culling);
                return;
            }

            camera.TryGetComponent(out GRRPCamera cameraSettings);
            bool lightingDebug = pathTracing && m_PathTracing.IsDebugView(this);
            if (!pathTracing)
                foreach (var effect in m_Effects)
                    lightingDebug |= effect.IsDebugView(this);
            bool temporalAllowed = !lightingDebug && camera.cameraType != CameraType.Reflection && m_Asset.debugView == GRRPDebugView.None;
            bool fieldDebug = !pathTracing && lightingDebug && GlobalIlluminationEffect.UsesDistanceFieldDebug(camera, m_Asset);
            float scale = camera.cameraType == CameraType.Game && !fieldDebug && !m_Asset.RayTracingDebug ? m_Asset.quality.renderScale : 1f;
            ReconstructionFrame reconstruction = m_Reconstruction.Prepare(camera, cameraSettings, scale, temporalAllowed);
            UseDlssRayReconstruction = reconstruction.UseDlssRayReconstruction;
            int width = reconstruction.InputSize.x, height = reconstruction.InputSize.y;
            int outputWidth = reconstruction.OutputSize.x, outputHeight = reconstruction.OutputSize.y;
            int lodWidth = reconstruction.ReferenceSize.x, lodHeight = reconstruction.ReferenceSize.y;
            OutputWidth = outputWidth;
            OutputHeight = outputHeight;
            DisplayWidth = reconstruction.DisplaySize.x;
            DisplayHeight = reconstruction.DisplaySize.y;
            bool sceneView = camera.cameraType == CameraType.SceneView;
            bool clusters = world.Clusters.HasWork && SupportsClusters();
            bool fieldOwners = !pathTracing && GlobalIlluminationEffect.NeedsInstanceMap(camera, m_Asset);
            EnsureTargets(width, height, clusters && (sceneView || fieldOwners));
            if (UseDlssRayReconstruction)
            {
                EnsureRRGuides(width, height);
                m_RRGuidesIdleFrames = 0;
            }
            bool ptUsesGBuffer = !pathTracing || (PathTracingEffect.Settings?.useGBufferPrimary.value ?? true);
            m_VoxelFoliage.Prepare(this, clusters && world.Clusters.UseNative && !lightingDebug && ptUsesGBuffer);

            if (m_LastFrame != Time.frameCount || m_LastNonce != GRRPPipeline.FrameNonce)
            {
                m_LastFrame = Time.frameCount;
                m_LastNonce = GRRPPipeline.FrameNonce;
                m_FrameIndex++;
            }
            float time = Time.realtimeSinceStartup;
            float deltaTime = m_LastTime > 0f ? time - m_LastTime : 0f;
            m_LastTime = time;

            context.SetupCameraProperties(camera);
            CommandBuffer cmd = CommandBufferPool.Get();
            using (new ProfilingScope(cmd, Profiling.Frame))
            {
                world.Clusters.BeginCamera(cmd);
                PrepareView(cmd, camera, cameraSettings, reconstruction, width, height, lodWidth, time, deltaTime, out FrameView frame);
                world.Lighting.Setup(cmd, ref culling, m_Asset.quality.maxPunctualLights, world.Sky, camera);
                SetupFog(cmd, camera);
                RenderGBuffer(context, cmd, world, camera, culling, frame, clusters, width, height, lodHeight, statistics, statisticsCamera);
                RenderLighting(context, cmd, world, camera, ref culling, frame, clusters, width, height, lodHeight, temporalAllowed, pathTracing);

                if (!lightingDebug && m_Asset.debugView == GRRPDebugView.None)
                {
                    RenderEffects(cmd, world, CameraEffectStage.AfterOpaque);
                    m_Reconstruction.CaptureOpaque(cmd, reconstruction, m_Color);
                    using (new ProfilingScope(cmd, Profiling.Transparent))
                    {
                        cmd.SetRenderTarget(m_Color, m_Depth);
                        var transparent = new RendererListDesc(new[] { s_ForwardTag, s_UnlitTag }, culling, camera)
                        {
                            sortingCriteria = SortingCriteria.CommonTransparent,
                            renderQueueRange = RenderQueueRange.transparent,
                            rendererConfiguration = PerObjectData.LightProbe
                        };
                        cmd.DrawRendererList(context.CreateRendererList(transparent));
                    }
                }

                cmd.SetGlobalTexture(ShaderIDs.Depth, m_Depth, RenderTextureSubElement.Depth);
                cmd.SetGlobalTexture(ShaderIDs.Velocity, m_Velocity);
                RenderTexture final;
                using (new ProfilingScope(cmd, Profiling.Reconstruction))
                    final = m_Reconstruction.Resolve(cmd, camera, cameraSettings, m_Post, reconstruction,
                        m_Color, m_Depth, m_Velocity, frame.jitterPixels, deltaTime, m_HasHistory,
                        RRGuides, frame.view, frame.projection, frame.nonJitteredViewProj, m_PrevViewProj, m_FrameIndex);
                // Defer destroying RR guide textures until after m_Reconstruction.Resolve has released
                // the Streamline DLSS-RR viewport and at least 2 idle frames have passed.
                if (!UseDlssRayReconstruction && m_RRDiffuseAlbedo != null && ++m_RRGuidesIdleFrames >= kRRGuidesIdleReleaseFrames)
                    ReleaseRRGuides();

                RenderTargetIdentifier target = camera.targetTexture != null ? new RenderTargetIdentifier(camera.targetTexture) : new RenderTargetIdentifier(BuiltinRenderTextureType.CameraTarget);
                bool flip = SystemInfo.graphicsUVStartsAtTop && camera.targetTexture != null;
                bool encode = camera.targetTexture != null && !GraphicsFormatUtility.IsSRGBFormat(camera.targetTexture.graphicsFormat) && !GraphicsFormatUtility.IsHDRFormat(camera.targetTexture.graphicsFormat) && QualitySettingsColorSpaceIsLinear();
                bool writeDepth = width == camera.pixelWidth && height == camera.pixelHeight && camera.targetTexture == null;
                GraphicsBuffer selection = null;
                int selectionCount = 0;
                if (sceneView && !m_Asset.RayTracingDebug)
                    selection = world.GetSelection(out selectionCount);
                FrameGenSettings fgSettings = cameraSettings != null && cameraSettings.frameGen != null ? cameraSettings.frameGen : GRRPCamera.DefaultFrameGen;
                if (!Application.isEditor && camera.cameraType == CameraType.Game && camera.targetTexture == null)
                    NativeFrameGen.SyncPlayer(fgSettings, camera.pixelWidth, camera.pixelHeight);
                bool frameGenActive = camera.cameraType == CameraType.Game && camera.targetTexture == null && NativeFrameGen.IsOpen;
                bool frameGenUI = frameGenActive && fgSettings.renderUI;
                if (frameGenActive)
                {
                    if (!NativeFrameGen.IsEmbedded)
                        NativeFrameGen.PumpInput(fgSettings.forwardInput);
                    int fgWidth = Mathf.Max(FrameGenSettings.MinCustomDimension, NativeFrameGen.ActiveWidth);
                    int fgHeight = Mathf.Max(FrameGenSettings.MinCustomDimension, NativeFrameGen.ActiveHeight);
                    if (m_FrameGenScene == null || m_FrameGenScene.width != fgWidth || m_FrameGenScene.height != fgHeight || !m_FrameGenScene.IsCreated() || m_FrameGenColor == null || !m_FrameGenColor.IsCreated())
                    {
                        Release(ref m_FrameGenScene);
                        Release(ref m_FrameGenColor);
                        Release(ref m_FrameGenDepth);
                        Release(ref m_FrameGenMotion);
                        m_FrameGenScene = Create("GRRP FrameGen Scene", fgWidth, fgHeight, GraphicsFormat.R8G8B8A8_UNorm, false);
                        m_FrameGenScene.filterMode = FilterMode.Bilinear;
                        m_FrameGenColor = Create("GRRP FrameGen Color", fgWidth, fgHeight, GraphicsFormat.R8G8B8A8_UNorm, true);
                        m_FrameGenColor.filterMode = FilterMode.Bilinear;
                        m_FrameGenDepth = Create("GRRP FrameGen Depth", fgWidth, fgHeight, GraphicsFormat.R32_SFloat, true);
                        m_FrameGenMotion = Create("GRRP FrameGen Motion", fgWidth, fgHeight, GraphicsFormat.R16G16_SFloat, true);
                    }
                    bool fgEncode = QualitySettingsColorSpaceIsLinear();
                    bool fgFlip = SystemInfo.graphicsUVStartsAtTop;
                    m_Post.Render(cmd, final, m_Depth, new Vector4(m_FrameIndex % 1024, time, deltaTime, 0f), outputWidth, outputHeight, new Vector2Int(fgWidth, fgHeight), m_FrameGenScene, new Rect(0f, 0f, fgWidth, fgHeight), fgFlip, fgEncode, false, m_InstanceMap, new Vector2Int(width, height), selection, selectionCount, deltaTime, !m_HasHistory, lightingDebug || m_Asset.debugView != GRRPDebugView.None && !m_Asset.LitTriangleDebug);
                    if (frameGenUI)
                    {
                        cmd.SetRenderTarget(m_FrameGenScene);
                        cmd.SetViewport(new Rect(0f, 0f, fgWidth, fgHeight));
                        cmd.SetViewProjectionMatrices(frame.view, frame.projection);
                        cmd.DrawRendererList(context.CreateUIOverlayRendererList(camera));
                        DrawStatistics(cmd, camera, statistics, fgFlip);
                    }
                    if (m_FrameGenPrepShader == null)
                    {
                        m_FrameGenPrepShader = GRRPResources.Temporal;
                        if (m_FrameGenPrepShader != null && m_FrameGenPrepShader.HasKernel("PrepareFrameGen"))
                            m_FrameGenPrepKernel = m_FrameGenPrepShader.FindKernel("PrepareFrameGen");
                    }
                    if (m_FrameGenPrepKernel >= 0)
                    {
                        cmd.SetComputeVectorParam(m_FrameGenPrepShader, s_FrameGenSizeId, new Vector4(fgWidth, fgHeight, 1f / fgWidth, 1f / fgHeight));
                        cmd.SetComputeTextureParam(m_FrameGenPrepShader, m_FrameGenPrepKernel, s_FrameGenColorInId, m_FrameGenScene);
                        cmd.SetComputeTextureParam(m_FrameGenPrepShader, m_FrameGenPrepKernel, s_FrameGenColorOutId, m_FrameGenColor);
                        cmd.SetComputeTextureParam(m_FrameGenPrepShader, m_FrameGenPrepKernel, ShaderIDs.Depth, m_Depth, 0, RenderTextureSubElement.Depth);
                        cmd.SetComputeTextureParam(m_FrameGenPrepShader, m_FrameGenPrepKernel, ShaderIDs.Velocity, m_Velocity);
                        cmd.SetComputeTextureParam(m_FrameGenPrepShader, m_FrameGenPrepKernel, s_FrameGenDepthId, m_FrameGenDepth);
                        cmd.SetComputeTextureParam(m_FrameGenPrepShader, m_FrameGenPrepKernel, s_FrameGenMotionId, m_FrameGenMotion);
                        cmd.DispatchCompute(m_FrameGenPrepShader, m_FrameGenPrepKernel, (fgWidth + 7) / 8, (fgHeight + 7) / 8, 1);
                    }
                    Vector2 fgJitter = new Vector2(frame.jitterPixels.x * ((float)fgWidth / Mathf.Max(1, width)), frame.jitterPixels.y * ((float)fgHeight / Mathf.Max(1, height)));
                    NativeFrameGen.Submit(cmd, camera, m_FrameGenColor, m_FrameGenDepth, m_FrameGenMotion, frame.projection, frame.nonJitteredViewProj, m_PrevViewProj, fgJitter, deltaTime, m_FrameIndex, !m_HasHistory);
                    m_Post.Blit(cmd, m_FrameGenScene, target, camera.pixelRect, fgFlip);
                }
                else
                {
                    if (m_FrameGenScene != null || m_FrameGenColor != null)
                    {
                        Release(ref m_FrameGenScene);
                        Release(ref m_FrameGenColor);
                        Release(ref m_FrameGenDepth);
                        Release(ref m_FrameGenMotion);
                    }
                    m_Post.Render(cmd, final, m_Depth, new Vector4(m_FrameIndex % 1024, time, deltaTime, 0f), outputWidth, outputHeight, new Vector2Int(camera.pixelWidth, camera.pixelHeight), target, camera.pixelRect, flip, encode, writeDepth, m_InstanceMap, new Vector2Int(width, height), selection, selectionCount, deltaTime, !m_HasHistory, lightingDebug || m_Asset.debugView != GRRPDebugView.None && !m_Asset.LitTriangleDebug);
                }

                m_PrevViewProj = frame.nonJitteredViewProj;
                m_PrevRelativeViewProj = frame.relativeNonJitteredViewProj;
                m_PrevCameraOrigin = frame.cameraOrigin;
                m_HasHistory = true;

                cmd.SetRenderTarget(target);
                cmd.SetViewport(camera.pixelRect);
                cmd.SetViewProjectionMatrices(frame.view, frame.projection);
#if UNITY_EDITOR
                if (UnityEditor.Handles.ShouldRenderGizmos())
                {
                    cmd.DrawRendererList(context.CreateGizmoRendererList(camera, GizmoSubset.PreImageEffects));
                    cmd.DrawRendererList(context.CreateGizmoRendererList(camera, GizmoSubset.PostImageEffects));
                }
                if (sceneView)
                    cmd.DrawRendererList(context.CreateWireOverlayRendererList(camera));
#endif
                if (!frameGenUI)
                {
                    if (camera.cameraType == CameraType.Game)
                        cmd.DrawRendererList(context.CreateUIOverlayRendererList(camera));
                    DrawStatistics(cmd, camera, statistics, flip);
                }
            }

            context.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);
            if (camera.cameraType == CameraType.Game && cameraSettings != null && cameraSettings.targetFrameRate > 0)
                PaceFrameRate(cameraSettings.targetFrameRate);
            else
                m_LastPaceTimestamp = 0;
        }

        void PaceFrameRate(int targetFps)
        {
            long now = Stopwatch.GetTimestamp();
            if (m_LastPaceTimestamp == 0)
            {
                m_LastPaceTimestamp = now;
                return;
            }
            double targetTicks = (double)Stopwatch.Frequency / targetFps;
            long deadline = m_LastPaceTimestamp + (long)targetTicks;
            if (now < deadline)
            {
                double remainingMs = (deadline - now) * 1000.0 / Stopwatch.Frequency;
                if (remainingMs > 2.0)
                    Thread.Sleep((int)(remainingMs - 1.5));
                while (Stopwatch.GetTimestamp() < deadline)
                    Thread.SpinWait(16);
                now = Stopwatch.GetTimestamp();
            }
            m_LastPaceTimestamp = now;
        }

        struct FrameView
        {
            public Matrix4x4 view, projection, jittered, relativeView;
            public Matrix4x4 viewProj, relativeViewProj, nonJitteredViewProj, relativeNonJitteredViewProj;
            public Vector3 cameraOrigin;
            public Vector2 jitterPixels, voxelJitter;
            public float windingSign;
        }

        void PrepareView(CommandBuffer cmd, Camera camera, GRRPCamera cameraSettings, in ReconstructionFrame reconstruction,
            int width, int height, int lodWidth, float time, float deltaTime, out FrameView frame)
        {
            Matrix4x4 view = camera.worldToCameraMatrix;
            Vector3 cameraOrigin = camera.transform.position;
            Matrix4x4 relativeView = CameraRelativeView(view, cameraOrigin);
            Matrix4x4 projection = camera.projectionMatrix;
            Matrix4x4 jittered = projection;
            Vector2 jitter = Vector2.zero;
            uint sequence = reconstruction.JitterCount;
            if (sequence != 0)
            {
                jitter = Halton((m_FrameIndex % sequence) + 1) - new Vector2(0.5f, 0.5f);
                if (reconstruction.Mode == AntialiasingMode.Temporal)
                    jitter *= (cameraSettings != null && cameraSettings.temporal != null ? cameraSettings.temporal : GRRPCamera.DefaultTemporal).jitterScale;
                if (camera.orthographic)
                {
                    jittered.m03 -= jitter.x * 2f / width;
                    jittered.m13 -= jitter.y * 2f / height;
                }
                else
                {
                    jittered.m02 += jitter.x * 2f / width;
                    jittered.m12 += jitter.y * 2f / height;
                }
            }
            Matrix4x4 gpuJittered = GL.GetGPUProjectionMatrix(jittered, true);
            Matrix4x4 gpuProjection = GL.GetGPUProjectionMatrix(projection, true);
            Vector2 jitterPixels = JitterInPixels(gpuJittered, gpuProjection, width, height);
            Matrix4x4 viewProj = gpuJittered * view;
            ViewProjection = viewProj;
            JitterPixels = jitterPixels;
            Vector2 voxelJitter = VoxelJitterPixels;
            Matrix4x4 nonJitteredViewProj = gpuProjection * view;
            Matrix4x4 relativeViewProj = gpuJittered * relativeView;
            Matrix4x4 relativeInvViewProj = relativeViewProj.inverse;
            Matrix4x4 relativeNonJitteredViewProj = gpuProjection * relativeView;
            RelativeViewProj = relativeViewProj;
            RelativeInvViewProj = relativeInvViewProj;
            CameraOrigin = cameraOrigin;
            if (!m_HasHistory)
            {
                m_PrevViewProj = nonJitteredViewProj;
                m_PrevRelativeViewProj = relativeNonJitteredViewProj;
                m_PrevCameraOrigin = cameraOrigin;
            }
            float windingSign = SystemInfo.graphicsUVStartsAtTop ? 1f : -1f;

            cmd.SetGlobalMatrix(ShaderIDs.ViewProj, viewProj);
            cmd.SetGlobalMatrix(ShaderIDs.NonJitteredViewProj, nonJitteredViewProj);
            cmd.SetGlobalMatrix(ShaderIDs.PrevViewProj, m_PrevViewProj);
            cmd.SetGlobalMatrix(ShaderIDs.InvViewProj, viewProj.inverse);
            cmd.SetGlobalVector(ShaderIDs.CameraOrigin, cameraOrigin);
            cmd.SetGlobalVector(ShaderIDs.PrevCameraOrigin, m_PrevCameraOrigin);
            cmd.SetGlobalMatrix(ShaderIDs.RelativeViewProj, relativeViewProj);
            cmd.SetGlobalMatrix(ShaderIDs.RelativeNonJitteredViewProj, relativeNonJitteredViewProj);
            cmd.SetGlobalMatrix(ShaderIDs.RelativePrevViewProj, m_PrevRelativeViewProj);
            cmd.SetGlobalMatrix(ShaderIDs.RelativeInvViewProj, relativeInvViewProj);
            cmd.SetGlobalVector(ShaderIDs.ScreenSize, new Vector4(width, height, 1f / width, 1f / height));
            cmd.SetGlobalVector(ShaderIDs.Jitter, new Vector4(jitter.x, jitter.y, 0f, 0f));
            cmd.SetGlobalVector(ShaderIDs.VoxelJitter, new Vector4(voxelJitter.x, voxelJitter.y, 0f, 0f));
            cmd.SetGlobalVector(ShaderIDs.FrameParams, new Vector4(m_FrameIndex % 1024, time, deltaTime, 0f));
            cmd.SetGlobalVector(ShaderIDs.ViewPosition, camera.transform.position);
            cmd.SetGlobalVector(ShaderIDs.RasterParams, new Vector4(0f, 0f, 0f, windingSign));
            cmd.SetGlobalMatrix(ShaderIDs.UnityMatrixV, view);
            cmd.SetGlobalInteger(ShaderIDs.DebugView, (int)m_Asset.debugView);
            cmd.SetGlobalFloat(ShaderIDs.TextureDerivativeScale, (float)width / lodWidth);

            frame = new FrameView
            {
                view = view,
                projection = projection,
                jittered = jittered,
                viewProj = viewProj,
                relativeView = relativeView,
                relativeViewProj = relativeViewProj,
                nonJitteredViewProj = nonJitteredViewProj,
                relativeNonJitteredViewProj = relativeNonJitteredViewProj,
                cameraOrigin = cameraOrigin,
                windingSign = windingSign,
                jitterPixels = jitterPixels,
                voxelJitter = voxelJitter,
            };
        }

        void RenderGBuffer(ScriptableRenderContext context, CommandBuffer cmd, GRRPWorld world, Camera camera,
            in CullingResults culling, in FrameView frame, bool clusters, int width, int height, int lodHeight,
            StatisticsCollector statistics, bool statisticsCamera)
        {
            m_GBufferTargets[0] = m_GBuffer0;
            m_GBufferTargets[1] = m_GBuffer1;
            m_GBufferTargets[2] = m_GBuffer2;
            m_GBufferTargets[3] = m_Color;
            m_GBufferTargets[4] = m_Velocity;

            using (new ProfilingScope(cmd, Profiling.GBuffer))
            {
                cmd.SetRenderTarget(m_GBufferTargets, m_Depth);
                cmd.ClearRenderTarget(!clusters, true, Color.clear, 0f);

                if (clusters)
                {
                    float near = camera.nearClipPlane;
                    float lodScale = lodHeight * 0.5f * frame.projection.m11;
                    var clusterView = new ClusterView
                    {
                        viewProj = frame.relativeViewProj,
                        prevViewProj = m_PrevRelativeViewProj,
                        cullingViewProj = frame.projection * frame.relativeView,
                        position = frame.cameraOrigin,
                        lodOrigin = frame.cameraOrigin,
                        rasterOrigin = frame.cameraOrigin,
                        prevRasterOrigin = m_PrevCameraOrigin,
                        orthographicDirection = new Vector3(frame.view.m20, frame.view.m21, frame.view.m22),
                        ortho = camera.orthographic,
                        shadow = false,
                        width = width,
                        height = height,
                        lodScale = lodScale / m_Asset.geometry.TrianglePixelError,
                        voxelScale = lodScale / m_Asset.foliage.VoxelPixelError,
                        voxelCoverage = m_Asset.foliage.PackedCoverage,
                        voxelJitter = new Vector2(2f * frame.voxelJitter.x / width, -2f * frame.voxelJitter.y / height),
                        nearPlane = near,
                        normalBias = 0f,
                        cullingMask = (uint)camera.cullingMask,
                        frameIndex = m_FrameIndex,
                        windingSign = frame.windingSign
                    };
                    bool usePackedSoftware = world.Clusters.UsePackedSoftwareRaster;
                    bool softwareRaster = world.Clusters.NeedsSoftwareTargets(usePackedSoftware);
                    bool packedSoftware = softwareRaster && usePackedSoftware;
                    bool unitySoftware = softwareRaster && !packedSoftware;
                    if (world.Clusters.NeedsTessellationTarget)
                    {
                        bool triangleColors = m_Asset.geometry.tessellationDebug &&
                            m_Asset.debugView == GRRPDebugView.Triangles && TessellationRasterizer.SupportsWireDebug;
                        var format = triangleColors ? GraphicsFormat.R32G32B32A32_UInt : TessellationRasterizer.PayloadFormat;
                        if (m_TessellationVisibility != null && m_TessellationVisibility.graphicsFormat != format)
                            Release(ref m_TessellationVisibility);
                        m_TessellationVisibility ??= Create("GRRP Tessellation Visibility Data", width, height, format, false);
                    }
                    else
                        Release(ref m_TessellationVisibility);
                    var targets = new ClusterTargets
                    {
                        overdraw = PrepareOverdraw(cmd, width, height),
                        softwareDepth = PrepareSoftwareTarget(ref m_SoftwareDepth, "GRRP Software Depth", width, height, unitySoftware),
                        softwareVisibility = PrepareSoftwareTarget(ref m_SoftwareVisibility, "GRRP Software Visibility", width, height, unitySoftware),
                        softwarePacked = PreparePackedSoftware(width, height, packedSoftware),
                        softwareHiZ = packedSoftware ? m_SoftwareHiZBinding : default,
                        visibility = m_Visibility,
                        tessellation = m_TessellationVisibility,
                        tessellationDebug = m_Asset.geometry.tessellationDebug ? m_Asset.debugView : GRRPDebugView.None,
                        depth = m_Depth,
                        hiZ = m_HiZ,
                        hiZValid = m_HiZValid && m_HasHistory,
                        viewport = new RectInt(0, 0, width, height),
                        boundTarget = new RectInt(0, 0, width, height)
                    };
                    world.Clusters.RenderVisibility(cmd, clusterView, ref targets, true, frame.relativeNonJitteredViewProj);
                    if (statisticsCamera && statistics != null && (statistics.Requirements & StatisticRequirements.VisibleClusters) != 0)
                        world.Clusters.RequestVisibleCounts(cmd);
                    world.Clusters.Classify(cmd, m_Visibility, m_MaterialMap, m_InstanceMap, width, height,
                        m_VoxelFoliage.Owners, m_VoxelFoliage.Tiles);

                    cmd.SetGlobalTexture(ShaderIDs.Visibility, m_Visibility);
                    cmd.SetGlobalTexture(ShaderIDs.MaterialMap, m_MaterialMap);
                    cmd.SetGlobalTexture(ShaderIDs.Depth, m_Depth, RenderTextureSubElement.Depth);
                    world.Clusters.BindResolveGlobals(cmd, targets);
                    cmd.SetRenderTarget(m_GBufferTargets, BuiltinRenderTextureType.None);
                    world.Clusters.Resolve(cmd);
                }

                cmd.SetRenderTarget(m_GBufferTargets, m_Depth);
                cmd.SetViewProjectionMatrices(frame.view, frame.jittered);
                var opaque = new RendererListDesc(s_GBufferTag, culling, camera)
                {
                    sortingCriteria = SortingCriteria.CommonOpaque,
                    renderQueueRange = RenderQueueRange.opaque,
                    rendererConfiguration = PerObjectData.MotionVectors | PerObjectData.LightProbe
                };
                cmd.DrawRendererList(context.CreateRendererList(opaque));

                if (clusters && m_Asset.geometry.occlusionCulling)
                {
                    world.Clusters.BuildHiZ(cmd, m_Depth, m_Visibility, m_HiZ, 2);
                    m_HiZValid = true;
                }
                else
                {
                    m_HiZValid = false;
                }
            }
        }

        void RenderLighting(ScriptableRenderContext context, CommandBuffer cmd, GRRPWorld world, Camera camera,
            ref CullingResults culling, in FrameView frame, bool clusters, int width, int height, int lodHeight, bool temporalAllowed,
            bool pathTracing)
        {
            if (m_Asset.RayTracingDebug)
            {
                m_PathTracing.ReleaseRuntimeResources();
                RenderBVHDebug(cmd, world, camera);
                return;
            }

            if (pathTracing)
            {
                cmd.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
                SceneTracing.BeginFrame();
                SceneTracingFeatures ptFeatures = SceneTracingFeatures.RayTracing;
                if (m_PathTracing.NeedsScreenDepth(this))
                    ptFeatures |= SceneTracingFeatures.Screen;
                SceneTracing.Request(ptFeatures);
                SceneTracing.Prepare(cmd, world, this);
                if (SceneTracing.RayTracingReady)
                {
                    RenderPathTracing(context, cmd, world, camera, frame, width, height);
                    return;
                }
            }

            m_PathTracing.ReleaseRuntimeResources();

            bool earlyDebug = m_Asset.debugView != GRRPDebugView.None && m_Asset.debugView != GRRPDebugView.Shadows && !m_Asset.LitTriangleDebug;
            if (m_Asset.LitTriangleDebug)
                PrepareTriangleTint(cmd, world, width, height, clusters);
            else
                Release(ref m_TriangleTint);
            if (earlyDebug)
                DispatchLighting(cmd, world, width, height);
            // The VSM pass samples camera depth. End the G-buffer target binding before shadow rendering.
            cmd.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            if (camera.cameraType == CameraType.Preview)
                m_Shadows.Disable(cmd);
            else
            {
                float footprintHeight = lodHeight;
                var virtualInputs = new VirtualShadowInputs
                {
                    depth = clusters && (camera.cameraType == CameraType.Game || camera.cameraType == CameraType.SceneView) ? m_Depth : null,
                    invViewProj = frame.viewProj.inverse,
                    viewProj = frame.nonJitteredViewProj,
                    pixelFootprint = camera.orthographic
                        ? new Vector2(0f, 2f * camera.orthographicSize / footprintHeight)
                        : new Vector2(2f / (frame.projection.m11 * footprintHeight), 0f),
                    width = width,
                    height = height
                };
                m_Shadows.Render(context, cmd, ref culling, world, clusters, camera, m_FrameIndex, frame.windingSign, new RectInt(0, 0, width, height), virtualInputs);
            }
            if (!earlyDebug)
                m_LocalShadows.Render(context, cmd, world, camera, ref culling, clusters && world.Clusters.UseNative,
                    m_FrameIndex, frame.windingSign, new RectInt(0, 0, width, height));
            else
                m_LocalShadows.Disable(cmd);
            // Fog, lighting and post effects sample the atlases as textures.
            cmd.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            world.Lighting.Upload(cmd);
            if (!earlyDebug)
                m_VolumetricFog.Render(cmd, camera, width, height, world, m_Shadows);
            cmd.SetViewProjectionMatrices(frame.view, frame.jittered);
            cmd.SetViewport(new Rect(0, 0, width, height));
            PrepareSceneTracing(cmd, world);
            RenderEffects(cmd, world, CameraEffectStage.BeforeLighting);
            if (!earlyDebug)
            {
                if (camera.clearFlags == CameraClearFlags.Skybox && RenderSettings.skybox != null && !world.Sky.Procedural)
                {
                    using (new ProfilingScope(cmd, Profiling.Sky))
                    {
                        cmd.SetRenderTarget(m_Color, m_Depth);
                        cmd.DrawRendererList(context.CreateSkyboxRendererList(camera, frame.jittered, frame.view));
                    }
                }
                DispatchLighting(cmd, world, width, height, temporalAllowed);
                if (UseDlssRayReconstruction)
                    WriteDeferredRRGuides(cmd, width, height);
                SceneTracing.CaptureLighting(cmd, this, m_Color, frame.nonJitteredViewProj);
            }
            RenderEffects(cmd, world, CameraEffectStage.AfterLighting);
        }

        void RenderPathTracing(ScriptableRenderContext context, CommandBuffer cmd, GRRPWorld world, Camera camera,
            in FrameView frame, int width, int height)
        {
            m_Shadows.Disable(cmd);
            m_Shadows.ReleaseRuntimeResources();
            m_LocalShadows.Disable(cmd);
            m_LocalShadows.ReleaseRuntimeResources();
            m_LocalShadowHistory.ReleaseRuntimeResources();
            Release(ref m_LocalDirect);
            Release(ref m_TriangleTint);
            Release(ref m_Overdraw);
            bool ptUsesGBuffer = PathTracingEffect.Settings?.useGBufferPrimary.value ?? true;
            foreach (var effect in m_Effects)
            {
                if (effect == m_Clouds)
                    continue;
                if (effect == m_VoxelFoliage && ptUsesGBuffer)
                    continue;
                effect.ReleaseRuntimeResources();
            }

            cmd.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            world.Lighting.Upload(cmd);
            world.Terrain.PrepareTracing(cmd);
            m_VolumetricFog.Render(cmd, camera, width, height, world, m_Shadows, this, rayTracedShadows: true);
            cmd.SetViewProjectionMatrices(frame.view, frame.jittered);
            cmd.SetViewport(new Rect(0, 0, width, height));

            using (new ProfilingScope(cmd, m_Clouds.Sampler))
                m_Clouds.Render(cmd, world, this);

            if (camera.clearFlags == CameraClearFlags.Skybox && RenderSettings.skybox != null && !world.Sky.Procedural)
            {
                using (new ProfilingScope(cmd, Profiling.Sky))
                {
                    cmd.SetRenderTarget(m_Color, m_Depth);
                    cmd.DrawRendererList(context.CreateSkyboxRendererList(camera, frame.jittered, frame.view));
                }
                cmd.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            }

            m_PathTracing.Render(cmd, world, this, m_Clouds, m_VolumetricFog, RRGuides, UseDlssRayReconstruction);
        }

        void WriteDeferredRRGuides(CommandBuffer cmd, int width, int height)
        {
            if (kWriteDeferredRRGuides < 0 || !RRGuides.Valid)
                return;
            RenderTexture hitDist = m_Reflections.FullResHitDistance;
            bool hasHitDist = hitDist != null && hitDist.IsCreated() && hitDist.width == width && hitDist.height == height;
            cmd.SetComputeTextureParam(m_Lighting, kWriteDeferredRRGuides, ShaderIDs.GBuffer0, m_GBuffer0);
            cmd.SetComputeTextureParam(m_Lighting, kWriteDeferredRRGuides, ShaderIDs.GBuffer1, m_GBuffer1);
            cmd.SetComputeTextureParam(m_Lighting, kWriteDeferredRRGuides, ShaderIDs.GBuffer2, m_GBuffer2);
            cmd.SetComputeTextureParam(m_Lighting, kWriteDeferredRRGuides, ShaderIDs.Depth, m_Depth, 0, RenderTextureSubElement.Depth);
            cmd.SetComputeIntParam(m_Lighting, s_ReflectionHitDistValidId, hasHitDist ? 1 : 0);
            cmd.SetComputeTextureParam(m_Lighting, kWriteDeferredRRGuides, s_ReflectionHitDistId, hasHitDist ? (Texture)hitDist : Texture2D.blackTexture);
            cmd.SetComputeTextureParam(m_Lighting, kWriteDeferredRRGuides, s_RRDiffuseAlbedoId, m_RRDiffuseAlbedo);
            cmd.SetComputeTextureParam(m_Lighting, kWriteDeferredRRGuides, s_RRSpecularAlbedoId, m_RRSpecularAlbedo);
            cmd.SetComputeTextureParam(m_Lighting, kWriteDeferredRRGuides, s_RRNormalRoughnessId, m_RRNormalRoughness);
            cmd.SetComputeTextureParam(m_Lighting, kWriteDeferredRRGuides, s_RRSpecularHitDistId, m_RRSpecularHitDist);
            cmd.DispatchCompute(m_Lighting, kWriteDeferredRRGuides, (width + 7) / 8, (height + 7) / 8, 1);
        }

        void RenderBVHDebug(CommandBuffer cmd, GRRPWorld world, Camera camera)
        {
            using (new ProfilingScope(cmd, s_BVHDebug))
            {
                // Release the G-buffer target binding before building or tracing the TLAS.
                cmd.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
                SceneTracing.BeginFrame();
                if (RayTracingScene.Supported)
                    SceneTracing.Request(SceneTracingFeatures.RayTracing);
                SceneTracing.Prepare(cmd, world, this);
                bool normals = m_Asset.debugView == GRRPDebugView.BVHNormals;
                if (!SceneTracing.DispatchBVHDebug(cmd, this, m_Color, camera.farClipPlane, normals))
                {
                    cmd.SetRenderTarget(m_Color);
                    cmd.ClearRenderTarget(false, true, Color.black);
                }
            }
        }

        static void RenderPreview(ScriptableRenderContext context, Camera camera, CullingResults culling)
        {
            context.SetupCameraProperties(camera);
            CommandBuffer cmd = CommandBufferPool.Get();
            using (new ProfilingScope(cmd, Profiling.Preview))
            {
                Transform t = camera.transform;
                Vector3 light = (t.up * 0.65f - t.forward * 0.55f - t.right * 0.35f).normalized;
                RenderTexture target = camera.targetTexture;
                bool linear = QualitySettingsColorSpaceIsLinear();
                bool encode = linear && target != null && !GraphicsFormatUtility.IsSRGBFormat(target.graphicsFormat) && !GraphicsFormatUtility.IsHDRFormat(target.graphicsFormat);
                cmd.SetGlobalVector(ShaderIDs.PreviewParams, new Vector4(light.x, light.y, light.z, encode ? 1f : 0f));
                cmd.SetGlobalVector(ShaderIDs.ScreenSize, new Vector4(camera.pixelWidth, camera.pixelHeight, 1f / Mathf.Max(1, camera.pixelWidth), 1f / Mathf.Max(1, camera.pixelHeight)));
                cmd.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
                bool clearColor = camera.clearFlags != CameraClearFlags.Depth && camera.clearFlags != CameraClearFlags.Nothing;
                Color background = linear && !encode ? camera.backgroundColor.linear : camera.backgroundColor;
                cmd.ClearRenderTarget(true, clearColor, background);
                var list = new RendererListDesc(s_PreviewTags, culling, camera)
                {
                    sortingCriteria = SortingCriteria.CommonOpaque,
                    renderQueueRange = RenderQueueRange.all
                };
                cmd.DrawRendererList(context.CreateRendererList(list));
            }
            context.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);
        }

        void PrepareSceneTracing(CommandBuffer cmd, GRRPWorld world)
        {
            SceneTracing.BeginFrame();
            foreach (var effect in m_Effects)
                effect.RequestSceneTracing(this, SceneTracing);
            SceneTracing.Prepare(cmd, world, this);
        }

        void RenderEffects(CommandBuffer cmd, GRRPWorld world, CameraEffectStage stage)
        {
            foreach (var effect in m_Effects)
                if (effect.Stage == stage)
                    using (new ProfilingScope(cmd, effect.Sampler))
                        effect.Render(cmd, world, this);
        }

        // Draws the RenderStatistics overlay of the volume stack of this camera over the final
        // image, which must be bound with the camera viewport.
        void DrawStatistics(CommandBuffer cmd, Camera camera, StatisticsCollector statistics, bool flip)
        {
            if (statistics == null)
                return;
            var settings = VolumeManager.instance.stack.GetComponent<RenderStatistics>();
            if (settings == null || !settings.ShowsOn(camera))
                return;
            statistics.Request(settings);
            Rect viewport = camera.pixelRect;
            m_StatisticsOverlay.Draw(cmd, settings, statistics, new Vector2Int(Mathf.RoundToInt(viewport.width), Mathf.RoundToInt(viewport.height)), flip);
        }

        internal void BindInstanceMap(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            cmd.SetComputeIntParam(shader, ShaderIDs.InstanceMapValid, m_InstanceMap != null ? 1 : 0);
            cmd.SetComputeTextureParam(shader, kernel, ShaderIDs.InstanceMap, m_InstanceMap != null ? m_InstanceMap : m_MaterialMap);
        }

        static readonly int s_Overdraw = Shader.PropertyToID("_GRRPOverdraw");

        // Full resolution fragment counter for the overdraw debug view; cleared once per frame
        // and filled by both culling passes, hardware and software rasterization.
        // Software raster targets share the lifetime of the other camera targets.
        static RenderTexture PrepareSoftwareTarget(ref RenderTexture target, string name, int width, int height, bool enabled)
        {
            if (!enabled)
            {
                Release(ref target);
                return null;
            }
            if (target == null || target.width != width || target.height != height)
            {
                Release(ref target);
                target = Create(name, width, height, GraphicsFormat.R32_UInt, true);
            }
            return target;
        }

        void ReleasePackedSoftware()
        {
            m_SoftwarePacked?.Release();
            m_SoftwarePacked = null;
            m_SoftwarePackedBinding = default;
        }

        NativeBindingSource PreparePackedSoftware(int width, int height, bool enabled)
        {
            if (!enabled)
            {
                ReleasePackedSoftware();
                return default;
            }

            int words = checked(width * height * 2);
            if (m_SoftwarePacked == null || m_SoftwarePacked.count != words)
            {
                ReleasePackedSoftware();
                m_SoftwarePacked = new GraphicsBuffer(GraphicsBuffer.Target.Raw, words, sizeof(uint))
                    { name = "GRRP Native Packed Software Visibility" };
                m_SoftwarePackedBinding = NativeBindingSource.Raw(m_SoftwarePacked);
            }
            if (m_SoftwareHiZBinding.NativePointer == IntPtr.Zero)
                m_SoftwareHiZBinding = NativeBindingSource.Texture(m_HiZ);
            return m_SoftwarePackedBinding;
        }

        RenderTexture PrepareOverdraw(CommandBuffer cmd, int width, int height)
        {
            if (m_Asset.debugView != GRRPDebugView.Overdraw)
            {
                Release(ref m_Overdraw);
                return null;
            }
            if (m_Overdraw == null || m_Overdraw.width != width || m_Overdraw.height != height)
            {
                Release(ref m_Overdraw);
                m_Overdraw = Create("GRRP Overdraw", width, height, GraphicsFormat.R32_UInt, true);
            }
            cmd.SetRenderTarget(m_Overdraw);
            cmd.ClearRenderTarget(false, true, Color.clear);
            return m_Overdraw;
        }

        static readonly int s_DebugHasClusters = Shader.PropertyToID("_GRRPDebugHasClusters");
        static readonly int s_TriangleTint = Shader.PropertyToID("_GRRPTriangleTint");
        static readonly int s_TriangleTintOut = Shader.PropertyToID("_GRRPTriangleTintOut");

        void PrepareTriangleTint(CommandBuffer cmd, GRRPWorld world, int width, int height, bool clusters)
        {
            // Shadow culling reuses the visible-list buffer. Resolve the camera's IDs now.
            m_TriangleTint ??= Create("GRRP Lit Triangle Debug Tint", width, height, GraphicsFormat.R8G8B8A8_UNorm, true);
            cmd.SetComputeTextureParam(m_Lighting, kTriangleTint, ShaderIDs.Visibility, m_Visibility);
            cmd.SetComputeBufferParam(m_Lighting, kTriangleTint, ShaderIDs.Visible, world.Clusters.Visible);
            cmd.SetComputeTextureParam(m_Lighting, kTriangleTint, s_TriangleTintOut, m_TriangleTint);
            cmd.SetComputeIntParams(m_Lighting, ShaderIDs.Sizes, width, height, 0, 0);
            cmd.SetComputeIntParam(m_Lighting, s_DebugHasClusters, clusters ? 1 : 0);
            TessellationRasterizer.BindDebug(cmd, m_Lighting, kTriangleTint,
                clusters && m_Asset.geometry.tessellationDebug ? m_TessellationVisibility : null,
                m_Visibility, world.Clusters.TessVisibleBase);
            cmd.DispatchCompute(m_Lighting, kTriangleTint, (width + 7) / 8, (height + 7) / 8, 1);
        }

        void DispatchLighting(CommandBuffer cmd, GRRPWorld world, int width, int height, bool temporalAllowed = false)
        {
            int kernel = m_Asset.debugView == GRRPDebugView.None || m_Asset.LitTriangleDebug ? kDeferred :
                m_Asset.debugView == GRRPDebugView.TriangleDensity ? kDensity :
                m_Asset.debugView == GRRPDebugView.Overdraw && m_Overdraw != null ? kOverdraw : kDebug;
            bool deferred = kernel == kDeferred;
            bool useFastLocal = deferred && !m_Asset.LitTriangleDebug && kLocalDirect >= 0 && (world.Lighting.UnshadowedFastCount > 0 || m_LocalRayTracedLights.IsActive);
            if (useFastLocal)
            {
                if (m_LocalDirect == null || m_LocalDirect.width != width || m_LocalDirect.height != height)
                {
                    Release(ref m_LocalDirect);
                    m_LocalDirect = Create("GRRP Local Direct", width, height, GraphicsFormat.R16G16B16A16_SFloat, true);
                }
                using (new ProfilingScope(cmd, Profiling.LocalLighting))
                {
                    cmd.SetComputeTextureParam(m_LocalLighting, kLocalDirect, ShaderIDs.GBuffer0, m_GBuffer0);
                    cmd.SetComputeTextureParam(m_LocalLighting, kLocalDirect, ShaderIDs.GBuffer1, m_GBuffer1);
                    cmd.SetComputeTextureParam(m_LocalLighting, kLocalDirect, ShaderIDs.GBuffer2, m_GBuffer2);
                    cmd.SetComputeTextureParam(m_LocalLighting, kLocalDirect, ShaderIDs.Depth, m_Depth, 0, RenderTextureSubElement.Depth);
                    cmd.SetComputeBufferParam(m_LocalLighting, kLocalDirect, ShaderIDs.PunctualLights, world.Lighting.LightBuffer);
                    cmd.SetComputeTextureParam(m_LocalLighting, kLocalDirect, ShaderIDs.LocalDirectOut, m_LocalDirect);
                    m_LocalRayTracedLights.BindLighting(cmd, m_LocalLighting, kLocalDirect);
                    cmd.DispatchCompute(m_LocalLighting, kLocalDirect, (width + 7) / 8, (height + 7) / 8, 1);
                }
            }
            else
            {
                Release(ref m_LocalDirect);
            }
            if (deferred)
            {
                cmd.SetGlobalVector(ShaderIDs.LightCounts, new Vector4(
                    world.Lighting.PunctualCount,
                    world.Lighting.UnshadowedPointCount,
                    world.Lighting.UnshadowedFastCount,
                    useFastLocal ? 1f : 0f));
            }
            using (new ProfilingScope(cmd, Profiling.Lighting))
            {
                var localShadows = m_Asset.LocalShadows;
                bool localPcss = localShadows.filter == LocalShadowFilter.PCSS ||
                    (localShadows.filter == LocalShadowFilter.RayTraced && !RayTracingScene.Supported);
                bool accumulate = temporalAllowed && !UseDlssRayReconstruction && deferred && kDeferredLocalTemporal >= 0 &&
                    localShadows.enabled && localPcss &&
                    localShadows.pcssTemporalAccumulation && localShadows.pcssHistoryWeight > 0f;
                if (m_LocalShadowHistory.Prepare(cmd, m_Lighting, kDeferredLocalTemporal, this, m_LocalShadows, accumulate))
                    kernel = kDeferredLocalTemporal;
                if (kernel == kOverdraw)
                    cmd.SetComputeTextureParam(m_Lighting, kernel, s_Overdraw, m_Overdraw);
                if (kernel == kDebug || kernel == kDensity)
                {
                    bool hasClusters = world.Clusters.HasWork && SupportsClusters();
                    cmd.SetComputeIntParam(m_Lighting, s_DebugHasClusters, hasClusters ? 1 : 0);
                    RenderTexture tessPayload = hasClusters && m_Asset.geometry.tessellationDebug ? m_TessellationVisibility : null;
                    TessellationRasterizer.BindDebug(cmd, m_Lighting, kernel, tessPayload, m_Visibility, world.Clusters.TessVisibleBase);
                }
                if (deferred)
                    cmd.SetComputeTextureParam(m_Lighting, kernel, s_TriangleTint,
                        m_TriangleTint != null ? (Texture)m_TriangleTint : Texture2D.blackTexture);
                cmd.SetComputeTextureParam(m_Lighting, kernel, ShaderIDs.GBuffer0, m_GBuffer0);
                cmd.SetComputeTextureParam(m_Lighting, kernel, ShaderIDs.GBuffer1, m_GBuffer1);
                cmd.SetComputeTextureParam(m_Lighting, kernel, ShaderIDs.GBuffer2, m_GBuffer2);
                cmd.SetComputeTextureParam(m_Lighting, kernel, ShaderIDs.Depth, m_Depth, 0, RenderTextureSubElement.Depth);
                cmd.SetComputeTextureParam(m_Lighting, kernel, ShaderIDs.Color, m_Color);
                cmd.SetComputeTextureParam(m_Lighting, kernel, ShaderIDs.Visibility, m_Visibility);
                cmd.SetComputeTextureParam(m_Lighting, kernel, ShaderIDs.MaterialMap, m_MaterialMap);
                cmd.SetComputeBufferParam(m_Lighting, kernel, ShaderIDs.Visible, world.Clusters.Visible);
                cmd.SetComputeBufferParam(m_Lighting, kernel, ShaderIDs.Clusters, world.Geometry.Clusters);
                cmd.SetComputeBufferParam(m_Lighting, kernel, ShaderIDs.Instances, world.Scene.Instances);
                cmd.SetComputeBufferParam(m_Lighting, kernel, ShaderIDs.Meshes, world.Geometry.Meshes);
                cmd.SetComputeBufferParam(m_Lighting, kernel, ShaderIDs.Groups, world.Geometry.Groups);
                cmd.SetComputeIntParam(m_Lighting, ShaderIDs.DebugView, (int)m_Asset.debugView);
                cmd.SetComputeBufferParam(m_Lighting, kernel, ShaderIDs.AmbientSH, world.Sky.AmbientSH);
                cmd.SetComputeBufferParam(m_Lighting, kernel, ShaderIDs.PunctualLights, world.Lighting.LightBuffer);
                cmd.SetComputeTextureParam(m_Lighting, kernel, ShaderIDs.SkyRadiance, world.Sky.SkyRadiance);
                if (m_Shadows.Atlas != null)
                    cmd.SetComputeTextureParam(m_Lighting, kernel, ShaderIDs.ShadowAtlas, m_Shadows.Atlas, 0, RenderTextureSubElement.Depth);
                else
                    cmd.SetComputeTextureParam(m_Lighting, kernel, ShaderIDs.ShadowAtlas, Texture2D.whiteTexture);
                if (deferred)
                {
                    cmd.SetComputeTextureParam(m_Lighting, kernel, ShaderIDs.LocalDirect,
                        useFastLocal ? (Texture)m_LocalDirect : Texture2D.blackTexture);
                    m_LocalShadows.Bind(cmd, m_Lighting, kernel);
                    m_VolumetricFog.Bind(cmd, m_Lighting, kernel);
                    BindInstanceMap(cmd, m_Lighting, kernel);
                    foreach (var effect in m_Effects)
                        effect.BindLighting(cmd, m_Lighting, kernel);
                    cmd.DispatchCompute(m_Lighting, kernel, (width + 15) / 16, (height + 15) / 16, 1);
                }
                else
                {
                    if (kernel == kDebug)
                        m_SoftShadows.BindLighting(cmd, m_Lighting, kernel);
                    cmd.DispatchCompute(m_Lighting, kernel, (width + 7) / 8, (height + 7) / 8, 1);
                }
            }
        }

        static bool QualitySettingsColorSpaceIsLinear() => UnityEngine.QualitySettings.activeColorSpace == ColorSpace.Linear;

        void SetupFog(CommandBuffer cmd, Camera camera)
        {
            var fog = VolumeManager.instance.stack.GetComponent<Fog>();
            if (fog == null || !fog.active || !fog.enabled.value || fog.density.value <= 0f)
            {
                FogParams = Vector4.zero;
                FogColor = Vector4.zero;
                FogSunParams = Vector4.zero;
                cmd.SetGlobalVector(ShaderIDs.FogParams, Vector4.zero);
                return;
            }
            Color albedo = fog.albedo.value.linear;
            FogParams = new Vector4(fog.density.value, fog.heightFalloff.value, fog.startDistance.value, camera.farClipPlane);
            FogColor = new Vector4(albedo.r, albedo.g, albedo.b, fog.baseHeight.value);
            FogSunParams = new Vector4(fog.anisotropy.value, fog.ambient.value, 0f, 0f);
            cmd.SetGlobalVector(ShaderIDs.FogParams, FogParams);
            cmd.SetGlobalVector(ShaderIDs.FogColor, FogColor);
            cmd.SetGlobalVector(ShaderIDs.FogSunParams, FogSunParams);
        }

        public void Dispose()
        {
            // Release DLSS-RR / reconstruction viewports first while targets are still alive.
            m_Reconstruction.Dispose();
            ReleaseTargets();
            foreach (var effect in m_Effects)
                effect.Dispose();
            m_StatisticsOverlay.Dispose();
            m_Post.Dispose();
            m_Shadows.Dispose();
            m_LocalShadows.Dispose();
            m_LocalShadowHistory.Dispose();
            m_VolumetricFog.Dispose();
            m_PathTracing.Dispose();
            SceneTracing.Dispose();
        }
    }
}
