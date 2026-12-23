using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed class LocalRayTracedLightEffect : CameraEffect
    {
        static class IDs
        {
            public static readonly int Params = Shader.PropertyToID("_LocalRtParams");
            public static readonly int Size = Shader.PropertyToID("_LocalRtSize");
            public static readonly int Projection = Shader.PropertyToID("_LocalRtProjection");
            public static readonly int Sampling = Shader.PropertyToID("_LocalRtSampling");
            public static readonly int Guide = Shader.PropertyToID("_LocalRtGuide");
            public static readonly int GuideOut = Shader.PropertyToID("_LocalRtGuideOut");
            public static readonly int RawGuide = Shader.PropertyToID("_LocalRtRawGuide");
            public static readonly int RawVisibility = Shader.PropertyToID("_LocalRtRawVisibility");
            public static readonly int RawSpecVisibility = Shader.PropertyToID("_LocalRtRawSpecVisibility");
            public static readonly int RawPenumbra = Shader.PropertyToID("_LocalRtRawPenumbra");
            public static readonly int Visibility = Shader.PropertyToID("_LocalRtVisibility");
            public static readonly int SpecVisibility = Shader.PropertyToID("_LocalRtSpecVisibility");
            public static readonly int VisibilityIn = Shader.PropertyToID("_LocalRtVisibilityIn");
            public static readonly int SpecVisibilityIn = Shader.PropertyToID("_LocalRtSpecVisibilityIn");
            public static readonly int PenumbraIn = Shader.PropertyToID("_LocalRtPenumbraIn");
            public static readonly int VisibilityOut = Shader.PropertyToID("_LocalRtVisibilityOut");
            public static readonly int SpecVisibilityOut = Shader.PropertyToID("_LocalRtSpecVisibilityOut");
            public static readonly int PenumbraOut = Shader.PropertyToID("_LocalRtPenumbraOut");
            public static readonly int PrevVisibility = Shader.PropertyToID("_LocalRtPrevVisibility");
            public static readonly int PrevSpecVisibility = Shader.PropertyToID("_LocalRtPrevSpecVisibility");
            public static readonly int PrevPenumbra = Shader.PropertyToID("_LocalRtPrevPenumbra");
            public static readonly int PrevGuide = Shader.PropertyToID("_LocalRtPrevGuide");
            public static readonly int History = Shader.PropertyToID("_LocalRtHistory");
            public static readonly int CameraDelta = Shader.PropertyToID("_LocalRtCameraDelta");
            public static readonly int FilterStep = Shader.PropertyToID("_LocalRtFilterStep");
        }

        static readonly ProfilingSampler s_Trace = new ProfilingSampler("GRRP Local RT Shadow Samples");
        static readonly ProfilingSampler s_Denoise = new ProfilingSampler("GRRP Local RT Shadow Upscale");

        readonly RenderTexture[] m_VisibilityHistory = new RenderTexture[2];
        readonly RenderTexture[] m_SpecVisibilityHistory = new RenderTexture[2];
        readonly RenderTexture[] m_PenumbraHistory = new RenderTexture[2];
        readonly RenderTexture[] m_GuideHistory = new RenderTexture[2];
        readonly RenderTexture[] m_FilterVisibility = new RenderTexture[2];
        readonly RenderTexture[] m_FilterSpecVisibility = new RenderTexture[2];
        readonly RenderTexture[] m_FilterPenumbra = new RenderTexture[2];
        RenderTexture m_RawVisibility, m_RawSpecVisibility, m_RawPenumbra, m_RawGuide;
        RenderTexture m_ResultVisibility, m_ResultSpecVisibility;
        ComputeShader m_TraceShader, m_DenoiseShader;
        int kSample = -1, kTemporal = -1, kFilter = -1;
        int m_Index, m_LastStride;
        uint m_LastFrame;
        bool m_HasHistory, m_LastSourceMeshes;
        Vector3 m_LastPosition, m_LastForward;
        Vector2 m_LastJitter;
        Vector4 m_Params, m_Size, m_Projection, m_LastSampling;

        public bool IsActive => m_ResultVisibility != null;
        public override CameraEffectStage Stage => CameraEffectStage.BeforeLighting;
        public override ProfilingSampler Sampler => Profiling.LocalRayTracedLights;

        bool PrepareShaders()
        {
            if (m_TraceShader == null)
            {
                m_TraceShader = GRRPResources.LocalLightsRayTraced;
                RayTracingScene.TryFindKernel(m_TraceShader, "SampleLocalLights", out kSample);
            }
            if (m_DenoiseShader == null)
            {
                m_DenoiseShader = GRRPResources.LocalLightsDenoise;
                if (m_DenoiseShader != null)
                {
                    kTemporal = m_DenoiseShader.HasKernel("Temporal") ? m_DenoiseShader.FindKernel("Temporal") : -1;
                    kFilter = m_DenoiseShader.HasKernel("Filter") ? m_DenoiseShader.FindKernel("Filter") : -1;
                }
            }
            return kSample >= 0 && kTemporal >= 0 && kFilter >= 0 &&
                m_DenoiseShader != null && m_DenoiseShader.IsSupported(kTemporal) && m_DenoiseShader.IsSupported(kFilter);
        }

        public override void RequestSceneTracing(CameraRenderer renderer, SceneTracing tracing)
        {
            Camera camera = renderer.Camera;
            if (renderer.HasRayTracedLocalLights && RayTracingScene.Supported &&
                (camera.cameraType == CameraType.Game || camera.cameraType == CameraType.SceneView) &&
                PrepareShaders())
                tracing.Request(SceneTracingFeatures.RayTracing);
        }

        public override void Render(CommandBuffer cmd, GRRPWorld world, CameraRenderer renderer)
        {
            bool previous = m_HasHistory;
            m_HasHistory = false;
            m_ResultVisibility = null;
            m_ResultSpecVisibility = null;
            m_Params = Vector4.zero;

            Camera camera = renderer.Camera;
            bool cameraSupported = camera.cameraType == CameraType.Game || camera.cameraType == CameraType.SceneView;
            if (!renderer.HasRayTracedLocalLights || !cameraSupported || !renderer.SceneTracing.RayTracingReady || !PrepareShaders())
            {
                ReleaseRuntimeResources();
                return;
            }
            bool sourceMeshes = renderer.RayTracing.UsesSourceMeshes;

            LocalShadowSettings settings = renderer.Asset.LocalShadows;
            int fullWidth = renderer.Width;
            int fullHeight = renderer.Height;
            int stride = settings.RayTracedStride;
            int traceWidth = (fullWidth + stride - 1) / stride;
            int traceHeight = (fullHeight + stride - 1) / stride;

            if (m_RawVisibility == null || m_RawVisibility.width != traceWidth || m_RawVisibility.height != traceHeight)
            {
                ReleaseRaw();
                m_RawVisibility = Make("GRRP Local RT Raw Visibility", traceWidth, traceHeight);
                m_RawSpecVisibility = Make("GRRP Local RT Raw Spec Visibility", traceWidth, traceHeight);
                m_RawPenumbra = MakeScalar("GRRP Local RT Raw Penumbra", traceWidth, traceHeight);
                m_RawGuide = CameraRenderer.Create("GRRP Local RT Raw Guide", traceWidth, traceHeight, GraphicsFormat.R32G32B32A32_SFloat, true);
            }

            bool useRR = renderer.UseDlssRayReconstruction;
            int denoiseIterations = useRR ? 0 : Mathf.Clamp(settings.rayTracedDenoiseIterations, 0, LocalShadowSettings.MaxRayTracedDenoiseIterations);
            int specDenoiseIterations = useRR ? 0 : Mathf.Clamp(settings.rayTracedSpecDenoiseIterations, 0, LocalShadowSettings.MaxRayTracedDenoiseIterations);
            int totalDenoiseIterations = Mathf.Max(denoiseIterations, specDenoiseIterations);
            int historySlots = useRR ? 1 : 2;
            int filterSlots = Mathf.Min(totalDenoiseIterations, 2);

            if (m_VisibilityHistory[0] == null || m_VisibilityHistory[0].width != fullWidth || m_VisibilityHistory[0].height != fullHeight)
            {
                ReleaseFull();
                previous = false;
            }
            for (int i = 0; i < 2; i++)
            {
                if (i < historySlots)
                {
                    if (m_VisibilityHistory[i] == null)
                    {
                        m_VisibilityHistory[i] = Make("GRRP Local RT Visibility History", fullWidth, fullHeight);
                        m_SpecVisibilityHistory[i] = Make("GRRP Local RT Spec Visibility History", fullWidth, fullHeight);
                        m_PenumbraHistory[i] = MakeScalar("GRRP Local RT Penumbra History", fullWidth, fullHeight);
                        m_GuideHistory[i] = CameraRenderer.Create("GRRP Local RT Guide History", fullWidth, fullHeight, GraphicsFormat.R32G32B32A32_SFloat, true);
                        previous = false;
                    }
                }
                else
                {
                    CameraRenderer.Release(ref m_VisibilityHistory[i]);
                    CameraRenderer.Release(ref m_SpecVisibilityHistory[i]);
                    CameraRenderer.Release(ref m_PenumbraHistory[i]);
                    CameraRenderer.Release(ref m_GuideHistory[i]);
                }

                if (i < filterSlots)
                {
                    if (m_FilterVisibility[i] == null)
                    {
                        m_FilterVisibility[i] = Make("GRRP Local RT Visibility Filter", fullWidth, fullHeight);
                        m_FilterSpecVisibility[i] = Make("GRRP Local RT Spec Visibility Filter", fullWidth, fullHeight);
                        m_FilterPenumbra[i] = MakeScalar("GRRP Local RT Penumbra Filter", fullWidth, fullHeight);
                    }
                }
                else
                {
                    CameraRenderer.Release(ref m_FilterVisibility[i]);
                    CameraRenderer.Release(ref m_FilterSpecVisibility[i]);
                    CameraRenderer.Release(ref m_FilterPenumbra[i]);
                }
            }

            Vector3 position = camera.transform.position;
            Vector3 forward = camera.transform.forward;
            float denoiseRadius = denoiseIterations > 0 ? (float)(1 << (denoiseIterations - 1)) * 1.5f : 0f;
            float specDenoiseRadius = specDenoiseIterations > 0 ? (float)(1 << (specDenoiseIterations - 1)) * 1.5f : 0f;
            m_Params = new Vector4(stride, 1f, 0f, denoiseRadius);
            m_Size = new Vector4(traceWidth, traceHeight, 1f / traceWidth, 1f / traceHeight);
            m_Projection = new Vector4(2f / (Mathf.Max(0.01f, Mathf.Abs(camera.projectionMatrix.m11)) * fullHeight),
                camera.orthographic ? 1f : 0f, 0f, 0f);
            var sampling = new Vector4(Mathf.Clamp(settings.rayTracedLocalSamples, 1, LocalShadowSettings.MaxRayTracedSamples),
                Mathf.Clamp(settings.rayTracedGlobalSamples, 1, LocalShadowSettings.MaxRayTracedSamples), 0f, 0f);

            previous &= !useRR && renderer.ValidHistory && renderer.FrameIndex == m_LastFrame + 1 &&
                stride == m_LastStride && sampling == m_LastSampling && sourceMeshes == m_LastSourceMeshes &&
                Vector3.Dot(m_LastForward, forward) > 0.7f && (position - m_LastPosition).sqrMagnitude < 16f;

            int old = historySlots > 1 ? m_Index : 0;
            m_Index = historySlots > 1 ? (m_Index ^ 1) : 0;
            int traceGroupsX = (traceWidth + 7) / 8;
            int traceGroupsY = (traceHeight + 7) / 8;
            int fullGroupsX = (fullWidth + 7) / 8;
            int fullGroupsY = (fullHeight + 7) / 8;

            using (new ProfilingScope(cmd, s_Trace))
            {
                cmd.SetComputeVectorParam(m_TraceShader, IDs.Params, m_Params);
                cmd.SetComputeVectorParam(m_TraceShader, IDs.Size, m_Size);
                cmd.SetComputeVectorParam(m_TraceShader, IDs.Projection, m_Projection);
                cmd.SetComputeVectorParam(m_TraceShader, IDs.Sampling, sampling);
                renderer.SceneTracing.TryBindRayTracing(cmd, m_TraceShader, kSample);
                cmd.SetComputeBufferParam(m_TraceShader, kSample, ShaderIDs.PunctualLights, world.Lighting.LightBuffer);
                cmd.SetComputeTextureParam(m_TraceShader, kSample, ShaderIDs.Depth, renderer.DepthTarget, 0, RenderTextureSubElement.Depth);
                cmd.SetComputeTextureParam(m_TraceShader, kSample, ShaderIDs.GBuffer0, renderer.GBuffer0);
                cmd.SetComputeTextureParam(m_TraceShader, kSample, ShaderIDs.GBuffer1, renderer.GBuffer1);
                cmd.SetComputeTextureParam(m_TraceShader, kSample, ShaderIDs.GBuffer2, renderer.GBuffer2);
                cmd.SetComputeTextureParam(m_TraceShader, kSample, IDs.GuideOut, m_RawGuide);
                cmd.SetComputeTextureParam(m_TraceShader, kSample, IDs.VisibilityOut, m_RawVisibility);
                cmd.SetComputeTextureParam(m_TraceShader, kSample, IDs.SpecVisibilityOut, m_RawSpecVisibility);
                cmd.SetComputeTextureParam(m_TraceShader, kSample, IDs.PenumbraOut, m_RawPenumbra);
                cmd.DispatchCompute(m_TraceShader, kSample, traceGroupsX, traceGroupsY, 1);
            }

            using (new ProfilingScope(cmd, s_Denoise))
            {
                Vector2 offset = m_LastJitter - renderer.JitterPixels;
                cmd.SetComputeVectorParam(m_DenoiseShader, IDs.Params, m_Params);
                cmd.SetComputeVectorParam(m_DenoiseShader, IDs.Size, m_Size);
                cmd.SetComputeVectorParam(m_DenoiseShader, IDs.Projection, m_Projection);
                cmd.SetComputeVectorParam(m_DenoiseShader, IDs.History, new Vector4(
                    offset.x / fullWidth, offset.y / fullHeight,
                    previous ? Mathf.Clamp(settings.rayTracedTemporalWeight, 0f, 0.99f) : 0f,
                    Mathf.Clamp01(settings.rayTracedTemporalClamp)));
                cmd.SetComputeVectorParam(m_DenoiseShader, IDs.CameraDelta, position - m_LastPosition);
                cmd.SetComputeTextureParam(m_DenoiseShader, kTemporal, ShaderIDs.Depth, renderer.DepthTarget, 0, RenderTextureSubElement.Depth);
                cmd.SetComputeTextureParam(m_DenoiseShader, kTemporal, ShaderIDs.GBuffer1, renderer.GBuffer1);
                cmd.SetComputeTextureParam(m_DenoiseShader, kTemporal, ShaderIDs.GBuffer2, renderer.GBuffer2);
                cmd.SetComputeTextureParam(m_DenoiseShader, kTemporal, ShaderIDs.Velocity, renderer.VelocityTarget);
                cmd.SetComputeTextureParam(m_DenoiseShader, kTemporal, IDs.RawGuide, m_RawGuide);
                cmd.SetComputeTextureParam(m_DenoiseShader, kTemporal, IDs.RawVisibility, m_RawVisibility);
                cmd.SetComputeTextureParam(m_DenoiseShader, kTemporal, IDs.RawSpecVisibility, m_RawSpecVisibility);
                cmd.SetComputeTextureParam(m_DenoiseShader, kTemporal, IDs.RawPenumbra, m_RawPenumbra);
                cmd.SetComputeTextureParam(m_DenoiseShader, kTemporal, IDs.PrevGuide, historySlots > 1 ? (Texture)m_GuideHistory[old] : Texture2D.blackTexture);
                cmd.SetComputeTextureParam(m_DenoiseShader, kTemporal, IDs.PrevVisibility, historySlots > 1 ? (Texture)m_VisibilityHistory[old] : Texture2D.blackTexture);
                cmd.SetComputeTextureParam(m_DenoiseShader, kTemporal, IDs.PrevSpecVisibility, historySlots > 1 ? (Texture)m_SpecVisibilityHistory[old] : Texture2D.blackTexture);
                cmd.SetComputeTextureParam(m_DenoiseShader, kTemporal, IDs.PrevPenumbra, historySlots > 1 ? (Texture)m_PenumbraHistory[old] : Texture2D.blackTexture);
                cmd.SetComputeTextureParam(m_DenoiseShader, kTemporal, IDs.GuideOut, m_GuideHistory[m_Index]);
                cmd.SetComputeTextureParam(m_DenoiseShader, kTemporal, IDs.VisibilityOut, m_VisibilityHistory[m_Index]);
                cmd.SetComputeTextureParam(m_DenoiseShader, kTemporal, IDs.SpecVisibilityOut, m_SpecVisibilityHistory[m_Index]);
                cmd.SetComputeTextureParam(m_DenoiseShader, kTemporal, IDs.PenumbraOut, m_PenumbraHistory[m_Index]);
                cmd.DispatchCompute(m_DenoiseShader, kTemporal, fullGroupsX, fullGroupsY, 1);

                m_ResultVisibility = m_VisibilityHistory[m_Index];
                m_ResultSpecVisibility = m_SpecVisibilityHistory[m_Index];

                if (totalDenoiseIterations > 0)
                {
                    RenderTexture srcV = m_VisibilityHistory[m_Index];
                    RenderTexture srcS = m_SpecVisibilityHistory[m_Index];
                    RenderTexture srcP = m_PenumbraHistory[m_Index];
                    RenderTexture dstV = m_FilterVisibility[0];
                    RenderTexture dstS = m_FilterSpecVisibility[0];
                    RenderTexture dstP = m_FilterPenumbra[0];

                    for (int iter = 0; iter < totalDenoiseIterations; iter++)
                    {
                        int step = 1 << iter;
                        float stepDiffRadius = iter < denoiseIterations ? denoiseRadius : 0f;
                        float stepSpecRadius = iter < specDenoiseIterations ? specDenoiseRadius : 0f;
                        cmd.SetComputeVectorParam(m_DenoiseShader, IDs.FilterStep, new Vector4(step, stepDiffRadius, stepSpecRadius, 0f));
                        cmd.SetComputeTextureParam(m_DenoiseShader, kFilter, IDs.Guide, m_GuideHistory[m_Index]);
                        cmd.SetComputeTextureParam(m_DenoiseShader, kFilter, IDs.VisibilityIn, srcV);
                        cmd.SetComputeTextureParam(m_DenoiseShader, kFilter, IDs.SpecVisibilityIn, srcS);
                        cmd.SetComputeTextureParam(m_DenoiseShader, kFilter, IDs.PenumbraIn, srcP);
                        cmd.SetComputeTextureParam(m_DenoiseShader, kFilter, IDs.VisibilityOut, dstV);
                        cmd.SetComputeTextureParam(m_DenoiseShader, kFilter, IDs.SpecVisibilityOut, dstS);
                        cmd.SetComputeTextureParam(m_DenoiseShader, kFilter, IDs.PenumbraOut, dstP);
                        cmd.DispatchCompute(m_DenoiseShader, kFilter, fullGroupsX, fullGroupsY, 1);

                        m_ResultVisibility = dstV;
                        m_ResultSpecVisibility = dstS;

                        if (srcV == m_VisibilityHistory[m_Index])
                        {
                            srcV = m_FilterVisibility[0];
                            srcS = m_FilterSpecVisibility[0];
                            srcP = m_FilterPenumbra[0];
                            dstV = m_FilterVisibility[1];
                            dstS = m_FilterSpecVisibility[1];
                            dstP = m_FilterPenumbra[1];
                        }
                        else
                        {
                            (srcV, dstV) = (dstV, srcV);
                            (srcS, dstS) = (dstS, srcS);
                            (srcP, dstP) = (dstP, srcP);
                        }
                    }
                }
            }

            m_LastSampling = sampling;
            m_LastFrame = renderer.FrameIndex;
            m_LastPosition = position;
            m_LastForward = forward;
            m_LastJitter = renderer.JitterPixels;
            m_LastStride = stride;
            m_LastSourceMeshes = sourceMeshes;
            m_HasHistory = !useRR;
        }

        static RenderTexture Make(string name, int width, int height) =>
            CameraRenderer.Create(name, width, height, GraphicsFormat.R16G16B16A16_SFloat, true);

        static RenderTexture MakeScalar(string name, int width, int height) =>
            CameraRenderer.Create(name, width, height, GraphicsFormat.R16_SFloat, true);

        public override void BindLighting(CommandBuffer cmd, ComputeShader shader, int kernel)
        {
            cmd.SetComputeVectorParam(shader, IDs.Params, m_Params);
            cmd.SetComputeVectorParam(shader, IDs.Size, m_Size);
            cmd.SetComputeVectorParam(shader, IDs.Projection, m_Projection);
            cmd.SetComputeTextureParam(shader, kernel, IDs.Visibility, m_ResultVisibility != null ? (Texture)m_ResultVisibility : Texture2D.whiteTexture);
            cmd.SetComputeTextureParam(shader, kernel, IDs.SpecVisibility, m_ResultSpecVisibility != null ? (Texture)m_ResultSpecVisibility : Texture2D.whiteTexture);
        }

        void ReleaseRaw()
        {
            CameraRenderer.Release(ref m_RawVisibility);
            CameraRenderer.Release(ref m_RawSpecVisibility);
            CameraRenderer.Release(ref m_RawPenumbra);
            CameraRenderer.Release(ref m_RawGuide);
        }

        void ReleaseFull()
        {
            for (int i = 0; i < 2; i++)
            {
                CameraRenderer.Release(ref m_VisibilityHistory[i]);
                CameraRenderer.Release(ref m_SpecVisibilityHistory[i]);
                CameraRenderer.Release(ref m_PenumbraHistory[i]);
                CameraRenderer.Release(ref m_GuideHistory[i]);
                CameraRenderer.Release(ref m_FilterVisibility[i]);
                CameraRenderer.Release(ref m_FilterSpecVisibility[i]);
                CameraRenderer.Release(ref m_FilterPenumbra[i]);
            }
        }

        void Release()
        {
            ReleaseRaw();
            ReleaseFull();
        }

        public override void ReleaseRuntimeResources()
        {
            Release();
            m_ResultVisibility = null;
            m_ResultSpecVisibility = null;
            m_HasHistory = false;
        }

        public override void Dispose() => Release();
    }
}
