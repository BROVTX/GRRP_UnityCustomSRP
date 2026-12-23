using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed class SoftShadowEffect : CameraEffect
    {
        static class IDs
        {
            public static readonly int Params = Shader.PropertyToID("_SoftShadowParams");
            public static readonly int Size = Shader.PropertyToID("_SoftShadowSize");
            public static readonly int Projection = Shader.PropertyToID("_SoftShadowProjection");
            public static readonly int Guide = Shader.PropertyToID("_SoftShadowGuide");
            public static readonly int Result = Shader.PropertyToID("_SoftShadowResult");
            public static readonly int GuideOutput = Shader.PropertyToID("_SoftShadowGuideOutput");
            public static readonly int Input = Shader.PropertyToID("_SoftShadowInput");
            public static readonly int Output = Shader.PropertyToID("_SoftShadowOutput");
            public static readonly int Previous = Shader.PropertyToID("_SoftShadowPrevious");
            public static readonly int PreviousGuide = Shader.PropertyToID("_SoftShadowPreviousGuide");
            public static readonly int History = Shader.PropertyToID("_SoftShadowHistory");
            public static readonly int CameraDelta = Shader.PropertyToID("_SoftShadowCameraDelta");
            public static readonly int Sampling = Shader.PropertyToID("_SoftShadowSampling");
            public static readonly int Quality = Shader.PropertyToID("_SoftShadowQuality");
        }

        static readonly ProfilingSampler s_Trace = new ProfilingSampler("GRRP Soft Shadow Samples");
        static readonly ProfilingSampler s_RayTrace = new ProfilingSampler("GRRP Ray Traced Shadow Samples");
        static readonly ProfilingSampler s_Denoise = new ProfilingSampler("GRRP Soft Shadow Denoise");
        readonly RenderTexture[] m_History = new RenderTexture[2], m_Guide = new RenderTexture[2];
        RenderTexture m_Raw, m_Result;
        ComputeShader m_Shader;
        int kTrace, kTemporal, kFilter, m_Index, m_LastStride, m_LastRtVersion = -1;
        uint m_LastFrame;
        bool m_HasHistory;
        Vector3 m_LastPosition, m_LastForward, m_LastSun;
        Vector2 m_LastJitter;
        Vector4 m_Params, m_Size, m_Projection, m_LastParams, m_LastSampling, m_LastQuality;
        bool m_LastVirtual, m_LastRayTraced, m_LastRayTracedSourceMeshes, m_LastTessellatedCasters;
        float m_LastStrength, m_LastRays;

        public override CameraEffectStage Stage => CameraEffectStage.BeforeLighting;
        public override ProfilingSampler Sampler => Profiling.SoftShadows;

        // Ray traced shadows replace the shadow map samples. The shadow maps stay as the
        // fallback for transparency, fog and pixels outside the mask.
        internal static bool UsesRayTracing(ShadowSettings settings) =>
            settings.technique == ShadowTechnique.RayTraced && RayTracingScene.Supported;

        public override void RequestSceneTracing(CameraRenderer renderer, SceneTracing tracing)
        {
            Camera camera = renderer.Camera;
            ShadowSettings settings = renderer.Asset.shadows;
            if (settings.enabled && UsesRayTracing(settings) &&
                (camera.cameraType == CameraType.Game || camera.cameraType == CameraType.SceneView))
                tracing.Request(SceneTracingFeatures.RayTracing);
        }

        public override void Render(CommandBuffer cmd, GRRPWorld world, CameraRenderer renderer)
        {
            ShadowSettings settings = renderer.Asset.shadows;
            Light sun = world.Lighting.MainLight;
            bool virtualMaps = renderer.Shadows.VirtualActive;
            bool tessellatedCasters = renderer.Shadows.TessellatedCasters;
            ShadowFilter filter = !virtualMaps && settings.filter == ShadowFilter.SMRT ? ShadowFilter.PCSS : settings.filter;
            bool previous = m_HasHistory;
            m_HasHistory = false;
            m_Result = null;
            m_Params = Vector4.zero;
            bool cameraSupported = renderer.Camera.cameraType == CameraType.Game || renderer.Camera.cameraType == CameraType.SceneView;
            if (!settings.enabled || !cameraSupported || sun == null || sun.shadows == LightShadows.None || sun.shadowStrength <= 0f)
            {
                ReleaseRuntimeResources();
                return;
            }
            bool rayTraced = !tessellatedCasters && UsesRayTracing(settings) && renderer.SceneTracing.RayTracingReady;
            bool rayTracedSourceMeshes = rayTraced && renderer.RayTracing.UsesSourceMeshes;
            if (!rayTraced && (filter == ShadowFilter.PCF || (!virtualMaps && renderer.ShadowAtlas == null)))
            {
                ReleaseRuntimeResources();
                return;
            }
            if (m_Shader == null)
            {
                m_Shader = GRRPResources.SoftShadows;
                if (m_Shader == null)
                {
                    ReleaseRuntimeResources();
                    return;
                }
                kTrace = m_Shader.HasKernel("SampleShadows") ? m_Shader.FindKernel("SampleShadows") : -1;
                kTemporal = m_Shader.HasKernel("Temporal") ? m_Shader.FindKernel("Temporal") : -1;
                kFilter = m_Shader.HasKernel("Filter") ? m_Shader.FindKernel("Filter") : -1;
            }
            if (kTrace < 0 || kTemporal < 0 || kFilter < 0 || !m_Shader.IsSupported(kTrace) ||
                !m_Shader.IsSupported(kTemporal) || !m_Shader.IsSupported(kFilter))
            {
                ReleaseRuntimeResources();
                return;
            }

            bool useRR = renderer.UseDlssRayReconstruction;
            int stride = settings.filterHalfResolution ? 2 : 1;
            var rayTracing = new Vector4(Mathf.Clamp(settings.rayTracedSamples, 1, 64), Mathf.Max(1f, settings.rayTracedDistance), 0f, 0f);
            int width = (renderer.Width + stride - 1) / stride, height = (renderer.Height + stride - 1) / stride;
            bool sizeMismatch = m_Raw == null || m_Raw.width != width || m_Raw.height != height || m_Guide[0] == null;
            if (sizeMismatch)
            {
                Release();
                m_Raw = Make("GRRP Soft Shadow Samples", width, height);
                m_Guide[0] = CameraRenderer.Create("GRRP Soft Shadow Geometry", width, height, GraphicsFormat.R32G32B32A32_SFloat, true);
                previous = false;
            }
            if (useRR)
            {
                CameraRenderer.Release(ref m_History[0]);
                CameraRenderer.Release(ref m_History[1]);
                CameraRenderer.Release(ref m_Guide[1]);
                previous = false;
            }
            else if (m_History[0] == null || m_History[1] == null || m_Guide[1] == null)
            {
                m_History[0] ??= Make("GRRP Soft Shadow History", width, height);
                m_History[1] ??= Make("GRRP Soft Shadow History", width, height);
                m_Guide[1] ??= CameraRenderer.Create("GRRP Soft Shadow Geometry", width, height, GraphicsFormat.R32G32B32A32_SFloat, true);
                previous = false;
            }

            Camera camera = renderer.Camera;
            Vector3 position = camera.transform.position, forward = camera.transform.forward;
            Vector3 direction = world.Lighting.MainLightDirection;
            m_Params = new Vector4(stride, rayTraced ? 3 : (int)filter, Mathf.Tan(Mathf.Clamp(settings.sunAngularRadius, 0f, 2f) * Mathf.Deg2Rad),
                Mathf.Clamp(settings.maxDenoiseRadius, 0f, 16f));
            var sampling = new Vector4(Mathf.Clamp(settings.blockerSearchRadius, 1f, 24f), Mathf.Clamp(settings.maxPenumbra, 1f, 32f),
                Mathf.Clamp(settings.smrtRays, 1, 8), Mathf.Clamp(settings.smrtSteps, 1, 12));
            var quality = new Vector4(Mathf.Clamp(settings.blockerSamples, 1, 32), Mathf.Clamp(settings.penumbraSamples, 1, 32),
                Mathf.Clamp01(settings.smrtGapFill), Mathf.Max(0f, settings.penumbraOffset));
            m_Size = new Vector4(width, height, 1f / width, 1f / height);
            m_Projection = new Vector4(2f / (Mathf.Max(0.01f, Mathf.Abs(camera.projectionMatrix.m11)) * renderer.Height),
                camera.orthographic ? 1f : 0f, 0f, 0f);
            int rtVersion = rayTraced && renderer.RayTracing != null ? renderer.RayTracing.Version : -1;
            previous &= renderer.ValidHistory && renderer.FrameIndex == m_LastFrame + 1 && stride == m_LastStride &&
                m_Params.y == m_LastParams.y && m_Params.z == m_LastParams.z && sampling == m_LastSampling && quality == m_LastQuality &&
                virtualMaps == m_LastVirtual && tessellatedCasters == m_LastTessellatedCasters &&
                rayTraced == m_LastRayTraced && rayTracedSourceMeshes == m_LastRayTracedSourceMeshes && rtVersion == m_LastRtVersion &&
                rayTracing.x == m_LastRays &&
                sun.shadowStrength == m_LastStrength && Vector3.Dot(m_LastSun, direction) > 0.9999f &&
                Vector3.Dot(m_LastForward, forward) > 0.7f && (position - m_LastPosition).sqrMagnitude < 16f;
            int old = m_Index;
            m_Index = useRR ? 0 : (m_Index ^ 1);
            int groupsX = (width + 7) / 8, groupsY = (height + 7) / 8;

            cmd.SetComputeVectorParam(m_Shader, IDs.Params, m_Params);
            cmd.SetComputeVectorParam(m_Shader, IDs.Size, m_Size);
            cmd.SetComputeVectorParam(m_Shader, IDs.Projection, m_Projection);
            if (rayTraced)
            {
                using (new ProfilingScope(cmd, s_RayTrace))
                    renderer.SceneTracing.DispatchSoftShadows(cmd, renderer, world, in m_Params, in m_Size, in m_Projection, in rayTracing, m_Guide[m_Index], m_Raw);
            }
            else
            {
                using (new ProfilingScope(cmd, s_Trace))
                {
                    cmd.SetComputeVectorParam(m_Shader, IDs.Sampling, sampling);
                    cmd.SetComputeVectorParam(m_Shader, IDs.Quality, quality);
                    renderer.Shadows.BindVirtualSampling(cmd, m_Shader, kTrace);
                    if (renderer.ShadowAtlas != null)
                        cmd.SetComputeTextureParam(m_Shader, kTrace, ShaderIDs.ShadowAtlas, renderer.ShadowAtlas, 0, RenderTextureSubElement.Depth);
                    else
                        cmd.SetComputeTextureParam(m_Shader, kTrace, ShaderIDs.ShadowAtlas, Texture2D.whiteTexture);
                    cmd.SetComputeTextureParam(m_Shader, kTrace, ShaderIDs.Depth, renderer.DepthTarget, 0, RenderTextureSubElement.Depth);
                    cmd.SetComputeTextureParam(m_Shader, kTrace, ShaderIDs.GBuffer1, renderer.GBuffer1);
                    cmd.SetComputeTextureParam(m_Shader, kTrace, ShaderIDs.GBuffer2, renderer.GBuffer2);
                    cmd.SetComputeTextureParam(m_Shader, kTrace, IDs.GuideOutput, m_Guide[m_Index]);
                    cmd.SetComputeTextureParam(m_Shader, kTrace, IDs.Output, m_Raw);
                    cmd.DispatchCompute(m_Shader, kTrace, groupsX, groupsY, 1);
                }
            }
            if (useRR)
            {
                m_Result = m_Raw;
            }
            else
            {
                using (new ProfilingScope(cmd, s_Denoise))
                {
                    Vector2 offset = m_LastJitter - renderer.JitterPixels;
                    cmd.SetComputeVectorParam(m_Shader, IDs.History, new Vector4(offset.x / renderer.Width, offset.y / renderer.Height,
                        previous ? Mathf.Clamp(settings.filterTemporalWeight, 0f, 0.99f) : 0f, settings.filterTemporalClamp));
                    cmd.SetComputeVectorParam(m_Shader, IDs.CameraDelta, position - m_LastPosition);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, ShaderIDs.Velocity, renderer.VelocityTarget);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.Input, m_Raw);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.Guide, m_Guide[m_Index]);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.Previous, m_History[old]);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.PreviousGuide, m_Guide[old]);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.Output, m_History[m_Index]);
                    cmd.DispatchCompute(m_Shader, kTemporal, groupsX, groupsY, 1);
                    m_Result = m_History[m_Index];

                    if (m_Params.w > 0f && m_Params.z > 0f)
                    {
                        cmd.SetComputeTextureParam(m_Shader, kFilter, IDs.Input, m_History[m_Index]);
                        cmd.SetComputeTextureParam(m_Shader, kFilter, IDs.Guide, m_Guide[m_Index]);
                        cmd.SetComputeTextureParam(m_Shader, kFilter, IDs.Output, m_Raw);
                        cmd.DispatchCompute(m_Shader, kFilter, groupsX, groupsY, 1);
                        m_Result = m_Raw;
                    }
                }
            }
            m_LastParams = m_Params;
            m_LastSampling = sampling;
            m_LastRays = rayTracing.x;
            m_LastQuality = quality;
            m_LastVirtual = virtualMaps;
            m_LastTessellatedCasters = tessellatedCasters;
            m_LastRayTraced = rayTraced;
            m_LastRayTracedSourceMeshes = rayTracedSourceMeshes;
            m_LastRtVersion = rtVersion;
            m_LastStrength = sun.shadowStrength;
            m_LastFrame = renderer.FrameIndex;
            m_LastPosition = position;
            m_LastForward = forward;
            m_LastSun = direction;
            m_LastJitter = renderer.JitterPixels;
            m_LastStride = stride;
            m_HasHistory = !useRR;
        }

        static RenderTexture Make(string name, int width, int height) =>
            CameraRenderer.Create(name, width, height, GraphicsFormat.R16G16B16A16_SFloat, true);

        public override void BindLighting(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            cmd.SetComputeVectorParam(shader, IDs.Params, m_Params);
            cmd.SetComputeVectorParam(shader, IDs.Size, m_Size);
            cmd.SetComputeVectorParam(shader, IDs.Projection, m_Projection);
            cmd.SetComputeTextureParam(shader, kernel, IDs.Guide, m_Result != null ? (Texture)m_Guide[m_Index] : Texture2D.blackTexture);
            cmd.SetComputeTextureParam(shader, kernel, IDs.Result, m_Result != null ? (Texture)m_Result : Texture2D.whiteTexture);
        }

        void Release()
        {
            CameraRenderer.Release(ref m_Raw);
            for (int i = 0; i < 2; i++)
            {
                CameraRenderer.Release(ref m_History[i]);
                CameraRenderer.Release(ref m_Guide[i]);
            }
        }

        public override void ReleaseRuntimeResources()
        {
            Release();
            m_Result = null;
            m_HasHistory = false;
        }

        public override void Dispose() => Release();
    }
}
