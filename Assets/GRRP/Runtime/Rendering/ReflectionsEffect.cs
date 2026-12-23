using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    // Traced specular reflections (Reflections volume). Rays go through the camera's scene
    // tracing service: the screen, then the distance fields or the ray tracing proxies. The result
    // replaces the environment probe in the specular term of deferred lighting.
    sealed class ReflectionsEffect : CameraEffect
    {
        static class IDs
        {
            public static readonly int Input = Shader.PropertyToID("_ReflectionInput");
            public static readonly int Previous = Shader.PropertyToID("_ReflectionPrevious");
            public static readonly int Output = Shader.PropertyToID("_ReflectionOutput");
            public static readonly int Size = Shader.PropertyToID("_ReflectionSize");
            public static readonly int Params = Shader.PropertyToID("_ReflectionParams");
            public static readonly int Trace = Shader.PropertyToID("_ReflectionTrace");
            public static readonly int History = Shader.PropertyToID("_ReflectionHistory");
            public static readonly int Reprojection = Shader.PropertyToID("_ReflectionReprojection");
            public static readonly int TemporalClamp = Shader.PropertyToID("_ReflectionTemporalClamp");
            public static readonly int Atrous = Shader.PropertyToID("_ReflectionAtrous");
            public static readonly int PreviousGuide = Shader.PropertyToID("_ReflectionPreviousGuide");
            public static readonly int Guide = Shader.PropertyToID("_ReflectionGuide");
            public static readonly int GuideOutput = Shader.PropertyToID("_ReflectionGuideOutput");
            public static readonly int HitDistOutput = Shader.PropertyToID("_ReflectionHitDistOutput");
            public static readonly int SuppressFireflies = Shader.PropertyToID("_ReflectionSuppressFireflies");
            public static readonly int ScreenThickness = Shader.PropertyToID("_ReflectionScreenThickness");
            public static readonly int Debug = Shader.PropertyToID("_ReflectionDebug");
            public static readonly int LightingDebug = Shader.PropertyToID("_GRRPReflectionDebug");
            public static readonly int Result = Shader.PropertyToID("_GRRPReflections");
            public static readonly int LightingParams = Shader.PropertyToID("_GRRPReflectionParams");
        }

        static readonly ProfilingSampler s_Trace = new ProfilingSampler("GRRP Reflections Trace");
        static readonly ProfilingSampler s_Filter = new ProfilingSampler("GRRP Reflections Filter");
        static readonly ProfilingSampler s_UpsampleRR = new ProfilingSampler("GRRP Reflections Upsample (RR)");
        // Screen part of the occlusion rays that shadow software hits.
        const float kOcclusionScreenDistance = 8f;

        readonly RenderTexture[] m_History = new RenderTexture[2];
        readonly RenderTexture[] m_Guide = new RenderTexture[2];
        RenderTexture m_Raw, m_Filtered, m_FullResResult, m_FullResHitDist, m_Result;
        ComputeShader m_Shader, m_RayTracedShader;
        int kTrace, kTemporal, kFilter, kUpsampleForRR = -1, kRayTrace = -1;
        int m_Index, m_Scale;
        uint m_LastFrame;
        Vector2 m_LastJitter, m_LastVoxelJitter;
        Vector4 m_LightingParams;
        int m_Debug;
        bool m_HasHistory, m_LastSuppressFireflies, m_LastRayTracedSourceMeshes;

        public override CameraEffectStage Stage => CameraEffectStage.BeforeLighting;
        public override ProfilingSampler Sampler => Profiling.Reflections;
        internal RenderTexture FullResHitDistance => m_FullResHitDist;

        static Reflections Settings => VolumeManager.instance.stack.GetComponent<Reflections>();

        static bool IsActive(CameraRenderer renderer, out Reflections settings)
        {
            settings = Settings;
            CameraType type = renderer.Camera.cameraType;
            return settings != null && settings.IsActive && renderer.Asset.debugView == GRRPDebugView.None &&
                (type == CameraType.Game || type == CameraType.SceneView);
        }

        static bool UsesScreen(Reflections settings) =>
            settings.tracing.value == ReflectionTracing.ScreenSpace || settings.useScreenSpace.value;

        bool PrepareRayTracing()
        {
            if (m_RayTracedShader == null)
            {
                m_RayTracedShader = GRRPResources.ReflectionsRayTraced;
                RayTracingScene.TryFindKernel(m_RayTracedShader, "Trace", out kRayTrace);
            }
            return kRayTrace >= 0;
        }

        public override void RequestSceneTracing(CameraRenderer renderer, SceneTracing tracing)
        {
            if (!IsActive(renderer, out Reflections settings))
            {
                CameraRenderer.Release(ref m_FullResResult);
                CameraRenderer.Release(ref m_FullResHitDist);
                return;
            }
            if (UsesScreen(settings))
                tracing.Request(SceneTracingFeatures.Screen | SceneTracingFeatures.ScreenHistory);
            // The occlusion rays that shadow software hits use a short screen trace as well.
            var software = SceneTracingFeatures.DistanceFields | SceneTracingFeatures.Screen;
            float radius = settings.traceDistance.value;
            switch (settings.tracing.value)
            {
                case ReflectionTracing.Software:
                    tracing.Request(software, radius);
                    break;
                case ReflectionTracing.Hardware:
                    if (PrepareRayTracing())
                        tracing.RequestRayTracing(software, radius);
                    else
                        tracing.Request(software, radius);
                    break;
            }
        }

        public override void Render(CommandBuffer cmd, GRRPWorld world, CameraRenderer renderer)
        {
            m_Result = null;
            m_LightingParams = Vector4.zero;
            int previousDebug = m_Debug;
            m_Debug = 0;
            bool previous = m_HasHistory;
            m_HasHistory = false;
            if (!IsActive(renderer, out Reflections settings))
            {
                ReleaseRuntimeResources();
                return;
            }

            SceneTracing tracing = renderer.SceneTracing;
            SceneTracingFeatures prepared = tracing.Prepared;
            bool hardware = settings.tracing.value == ReflectionTracing.Hardware &&
                tracing.RayTracingReady && PrepareRayTracing();
            bool rayTracedSourceMeshes = hardware && tracing.RayTracing.UsesSourceMeshes;
            bool software = !hardware && settings.tracing.value != ReflectionTracing.ScreenSpace &&
                (prepared & SceneTracingFeatures.DistanceFields) != 0;
            bool screen = UsesScreen(settings) && (prepared & SceneTracingFeatures.Screen) != 0;
            SceneTracingFeatures features = (screen ? SceneTracingFeatures.Screen | SceneTracingFeatures.ScreenHistory : SceneTracingFeatures.None)
                | (hardware ? SceneTracingFeatures.RayTracing : SceneTracingFeatures.None)
                | (software ? SceneTracingFeatures.DistanceFields | SceneTracingFeatures.Screen : SceneTracingFeatures.None);

            if (m_Shader == null)
            {
                m_Shader = GRRPResources.Reflections;
                kTrace = m_Shader.FindKernel("Trace");
                kTemporal = m_Shader.FindKernel("Temporal");
                kFilter = m_Shader.FindKernel("Filter");
                kUpsampleForRR = m_Shader.HasKernel("UpsampleForRR") ? m_Shader.FindKernel("UpsampleForRR") : -1;
            }

            ReflectionDebug debugView = settings.debugView.value;
            bool hitSource = debugView == ReflectionDebug.HitSource;
            bool suppressFireflies = settings.suppressFireflies.value && !hitSource && debugView != ReflectionDebug.HistoryWeight;
            bool useRR = renderer.UseDlssRayReconstruction && !hitSource && debugView != ReflectionDebug.HistoryWeight && kUpsampleForRR >= 0;

            int scale = settings.quarterResolution.value ? 4 : settings.halfResolution.value ? 2 : 1;
            int width = (renderer.Width + scale - 1) / scale, height = (renderer.Height + scale - 1) / scale;
            if (m_Raw == null || m_Raw.width != width || m_Raw.height != height || !m_Raw.IsCreated())
            {
                ReleaseTargets();
                m_Raw = Make("GRRP Reflections Samples", width, height);
                previous = false;
            }
            if (useRR)
            {
                CameraRenderer.Release(ref m_Filtered);
                for (int i = 0; i < m_History.Length; i++)
                {
                    CameraRenderer.Release(ref m_History[i]);
                    CameraRenderer.Release(ref m_Guide[i]);
                }
                previous = false;
            }
            else if (m_History[0] == null || m_History[0].width != width || m_History[0].height != height ||
                !m_History[0].IsCreated() || m_Guide[0] == null || !m_Guide[0].IsCreated())
            {
                GraphicsFormat guideFormat = SystemInfo.IsFormatSupported(GraphicsFormat.R16G16_SFloat, GraphicsFormatUsage.LoadStore)
                    ? GraphicsFormat.R16G16_SFloat : GraphicsFormat.R32G32_SFloat;
                for (int i = 0; i < m_History.Length; i++)
                {
                    CameraRenderer.Release(ref m_History[i]);
                    CameraRenderer.Release(ref m_Guide[i]);
                    m_History[i] = Make("GRRP Reflections History", width, height);
                    m_Guide[i] = CameraRenderer.Create("GRRP Reflection Guide", width, height, guideFormat, true);
                }
                previous = false;
            }
            // Editor views skip frames; reprojection still holds, so only resolution changes and
            // camera cuts drop the history. The hit source view shows single frames.
            previous &= renderer.ValidHistory && scale == m_Scale && previousDebug == (int)debugView &&
                !hitSource && m_LastSuppressFireflies == suppressFireflies && m_LastRayTracedSourceMeshes == rayTracedSourceMeshes;
            int old = m_Index;
            m_Index ^= 1;
            var size = new Vector4(width, height, 1f / width, 1f / height);
            var parameters = new Vector4(settings.maxRoughness.value, settings.traceDistance.value, settings.screenTraceDistance.value, scale);
            var trace = new Vector4(settings.screenSteps.value, screen ? 1f : 0f, hardware || software ? 1f : 0f, renderer.FrameIndex & 0xffff);
            Vector2 jitter = m_LastJitter - renderer.JitterPixels;
            Vector2 voxelJitter = renderer.VoxelJitterPixels;
            Vector2 voxelDelta = m_LastVoxelJitter - voxelJitter;
            var history = new Vector4(jitter.x / renderer.Width, jitter.y / renderer.Height, settings.temporalWeight.value, previous ? 1f : 0f);
            int groupsX = (width + 7) / 8, groupsY = (height + 7) / 8;

            using (new ProfilingScope(cmd, s_Trace))
            {
                ComputeShader shader = hardware ? m_RayTracedShader : m_Shader;
                int kernel = hardware ? kRayTrace : kTrace;
                SetCommon(cmd, shader, kernel, renderer, size, parameters, trace, history);
                cmd.SetComputeBufferParam(shader, kernel, ShaderIDs.AmbientSH, world.Sky.AmbientSH);
                if (renderer.ShadowAtlas != null)
                    cmd.SetComputeTextureParam(shader, kernel, ShaderIDs.ShadowAtlas, renderer.ShadowAtlas, 0, RenderTextureSubElement.Depth);
                else
                    cmd.SetComputeTextureParam(shader, kernel, ShaderIDs.ShadowAtlas, Texture2D.whiteTexture);
                tracing.Bind(cmd, shader, kernel, features, settings.meshTraceDistance.value, settings.traceDistance.value,
                    software ? kOcclusionScreenDistance : 0f);
                world.Terrain.PrepareTracing(cmd);
                world.Terrain.BindTracing(cmd, shader, kernel, renderer.Camera.cullingMask, hardware || software, albedo: true);
                cmd.SetComputeTextureParam(shader, kernel, IDs.Output, m_Raw);
                cmd.DispatchCompute(shader, kernel, groupsX, groupsY, 1);
            }

            if (useRR)
            {
                if (m_FullResResult == null || m_FullResResult.width != renderer.Width || m_FullResResult.height != renderer.Height ||
                    !m_FullResResult.IsCreated() || m_FullResHitDist == null || !m_FullResHitDist.IsCreated())
                {
                    CameraRenderer.Release(ref m_FullResResult);
                    CameraRenderer.Release(ref m_FullResHitDist);
                    m_FullResResult = Make("GRRP Reflections FullRes RR", renderer.Width, renderer.Height);
                    m_FullResHitDist = CameraRenderer.Create("GRRP Reflections HitDist RR", renderer.Width, renderer.Height, GraphicsFormat.R16_SFloat, true);
                }
                using (new ProfilingScope(cmd, s_UpsampleRR))
                {
                    SetCommon(cmd, m_Shader, kUpsampleForRR, renderer, size, parameters, trace, history);
                    cmd.SetComputeTextureParam(m_Shader, kUpsampleForRR, IDs.Input, m_Raw);
                    cmd.SetComputeTextureParam(m_Shader, kUpsampleForRR, IDs.Output, m_FullResResult);
                    cmd.SetComputeTextureParam(m_Shader, kUpsampleForRR, IDs.HitDistOutput, m_FullResHitDist);
                    cmd.DispatchCompute(m_Shader, kUpsampleForRR, (renderer.Width + 7) / 8, (renderer.Height + 7) / 8, 1);
                }
                m_Result = m_FullResResult;
                m_LightingParams = new Vector4(1f, 1f, settings.intensity.value, settings.maxRoughness.value);
            }
            else
            {
                CameraRenderer.Release(ref m_FullResResult);
                CameraRenderer.Release(ref m_FullResHitDist);
                using (new ProfilingScope(cmd, s_Filter))
                {
                    SetCommon(cmd, m_Shader, kTemporal, renderer, size, parameters, trace, history);
                    cmd.SetComputeVectorParam(m_Shader, IDs.Reprojection,
                        new Vector4(voxelDelta.x / renderer.Width, voxelDelta.y / renderer.Height, m_LastFrame & 15u, 0f));
                    cmd.SetComputeFloatParam(m_Shader, IDs.TemporalClamp, settings.temporalClamp.value);
                    cmd.SetComputeIntParam(m_Shader, IDs.SuppressFireflies, suppressFireflies ? 1 : 0);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, ShaderIDs.Velocity, renderer.VelocityTarget);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.Input, m_Raw);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.Previous, m_History[old]);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.PreviousGuide, m_Guide[old]);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.Output, m_History[m_Index]);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.GuideOutput, m_Guide[m_Index]);
                    cmd.DispatchCompute(m_Shader, kTemporal, groupsX, groupsY, 1);
                    m_Result = m_History[m_Index];

                    int radius = settings.filterRadius.value;
                    int iterations = settings.filterIterations.value;
                    if (radius > 0 && iterations > 0 && !hitSource && debugView != ReflectionDebug.HistoryWeight)
                    {
                        if (m_Filtered == null || m_Filtered.width != width || m_Filtered.height != height)
                        {
                            CameraRenderer.Release(ref m_Filtered);
                            m_Filtered = Make("GRRP Reflections Filtered", width, height);
                        }
                        SetCommon(cmd, m_Shader, kFilter, renderer, size, parameters, trace, history);
                        cmd.SetComputeTextureParam(m_Shader, kFilter, IDs.Guide, m_Guide[m_Index]);
                        int coveredRadius = 0;
                        for (int iteration = 0; iteration < iterations && coveredRadius < radius; iteration++)
                        {
                            int step = Mathf.Min(1 << iteration, radius - coveredRadius);
                            RenderTexture output = m_Result == m_Filtered ? m_Raw : m_Filtered;
                            cmd.SetComputeVectorParam(m_Shader, IDs.Atrous, new Vector4(radius, step, coveredRadius, 0f));
                            cmd.SetComputeTextureParam(m_Shader, kFilter, IDs.Input, m_Result);
                            cmd.SetComputeTextureParam(m_Shader, kFilter, IDs.Output, output);
                            cmd.DispatchCompute(m_Shader, kFilter, groupsX, groupsY, 1);
                            m_Result = output;
                            coveredRadius += step;
                        }
                    }
                    else
                        CameraRenderer.Release(ref m_Filtered);
                }
                m_LightingParams = new Vector4(1f, scale, settings.intensity.value, settings.maxRoughness.value);
            }
            m_Debug = (int)debugView;
            m_LastFrame = renderer.FrameIndex;
            m_LastJitter = renderer.JitterPixels;
            m_LastVoxelJitter = voxelJitter;
            m_LastSuppressFireflies = suppressFireflies;
            m_LastRayTracedSourceMeshes = rayTracedSourceMeshes;
            m_Scale = scale;
            m_HasHistory = !useRR;
        }

        static void SetCommon(CommandBuffer cmd, ComputeShader shader, int kernel, CameraRenderer renderer,
            Vector4 size, Vector4 parameters, Vector4 trace, Vector4 history)
        {
            cmd.SetComputeVectorParam(shader, IDs.Size, size);
            cmd.SetComputeVectorParam(shader, IDs.Params, parameters);
            cmd.SetComputeVectorParam(shader, IDs.Trace, trace);
            cmd.SetComputeVectorParam(shader, IDs.History, history);
            cmd.SetComputeFloatParam(shader, IDs.ScreenThickness, Settings.screenThickness.value);
            cmd.SetComputeIntParam(shader, IDs.Debug, (int)Settings.debugView.value);
            cmd.SetComputeTextureParam(shader, kernel, ShaderIDs.Depth, renderer.DepthTarget, 0, RenderTextureSubElement.Depth);
            cmd.SetComputeTextureParam(shader, kernel, ShaderIDs.GBuffer0, renderer.GBuffer0);
            cmd.SetComputeTextureParam(shader, kernel, ShaderIDs.GBuffer1, renderer.GBuffer1);
            cmd.SetComputeTextureParam(shader, kernel, ShaderIDs.GBuffer2, renderer.GBuffer2);
        }

        public override void BindLighting(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            cmd.SetComputeVectorParam(shader, IDs.LightingParams, m_LightingParams);
            cmd.SetComputeIntParam(shader, IDs.LightingDebug, m_Debug);
            cmd.SetComputeTextureParam(shader, kernel, IDs.Result, m_Result != null ? (Texture)m_Result : Texture2D.blackTexture);
        }

        static RenderTexture Make(string name, int width, int height) =>
            CameraRenderer.Create(name, width, height, GraphicsFormat.R16G16B16A16_SFloat, true);

        void ReleaseTargets()
        {
            CameraRenderer.Release(ref m_Raw);
            CameraRenderer.Release(ref m_Filtered);
            CameraRenderer.Release(ref m_FullResResult);
            CameraRenderer.Release(ref m_FullResHitDist);
            for (int i = 0; i < m_History.Length; i++)
            {
                CameraRenderer.Release(ref m_History[i]);
                CameraRenderer.Release(ref m_Guide[i]);
            }
        }

        public override void ReleaseRuntimeResources()
        {
            ReleaseTargets();
            m_Result = null;
            m_LightingParams = Vector4.zero;
            m_Debug = 0;
            m_HasHistory = false;
        }

        public override void Dispose() => ReleaseTargets();
    }
}
