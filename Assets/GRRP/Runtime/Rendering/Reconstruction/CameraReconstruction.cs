using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    readonly struct ReconstructionFrame
    {
        public readonly AntialiasingMode Mode;
        public readonly Vector2Int InputSize, OutputSize, DisplaySize, ReferenceSize;
        public readonly ReconstructionQuality Quality;
        public readonly DLSSModel Model;
        public readonly bool UseDlssRayReconstruction;
        public readonly DLSSRRPreset DlssRRPreset;

        public ReconstructionFrame(AntialiasingMode mode, Vector2Int input, Vector2Int output, Vector2Int display, Vector2Int reference,
            ReconstructionQuality quality = ReconstructionQuality.Quality, DLSSModel model = DLSSModel.Recommended,
            bool useDlssRayReconstruction = false, DLSSRRPreset dlssRRPreset = DLSSRRPreset.Default)
        {
            Mode = mode;
            InputSize = input;
            OutputSize = output;
            DisplaySize = display;
            ReferenceSize = reference;
            Quality = quality;
            Model = model;
            UseDlssRayReconstruction = useDlssRayReconstruction;
            DlssRRPreset = dlssRRPreset;
        }

        public bool UsesVendor => UseDlssRayReconstruction || Mode == AntialiasingMode.DLSS || Mode == AntialiasingMode.FSR3;
        public bool ReconstructsOutput => UsesVendor || Mode == AntialiasingMode.TemporalSuperResolution;

        public uint JitterCount
        {
            get
            {
                if (!UseDlssRayReconstruction && Mode == AntialiasingMode.None)
                    return 0;
                if (!UseDlssRayReconstruction && Mode == AntialiasingMode.Temporal)
                    return 16;
                float ratio = (float)OutputSize.x / InputSize.x;
                float phases = 8f * ratio * ratio;
                int count = !UseDlssRayReconstruction && Mode == AntialiasingMode.FSR3 ? Mathf.FloorToInt(phases) : Mathf.CeilToInt(phases);
                return (uint)Mathf.Clamp(count, 8, UsesVendor ? 128 : 64);
            }
        }
    }

    sealed class CameraReconstruction : IDisposable
    {
        static readonly int s_PreparedVelocity = Shader.PropertyToID("_GRRPPreparedVelocity");
        static readonly ProfilingSampler s_Dlss = new ProfilingSampler("GRRP DLSS");
        static readonly ProfilingSampler s_Fsr = new ProfilingSampler("GRRP FSR 3.1");
#if UNITY_EDITOR
        const int kEditorUnsetFrame = -1000;
        const int kEditorGameViewDlssRRGraceFrames = 30;
        // Avoid running two 300-600 MB Streamline DLSS-RR contexts simultaneously when both
        // Game and Scene views are visible in the Unity Editor.
        static int s_LastGameDlssRRFrame = kEditorUnsetFrame;
#endif
        readonly DlssReconstruction m_Dlss = new DlssReconstruction();
        readonly DlssRayReconstruction m_DlssRR = new DlssRayReconstruction();
        readonly Fsr3Reconstruction m_Fsr = new Fsr3Reconstruction();
        RenderTexture m_Output, m_Velocity;
        ComputeShader m_MotionShader;
        int kPrepareMotion;
        ReconstructionFrame m_LastFrame;
        Vector3 m_LastPosition, m_LastForward;
        Matrix4x4 m_LastProjection;
        uint m_LastHistoryVersion;
        int m_LastRenderFrame = -1;
        bool m_HasHistory;

        internal static Vector2Int ScaleSize(Vector2Int size, float scale) =>
            new Vector2Int(Mathf.Max(8, Mathf.RoundToInt(size.x * scale)), Mathf.Max(8, Mathf.RoundToInt(size.y * scale)));

        internal static Vector2Int AlignEven(Vector2Int size) =>
            new Vector2Int(Mathf.Max(16, size.x & ~1), Mathf.Max(16, size.y & ~1));

        internal static Vector2Int ResolveOutputSize(Vector2Int baseSize, float outputScale)
        {
            float clamped = outputScale > 0f
                ? Mathf.Clamp(outputScale, GRRPCamera.MinUpscaleOutputScale, GRRPCamera.MaxUpscaleOutputScale)
                : GRRPCamera.MinUpscaleOutputScale;
            if (clamped <= 1.0001f)
                return baseSize;

            int gpuMax = SystemInfo.maxTextureSize > 0 ? SystemInfo.maxTextureSize : GRRPCamera.MaxUpscaleDimension;
            int maxDim = Mathf.Min(GRRPCamera.MaxUpscaleDimension, gpuMax);
            float maxScale = maxDim / (float)Mathf.Max(1, Mathf.Max(baseSize.x, baseSize.y));
            float effective = Mathf.Min(clamped, maxScale);
            if (effective <= 1.0001f)
                return baseSize;

            int w = Mathf.Min(maxDim, Mathf.Max(8, (Mathf.RoundToInt(baseSize.x * effective) + 1) & ~1));
            int h = Mathf.Min(maxDim, Mathf.Max(8, (Mathf.RoundToInt(baseSize.y * effective) + 1) & ~1));
            return new Vector2Int(w, h);
        }

        internal static float QualityRatio(ReconstructionQuality quality) => quality switch
        {
            ReconstructionQuality.Native => 1f,
            ReconstructionQuality.Balanced => 1f / 1.7f,
            ReconstructionQuality.Performance => 0.5f,
            ReconstructionQuality.UltraPerformance => 1f / 3f,
            _ => 1f / 1.5f
        };

        public ReconstructionFrame Prepare(Camera camera, GRRPCamera settings, float renderScale, bool allowTemporal)
        {
            AntialiasingMode mode = allowTemporal ? (settings != null ? settings.antialiasing : AntialiasingMode.Temporal) : AntialiasingMode.None;
            var cameraSize = new Vector2Int(Mathf.Max(8, camera.pixelWidth), Mathf.Max(8, camera.pixelHeight));
            float outputScale = !camera.stereoEnabled && settings != null ? settings.ClampedUpscaleOutputScale : 1f;
            var baseOutput = ScaleSize(cameraSize, renderScale);

            var dlss = settings != null && settings.dlss != null ? settings.dlss : GRRPCamera.DefaultDLSS;
            bool wantDlssRR = allowTemporal && mode == AntialiasingMode.DLSS && dlss.rayReconstruction && !camera.stereoEnabled;
#if UNITY_EDITOR
            if (wantDlssRR && camera.cameraType == CameraType.SceneView &&
                Time.frameCount - s_LastGameDlssRRFrame <= kEditorGameViewDlssRRGraceFrames)
                wantDlssRR = false;
#endif
            if (wantDlssRR && DlssRayReconstruction.IsAvailable)
            {
#if UNITY_EDITOR
                if (camera.cameraType == CameraType.Game)
                    s_LastGameDlssRRFrame = Time.frameCount;
#endif
                ReconstructionQuality quality = dlss.quality;
                Vector2Int alignedRef = AlignEven(cameraSize);
                Vector2Int output = AlignEven(ResolveOutputSize(alignedRef, outputScale));
                Vector2Int input = m_DlssRR.TryGetInputSize(alignedRef, quality, out var optimal)
                    ? AlignEven(optimal)
                    : AlignEven(ScaleSize(alignedRef, QualityRatio(quality)));
                input = new Vector2Int(Mathf.Min(input.x, output.x), Mathf.Min(input.y, output.y));
                return new ReconstructionFrame(AntialiasingMode.DLSS, input, output, cameraSize, alignedRef, quality, dlss.model,
                    useDlssRayReconstruction: true, dlssRRPreset: dlss.rayReconstructionPreset);
            }

            if (mode == AntialiasingMode.DLSS || mode == AntialiasingMode.FSR3)
            {
                var fsr = settings != null && settings.fsr3 != null ? settings.fsr3 : GRRPCamera.DefaultFSR3;
                ReconstructionQuality quality = mode == AntialiasingMode.DLSS ? dlss.quality : fsr.quality;
                var output = ResolveOutputSize(cameraSize, outputScale);
                var input = ScaleSize(cameraSize, QualityRatio(quality));

                if (!camera.stereoEnabled)
                {
                    if (mode == AntialiasingMode.DLSS && m_Dlss.TryGetInputSize(cameraSize, quality, out var optimal))
                        return new ReconstructionFrame(mode, optimal, output, cameraSize, cameraSize, quality, dlss.model);
                    if (mode == AntialiasingMode.FSR3 && Fsr3Reconstruction.IsSupported(camera, input))
                        return new ReconstructionFrame(mode, input, output, cameraSize, cameraSize, quality);
                }

                var fallback = input == output ? AntialiasingMode.Temporal : AntialiasingMode.TemporalSuperResolution;
                return new ReconstructionFrame(fallback, input, output, cameraSize, cameraSize);
            }
            if (mode == AntialiasingMode.TemporalSuperResolution)
            {
                var tsr = settings != null && settings.superResolution != null ? settings.superResolution : GRRPCamera.DefaultSuperResolution;
                var input = ScaleSize(baseOutput, tsr.ScreenPercentage / 100f);
                var output = ResolveOutputSize(baseOutput, outputScale);
                return new ReconstructionFrame(mode, input, output, cameraSize, baseOutput);
            }
            return new ReconstructionFrame(mode, baseOutput, baseOutput, cameraSize, baseOutput);
        }

        public void CaptureOpaque(CommandBuffer cmd, in ReconstructionFrame frame, RenderTexture color)
        {
            if (!frame.UseDlssRayReconstruction && frame.Mode == AntialiasingMode.FSR3)
                m_Fsr.CaptureOpaque(cmd, color);
        }

        public RenderTexture Resolve(CommandBuffer cmd, Camera camera, GRRPCamera settings, PostProcessor post, in ReconstructionFrame frame,
            RenderTexture color, RenderTexture depth, RenderTexture velocity, Vector2 jitterPixels, float deltaTime, bool validHistory,
            in RayReconstructionGuides guides, in Matrix4x4 view, in Matrix4x4 projection,
            in Matrix4x4 nonJitteredViewProj, in Matrix4x4 prevViewProj, uint frameIndex)
        {
            var position = camera.transform.position;
            var forward = camera.transform.forward;
            var camProjection = camera.projectionMatrix;
            uint historyVersion = settings != null ? settings.HistoryVersion : 0u;
            bool changed = !m_HasHistory || frame.Mode != m_LastFrame.Mode ||
                frame.UseDlssRayReconstruction != m_LastFrame.UseDlssRayReconstruction ||
                frame.DlssRRPreset != m_LastFrame.DlssRRPreset ||
                frame.InputSize != m_LastFrame.InputSize ||
                frame.OutputSize != m_LastFrame.OutputSize ||
                frame.Model != m_LastFrame.Model ||
                frame.Quality != m_LastFrame.Quality;
            bool reset = changed || !validHistory || (Application.isPlaying && Time.frameCount > m_LastRenderFrame + 1) ||
                historyVersion != m_LastHistoryVersion || (position - m_LastPosition).sqrMagnitude > 64f ||
                Vector3.Dot(forward, m_LastForward) < 0.7071f ||
                Mathf.Abs(camProjection.m11 - m_LastProjection.m11) > 0.1f * Mathf.Abs(m_LastProjection.m11) ||
                camProjection.m33 != m_LastProjection.m33;
            if (reset)
                post.InvalidateHistory();

            bool runDlssRR = frame.UseDlssRayReconstruction && guides.Valid;
            bool releasedVendorThisFrame = false;
            if (m_DlssRR.IsActive && !runDlssRR)
            {
                m_DlssRR.Release(cmd);
                releasedVendorThisFrame = true;
            }
            if (m_Dlss.IsActive && (frame.UseDlssRayReconstruction || frame.Mode != AntialiasingMode.DLSS))
            {
                m_Dlss.Release(cmd);
                releasedVendorThisFrame = true;
            }
            if (!m_LastFrame.UseDlssRayReconstruction && m_LastFrame.Mode == AntialiasingMode.FSR3 &&
                (frame.UseDlssRayReconstruction || frame.Mode != AntialiasingMode.FSR3))
            {
                m_Fsr.Release();
                releasedVendorThisFrame = true;
            }

            m_LastFrame = frame;
            m_LastPosition = position;
            m_LastForward = forward;
            m_LastProjection = camProjection;
            m_LastHistoryVersion = historyVersion;
            m_LastRenderFrame = Time.frameCount;
            // When tearing down a vendor backend (Streamline DLSS-RR <-> NVUnityPlugin DLSS-SR <-> FSR3),
            // wait 1 frame before initializing another vendor backend so D3D12/NGX command lists never
            // collide on the same frame; mark history invalid so the next frame cleanly initializes it.
            bool wantsNewVendor = runDlssRR || (!frame.UseDlssRayReconstruction && (frame.Mode == AntialiasingMode.DLSS || frame.Mode == AntialiasingMode.FSR3));
            m_HasHistory = !(releasedVendorThisFrame && wantsNewVendor);

            if (runDlssRR && !releasedVendorThisFrame)
            {
                post.ReleaseReconstructionHistory();
                EnsureTarget(ref m_Output, "GRRP Reconstructed Color", frame.OutputSize, GraphicsFormat.R16G16B16A16_SFloat);
                bool rendered;
                using (new ProfilingScope(cmd, Profiling.DlssRayReconstruction))
                {
                    RenderTexture motion = PrepareVelocity(cmd, depth, velocity, frame.InputSize);
                    rendered = m_DlssRR.Render(cmd, camera, frame, color, depth, motion, guides, m_Output,
                        view, projection, nonJitteredViewProj, prevViewProj, jitterPixels, frameIndex, reset);
                }
                if (rendered)
                    return m_Output;
                if (m_DlssRR.IsActive)
                    m_DlssRR.Release(cmd);
            }

            bool fsr = !releasedVendorThisFrame && !frame.UseDlssRayReconstruction && frame.Mode == AntialiasingMode.FSR3;
            bool dlssSr = !releasedVendorThisFrame && !frame.UseDlssRayReconstruction && frame.Mode == AntialiasingMode.DLSS && m_Dlss.TryPrepare(cmd, frame, ref reset);
            if (fsr || dlssSr)
            {
                post.ReleaseReconstructionHistory();
                EnsureTarget(ref m_Output, "GRRP Reconstructed Color", frame.OutputSize, GraphicsFormat.R16G16B16A16_SFloat);
                using (new ProfilingScope(cmd, fsr ? s_Fsr : s_Dlss))
                {
                    RenderTexture motion = PrepareVelocity(cmd, depth, velocity, frame.InputSize);
                    if (fsr)
                    {
                        float sharpness = (settings != null && settings.fsr3 != null ? settings.fsr3 : GRRPCamera.DefaultFSR3).sharpness;
                        m_Fsr.Render(cmd, camera, frame, color, depth, motion, m_Output, jitterPixels, deltaTime, sharpness, reset);
                    }
                    else
                        m_Dlss.Render(cmd, color, depth, motion, m_Output, jitterPixels, reset);
                }
                return m_Output;
            }

            CameraRenderer.Release(ref m_Output);
            CameraRenderer.Release(ref m_Velocity);
            if (frame.Mode == AntialiasingMode.TemporalSuperResolution || frame.InputSize != frame.OutputSize)
            {
                var tsr = settings != null && settings.superResolution != null ? settings.superResolution : GRRPCamera.DefaultSuperResolution;
                if (frame.UsesVendor)
                    tsr = GRRPCamera.DefaultSuperResolution;
                return post.Upscale(cmd, color, velocity, depth, frame.InputSize.x, frame.InputSize.y,
                    frame.OutputSize.x, frame.OutputSize.y, jitterPixels, tsr);
            }
            var temporal = settings != null && settings.temporal != null ? settings.temporal : GRRPCamera.DefaultTemporal;
            return post.Temporal(cmd, color, velocity, depth, frame.InputSize.x, frame.InputSize.y,
                frame.Mode != AntialiasingMode.None, temporal);
        }

        RenderTexture PrepareVelocity(CommandBuffer cmd, RenderTexture depth, RenderTexture velocity, Vector2Int size)
        {
            if (m_MotionShader == null)
            {
                m_MotionShader = GRRPResources.Temporal;
                kPrepareMotion = m_MotionShader.HasKernel("PrepareMotion") ? m_MotionShader.FindKernel("PrepareMotion") : -1;
            }
            if (kPrepareMotion < 0 || !m_MotionShader.IsSupported(kPrepareMotion))
                return velocity;

            EnsureTarget(ref m_Velocity, "GRRP Reconstruction Motion", size, GraphicsFormat.R16G16_SFloat);
            cmd.SetComputeTextureParam(m_MotionShader, kPrepareMotion, ShaderIDs.Depth, depth, 0, RenderTextureSubElement.Depth);
            cmd.SetComputeTextureParam(m_MotionShader, kPrepareMotion, ShaderIDs.Velocity, velocity);
            cmd.SetComputeTextureParam(m_MotionShader, kPrepareMotion, s_PreparedVelocity, m_Velocity);
            cmd.DispatchCompute(m_MotionShader, kPrepareMotion, (size.x + 7) / 8, (size.y + 7) / 8, 1);
            return m_Velocity;
        }

        static void EnsureTarget(ref RenderTexture target, string name, Vector2Int size, GraphicsFormat format)
        {
            if (target != null && target.width == size.x && target.height == size.y && target.IsCreated())
                return;
            CameraRenderer.Release(ref target);
            target = CameraRenderer.Create(name, size.x, size.y, format, true);
            target.filterMode = FilterMode.Bilinear;
        }

        public void Dispose()
        {
            if (m_DlssRR.IsActive || m_Dlss.IsActive)
            {
                CommandBuffer cmd = CommandBufferPool.Get();
                if (m_DlssRR.IsActive)
                    m_DlssRR.Release(cmd);
                if (m_Dlss.IsActive)
                    m_Dlss.Release(cmd);
                Graphics.ExecuteCommandBuffer(cmd);
                CommandBufferPool.Release(cmd);
            }
            m_Fsr.Release();
            CameraRenderer.Release(ref m_Output);
            CameraRenderer.Release(ref m_Velocity);
        }
    }
}
