using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed class AmbientOcclusionEffect : CameraEffect
    {
        static class IDs
        {
            public static readonly int Config = Shader.PropertyToID("_AOConfig");
            public static readonly int Size = Shader.PropertyToID("_AOSize");
            public static readonly int Projection = Shader.PropertyToID("_AOProjection");
            public static readonly int Trace = Shader.PropertyToID("_AOTrace");
            public static readonly int History = Shader.PropertyToID("_AOHistory");
            public static readonly int CameraDelta = Shader.PropertyToID("_AOCameraDelta");
            public static readonly int FilterRadius = Shader.PropertyToID("_AOFilterRadius");
            public static readonly int Input = Shader.PropertyToID("_AOInput");
            public static readonly int Output = Shader.PropertyToID("_AOOutput");
            public static readonly int GuideOutput = Shader.PropertyToID("_AOGuideOutput");
            public static readonly int Guide = Shader.PropertyToID("_AOGuide");
            public static readonly int Previous = Shader.PropertyToID("_AOPrevious");
            public static readonly int PreviousGuide = Shader.PropertyToID("_AOPreviousGuide");
            public static readonly int Result = Shader.PropertyToID("_AOResult");
        }

        static readonly ProfilingSampler s_Trace = new ProfilingSampler("GRRP GTAO Horizons");
        static readonly ProfilingSampler s_Temporal = new ProfilingSampler("GRRP GTAO Temporal");
        static readonly ProfilingSampler s_Filter = new ProfilingSampler("GRRP GTAO Filter");
        readonly RenderTexture[] m_History = new RenderTexture[2], m_Guide = new RenderTexture[2];

        ComputeShader m_Shader;
        RenderTexture m_Raw, m_Result;
        int kTrace, kTemporal, kFilter, m_Index, m_LastStride;
        uint m_LastFrame;
        bool m_HasHistory;
        float m_LastRadius;
        Vector2 m_LastJitter;
        Vector3 m_LastPosition, m_LastForward;
        Vector4 m_Config, m_Size, m_Projection;

        public override CameraEffectStage Stage => CameraEffectStage.BeforeLighting;
        public override ProfilingSampler Sampler => Profiling.AmbientOcclusion;

        static AmbientOcclusion Settings => VolumeManager.instance.stack.GetComponent<AmbientOcclusion>();

        static bool IsSupported(CameraRenderer renderer) => renderer.Asset.debugView == GRRPDebugView.None &&
            (renderer.Camera.cameraType == CameraType.Game || renderer.Camera.cameraType == CameraType.SceneView);

        public override bool IsDebugView(CameraRenderer renderer)
        {
            var settings = Settings;
            return IsSupported(renderer) && settings != null && settings.active && settings.enabled.value &&
                settings.debugView.value != AmbientOcclusionDebug.None;
        }

        public override void Render(CommandBuffer cmd, GRRPWorld world, CameraRenderer renderer)
        {
            var settings = Settings;
            bool previous = m_HasHistory;
            m_HasHistory = false;
            m_Result = null;
            m_Config = Vector4.zero;
            if (!IsSupported(renderer) || settings == null || !settings.active || !settings.enabled.value ||
                (settings.intensity.value <= 0f && settings.debugView.value == AmbientOcclusionDebug.None))
            {
                ReleaseRuntimeResources();
                return;
            }

            Camera camera = renderer.Camera;
            int stride = settings.halfResolution.value ? 2 : 1;
            int width = (renderer.Width + stride - 1) / stride, height = (renderer.Height + stride - 1) / stride;
            m_Size = new Vector4(width, height, 1f / width, 1f / height);
            m_Config = new Vector4(stride, settings.intensity.value, (int)settings.mode.value, (int)settings.debugView.value);
            Matrix4x4 projection = camera.projectionMatrix;
            m_Projection = new Vector4(2f / (Mathf.Max(0.01f, Mathf.Abs(projection.m11)) * renderer.Height),
                camera.orthographic ? 1f : 0f, 0f, 0f);

            if (m_Shader == null)
            {
                m_Shader = GRRPResources.AmbientOcclusion;
                kTrace = m_Shader.FindKernel("TraceHorizons");
                kTemporal = m_Shader.FindKernel("Temporal");
                kFilter = m_Shader.FindKernel("Filter");
            }
            bool useRR = renderer.UseDlssRayReconstruction && settings.debugView.value == AmbientOcclusionDebug.None;
            if (m_Raw == null || m_Raw.width != width || m_Raw.height != height || m_Guide[0] == null)
            {
                ReleaseTargets();
                m_Raw = Make("GRRP AO Samples", width, height);
                m_Guide[0] = CameraRenderer.Create("GRRP AO Geometry", width, height, GraphicsFormat.R32G32B32A32_SFloat, true);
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
                m_History[0] ??= Make("GRRP AO History", width, height);
                m_History[1] ??= Make("GRRP AO History", width, height);
                m_Guide[1] ??= CameraRenderer.Create("GRRP AO Geometry", width, height, GraphicsFormat.R32G32B32A32_SFloat, true);
                previous = false;
            }

            float radius = settings.radius.value;
            Vector3 position = camera.transform.position;
            Vector3 forward = camera.transform.forward;
            previous &= !useRR && renderer.ValidHistory && renderer.FrameIndex == m_LastFrame + 1 && stride == m_LastStride &&
                Mathf.Abs(m_LastRadius - radius) <= Mathf.Max(0.01f, 0.1f * m_LastRadius) &&
                Vector3.Dot(m_LastForward, forward) > 0.7f && (position - m_LastPosition).sqrMagnitude < 16f;
            int old = m_Index;
            m_Index = useRR ? 0 : (m_Index ^ 1);
            int groupsX = (width + 7) / 8, groupsY = (height + 7) / 8;

            cmd.SetComputeVectorParam(m_Shader, IDs.Config, m_Config);
            cmd.SetComputeVectorParam(m_Shader, IDs.Size, m_Size);
            cmd.SetComputeVectorParam(m_Shader, IDs.Projection, m_Projection);
            using (new ProfilingScope(cmd, s_Trace))
            {
                cmd.SetComputeVectorParam(m_Shader, IDs.Trace, new Vector4(radius, settings.slices.value, settings.steps.value, 0f));
                cmd.SetComputeTextureParam(m_Shader, kTrace, ShaderIDs.Depth, renderer.DepthTarget, 0, RenderTextureSubElement.Depth);
                cmd.SetComputeTextureParam(m_Shader, kTrace, ShaderIDs.GBuffer1, renderer.GBuffer1);
                cmd.SetComputeTextureParam(m_Shader, kTrace, ShaderIDs.GBuffer2, renderer.GBuffer2);
                cmd.SetComputeTextureParam(m_Shader, kTrace, IDs.GuideOutput, m_Guide[m_Index]);
                cmd.SetComputeTextureParam(m_Shader, kTrace, IDs.Output, m_Raw);
                cmd.DispatchCompute(m_Shader, kTrace, groupsX, groupsY, 1);
            }

            if (useRR)
            {
                m_Result = m_Raw;
            }
            else
            {
                using (new ProfilingScope(cmd, s_Temporal))
                {
                    Vector2 offset = m_LastJitter - renderer.JitterPixels;
                    cmd.SetComputeVectorParam(m_Shader, IDs.History, new Vector4(offset.x / renderer.Width, offset.y / renderer.Height,
                        previous ? settings.temporalWeight.value : 0f, settings.temporalClamp.value));
                    cmd.SetComputeVectorParam(m_Shader, IDs.CameraDelta, position - m_LastPosition);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, ShaderIDs.Velocity, renderer.VelocityTarget);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.Guide, m_Guide[m_Index]);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.PreviousGuide, m_Guide[old]);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.Previous, m_History[old]);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.Input, m_Raw);
                    cmd.SetComputeTextureParam(m_Shader, kTemporal, IDs.Output, m_History[m_Index]);
                    cmd.DispatchCompute(m_Shader, kTemporal, groupsX, groupsY, 1);
                }
                m_Result = m_History[m_Index];

                if (settings.filterRadius.value > 0 && settings.debugView.value != AmbientOcclusionDebug.HistoryWeight)
                {
                    using (new ProfilingScope(cmd, s_Filter))
                    {
                        cmd.SetComputeIntParam(m_Shader, IDs.FilterRadius, settings.filterRadius.value);
                        cmd.SetComputeTextureParam(m_Shader, kFilter, IDs.Guide, m_Guide[m_Index]);
                        cmd.SetComputeTextureParam(m_Shader, kFilter, IDs.Input, m_History[m_Index]);
                        cmd.SetComputeTextureParam(m_Shader, kFilter, IDs.Output, m_Raw);
                        cmd.DispatchCompute(m_Shader, kFilter, groupsX, groupsY, 1);
                    }
                    m_Result = m_Raw;
                }
            }

            m_LastStride = stride;
            m_LastRadius = radius;
            m_LastFrame = renderer.FrameIndex;
            m_LastPosition = position;
            m_LastForward = forward;
            m_LastJitter = renderer.JitterPixels;
            m_HasHistory = !useRR;
        }

        static RenderTexture Make(string name, int width, int height) =>
            CameraRenderer.Create(name, width, height, GraphicsFormat.R16G16B16A16_SFloat, true);

        public override void BindLighting(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            cmd.SetComputeVectorParam(shader, IDs.Config, m_Config);
            cmd.SetComputeVectorParam(shader, IDs.Size, m_Size);
            cmd.SetComputeVectorParam(shader, IDs.Projection, m_Projection);
            cmd.SetComputeTextureParam(shader, kernel, IDs.Guide, m_Result != null ? (Texture)m_Guide[m_Index] : Texture2D.blackTexture);
            cmd.SetComputeTextureParam(shader, kernel, IDs.Result, m_Result != null ? (Texture)m_Result : Texture2D.whiteTexture);
        }

        void ReleaseTargets()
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
            ReleaseTargets();
            m_Result = null;
            m_HasHistory = false;
        }

        public override void Dispose() => ReleaseTargets();
    }
}
