using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed class PathTracingEffect : IDisposable
    {
        const float kSpecDemodFloor = 0.02f;

        static readonly int s_Params0 = Shader.PropertyToID("_GRRPPtParams0");
        static readonly int s_Params1 = Shader.PropertyToID("_GRRPPtParams1");
        static readonly int s_Config = Shader.PropertyToID("_GRRPPtConfig");
        static readonly int s_Misc = Shader.PropertyToID("_GRRPPtMisc");
        static readonly int s_Temporal = Shader.PropertyToID("_GRRPPtTemporal");
        static readonly int s_TemporalParams = Shader.PropertyToID("_GRRPPtTemporalParams");
        static readonly int s_VoxelJitterDelta = Shader.PropertyToID("_GRRPPtVoxelJitterDelta");
        static readonly int s_CameraDelta = Shader.PropertyToID("_GRRPPtCameraDelta");
        static readonly int s_TemporalFlags = Shader.PropertyToID("_GRRPPtTemporalFlags");
        static readonly int s_AtrousParams0 = Shader.PropertyToID("_GRRPPtAtrousParams0");
        static readonly int s_AtrousParams1 = Shader.PropertyToID("_GRRPPtAtrousParams1");
        static readonly int s_ShadowParams = Shader.PropertyToID("_GRRPPtShadowParams");
        static readonly int s_ShadowFilterParams = Shader.PropertyToID("_GRRPPtShadowFilterParams");
        static readonly int s_PreTraceParams = Shader.PropertyToID("_GRRPPtPreTraceParams");

        static readonly int s_DiffIn = Shader.PropertyToID("_GRRPPtDiffIn");
        static readonly int s_SpecIn = Shader.PropertyToID("_GRRPPtSpecIn");
        static readonly int s_ShadowIn = Shader.PropertyToID("_GRRPPtShadowIn");
        static readonly int s_DiffPrev = Shader.PropertyToID("_GRRPPtDiffPrev");
        static readonly int s_SpecPrev = Shader.PropertyToID("_GRRPPtSpecPrev");
        static readonly int s_ShadowPrev = Shader.PropertyToID("_GRRPPtShadowPrev");
        static readonly int s_MomentsPrev = Shader.PropertyToID("_GRRPPtMomentsPrev");
        static readonly int s_MomentsIn = Shader.PropertyToID("_GRRPPtMomentsIn");
        static readonly int s_GuideCurr = Shader.PropertyToID("_GRRPPtGuideCurr");
        static readonly int s_GuidePrev = Shader.PropertyToID("_GRRPPtGuidePrev");
        static readonly int s_PrimaryDiffIn = Shader.PropertyToID("_GRRPPtPrimaryDiffIn");
        static readonly int s_PrimarySpecIn = Shader.PropertyToID("_GRRPPtPrimarySpecIn");

        static readonly int s_DiffOut = Shader.PropertyToID("_GRRPPtDiffOut");
        static readonly int s_SpecOut = Shader.PropertyToID("_GRRPPtSpecOut");
        static readonly int s_ShadowOut = Shader.PropertyToID("_GRRPPtShadowOut");
        static readonly int s_MomentsOut = Shader.PropertyToID("_GRRPPtMomentsOut");

        ComputeShader m_Shader;
        int kTrace = -1;
        int kTraceRR = -1;
        int kTemporalAccumulate = -1;
        int kHistoryFix = -1;
        int kAtrousFilter = -1;
        int kRemodulate = -1;
        bool m_CheckedShader;

        // Denoiser buffers (allocated strictly on demand when built-in denoiser is active).
        RenderTexture m_RawDiff;
        RenderTexture m_RawSpec;
        readonly RenderTexture[] m_DiffHistory = new RenderTexture[2];
        readonly RenderTexture[] m_SpecHistory = new RenderTexture[2];
        readonly RenderTexture[] m_Moments = new RenderTexture[2];
        readonly RenderTexture[] m_TemporalGuide = new RenderTexture[2];
        RenderTexture m_SpatialDiff;
        RenderTexture m_SpatialSpec;
        // Compact R16G16_SFloat direct sun shadow buffers (vis, hitDist); allocated strictly when sunShadowActive.
        RenderTexture m_RawShadow;
        readonly RenderTexture[] m_ShadowHistory = new RenderTexture[2];
        RenderTexture m_SpatialShadow;
        // Only allocated when denoiseActive && !useGBufferPrimary.
        RenderTexture m_PrimaryDiff;
        RenderTexture m_PrimarySpec;
        // 1x1 dummy UAVs for unbound optional outputs.
        RenderTexture m_DummyRGBA;
        RenderTexture m_DummyRG;
        RenderTexture m_DummyR;

        int m_HistoryIndex;
        Matrix4x4 m_LastView;
        Matrix4x4 m_LastProj;
        Vector3 m_LastPosition;
        Vector3 m_LastForward;
        Vector2 m_LastJitter;
        Vector2 m_LastVoxelJitter;
        Vector3 m_LastSunDir;
        Vector3 m_LastSunColor;
        Vector2Int m_LastAccumSize;
        uint m_LastFrame;
        int m_LastSettingsHash;
        int m_LastRtVersion = -1;
        bool m_HasTemporalState;

        public static PathTracing Settings => VolumeManager.instance.stack.GetComponent<PathTracing>();

        static void TryFindComputeKernel(ComputeShader shader, string name, out int kernel)
        {
            kernel = -1;
            if (shader == null || !shader.HasKernel(name))
                return;
            int id = shader.FindKernel(name);
            if (shader.IsSupported(id))
                kernel = id;
        }

        bool EnsureShader()
        {
            if (!m_CheckedShader)
            {
                m_CheckedShader = true;
                if (!RayTracingScene.Supported)
                    return false;
                m_Shader = GRRPResources.PathTracing;
                if (m_Shader != null)
                {
                    RayTracingScene.TryFindKernel(m_Shader, "Trace", out kTrace);
                    RayTracingScene.TryFindKernel(m_Shader, "TraceRR", out kTraceRR);
                    TryFindComputeKernel(m_Shader, "TemporalAccumulate", out kTemporalAccumulate);
                    TryFindComputeKernel(m_Shader, "HistoryFix", out kHistoryFix);
                    TryFindComputeKernel(m_Shader, "AtrousFilter", out kAtrousFilter);
                    TryFindComputeKernel(m_Shader, "Remodulate", out kRemodulate);
                }
            }
            return RayTracingScene.NativeSupported || kTrace >= 0;
        }

        public bool IsActive(CameraRenderer camera)
        {
            if (camera == null || camera.Asset.debugView != GRRPDebugView.None || camera.Asset.RayTracingDebug)
                return false;
            CameraType type = camera.Camera.cameraType;
            if (type != CameraType.Game && type != CameraType.SceneView)
                return false;
            PathTracing settings = Settings;
            return settings != null && settings.IsActive && EnsureShader();
        }

        public bool NeedsScreenDepth(CameraRenderer camera)
        {
            if (!IsActive(camera))
                return false;
            PathTracing settings = Settings;
            return settings != null &&
                settings.useGBufferPrimary.value &&
                settings.screenSpacePreTrace.value &&
                settings.screenTraceDistance.value > 0.04f;
        }

        public bool IsDebugView(CameraRenderer camera)
        {
            if (!IsActive(camera))
                return false;
            PathTracing settings = Settings;
            return settings != null && settings.debugView.value != PathTracingDebug.None;
        }

        public void InvalidateAccumulation()
        {
            m_HasTemporalState = false;
        }

        public void ReleaseRuntimeResources()
        {
            ReleaseDenoiserBuffers();
            InvalidateAccumulation();
        }

        static bool IsPostDenoiseDebug(PathTracingDebug debugView)
        {
            return debugView == PathTracingDebug.DemodulatedDiffuse ||
                debugView == PathTracingDebug.DemodulatedSpecular ||
                debugView == PathTracingDebug.HistoryLength ||
                debugView == PathTracingDebug.Variance ||
                debugView == PathTracingDebug.DirectShadow;
        }

        public bool Render(
            CommandBuffer cmd,
            GRRPWorld world,
            CameraRenderer camera,
            CloudsEffect clouds,
            VolumetricFog volumetricFog,
            in RayReconstructionGuides rrGuides,
            bool writeGuides)
        {
            PathTracing settings = Settings;
            if (settings == null || !EnsureShader())
                return false;

            if (!camera.SceneTracing.RayTracingReady)
                return false;

            bool rrGuidesValid = writeGuides && rrGuides.Valid && (RayTracingScene.NativeSupported || kTraceRR >= 0);
            int traceKernel = rrGuidesValid ? kTraceRR : kTrace;

            int width = camera.Width;
            int height = camera.Height;
            bool useGBufferPrimary = settings.useGBufferPrimary.value;
            bool hasSun = world.Lighting.MainLightColor.sqrMagnitude > 1e-10f;

            EnsureDummyTargets();

            // Camera-level DLSS Ray Reconstruction automatically disables the built-in denoiser.
            PathTracingDebug debugView = settings.debugView.value;
            bool debugAllowsDenoise = debugView == PathTracingDebug.None || IsPostDenoiseDebug(debugView);
            bool denoiserKernelsReady = kTemporalAccumulate >= 0 && kRemodulate >= 0;
            bool denoiseActive = !writeGuides &&
                settings.denoise.value &&
                denoiserKernelsReady &&
                debugAllowsDenoise;

            bool sunShadowActive = denoiseActive &&
                useGBufferPrimary &&
                hasSun &&
                settings.separateDirectShadow.value;

            bool useTemporal = denoiseActive &&
                settings.temporalAccumulation.value &&
                (settings.temporalWeight.value > 0.0001f ||
                 settings.specularTemporalWeight.value > 0.0001f ||
                 (sunShadowActive && settings.shadowTemporalWeight.value > 0.0001f));
            bool useStatic = denoiseActive && settings.staticAccumulation.value;
            bool needDoubleHistory = useTemporal || useStatic;
            int spatialIterations = denoiseActive && kAtrousFilter >= 0 ? Mathf.Clamp(settings.spatialIterations.value, 0, 8) : 0;
            int shadowIterations = sunShadowActive ? Mathf.Min(spatialIterations, Mathf.Max(0, settings.shadowFilterIterations.value)) : 0;
            bool runHistoryFix = denoiseActive && useTemporal && settings.historyFix.value && kHistoryFix >= 0;
            bool needSpatialBuffers = denoiseActive && (runHistoryFix || spatialIterations > 0);
            bool needSpatialShadow = sunShadowActive && (runHistoryFix || shadowIterations > 0);
            bool needPrimaryBuffers = denoiseActive && !useGBufferPrimary;
            bool preTraceActive = useGBufferPrimary &&
                settings.screenSpacePreTrace.value &&
                settings.screenTraceDistance.value > 0.04f &&
                camera.SceneTracing.ScreenReady;

            bool historyValid = false;
            bool stationaryStatic = false;
            Vector2 jitterDeltaUV = Vector2.zero;
            Vector2 voxelJitterDeltaUV = Vector2.zero;
            Vector3 cameraDelta = Vector3.zero;
            int prevIndex = m_HistoryIndex;
            int curIndex = m_HistoryIndex;

            if (denoiseActive)
            {
                bool reallocated = EnsureDenoiserCoreBuffers(width, height, needDoubleHistory);
                if (sunShadowActive)
                    reallocated |= EnsureShadowCoreBuffers(width, height, needDoubleHistory);
                else
                    ReleaseShadowCoreBuffers();

                if (needSpatialBuffers)
                    EnsureSpatialBuffers(width, height);
                else
                    ReleaseSpatialBuffers();

                if (needSpatialShadow)
                    EnsureSpatialShadowBuffer(width, height);
                else
                    ReleaseSpatialShadowBuffer();

                if (needPrimaryBuffers)
                    EnsurePrimaryBuffers(width, height);
                else
                    ReleasePrimaryBuffers();

                if (needDoubleHistory)
                {
                    int settingsHash = ComputeSettingsHash(settings, world);
                    int rtVersion = camera.RayTracing != null ? camera.RayTracing.Version : -1;
                    Camera cam = camera.Camera;
                    Matrix4x4 view = cam.worldToCameraMatrix;
                    Matrix4x4 proj = cam.projectionMatrix;
                    Vector3 position = cam.transform.position;
                    Vector3 forward = cam.transform.forward;
                    Vector2 voxelJitter = camera.VoxelJitterPixels;
                    Vector3 sunDir = world.Lighting.MainLightDirection;
                    Vector3 sunColor = world.Lighting.MainLightColor;
                    var size = new Vector2Int(width, height);

                    bool continuousFrame = m_HasTemporalState &&
                        !reallocated &&
                        camera.ValidHistory &&
                        camera.FrameIndex == m_LastFrame + 1u &&
                        size == m_LastAccumSize &&
                        settingsHash == m_LastSettingsHash &&
                        rtVersion == m_LastRtVersion &&
                        Vector3.Dot(m_LastForward, forward) > 0.5f &&
                        (position - m_LastPosition).sqrMagnitude < 16f;

                    bool stationary = continuousFrame &&
                        MatricesNearEqual(view, m_LastView) &&
                        MatricesNearEqual(proj, m_LastProj) &&
                        (sunDir - m_LastSunDir).sqrMagnitude < 1e-7f &&
                        (sunColor - m_LastSunColor).sqrMagnitude < 1e-7f;

                    historyValid = continuousFrame;
                    stationaryStatic = useStatic && stationary;

                    if (continuousFrame)
                    {
                        Vector2 jitterOffset = m_LastJitter - camera.JitterPixels;
                        Vector2 voxelOffset = m_LastVoxelJitter - voxelJitter;
                        float invW = 1f / Mathf.Max(1, width);
                        float invH = 1f / Mathf.Max(1, height);
                        jitterDeltaUV = new Vector2(jitterOffset.x * invW, jitterOffset.y * invH);
                        voxelJitterDeltaUV = new Vector2(voxelOffset.x * invW, voxelOffset.y * invH);
                        cameraDelta = position - m_LastPosition;
                    }

                    prevIndex = m_HistoryIndex;
                    m_HistoryIndex ^= 1;
                    curIndex = m_HistoryIndex;

                    m_LastView = view;
                    m_LastProj = proj;
                    m_LastPosition = position;
                    m_LastForward = forward;
                    m_LastJitter = camera.JitterPixels;
                    m_LastVoxelJitter = voxelJitter;
                    m_LastSunDir = sunDir;
                    m_LastSunColor = sunColor;
                    m_LastAccumSize = size;
                    m_LastFrame = camera.FrameIndex;
                    m_LastSettingsHash = settingsHash;
                    m_LastRtVersion = rtVersion;
                    m_HasTemporalState = true;
                }
                else
                {
                    InvalidateAccumulation();
                    prevIndex = 0;
                    curIndex = 0;
                    m_HistoryIndex = 0;
                }
            }
            else
            {
                InvalidateAccumulation();
                ReleaseDenoiserBuffers();
            }

            float halfAngleRad = settings.sunAngularDiameter.value * 0.5f * Mathf.Deg2Rad;
            float sunCosHalfAngle = halfAngleRad > 1e-5f ? Mathf.Cos(halfAngleRad) : 1f;
            float sunTanHalfAngle = halfAngleRad > 1e-5f ? Mathf.Tan(halfAngleRad) : 0f;
            uint flags = 0u;
            if (useGBufferPrimary)
                flags |= 1u;
            if (rrGuidesValid)
                flags |= 2u;
            if (world.Sky.Procedural)
                flags |= 4u;
            if (denoiseActive)
                flags |= 8u;
            if (sunShadowActive)
                flags |= 16u;

            float preTraceDist = preTraceActive ? settings.screenTraceDistance.value : 0f;
            float proxyBackfaceWindow = useGBufferPrimary ? settings.proxyBackfaceWindow.value : 0f;
            float maxProxySkip = preTraceActive ? Mathf.Min(preTraceDist, Mathf.Max(0.35f, proxyBackfaceWindow)) : 0f;

            var params0 = new Vector4(
                settings.maxRayDistance.value,
                sunCosHalfAngle,
                settings.indirectIntensity.value,
                settings.skyIntensity.value);
            var params1 = new Vector4(
                settings.emissiveIntensity.value,
                settings.fireflyClamp.value,
                camera.Camera.farClipPlane,
                kSpecDemodFloor);
            var shadowParams = new Vector4(
                sunTanHalfAngle,
                useTemporal ? settings.shadowTemporalWeight.value : 0f,
                settings.shadowPenumbraScale.value,
                shadowIterations);
            var shadowFilterParams = new Vector4(
                settings.shadowSigmaNormal.value,
                settings.shadowSigmaColor.value,
                settings.atrousSigmaNormal.value,
                0f);
            var preTraceParams = new Vector4(
                preTraceDist,
                preTraceActive ? settings.screenTraceSteps.value : 0f,
                proxyBackfaceWindow,
                maxProxySkip);

            using (new ProfilingScope(cmd, Profiling.PathTracing))
            {
                if (m_Shader != null)
                {
                    cmd.SetComputeVectorParam(m_Shader, s_Params0, params0);
                    cmd.SetComputeVectorParam(m_Shader, s_Params1, params1);
                    cmd.SetComputeIntParams(m_Shader, s_Config,
                        settings.samplesPerPixel.value,
                        settings.maxBounces.value,
                        settings.russianRouletteBounce.value,
                        (int)flags);
                    cmd.SetComputeIntParams(m_Shader, s_Misc,
                        (int)camera.FrameIndex,
                        (int)debugView,
                        world.Lighting.PunctualCount,
                        hasSun ? 1 : 0);
                    cmd.SetComputeVectorParam(m_Shader, s_ShadowParams, shadowParams);
                    cmd.SetComputeVectorParam(m_Shader, s_ShadowFilterParams, shadowFilterParams);
                    cmd.SetComputeVectorParam(m_Shader, s_PreTraceParams, preTraceParams);
                }

                // Stage 1: Path Trace + Lossless NRD Demodulation + Optional Separated Sun Shadow.
                var traceArgs = new PathTracingDispatchArgs
                {
                    params0 = params0,
                    params1 = params1,
                    spp = (uint)settings.samplesPerPixel.value,
                    maxBounces = (uint)settings.maxBounces.value,
                    rrStartBounce = (uint)settings.russianRouletteBounce.value,
                    flags = flags,
                    frameIndex = camera.FrameIndex,
                    debugView = (uint)debugView,
                    punctualCount = (uint)world.Lighting.PunctualCount,
                    hasSun = hasSun ? 1u : 0u,
                    shadowParams = shadowParams,
                    preTraceParams = preTraceParams,
                    writeRR = rrGuidesValid,
                    denoiseActive = denoiseActive,
                    sunShadowActive = sunShadowActive,
                    needPrimaryBuffers = needPrimaryBuffers,
                    preTraceActive = preTraceActive,
                    colorTarget = camera.ColorTarget,
                    rawDiff = m_RawDiff,
                    rawSpec = m_RawSpec,
                    rawShadow = m_RawShadow,
                    temporalGuide = m_TemporalGuide[curIndex],
                    primaryDiff = m_PrimaryDiff,
                    primarySpec = m_PrimarySpec,
                    rrDiffuseAlbedo = rrGuides.DiffuseAlbedo,
                    rrSpecularAlbedo = rrGuides.SpecularAlbedo,
                    rrNormalRoughness = rrGuides.NormalRoughness,
                    rrSpecularHitDist = rrGuides.SpecularHitDistance,
                    dummyRGBA = m_DummyRGBA,
                    dummyRG = m_DummyRG
                };
                if (!camera.SceneTracing.DispatchPathTracing(cmd, world, camera, clouds, volumetricFog, m_Shader, traceKernel, in traceArgs))
                    return false;

                int gx = (width + 7) / 8;
                int gy = (height + 7) / 8;

                if (denoiseActive)
                {
                    float staticConvStart = Mathf.Clamp(settings.maxAccumulatedSamples.value * 0.08f, 12f, 32f);
                    cmd.SetComputeVectorParam(m_Shader, s_Temporal, new Vector4(
                        jitterDeltaUV.x,
                        jitterDeltaUV.y,
                        useTemporal ? settings.temporalWeight.value : 0f,
                        useTemporal ? settings.specularTemporalWeight.value : 0f));
                    cmd.SetComputeVectorParam(m_Shader, s_TemporalParams, new Vector4(
                        settings.temporalClamp.value,
                        settings.disocclusionSensitivity.value,
                        settings.foliageDisocclusionRelax.value,
                        Mathf.Max(1, settings.maxAccumulatedSamples.value)));
                    cmd.SetComputeVectorParam(m_Shader, s_VoxelJitterDelta, new Vector4(
                        voxelJitterDeltaUV.x,
                        voxelJitterDeltaUV.y,
                        Mathf.Max(1, settings.historyFixFrames.value),
                        settings.fireflySuppression.value ? 1f : 0f));
                    cmd.SetComputeVectorParam(m_Shader, s_CameraDelta, new Vector4(
                        cameraDelta.x,
                        cameraDelta.y,
                        cameraDelta.z,
                        staticConvStart));
                    cmd.SetComputeIntParams(m_Shader, s_TemporalFlags,
                        historyValid ? 1 : 0,
                        useTemporal ? 1 : 0,
                        stationaryStatic ? 1 : 0,
                        runHistoryFix ? 1 : 0);

                    // Stage 2: Temporal Accumulation (pure history buffers, never overwritten by spatial passes).
                    Texture prevDiffTex = needDoubleHistory && m_DiffHistory[prevIndex] != null ? (Texture)m_DiffHistory[prevIndex] : Texture2D.blackTexture;
                    Texture prevSpecTex = needDoubleHistory && m_SpecHistory[prevIndex] != null ? (Texture)m_SpecHistory[prevIndex] : Texture2D.blackTexture;
                    Texture prevShadowTex = sunShadowActive && needDoubleHistory && m_ShadowHistory[prevIndex] != null ? (Texture)m_ShadowHistory[prevIndex] : Texture2D.blackTexture;
                    Texture prevMomentsTex = needDoubleHistory && m_Moments[prevIndex] != null ? (Texture)m_Moments[prevIndex] : Texture2D.blackTexture;
                    Texture prevGuideTex = needDoubleHistory && m_TemporalGuide[prevIndex] != null ? (Texture)m_TemporalGuide[prevIndex] : Texture2D.blackTexture;

                    cmd.SetComputeTextureParam(m_Shader, kTemporalAccumulate, s_DiffIn, m_RawDiff);
                    cmd.SetComputeTextureParam(m_Shader, kTemporalAccumulate, s_SpecIn, m_RawSpec);
                    cmd.SetComputeTextureParam(m_Shader, kTemporalAccumulate, s_ShadowIn, sunShadowActive ? (Texture)m_RawShadow : Texture2D.blackTexture);
                    cmd.SetComputeTextureParam(m_Shader, kTemporalAccumulate, s_GuideCurr, m_TemporalGuide[curIndex]);
                    cmd.SetComputeTextureParam(m_Shader, kTemporalAccumulate, s_DiffPrev, prevDiffTex);
                    cmd.SetComputeTextureParam(m_Shader, kTemporalAccumulate, s_SpecPrev, prevSpecTex);
                    cmd.SetComputeTextureParam(m_Shader, kTemporalAccumulate, s_ShadowPrev, prevShadowTex);
                    cmd.SetComputeTextureParam(m_Shader, kTemporalAccumulate, s_MomentsPrev, prevMomentsTex);
                    cmd.SetComputeTextureParam(m_Shader, kTemporalAccumulate, s_GuidePrev, prevGuideTex);
                    cmd.SetComputeTextureParam(m_Shader, kTemporalAccumulate, ShaderIDs.Velocity, camera.VelocityTarget);
                    cmd.SetComputeTextureParam(m_Shader, kTemporalAccumulate, ShaderIDs.GBuffer1, camera.GBuffer1);
                    cmd.SetComputeTextureParam(m_Shader, kTemporalAccumulate, s_DiffOut, m_DiffHistory[curIndex]);
                    cmd.SetComputeTextureParam(m_Shader, kTemporalAccumulate, s_SpecOut, m_SpecHistory[curIndex]);
                    cmd.SetComputeTextureParam(m_Shader, kTemporalAccumulate, s_ShadowOut, sunShadowActive ? m_ShadowHistory[curIndex] : m_DummyRG);
                    cmd.SetComputeTextureParam(m_Shader, kTemporalAccumulate, s_MomentsOut, m_Moments[curIndex]);
                    cmd.DispatchCompute(m_Shader, kTemporalAccumulate, gx, gy, 1);

                    RenderTexture currentDiff = m_DiffHistory[curIndex];
                    RenderTexture currentSpec = m_SpecHistory[curIndex];
                    RenderTexture currentShadow = sunShadowActive ? m_ShadowHistory[curIndex] : null;

                    // Stage 3: Sparse Disocclusion Pre-Filter (History Fix) on low-history pixels.
                    if (runHistoryFix)
                    {
                        cmd.SetComputeTextureParam(m_Shader, kHistoryFix, s_DiffIn, currentDiff);
                        cmd.SetComputeTextureParam(m_Shader, kHistoryFix, s_SpecIn, currentSpec);
                        cmd.SetComputeTextureParam(m_Shader, kHistoryFix, s_ShadowIn, sunShadowActive ? (Texture)currentShadow : Texture2D.blackTexture);
                        cmd.SetComputeTextureParam(m_Shader, kHistoryFix, s_MomentsIn, m_Moments[curIndex]);
                        cmd.SetComputeTextureParam(m_Shader, kHistoryFix, s_GuideCurr, m_TemporalGuide[curIndex]);
                        cmd.SetComputeTextureParam(m_Shader, kHistoryFix, s_DiffOut, m_SpatialDiff);
                        cmd.SetComputeTextureParam(m_Shader, kHistoryFix, s_SpecOut, m_SpatialSpec);
                        cmd.SetComputeTextureParam(m_Shader, kHistoryFix, s_ShadowOut, sunShadowActive ? m_SpatialShadow : m_DummyRG);
                        cmd.DispatchCompute(m_Shader, kHistoryFix, gx, gy, 1);
                        currentDiff = m_SpatialDiff;
                        currentSpec = m_SpatialSpec;
                        if (sunShadowActive)
                            currentShadow = m_SpatialShadow;
                    }

                    // Stage 4: Multi-Iteration Variance-Guided A-Trous Spatial Filter.
                    // Direct sun shadow piggybacks ONLY on the first shadowIterations passes (zero extra dispatches).
                    if (spatialIterations > 0)
                    {
                        float radiusScale = settings.spatialRadiusScale.value;
                        float sigmaLum = settings.atrousSigmaLuminance.value;
                        float sigmaNorm = settings.atrousSigmaNormal.value;
                        float sigmaDepth = settings.atrousSigmaDepth.value;
                        float specStrength = settings.specularFilterStrength.value;
                        float foliageRelax = settings.foliageDisocclusionRelax.value;

                        for (int iter = 0; iter < spatialIterations; iter++)
                        {
                            float stepSize = Mathf.Max(1f, Mathf.Round((1 << iter) * radiusScale));
                            RenderTexture dstDiff = currentDiff == m_SpatialDiff ? m_RawDiff : m_SpatialDiff;
                            RenderTexture dstSpec = currentSpec == m_SpatialSpec ? m_RawSpec : m_SpatialSpec;
                            bool filterShadow = sunShadowActive && iter < shadowIterations;
                            RenderTexture dstShadow = filterShadow
                                ? (currentShadow == m_SpatialShadow ? m_RawShadow : m_SpatialShadow)
                                : m_DummyRG;

                            cmd.SetComputeVectorParam(m_Shader, s_AtrousParams0, new Vector4(stepSize, sigmaLum, sigmaNorm, sigmaDepth));
                            cmd.SetComputeVectorParam(m_Shader, s_AtrousParams1, new Vector4(specStrength, foliageRelax, iter, filterShadow ? 1f : 0f));
                            cmd.SetComputeTextureParam(m_Shader, kAtrousFilter, s_DiffIn, currentDiff);
                            cmd.SetComputeTextureParam(m_Shader, kAtrousFilter, s_SpecIn, currentSpec);
                            cmd.SetComputeTextureParam(m_Shader, kAtrousFilter, s_ShadowIn, filterShadow ? (Texture)currentShadow : Texture2D.blackTexture);
                            cmd.SetComputeTextureParam(m_Shader, kAtrousFilter, s_GuideCurr, m_TemporalGuide[curIndex]);
                            cmd.SetComputeTextureParam(m_Shader, kAtrousFilter, s_MomentsIn, m_Moments[curIndex]);
                            cmd.SetComputeTextureParam(m_Shader, kAtrousFilter, s_DiffOut, dstDiff);
                            cmd.SetComputeTextureParam(m_Shader, kAtrousFilter, s_SpecOut, dstSpec);
                            cmd.SetComputeTextureParam(m_Shader, kAtrousFilter, s_ShadowOut, dstShadow);
                            cmd.DispatchCompute(m_Shader, kAtrousFilter, gx, gy, 1);

                            currentDiff = dstDiff;
                            currentSpec = dstSpec;
                            if (filterShadow)
                                currentShadow = dstShadow;
                        }
                    }

                    // Stage 5: Full-Resolution Albedo/BRDF + Analytic Sun Remodulation + Clouds + Volumetric Fog.
                    cmd.SetComputeTextureParam(m_Shader, kRemodulate, s_DiffIn, currentDiff);
                    cmd.SetComputeTextureParam(m_Shader, kRemodulate, s_SpecIn, currentSpec);
                    cmd.SetComputeTextureParam(m_Shader, kRemodulate, s_ShadowIn, sunShadowActive && currentShadow != null ? (Texture)currentShadow : Texture2D.whiteTexture);
                    cmd.SetComputeTextureParam(m_Shader, kRemodulate, s_GuideCurr, m_TemporalGuide[curIndex]);
                    cmd.SetComputeTextureParam(m_Shader, kRemodulate, s_MomentsIn, m_Moments[curIndex]);
                    cmd.SetComputeTextureParam(m_Shader, kRemodulate, ShaderIDs.GBuffer0, camera.GBuffer0);
                    cmd.SetComputeTextureParam(m_Shader, kRemodulate, ShaderIDs.GBuffer1, camera.GBuffer1);
                    cmd.SetComputeTextureParam(m_Shader, kRemodulate, ShaderIDs.GBuffer2, camera.GBuffer2);
                    cmd.SetComputeTextureParam(m_Shader, kRemodulate, ShaderIDs.Depth, camera.DepthTarget, 0, RenderTextureSubElement.Depth);
                    cmd.SetComputeTextureParam(m_Shader, kRemodulate, s_PrimaryDiffIn, needPrimaryBuffers ? (Texture)m_PrimaryDiff : Texture2D.blackTexture);
                    cmd.SetComputeTextureParam(m_Shader, kRemodulate, s_PrimarySpecIn, needPrimaryBuffers ? (Texture)m_PrimarySpec : Texture2D.blackTexture);
                    cmd.SetComputeTextureParam(m_Shader, kRemodulate, ShaderIDs.Color, camera.ColorTarget);
                    clouds.BindLighting(cmd, m_Shader, kRemodulate);
                    volumetricFog.Bind(cmd, m_Shader, kRemodulate);
                    cmd.DispatchCompute(m_Shader, kRemodulate, gx, gy, 1);
                }
            }

            return true;
        }

        static int ComputeSettingsHash(PathTracing s, GRRPWorld world)
        {
            var h = new HashCode();
            h.Add(s.samplesPerPixel.value);
            h.Add(s.maxBounces.value);
            h.Add(s.maxRayDistance.value);
            h.Add(s.sunAngularDiameter.value);
            h.Add(s.indirectIntensity.value);
            h.Add(s.skyIntensity.value);
            h.Add(s.emissiveIntensity.value);
            h.Add(s.fireflyClamp.value);
            h.Add(s.russianRouletteBounce.value);
            h.Add(s.useGBufferPrimary.value);
            h.Add(s.screenSpacePreTrace.value);
            h.Add(s.screenTraceDistance.value);
            h.Add(s.screenTraceSteps.value);
            h.Add(s.proxyBackfaceWindow.value);
            h.Add(s.separateDirectShadow.value);
            h.Add(world.Lighting.PunctualCount);
            h.Add(world.Sky.Procedural);
            return h.ToHashCode();
        }

        static bool MatricesNearEqual(in Matrix4x4 a, in Matrix4x4 b)
        {
            for (int i = 0; i < 16; i++)
                if (Mathf.Abs(a[i] - b[i]) > 1e-5f)
                    return false;
            return true;
        }

        void EnsureDummyTargets()
        {
            if (m_DummyRGBA == null || !m_DummyRGBA.IsCreated())
            {
                CameraRenderer.Release(ref m_DummyRGBA);
                m_DummyRGBA = CameraRenderer.Create("GRRP PT Dummy RGBA", 1, 1, GraphicsFormat.R16G16B16A16_SFloat, true);
            }
            if (m_DummyRG == null || !m_DummyRG.IsCreated())
            {
                CameraRenderer.Release(ref m_DummyRG);
                m_DummyRG = CameraRenderer.Create("GRRP PT Dummy RG", 1, 1, GraphicsFormat.R16G16_SFloat, true);
            }
            if (m_DummyR == null || !m_DummyR.IsCreated())
            {
                CameraRenderer.Release(ref m_DummyR);
                m_DummyR = CameraRenderer.Create("GRRP PT Dummy R", 1, 1, GraphicsFormat.R16_SFloat, true);
            }
        }

        static bool IsValidTarget(RenderTexture rt, int width, int height)
        {
            return rt != null && rt.width == width && rt.height == height && rt.IsCreated();
        }

        bool EnsureDenoiserCoreBuffers(int width, int height, bool doubleBuffered)
        {
            int count = doubleBuffered ? 2 : 1;
            bool ok = IsValidTarget(m_RawDiff, width, height) && IsValidTarget(m_RawSpec, width, height);
            for (int i = 0; i < count && ok; i++)
            {
                ok = IsValidTarget(m_DiffHistory[i], width, height) &&
                    IsValidTarget(m_SpecHistory[i], width, height) &&
                    IsValidTarget(m_Moments[i], width, height) &&
                    IsValidTarget(m_TemporalGuide[i], width, height);
            }

            if (ok)
            {
                if (!doubleBuffered)
                    ReleaseSecondHistorySlot();
                return false;
            }

            ReleaseDenoiserCoreBuffers();
            m_RawDiff = CameraRenderer.Create("GRRP PT Raw Diff", width, height, GraphicsFormat.R16G16B16A16_SFloat, true);
            m_RawSpec = CameraRenderer.Create("GRRP PT Raw Spec", width, height, GraphicsFormat.R16G16B16A16_SFloat, true);
            for (int i = 0; i < count; i++)
            {
                m_DiffHistory[i] = CameraRenderer.Create("GRRP PT Diff History", width, height, GraphicsFormat.R16G16B16A16_SFloat, true);
                m_SpecHistory[i] = CameraRenderer.Create("GRRP PT Spec History", width, height, GraphicsFormat.R16G16B16A16_SFloat, true);
                m_Moments[i] = CameraRenderer.Create("GRRP PT Moments", width, height, GraphicsFormat.R32G32B32A32_SFloat, true);
                m_TemporalGuide[i] = CameraRenderer.Create("GRRP PT Temporal Guide", width, height, GraphicsFormat.R32G32B32A32_SFloat, true);
            }
            return true;
        }

        bool EnsureShadowCoreBuffers(int width, int height, bool doubleBuffered)
        {
            int count = doubleBuffered ? 2 : 1;
            bool ok = IsValidTarget(m_RawShadow, width, height);
            for (int i = 0; i < count && ok; i++)
                ok = IsValidTarget(m_ShadowHistory[i], width, height);

            if (ok)
            {
                if (!doubleBuffered)
                    CameraRenderer.Release(ref m_ShadowHistory[1]);
                return false;
            }

            ReleaseShadowCoreBuffers();
            m_RawShadow = CameraRenderer.Create("GRRP PT Raw Shadow", width, height, GraphicsFormat.R16G16_SFloat, true);
            for (int i = 0; i < count; i++)
                m_ShadowHistory[i] = CameraRenderer.Create("GRRP PT Shadow History", width, height, GraphicsFormat.R16G16_SFloat, true);
            return true;
        }

        void EnsureSpatialBuffers(int width, int height)
        {
            if (IsValidTarget(m_SpatialDiff, width, height) && IsValidTarget(m_SpatialSpec, width, height))
                return;
            ReleaseSpatialBuffers();
            m_SpatialDiff = CameraRenderer.Create("GRRP PT Spatial Diff", width, height, GraphicsFormat.R16G16B16A16_SFloat, true);
            m_SpatialSpec = CameraRenderer.Create("GRRP PT Spatial Spec", width, height, GraphicsFormat.R16G16B16A16_SFloat, true);
        }

        void EnsureSpatialShadowBuffer(int width, int height)
        {
            if (IsValidTarget(m_SpatialShadow, width, height))
                return;
            ReleaseSpatialShadowBuffer();
            m_SpatialShadow = CameraRenderer.Create("GRRP PT Spatial Shadow", width, height, GraphicsFormat.R16G16_SFloat, true);
        }

        void EnsurePrimaryBuffers(int width, int height)
        {
            if (IsValidTarget(m_PrimaryDiff, width, height) && IsValidTarget(m_PrimarySpec, width, height))
                return;
            ReleasePrimaryBuffers();
            m_PrimaryDiff = CameraRenderer.Create("GRRP PT Primary Diff", width, height, GraphicsFormat.R16G16B16A16_SFloat, true);
            m_PrimarySpec = CameraRenderer.Create("GRRP PT Primary Spec", width, height, GraphicsFormat.R16G16B16A16_SFloat, true);
        }

        void ReleaseSecondHistorySlot()
        {
            CameraRenderer.Release(ref m_DiffHistory[1]);
            CameraRenderer.Release(ref m_SpecHistory[1]);
            CameraRenderer.Release(ref m_Moments[1]);
            CameraRenderer.Release(ref m_TemporalGuide[1]);
            CameraRenderer.Release(ref m_ShadowHistory[1]);
        }

        void ReleaseDenoiserCoreBuffers()
        {
            CameraRenderer.Release(ref m_RawDiff);
            CameraRenderer.Release(ref m_RawSpec);
            for (int i = 0; i < 2; i++)
            {
                CameraRenderer.Release(ref m_DiffHistory[i]);
                CameraRenderer.Release(ref m_SpecHistory[i]);
                CameraRenderer.Release(ref m_Moments[i]);
                CameraRenderer.Release(ref m_TemporalGuide[i]);
            }
        }

        void ReleaseShadowCoreBuffers()
        {
            CameraRenderer.Release(ref m_RawShadow);
            for (int i = 0; i < 2; i++)
                CameraRenderer.Release(ref m_ShadowHistory[i]);
        }

        void ReleaseSpatialBuffers()
        {
            CameraRenderer.Release(ref m_SpatialDiff);
            CameraRenderer.Release(ref m_SpatialSpec);
        }

        void ReleaseSpatialShadowBuffer()
        {
            CameraRenderer.Release(ref m_SpatialShadow);
        }

        void ReleasePrimaryBuffers()
        {
            CameraRenderer.Release(ref m_PrimaryDiff);
            CameraRenderer.Release(ref m_PrimarySpec);
        }

        void ReleaseDenoiserBuffers()
        {
            ReleaseDenoiserCoreBuffers();
            ReleaseShadowCoreBuffers();
            ReleaseSpatialBuffers();
            ReleaseSpatialShadowBuffer();
            ReleasePrimaryBuffers();
        }

        public void Dispose()
        {
            ReleaseDenoiserBuffers();
            CameraRenderer.Release(ref m_DummyRGBA);
            CameraRenderer.Release(ref m_DummyRG);
            CameraRenderer.Release(ref m_DummyR);
            InvalidateAccumulation();
        }
    }
}
