using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed class GlobalIlluminationEffect : CameraEffect
    {
        static class IDs
        {
            public static readonly int Config = Shader.PropertyToID("_GIConfig");
            public static readonly int Size = Shader.PropertyToID("_GISize");
            public static readonly int View = Shader.PropertyToID("_GIView");
            public static readonly int Input = Shader.PropertyToID("_GIInput");
            public static readonly int Output = Shader.PropertyToID("_GIOutput");
            public static readonly int OctInput = Shader.PropertyToID("_GIOctInput");
            public static readonly int OctPrevious = Shader.PropertyToID("_GIOctPrevious");
            public static readonly int OctOutput = Shader.PropertyToID("_GIOctOutput");
            public static readonly int SHInput = Shader.PropertyToID("_GISHInput");
            public static readonly int SHPrevious = Shader.PropertyToID("_GISHPrevious");
            public static readonly int SHOutput = Shader.PropertyToID("_GISHOutput");
            public static readonly int SHResult = Shader.PropertyToID("_GISHResult");
            public static readonly int DirectionalSH = Shader.PropertyToID("_GIDirectionalSH");
            public static readonly int Upsampled = Shader.PropertyToID("_GIUpsampled");
            public static readonly int GuideOutput = Shader.PropertyToID("_GIGuideOutput");
            public static readonly int Moments = Shader.PropertyToID("_GIMoments");
            public static readonly int OldMoments = Shader.PropertyToID("_GIOldMoments");
            public static readonly int MomentsOutput = Shader.PropertyToID("_GIMomentsOutput");
            public static readonly int Guide = Shader.PropertyToID("_GIGuide");
            public static readonly int OldGuide = Shader.PropertyToID("_GIOldGuide");
            public static readonly int Previous = Shader.PropertyToID("_GIPrevious");
            public static readonly int Result = Shader.PropertyToID("_GIResult");
            public static readonly int SourceIntensity = Shader.PropertyToID("_GISourceIntensity");
            public static readonly int DebugExposure = Shader.PropertyToID("_GIDebugExposure");
            public static readonly int History = Shader.PropertyToID("_GIHistory");
            public static readonly int RayMissBrightness = Shader.PropertyToID("_GIRayMissBrightness");
            public static readonly int RelaxedHistory = Shader.PropertyToID("_GIRelaxedHistory");
            public static readonly int VoxelJitterDelta = Shader.PropertyToID("_GIVoxelJitterDelta");
            public static readonly int ProbeJitter = Shader.PropertyToID("_GIProbeJitter");
            public static readonly int CameraDelta = Shader.PropertyToID("_GICameraDelta");
            public static readonly int ScreenTraceDistance = Shader.PropertyToID("_GIScreenTraceDistance");
            public static readonly int RaysPerProbe = Shader.PropertyToID("_GIRaysPerProbe");
            public static readonly int ViewProj = Shader.PropertyToID("_GIViewProj");
            public static readonly int AtrousStep = Shader.PropertyToID("_GIAtrousStep");
            public static readonly int ProceduralSky = Shader.PropertyToID("_GIProceduralSky");
            public static readonly int RayLength = Shader.PropertyToID("_GIRayLength");
            public static readonly int DebugMask = Shader.PropertyToID("_GIDebugMask");
            public static readonly int SdfDebugMask = Shader.PropertyToID("_SdfDebugMask");
            public static readonly int RayList = Shader.PropertyToID("_GIRayList");
            public static readonly int RayListRead = Shader.PropertyToID("_GIRayListRead");
            public static readonly int RayCounter = Shader.PropertyToID("_GIRayCounter");
            public static readonly int RayCounterRead = Shader.PropertyToID("_GIRayCounterRead");
            public static readonly int RayDispatchArgs = Shader.PropertyToID("_GIRayDispatchArgs");
            public static readonly int RayCapacity = Shader.PropertyToID("_GIRayCapacity");
        }

        const int kProbeOctRes = 4;
        const int kMaxCompactedRays = 2 * 1024 * 1024;

        static readonly ProfilingSampler s_PlaceProbes = new ProfilingSampler("GRRP GI Place Probes");
        static readonly ProfilingSampler s_RadianceCache = new ProfilingSampler("GRRP GI Trace Radiance Cache");
        static readonly ProfilingSampler s_PrepareRays = new ProfilingSampler("GRRP GI Prepare Probe Rays");
        static readonly ProfilingSampler s_Trace = new ProfilingSampler("GRRP GI Trace Screen Probes");
        static readonly ProfilingSampler s_HardwareTrace = new ProfilingSampler("GRRP GI Trace Screen Probes (RT)");
        static readonly ProfilingSampler s_HardwareDirectTrace = new ProfilingSampler("GRRP GI Trace Direct (RT)");
        static readonly ProfilingSampler s_FilterOct = new ProfilingSampler("GRRP GI Filter Oct Probes & Integrate SH");
        static readonly ProfilingSampler s_Temporal = new ProfilingSampler("GRRP Global Illumination Temporal");
        static readonly ProfilingSampler s_Filter = new ProfilingSampler("GRRP Global Illumination Atrous");
        static readonly ProfilingSampler s_UpsampleRR = new ProfilingSampler("GRRP GI Upsample (RR)");

        readonly GISurfaceCache m_SurfaceCache = new GISurfaceCache();
        readonly GIIrradianceCache m_IrradianceCache = new GIIrradianceCache();
        readonly GIRadianceCache m_RadianceCache = new GIRadianceCache();
        readonly RenderTexture[] m_History = new RenderTexture[2], m_Guide = new RenderTexture[2];
        readonly RenderTexture[] m_Moments = new RenderTexture[2];
        readonly RenderTexture[] m_OctHistory = new RenderTexture[2];
        readonly RenderTexture[] m_SHHistory = new RenderTexture[2];
        GraphicsBuffer m_RayList, m_RayCounter, m_RayDispatchArgs;
        int m_RayCapacity;
        ComputeShader m_Shader, m_HardwareShader;
        TerrainSystem m_Terrain;
        SceneTracing m_Tracing;
        int m_CullingMask;
        RenderTexture m_Raw, m_Filtered, m_FullResRR, m_Result;
        RenderTexture m_OctRaw;
        RenderTexture m_SHRaw, m_SHFiltered, m_SHResult;
        Vector2 m_LastJitter, m_LastVoxelJitter, m_LastSourceIntensity;
        float m_DebugExposure, m_DetailDistance, m_LastDebug, m_LastRayMissBrightness;
        Vector4 m_LastTraceSettings;
        int m_LastRaysPerProbe;
        Vector3 m_LastPosition, m_LastForward;
        int kPlaceProbes, kTraceRadCache, kClearRayCounter, kPrepareProbeRays, kBuildRayArgs, kTraceProbes, kFilterOct, kTemporal, kAtrous, kUpsampleForRR = -1;
        int kHardwareTraceProbes = -1, kHardwareTraceRadCache = -1, kHardwareTraceDirect = -1;
        int m_Index, m_Stride;
        uint m_LastFrame;
        Vector4 m_Size, m_Config, m_View;
        bool m_HasHistory, m_LastSurfaceCache, m_LastRadianceCache, m_LastHardware, m_LastDirect, m_LastRtSourceMeshes, m_Hardware, m_Direct, m_DirectionalSH, m_Upsampled;

        internal static bool SkipTrace, SkipTemporal, SkipFilter;
        internal static int DebugMask;
        internal static Vector2Int LastProbeGrid { get; private set; }

        public override CameraEffectStage Stage => CameraEffectStage.BeforeLighting;
        public override ProfilingSampler Sampler => Profiling.GlobalIllumination;

        static bool IsSupported(Camera camera, GRRPAsset asset) =>
            asset.debugView == GRRPDebugView.None && (camera.cameraType == CameraType.Game || camera.cameraType == CameraType.SceneView);

        static GlobalIllumination Settings => VolumeManager.instance.stack.GetComponent<GlobalIllumination>();

        static bool IsDistanceFieldDebug(GlobalIlluminationDebug view) =>
            view == GlobalIlluminationDebug.DistanceField || view == GlobalIlluminationDebug.DistanceFieldClipmaps ||
            view == GlobalIlluminationDebug.DistanceFieldCoverage;

        static bool WantsHardware(GlobalIllumination settings) =>
            settings.tracing.value == GlobalIlluminationTracing.Hardware && RayTracingScene.Supported;

        internal static bool NeedsInstanceMap(Camera camera, GRRPAsset asset)
        {
            var settings = Settings;
            return IsSupported(camera, asset) && settings != null && settings.active && settings.enabled.value &&
                settings.debugView.value != GlobalIlluminationDebug.DistanceField &&
                settings.debugView.value != GlobalIlluminationDebug.DistanceFieldClipmaps;
        }

        internal static bool UsesDistanceFieldDebug(Camera camera, GRRPAsset asset)
        {
            var settings = Settings;
            return IsSupported(camera, asset) && settings != null && settings.active && settings.enabled.value &&
                !WantsHardware(settings) && IsDistanceFieldDebug(settings.debugView.value);
        }

        static float FieldRadius(GlobalIllumination settings) => Mathf.Max(settings.sceneRadius.value, settings.farFieldDistance.value);

        static SceneTracingFeatures ScreenFeatures(GlobalIllumination settings) =>
            settings.screenTraceDistance.value > 0f ? SceneTracingFeatures.Screen : SceneTracingFeatures.None;

        static SceneTracingFeatures SoftwareFeatures(GlobalIllumination settings) =>
            SceneTracingFeatures.DistanceFields | ScreenFeatures(settings);

        public override void RequestSceneTracing(CameraRenderer renderer, SceneTracing tracing)
        {
            var settings = Settings;
            if (!IsSupported(renderer.Camera, renderer.Asset) || settings == null || !settings.active || !settings.enabled.value)
                return;
            if (WantsHardware(settings) && PrepareHardware())
            {
                tracing.Request(ScreenFeatures(settings));
                tracing.RequestRayTracing(SceneTracingFeatures.DistanceFields, FieldRadius(settings));
            }
            else
                tracing.Request(SoftwareFeatures(settings), FieldRadius(settings));
        }

        public override bool IsDebugView(CameraRenderer renderer)
        {
            var settings = Settings;
            return IsSupported(renderer.Camera, renderer.Asset) && settings != null && settings.active && settings.enabled.value &&
                settings.debugView.value != GlobalIlluminationDebug.None;
        }

        public override void Render(CommandBuffer cmd, GRRPWorld world, CameraRenderer renderer)
        {
            var settings = Settings;
            Camera camera = renderer.Camera;
            m_Terrain = world.Terrain;
            m_Tracing = renderer.SceneTracing;
            m_CullingMask = camera.cullingMask;
            bool previous = m_HasHistory;
            m_HasHistory = false;
            m_View = Vector4.zero;
            m_Config = Vector4.zero;
            m_DebugExposure = 1f;
            m_Result = null;
            m_SHResult = null;
            m_DirectionalSH = false;
            m_Upsampled = false;
            if (!IsSupported(camera, renderer.Asset) || settings == null || !settings.active || !settings.enabled.value)
            {
                ReleaseRuntimeResources();
                return;
            }

            float radius = FieldRadius(settings);
            m_DetailDistance = Mathf.Min(settings.traceDistance.value, settings.meshTraceDistance.value);
            m_Hardware = WantsHardware(settings) && m_Tracing.RayTracingReady && PrepareHardware();
            m_Direct = m_Hardware && settings.hardwareMode.value == GlobalIlluminationHardwareMode.Direct && kHardwareTraceDirect >= 0;
            if (!m_Hardware && (m_Tracing.Prepared & SceneTracingFeatures.DistanceFields) == 0)
            {
                ReleaseRuntimeResources();
                return;
            }
            m_Terrain.PrepareTracing(cmd);
            int stride = m_Direct ? settings.directPixelSpacing.value : settings.pixelSpacing.value;
            int width = (renderer.Width + stride - 1) / stride, height = (renderer.Height + stride - 1) / stride;
            float footprint = 2f / (Mathf.Max(0.01f, Mathf.Abs(camera.projectionMatrix.m11)) * renderer.Height);
            m_Size = new Vector4(width, height, 1f / width, 1f / height);
            LastProbeGrid = new Vector2Int(width, height);
            m_DebugExposure = Mathf.Pow(2f, settings.debugExposure.value);
            m_View = new Vector4(camera.orthographic ? 0f : footprint, camera.orthographic ? footprint : 0f, (int)settings.debugView.value, 1f);
            m_Config = new Vector4(stride, m_Direct ? settings.rayTracedRayLength.value : settings.traceDistance.value,
                m_Hardware ? 0f : m_Tracing.FieldNodeCount, settings.intensity.value);
            m_DirectionalSH = settings.directionalSH.value;
            if (!m_Hardware && IsDistanceFieldDebug(settings.debugView.value))
            {
                ReleaseRuntimeResources();
                return;
            }

            if (m_Shader == null)
            {
                m_Shader = GRRPResources.GlobalIllumination;
                kPlaceProbes = m_Shader.FindKernel("PlaceProbes");
                kTraceRadCache = m_Shader.FindKernel("TraceRadianceCache");
                kClearRayCounter = m_Shader.FindKernel("ClearRayCounter");
                kPrepareProbeRays = m_Shader.FindKernel("PrepareProbeRays");
                kBuildRayArgs = m_Shader.FindKernel("BuildRayDispatchArgs");
                kTraceProbes = m_Shader.FindKernel("TraceScreenProbes");
                kFilterOct = m_Shader.FindKernel("FilterAndIntegrateProbes");
                kTemporal = m_Shader.FindKernel("Temporal");
                kAtrous = m_Shader.FindKernel("Atrous");
                kUpsampleForRR = m_Shader.HasKernel("UpsampleForRR") ? m_Shader.FindKernel("UpsampleForRR") : -1;
            }

            var debugView = settings.debugView.value;
            bool useRR = renderer.UseDlssRayReconstruction && debugView == GlobalIlluminationDebug.None;

            // Reserve independent samples/probes for opaque surfaces and two-sided foliage.
            int atlasHeight = 2 * height;
            if (m_Raw == null || m_Raw.width != width || m_Raw.height != atlasHeight || m_Guide[0] == null || m_Moments[0] == null)
            {
                ReleaseTargets();
                m_Raw = Make("GRRP GI Samples", width, atlasHeight);
                m_SHRaw = Make("GRRP GI SH Raw", width, atlasHeight);
                m_Guide[0] = CameraRenderer.Create("GRRP GI Geometry", width, atlasHeight, GraphicsFormat.R32G32B32A32_SFloat, true);
                m_Moments[0] = CameraRenderer.Create("GRRP GI Moments", width, atlasHeight, GraphicsFormat.R16G16B16A16_SFloat, true);
                previous = false;
            }
            if (useRR)
            {
                CameraRenderer.Release(ref m_History[0]);
                CameraRenderer.Release(ref m_History[1]);
                CameraRenderer.Release(ref m_SHHistory[0]);
                CameraRenderer.Release(ref m_SHHistory[1]);
                CameraRenderer.Release(ref m_Filtered);
                CameraRenderer.Release(ref m_SHFiltered);
                CameraRenderer.Release(ref m_Guide[1]);
                CameraRenderer.Release(ref m_Moments[1]);
                previous = false;
            }
            else if (m_History[0] == null || m_History[1] == null || m_Guide[1] == null || m_Moments[1] == null)
            {
                for (int i = 0; i < 2; i++)
                {
                    m_History[i] ??= Make("GRRP GI History", width, atlasHeight);
                    m_SHHistory[i] ??= Make("GRRP GI SH History", width, atlasHeight);
                    m_Guide[i] ??= CameraRenderer.Create("GRRP GI Geometry", width, atlasHeight, GraphicsFormat.R32G32B32A32_SFloat, true);
                    m_Moments[i] ??= CameraRenderer.Create("GRRP GI Moments", width, atlasHeight, GraphicsFormat.R16G16B16A16_SFloat, true);
                }
                previous = false;
            }
            if (m_Direct)
            {
                ReleaseProbeTargets();
            }
            else
            {
                if (m_OctRaw == null || m_OctRaw.width != width * kProbeOctRes || m_OctRaw.height != atlasHeight * kProbeOctRes || m_OctHistory[0] == null)
                {
                    ReleaseProbeTargets();
                    m_OctRaw = Make("GRRP GI Oct Raw", width * kProbeOctRes, atlasHeight * kProbeOctRes);
                    m_OctHistory[0] = Make("GRRP GI Oct History", width * kProbeOctRes, atlasHeight * kProbeOctRes);
                    EnsureRayQueueBuffers(width, atlasHeight);
                    previous = false;
                }
                if (useRR)
                    CameraRenderer.Release(ref m_OctHistory[1]);
                else if (m_OctHistory[1] == null)
                {
                    m_OctHistory[1] = Make("GRRP GI Oct History", width * kProbeOctRes, atlasHeight * kProbeOctRes);
                    previous = false;
                }
            }

            Vector3 position = camera.transform.position;
            Vector3 forward = camera.transform.forward;
            var traceSettings = new Vector4(m_Direct ? settings.rayTracedRayLength.value : settings.traceDistance.value,
                settings.screenTraceDistance.value, radius, settings.meshTraceDistance.value);
            int raysPerProbe = m_Direct ? settings.directRaysPerPixel.value
                : (m_Hardware ? settings.rayTracedRaysPerProbe.value : settings.raysPerProbe.value);
            bool showLighting = debugView == GlobalIlluminationDebug.None || debugView == GlobalIlluminationDebug.IndirectLighting ||
                debugView == GlobalIlluminationDebug.Irradiance || debugView == GlobalIlluminationDebug.HistoryWeight;
            if (m_Hardware && showLighting)
                renderer.RayTracing.PrepareGIBounceMaterials(cmd);
            bool useRayMissFallback = !useRR && !m_Direct && settings.rayMissFallback.value && showLighting && !SkipTrace && !SkipTemporal;
            float rayMissBrightness = useRayMissFallback ? settings.rayMissBrightness.value : -1f;
            bool rtSourceMeshes = m_Hardware && renderer.RayTracing.UsesSourceMeshes;
            bool backendChanged = m_Hardware != m_LastHardware || m_Direct != m_LastDirect || rtSourceMeshes != m_LastRtSourceMeshes;
            bool useRadianceCache = !m_Direct && settings.radianceCache.value && showLighting;
            previous &= renderer.FrameIndex == m_LastFrame + 1 && renderer.ValidHistory && stride == m_Stride && !backendChanged &&
                m_LastTraceSettings == traceSettings && m_LastDebug == m_View.z && m_LastSurfaceCache == settings.surfaceCache.value &&
                m_LastRadianceCache == useRadianceCache && m_LastRaysPerProbe == raysPerProbe &&
                (m_LastRayMissBrightness >= 0f) == useRayMissFallback &&
                Vector3.Dot(m_LastForward, forward) > 0.7f && (m_LastPosition - position).sqrMagnitude < 16f;
            int old = useRR ? 0 : m_Index;
            m_Index = useRR ? 0 : (m_Index ^ 1);
            Texture oldGuideTex = useRR ? (Texture)Texture2D.blackTexture : m_Guide[old];
            int groupsX = (width + 7) / 8, groupsY = (atlasHeight + 7) / 8;
            Vector2 sourceIntensity = new Vector2(settings.indirectSunIntensity.value, settings.indirectSkyIntensity.value);
            Light sun = world.Lighting.MainLight;
            Color sunColor = sun != null ? sun.color.linear * sun.intensity : Color.black;
            if (backendChanged)
                m_SurfaceCache.Disable();
            m_SurfaceCache.Prepare(cmd, m_Shader, settings.surfaceCache.value && m_View.z == 0f,
                m_Hardware ? renderer.RayTracing.Version : world.Scene.DistanceFieldVersion,
                m_Hardware ? world.SdfColors.Revision : world.Scene.DistanceFieldMaterialVersion,
                renderer.FrameIndex, world.Lighting.MainLightDirection,
                new Vector3(sunColor.r, sunColor.g, sunColor.b), sourceIntensity);
            float sunChange = Mathf.Abs(sourceIntensity.x - m_LastSourceIntensity.x) / Mathf.Max(0.25f, m_LastSourceIntensity.x);
            float skyChange = Mathf.Abs(sourceIntensity.y - m_LastSourceIntensity.y) / Mathf.Max(0.25f, m_LastSourceIntensity.y);
            float lightingChange = Mathf.Max(sunChange, skyChange);
            if (useRayMissFallback)
                lightingChange = Mathf.Max(lightingChange, Mathf.Abs(rayMissBrightness - m_LastRayMissBrightness));
            float lightingContinuity = Mathf.Clamp01(1f - 2f * lightingChange);
            bool resetCaches = backendChanged || lightingContinuity <= 0f;
            m_IrradianceCache.Prepare(cmd, m_Shader, settings.irradianceCache.value,
                settings.irradianceCacheCellSize.value, resetCaches);
            m_RadianceCache.Prepare(cmd, m_Shader, useRadianceCache, settings.radianceCacheCellSize.value,
                settings.radianceCacheStartDistance.value, settings.radianceCacheUpdateBudget.value,
                renderer.FrameIndex, resetCaches);

            if (useRR)
                previous = false;
            float historyWeight = previous ? settings.temporalWeight.value * lightingContinuity : 0f;
            Vector2 offset = m_LastJitter - renderer.JitterPixels;
            Vector2 voxelJitter = renderer.VoxelJitterPixels;
            Vector2 voxelOffset = m_LastVoxelJitter - voxelJitter;
            Vector4 historyParam = new Vector4(offset.x / renderer.Width, offset.y / renderer.Height,
                historyWeight, settings.temporalClamp.value);
            Vector3 cameraDelta = position - m_LastPosition;

            bool forceProbeJitter = useRR && stride > 1;
            SetSharedParams(cmd, m_Shader, renderer, historyParam, cameraDelta, rayMissBrightness,
                voxelOffset, settings, sourceIntensity, raysPerProbe, forceProbeJitter);
            if (m_Hardware)
            {
                SetSharedParams(cmd, m_HardwareShader, renderer, historyParam, cameraDelta, rayMissBrightness,
                    voxelOffset, settings, sourceIntensity, raysPerProbe, forceProbeJitter);
            }

            // Stage 1: Place screen probes / direct samples and mark needed World-Space Radiance Cache cells.
            using (new ProfilingScope(cmd, s_PlaceProbes))
            {
                cmd.SetComputeMatrixParam(m_Shader, IDs.ViewProj, renderer.ViewProjection);
                cmd.SetComputeTextureParam(m_Shader, kPlaceProbes, ShaderIDs.Depth, renderer.DepthTarget, 0, RenderTextureSubElement.Depth);
                cmd.SetComputeTextureParam(m_Shader, kPlaceProbes, ShaderIDs.GBuffer1, renderer.GBuffer1);
                cmd.SetComputeTextureParam(m_Shader, kPlaceProbes, ShaderIDs.GBuffer2, renderer.GBuffer2);
                cmd.SetComputeTextureParam(m_Shader, kPlaceProbes, IDs.OldGuide, oldGuideTex);
                cmd.SetComputeTextureParam(m_Shader, kPlaceProbes, IDs.GuideOutput, m_Guide[m_Index]);
                m_RadianceCache.BindMark(cmd, m_Shader, kPlaceProbes);
                if (!SkipTrace)
                    cmd.DispatchCompute(m_Shader, kPlaceProbes, groupsX, (height + 7) / 8, 1);
            }

            ComputeShader traceShader = m_Hardware ? m_HardwareShader : m_Shader;
            uint traceFlags = ((DebugMask & 8) != 0 ? 1u : 0u) | ((DebugMask & 16) != 0 ? 2u : 0u);
            SceneTracingFeatures sceneFeatures = m_Hardware ? SceneTracingFeatures.RayTracing : SceneTracingFeatures.DistanceFields;

            if (m_Direct)
            {
                // Hardware Direct RTGI: trace cosine-weighted rays directly per sample (screen-space first, then DXR).
                using (new ProfilingScope(cmd, s_HardwareDirectTrace))
                {
                    BindTracingInputs(cmd, m_HardwareShader, kHardwareTraceDirect, world, renderer, settings, sceneFeatures, traceFlags);
                    cmd.SetComputeTextureParam(m_HardwareShader, kHardwareTraceDirect, IDs.Guide, m_Guide[m_Index]);
                    cmd.SetComputeTextureParam(m_HardwareShader, kHardwareTraceDirect, IDs.Output, m_Raw);
                    cmd.SetComputeTextureParam(m_HardwareShader, kHardwareTraceDirect, IDs.SHOutput, m_SHRaw);
                    if (!SkipTrace)
                        cmd.DispatchCompute(m_HardwareShader, kHardwareTraceDirect, groupsX, groupsY, 1);
                }
            }
            else
            {
                // Stage 2: Compact and trace World-Space Radiance Cache updates (4 probes x 16 rays per group).
                if (m_RadianceCache.Active && !SkipTrace)
                {
                    int radKernel = m_Hardware ? kHardwareTraceRadCache : kTraceRadCache;
                    using (new ProfilingScope(cmd, s_RadianceCache))
                    {
                        m_RadianceCache.BuildUpdates(cmd, m_Shader);
                        BindTracingInputs(cmd, traceShader, radKernel, world, renderer, settings, sceneFeatures, traceFlags);
                        m_RadianceCache.BindTrace(cmd, traceShader, radKernel);
                        cmd.DispatchCompute(traceShader, radKernel, m_RadianceCache.DispatchArgs, 0);
                    }
                }

                // Stage 3a: Reproject octahedral history and compact active rays into a flat queue.
                if (!SkipTrace)
                {
                    using (new ProfilingScope(cmd, s_PrepareRays))
                    {
                        cmd.SetComputeBufferParam(m_Shader, kClearRayCounter, IDs.RayCounter, m_RayCounter);
                        cmd.DispatchCompute(m_Shader, kClearRayCounter, 1, 1, 1);

                        cmd.SetComputeIntParam(m_Shader, IDs.RayCapacity, m_RayCapacity);
                        cmd.SetComputeTextureParam(m_Shader, kPrepareProbeRays, ShaderIDs.Velocity, renderer.VelocityTarget);
                        cmd.SetComputeTextureParam(m_Shader, kPrepareProbeRays, ShaderIDs.GBuffer1, renderer.GBuffer1);
                        cmd.SetComputeTextureParam(m_Shader, kPrepareProbeRays, IDs.Guide, m_Guide[m_Index]);
                        cmd.SetComputeTextureParam(m_Shader, kPrepareProbeRays, IDs.OldGuide, oldGuideTex);
                        cmd.SetComputeTextureParam(m_Shader, kPrepareProbeRays, IDs.OctPrevious, m_OctHistory[old]);
                        cmd.SetComputeTextureParam(m_Shader, kPrepareProbeRays, IDs.OctOutput, m_OctRaw);
                        cmd.SetComputeBufferParam(m_Shader, kPrepareProbeRays, IDs.RayList, m_RayList);
                        cmd.SetComputeBufferParam(m_Shader, kPrepareProbeRays, IDs.RayCounter, m_RayCounter);
                        cmd.DispatchCompute(m_Shader, kPrepareProbeRays, (width + 1) / 2, (atlasHeight + 1) / 2, 1);

                        cmd.SetComputeBufferParam(m_Shader, kBuildRayArgs, IDs.RayCounter, m_RayCounter);
                        cmd.SetComputeBufferParam(m_Shader, kBuildRayArgs, IDs.RayDispatchArgs, m_RayDispatchArgs);
                        cmd.DispatchCompute(m_Shader, kBuildRayArgs, 1, 1, 1);
                    }
                }

                // Stage 3b: Trace compacted active Screen Probe rays at 100% SIMD warp occupancy.
                int probeKernel = m_Hardware ? kHardwareTraceProbes : kTraceProbes;
                using (new ProfilingScope(cmd, m_Hardware ? s_HardwareTrace : s_Trace))
                {
                    BindTracingInputs(cmd, traceShader, probeKernel, world, renderer, settings, sceneFeatures, traceFlags);
                    cmd.SetComputeIntParam(traceShader, IDs.RayCapacity, m_RayCapacity);
                    cmd.SetComputeTextureParam(traceShader, probeKernel, IDs.Guide, m_Guide[m_Index]);
                    cmd.SetComputeTextureParam(traceShader, probeKernel, IDs.OctOutput, m_OctRaw);
                    cmd.SetComputeBufferParam(traceShader, probeKernel, IDs.RayListRead, m_RayList);
                    cmd.SetComputeBufferParam(traceShader, probeKernel, IDs.RayCounterRead, m_RayCounter);
                    m_RadianceCache.BindRead(cmd, traceShader, probeKernel);
                    if (!SkipTrace)
                        cmd.DispatchCompute(traceShader, probeKernel, m_RayDispatchArgs, 0);
                }

                // Stage 4: Parallax-aware Octahedral Probe Filtering + L0/L1 SH Integration.
                using (new ProfilingScope(cmd, s_FilterOct))
                {
                    cmd.SetComputeTextureParam(m_Shader, kFilterOct, IDs.Guide, m_Guide[m_Index]);
                    cmd.SetComputeTextureParam(m_Shader, kFilterOct, IDs.OctInput, m_OctRaw);
                    cmd.SetComputeTextureParam(m_Shader, kFilterOct, IDs.OctOutput, m_OctHistory[m_Index]);
                    cmd.SetComputeTextureParam(m_Shader, kFilterOct, IDs.Output, m_Raw);
                    cmd.SetComputeTextureParam(m_Shader, kFilterOct, IDs.SHOutput, m_SHRaw);
                    cmd.SetComputeTextureParam(m_Shader, kFilterOct, IDs.MomentsOutput, m_Moments[m_Index]);
                    if (!SkipTrace)
                        cmd.DispatchCompute(m_Shader, kFilterOct, (width + 1) / 2, (atlasHeight + 1) / 2, 1);
                }
            }

            if (useRR)
            {
                // DLSS Ray Reconstruction replaces temporal/spatial GI denoising.
                // Bilaterally upsample low-res probes (e.g. 1/4 or 1/16 res) to full resolution
                // so DLSS-RR receives spatially coherent per-pixel GI instead of coarse blocks.
                if (stride > 1 && kUpsampleForRR >= 0)
                {
                    if (m_FullResRR == null || m_FullResRR.width != renderer.Width || m_FullResRR.height != renderer.Height || !m_FullResRR.IsCreated())
                    {
                        CameraRenderer.Release(ref m_FullResRR);
                        m_FullResRR = Make("GRRP GI FullRes RR", renderer.Width, renderer.Height);
                    }
                    using (new ProfilingScope(cmd, s_UpsampleRR))
                    {
                        cmd.SetComputeIntParam(m_Shader, IDs.DirectionalSH, m_DirectionalSH ? 1 : 0);
                        cmd.SetComputeTextureParam(m_Shader, kUpsampleForRR, ShaderIDs.Depth, renderer.DepthTarget, 0, RenderTextureSubElement.Depth);
                        cmd.SetComputeTextureParam(m_Shader, kUpsampleForRR, ShaderIDs.GBuffer1, renderer.GBuffer1);
                        cmd.SetComputeTextureParam(m_Shader, kUpsampleForRR, ShaderIDs.GBuffer2, renderer.GBuffer2);
                        cmd.SetComputeTextureParam(m_Shader, kUpsampleForRR, IDs.Guide, m_Guide[m_Index]);
                        cmd.SetComputeTextureParam(m_Shader, kUpsampleForRR, IDs.Input, m_Raw);
                        cmd.SetComputeTextureParam(m_Shader, kUpsampleForRR, IDs.SHInput, m_SHRaw);
                        cmd.SetComputeTextureParam(m_Shader, kUpsampleForRR, IDs.Output, m_FullResRR);
                        m_IrradianceCache.Bind(cmd, m_Shader, kUpsampleForRR);
                        cmd.DispatchCompute(m_Shader, kUpsampleForRR, (renderer.Width + 7) / 8, (renderer.Height + 7) / 8, 1);
                    }
                    m_Result = m_FullResRR;
                    m_SHResult = m_SHRaw;
                    m_Upsampled = true;
                }
                else
                {
                    CameraRenderer.Release(ref m_FullResRR);
                    m_Result = m_Raw;
                    m_SHResult = m_SHRaw;
                    m_Upsampled = false;
                }
            }
            else
            {
                CameraRenderer.Release(ref m_FullResRR);
                // Stage 5: Temporal Accumulation (L0 + L1 SH + Moments + Irradiance Cache).
                using (new ProfilingScope(cmd, s_Temporal))
                {
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, ShaderIDs.Velocity, renderer.VelocityTarget);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, ShaderIDs.GBuffer1, renderer.GBuffer1);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.Input, m_Raw);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.SHInput, m_SHRaw);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.Guide, m_Guide[m_Index]);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.OldGuide, m_Guide[old]);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.Previous, m_History[old]);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.SHPrevious, m_SHHistory[old]);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.OldMoments, m_Moments[old]);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.MomentsOutput, m_Moments[m_Index]);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.Output, m_History[m_Index]);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.SHOutput, m_SHHistory[m_Index]);
                    m_IrradianceCache.Bind(cmd, m_Shader, kTemporal);
                    if (!SkipTemporal)
                        cmd.DispatchCompute(m_Shader, kTemporal, groupsX, groupsY, 1);
                }

                // Stage 6: Edge-stopped Spatial À-Trous Filtering (L0 + L1 SH).
                m_Result = m_History[m_Index];
                m_SHResult = m_SHHistory[m_Index];
                int remaining = settings.filterRadius.value;
                bool needSpatialTemp = remaining > 1 && !SkipFilter && settings.debugView.value != GlobalIlluminationDebug.HistoryWeight;
                if (!needSpatialTemp)
                {
                    CameraRenderer.Release(ref m_Filtered);
                    CameraRenderer.Release(ref m_SHFiltered);
                }
                if (remaining > 0 && !SkipFilter && settings.debugView.value != GlobalIlluminationDebug.HistoryWeight)
                {
                    if (m_Filtered == null && remaining > 1)
                    {
                        m_Filtered = Make("GRRP GI Spatial", width, atlasHeight);
                        m_SHFiltered = Make("GRRP GI SH Spatial", width, atlasHeight);
                    }
                    using (new ProfilingScope(cmd, s_Filter))
                    {
                        cmd.SetComputeTextureParam(m_Shader, kAtrous, IDs.Guide, m_Guide[m_Index]);
                        cmd.SetComputeTextureParam(m_Shader, kAtrous, IDs.Moments, m_Moments[m_Index]);
                        cmd.SetComputeTextureParam(m_Shader, kAtrous, ShaderIDs.Depth, renderer.DepthTarget, 0, RenderTextureSubElement.Depth);
                        cmd.SetComputeTextureParam(m_Shader, kAtrous, ShaderIDs.GBuffer1, renderer.GBuffer1);
                        for (int strideStep = 1; remaining > 0; strideStep *= 2)
                        {
                            int step = Mathf.Min(strideStep, remaining);
                            RenderTexture output = m_Result == m_Raw ? m_Filtered : m_Raw;
                            RenderTexture shOutput = m_SHResult == m_SHRaw ? m_SHFiltered : m_SHRaw;
                            cmd.SetComputeIntParam(m_Shader, IDs.AtrousStep, step);
                            cmd.SetComputeTextureParam(m_Shader, kAtrous, IDs.Input, m_Result);
                            cmd.SetComputeTextureParam(m_Shader, kAtrous, IDs.SHInput, m_SHResult);
                            cmd.SetComputeTextureParam(m_Shader, kAtrous, IDs.Output, output);
                            cmd.SetComputeTextureParam(m_Shader, kAtrous, IDs.SHOutput, shOutput);
                            cmd.DispatchCompute(m_Shader, kAtrous, groupsX, groupsY, 1);
                            m_Result = output;
                            m_SHResult = shOutput;
                            remaining -= step;
                        }
                    }
                }
            }

            m_LastJitter = renderer.JitterPixels;
            m_LastVoxelJitter = voxelJitter;
            m_LastTraceSettings = traceSettings;
            m_LastDebug = m_View.z;
            m_LastSurfaceCache = settings.surfaceCache.value;
            m_LastRadianceCache = useRadianceCache;
            m_LastRaysPerProbe = raysPerProbe;
            m_LastRayMissBrightness = rayMissBrightness;
            m_LastHardware = m_Hardware;
            m_LastDirect = m_Direct;
            m_LastRtSourceMeshes = rtSourceMeshes;
            m_LastSourceIntensity = sourceIntensity;
            m_LastPosition = position;
            m_LastForward = forward;
            m_LastFrame = renderer.FrameIndex;
            m_Stride = stride;
            m_HasHistory = !useRR;
        }

        void EnsureRayQueueBuffers(int width, int atlasHeight)
        {
            int needed = Mathf.Clamp(width * atlasHeight * 8, 4096, kMaxCompactedRays);
            if (m_RayList == null || m_RayCapacity < needed)
            {
                m_RayList?.Dispose();
                m_RayCapacity = needed;
                m_RayList = new GraphicsBuffer(GraphicsBuffer.Target.Structured, m_RayCapacity, 8)
                {
                    name = "GRRP GI Active Ray List"
                };
            }
            if (m_RayCounter == null)
            {
                m_RayCounter = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 4, 4)
                {
                    name = "GRRP GI Active Ray Counter"
                };
            }
            if (m_RayDispatchArgs == null)
            {
                m_RayDispatchArgs = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.IndirectArguments, 3, 4)
                {
                    name = "GRRP GI Ray Dispatch Args"
                };
            }
        }

        void SetSharedParams(CommandBuffer cmd, ComputeShader shader, CameraRenderer renderer,
            Vector4 historyParam, Vector3 cameraDelta, float rayMissBrightness, Vector2 voxelOffset,
            GlobalIllumination settings, Vector2 sourceIntensity, int raysPerProbe, bool forceProbeJitter)
        {
            cmd.SetComputeVectorParam(shader, IDs.History, historyParam);
            cmd.SetComputeVectorParam(shader, IDs.VoxelJitterDelta,
                new Vector4(voxelOffset.x / renderer.Width, voxelOffset.y / renderer.Height));
            cmd.SetComputeVectorParam(shader, IDs.CameraDelta, cameraDelta);
            cmd.SetComputeVectorParam(shader, IDs.RelaxedHistory,
                new Vector4(settings.relaxedHistoryTolerance.value, settings.relaxedHistoryFrames.value));
            cmd.SetComputeFloatParam(shader, IDs.RayMissBrightness, rayMissBrightness);
            cmd.SetComputeVectorParam(shader, IDs.Size, m_Size);
            cmd.SetComputeVectorParam(shader, IDs.Config, m_Config);
            cmd.SetComputeVectorParam(shader, IDs.View, m_View);
            cmd.SetComputeVectorParam(shader, IDs.SourceIntensity, new Vector4(sourceIntensity.x, sourceIntensity.y, 0f, 0f));
            cmd.SetComputeFloatParam(shader, IDs.ScreenTraceDistance, settings.screenTraceDistance.value);
            cmd.SetComputeIntParam(shader, IDs.RaysPerProbe, raysPerProbe);
            cmd.SetComputeIntParam(shader, IDs.ProbeJitter, (settings.probeJitter.value || forceProbeJitter) ? 1 : 0);
            cmd.SetComputeIntParam(shader, IDs.DebugMask, DebugMask);
            cmd.SetComputeIntParam(shader, IDs.SdfDebugMask, DebugMask >> 8);
        }

        void BindTracingInputs(CommandBuffer cmd, ComputeShader shader, int kernel, GRRPWorld world,
            CameraRenderer renderer, GlobalIllumination settings, SceneTracingFeatures sceneFeatures, uint traceFlags)
        {
            cmd.SetComputeMatrixParam(shader, IDs.ViewProj, renderer.ViewProjection);
            cmd.SetComputeTextureParam(shader, kernel, ShaderIDs.Depth, renderer.DepthTarget, 0, RenderTextureSubElement.Depth);
            cmd.SetComputeTextureParam(shader, kernel, ShaderIDs.GBuffer0, renderer.GBuffer0);
            cmd.SetComputeTextureParam(shader, kernel, ShaderIDs.GBuffer1, renderer.GBuffer1);
            cmd.SetComputeTextureParam(shader, kernel, ShaderIDs.GBuffer2, renderer.GBuffer2);
            renderer.BindInstanceMap(cmd, shader, kernel);
            cmd.SetComputeTextureParam(shader, kernel, ShaderIDs.Color, renderer.ColorTarget);
            cmd.SetComputeBufferParam(shader, kernel, ShaderIDs.AmbientSH, world.Sky.AmbientSH);
            cmd.SetComputeBufferParam(shader, kernel, ShaderIDs.PunctualLights, world.Lighting.LightBuffer);
            cmd.SetComputeTextureParam(shader, kernel, ShaderIDs.SkyRadiance, world.Sky.SkyRadiance);
            cmd.SetComputeIntParam(shader, IDs.ProceduralSky, world.Sky.Procedural ? 1 : 0);
            if (renderer.ShadowAtlas != null)
                cmd.SetComputeTextureParam(shader, kernel, ShaderIDs.ShadowAtlas, renderer.ShadowAtlas, 0, RenderTextureSubElement.Depth);
            else
                cmd.SetComputeTextureParam(shader, kernel, ShaderIDs.ShadowAtlas, Texture2D.whiteTexture);
            m_SurfaceCache.Bind(cmd, shader, kernel, false);
            m_IrradianceCache.Bind(cmd, shader, kernel);
            m_Tracing.Bind(cmd, shader, kernel, sceneFeatures | ScreenFeatures(settings),
                m_DetailDistance, settings.rayTracedRayLength.value, settings.screenTraceDistance.value, traceFlags);
            m_Terrain.BindTracing(cmd, shader, kernel, m_CullingMask, true, albedo: true);
        }

        bool PrepareHardware()
        {
            if (m_HardwareShader == null)
            {
                m_HardwareShader = GRRPResources.GlobalIlluminationRayTraced;
                RayTracingScene.TryFindKernel(m_HardwareShader, "TraceScreenProbes", out kHardwareTraceProbes);
                RayTracingScene.TryFindKernel(m_HardwareShader, "TraceRadianceCache", out kHardwareTraceRadCache);
                RayTracingScene.TryFindKernel(m_HardwareShader, "TraceDirect", out kHardwareTraceDirect);
            }
            return kHardwareTraceProbes >= 0 && kHardwareTraceRadCache >= 0;
        }

        static RenderTexture Make(string name, int w, int h) =>
            CameraRenderer.Create(name, w, h, GraphicsFormat.R16G16B16A16_SFloat, true);

        public override void BindLighting(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            cmd.SetComputeVectorParam(shader, IDs.Config, m_Config);
            cmd.SetComputeVectorParam(shader, IDs.View, m_View);
            cmd.SetComputeVectorParam(shader, IDs.Size, m_Size);
            cmd.SetComputeFloatParam(shader, IDs.DebugExposure, m_DebugExposure);
            cmd.SetComputeIntParam(shader, IDs.DirectionalSH, m_DirectionalSH && m_SHResult != null ? 1 : 0);
            cmd.SetComputeIntParam(shader, IDs.Upsampled, m_Upsampled ? 1 : 0);
            cmd.SetComputeTextureParam(shader, kernel, IDs.Result, m_Result != null ? (Texture)m_Result : Texture2D.blackTexture);
            cmd.SetComputeTextureParam(shader, kernel, IDs.SHResult, m_SHResult != null ? (Texture)m_SHResult : Texture2D.blackTexture);
            cmd.SetComputeTextureParam(shader, kernel, IDs.Guide, m_Result != null ? (Texture)m_Guide[m_Index] : Texture2D.blackTexture);
            m_Tracing?.BindFields(cmd, shader, kernel, !m_Hardware, m_DetailDistance);
            m_SurfaceCache.Bind(cmd, shader, kernel, true);
            m_IrradianceCache.Bind(cmd, shader, kernel);
            m_Terrain.BindTracing(cmd, shader, kernel, m_CullingMask, m_View.w > 0f);
        }

        void ReleaseProbeTargets()
        {
            CameraRenderer.Release(ref m_OctRaw);
            for (int i = 0; i < 2; i++)
                CameraRenderer.Release(ref m_OctHistory[i]);
            m_RayList?.Dispose();
            m_RayList = null;
            m_RayCounter?.Dispose();
            m_RayCounter = null;
            m_RayDispatchArgs?.Dispose();
            m_RayDispatchArgs = null;
            m_RayCapacity = 0;
        }

        void ReleaseTargets()
        {
            CameraRenderer.Release(ref m_Raw);
            CameraRenderer.Release(ref m_Filtered);
            CameraRenderer.Release(ref m_FullResRR);
            CameraRenderer.Release(ref m_SHRaw);
            CameraRenderer.Release(ref m_SHFiltered);
            for (int i = 0; i < 2; i++)
            {
                CameraRenderer.Release(ref m_History[i]);
                CameraRenderer.Release(ref m_SHHistory[i]);
                CameraRenderer.Release(ref m_Guide[i]);
                CameraRenderer.Release(ref m_Moments[i]);
            }
            ReleaseProbeTargets();
        }

        public override void ReleaseRuntimeResources()
        {
            ReleaseTargets();
            m_SurfaceCache.ReleaseRuntimeResources();
            m_IrradianceCache.ReleaseRuntimeResources();
            m_RadianceCache.ReleaseRuntimeResources();
            m_Result = null;
            m_SHResult = null;
            m_HasHistory = false;
        }

        public override void Dispose()
        {
            ReleaseTargets();
            m_SurfaceCache.Dispose();
            m_IrradianceCache.Dispose();
            m_RadianceCache.Dispose();
        }
    }
}
