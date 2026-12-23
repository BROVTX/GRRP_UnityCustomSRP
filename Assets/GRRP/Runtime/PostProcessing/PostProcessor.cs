using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed class PostProcessor : IDisposable
    {
        const int kMaxBloomLevels = 8;

        readonly ComputeShader m_Temporal;
        readonly ComputeShader m_Upscale;
        readonly int kUpscale, kSharpen, kSupersampleDownsample;
        RenderTexture m_Upscaled;
        RenderTexture m_Sharpened;
        RenderTexture m_Downsampled;
        readonly ComputeShader m_Bloom;
        readonly ComputeShader m_Exposure;
        readonly ComputeShader m_Composite;
        readonly Material m_Final;
        readonly int kComposite;
        RenderTexture m_Output;
        readonly int kTemporal, kPrefilter, kDownsample, kUpsample, kHistogram, kAverage;
        readonly RenderTexture[] m_Down = new RenderTexture[kMaxBloomLevels];
        readonly RenderTexture[] m_Up = new RenderTexture[kMaxBloomLevels];
        readonly GraphicsBuffer m_Histogram;
        readonly GraphicsBuffer m_ExposureBuffer;
        RenderTexture[] m_History = new RenderTexture[2];
        int m_HistoryIndex;
        bool m_HistoryValid;
        bool m_ExposureReset = true;
        int m_BloomWidth;
        int m_BloomHeight;
        int m_BloomLevels;
        RenderTexture m_BloomTarget;
        RenderTexture m_InstanceFallback;

        public PostProcessor()
        {
            m_Temporal = GRRPResources.Temporal;
            m_Upscale = GRRPResources.TemporalUpscale;
            kUpscale = m_Upscale.FindKernel("Upscale");
            kSharpen = m_Upscale.FindKernel("Sharpen");
            kSupersampleDownsample = m_Upscale.FindKernel("Downsample");
            m_Bloom = GRRPResources.Bloom;
            m_Exposure = GRRPResources.Exposure;
            m_Final = CoreUtils.CreateEngineMaterial(GRRPResources.Final);
            m_Composite = GRRPResources.Composite;
            kComposite = m_Composite.FindKernel("Composite");
            kTemporal = m_Temporal.FindKernel("Resolve");
            kPrefilter = m_Bloom.FindKernel("Prefilter");
            kDownsample = m_Bloom.FindKernel("Downsample");
            kUpsample = m_Bloom.FindKernel("Upsample");
            kHistogram = m_Exposure.FindKernel("BuildHistogram");
            kAverage = m_Exposure.FindKernel("Average");
            m_Histogram = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 64, 4) { name = "GRRP Exposure Histogram" };
            m_ExposureBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 2, 4) { name = "GRRP Exposure" };
            m_Histogram.SetData(new uint[64]);
            m_InstanceFallback = new RenderTexture(new RenderTextureDescriptor(1, 1, GraphicsFormat.R32_UInt, GraphicsFormat.None, 1)) { name = "GRRP Instance Fallback", hideFlags = HideFlags.HideAndDontSave };
            m_InstanceFallback.Create();
            m_ExposureBuffer.SetData(new float[] { 1f, 0f });
        }

        public GraphicsBuffer ExposureBuffer => m_ExposureBuffer;
        internal RenderTexture OutputTarget => m_Output;
        internal RenderTexture HistoryTarget => m_History[m_HistoryIndex];

        public void InvalidateHistory() => m_HistoryValid = false;

        public void ReleaseReconstructionHistory()
        {
            Release(ref m_History[0]);
            Release(ref m_History[1]);
            Release(ref m_Upscaled);
            Release(ref m_Sharpened);
            Release(ref m_Downsampled);
            m_HistoryValid = false;
        }

        static RenderTexture CreateTarget(string name, int width, int height, GraphicsFormat format)
        {
            var desc = new RenderTextureDescriptor(width, height, format, GraphicsFormat.None, 1) { enableRandomWrite = true, msaaSamples = 1 };
            var rt = new RenderTexture(desc) { name = name, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
            rt.Create();
            return rt;
        }

        static void Release(ref RenderTexture rt)
        {
            if (rt == null)
                return;
            rt.Release();
            UnityEngine.Object.DestroyImmediate(rt);
            rt = null;
        }

        void EnsureHistory(int width, int height)
        {
            if (m_History[0] != null && m_History[0].width == width && m_History[0].height == height)
                return;
            Release(ref m_History[0]);
            Release(ref m_History[1]);
            m_History[0] = CreateTarget("GRRP TAA History A", width, height, GraphicsFormat.R16G16B16A16_SFloat);
            m_History[1] = CreateTarget("GRRP TAA History B", width, height, GraphicsFormat.R16G16B16A16_SFloat);
            m_HistoryValid = false;
        }

        void ReleaseBloom()
        {
            for (int i = 0; i < kMaxBloomLevels; i++)
            {
                Release(ref m_Down[i]);
                Release(ref m_Up[i]);
            }
            m_BloomWidth = 0;
            m_BloomHeight = 0;
            m_BloomLevels = 0;
            m_BloomTarget = null;
        }

        void EnsureBloom(int width, int height)
        {
            int w = Math.Max(1, width / 2);
            int h = Math.Max(1, height / 2);
            if (m_BloomWidth == w && m_BloomHeight == h && m_Down[0] != null)
                return;
            ReleaseBloom();
            m_BloomWidth = w;
            m_BloomHeight = h;
            m_BloomLevels = 0;
            for (int i = 0; i < kMaxBloomLevels && w >= 4 && h >= 4; i++)
            {
                m_Down[i] = CreateTarget("GRRP Bloom Down " + i, w, h, GraphicsFormat.B10G11R11_UFloatPack32);
                m_Up[i] = CreateTarget("GRRP Bloom Up " + i, w, h, GraphicsFormat.B10G11R11_UFloatPack32);
                m_BloomLevels++;
                w /= 2;
                h /= 2;
            }
        }

        public RenderTexture Temporal(CommandBuffer cmd, RenderTexture color, RenderTexture velocity, RenderTexture depth, int width, int height, bool enabled, TemporalAntialiasingSettings settings)
        {
            if (!enabled)
            {
                ReleaseReconstructionHistory();
                return color;
            }
            EnsureHistory(width, height);
            RenderTexture history = m_History[m_HistoryIndex];
            RenderTexture output = m_History[1 - m_HistoryIndex];
            cmd.SetComputeTextureParam(m_Temporal, kTemporal, ShaderIDs.Source, color);
            cmd.SetComputeTextureParam(m_Temporal, kTemporal, ShaderIDs.History, history);
            cmd.SetComputeTextureParam(m_Temporal, kTemporal, ShaderIDs.Output, output);
            cmd.SetComputeTextureParam(m_Temporal, kTemporal, ShaderIDs.Velocity, velocity);
            cmd.SetComputeTextureParam(m_Temporal, kTemporal, ShaderIDs.Depth, depth, 0, RenderTextureSubElement.Depth);
            cmd.SetComputeVectorParam(m_Temporal, ShaderIDs.TemporalParams, new Vector4(m_HistoryValid ? 1f : 0f, settings.staticBlend, Mathf.Max(settings.staticBlend, settings.motionBlend), settings.historyClamp));
            cmd.DispatchCompute(m_Temporal, kTemporal, (width + 7) / 8, (height + 7) / 8, 1);
            m_HistoryIndex = 1 - m_HistoryIndex;
            m_HistoryValid = true;
            return output;
        }

        public RenderTexture Upscale(CommandBuffer cmd, RenderTexture color, RenderTexture velocity, RenderTexture depth, int inputWidth, int inputHeight, int outputWidth, int outputHeight,
            Vector2 jitterPixels, TemporalSuperResolutionSettings settings)
        {
            EnsureHistory(outputWidth, outputHeight);
            RenderTexture history = m_History[m_HistoryIndex];
            RenderTexture next = m_History[1 - m_HistoryIndex];
            if (m_Upscaled == null || m_Upscaled.width != outputWidth || m_Upscaled.height != outputHeight)
            {
                Release(ref m_Upscaled);
                Release(ref m_Sharpened);
                m_Upscaled = CreateTarget("GRRP Upscaled", outputWidth, outputHeight, GraphicsFormat.R16G16B16A16_SFloat);
            }

            float ratio = (float)outputWidth / inputWidth;
            float staticSamples = Mathf.Clamp(settings.maxSamples * ratio * ratio, 4f, 256f);
            var cs = m_Upscale;
            cmd.SetComputeTextureParam(cs, kUpscale, ShaderIDs.Source, color);
            cmd.SetComputeTextureParam(cs, kUpscale, ShaderIDs.History, history);
            cmd.SetComputeTextureParam(cs, kUpscale, ShaderIDs.HistoryOut, next);
            cmd.SetComputeTextureParam(cs, kUpscale, ShaderIDs.Output, m_Upscaled);
            cmd.SetComputeTextureParam(cs, kUpscale, ShaderIDs.Velocity, velocity);
            cmd.SetComputeTextureParam(cs, kUpscale, ShaderIDs.Depth, depth, 0, RenderTextureSubElement.Depth);
            cmd.SetComputeVectorParam(cs, ShaderIDs.InputSize, new Vector4(inputWidth, inputHeight, 1f / inputWidth, 1f / inputHeight));
            cmd.SetComputeVectorParam(cs, ShaderIDs.UpscaleOutputSize, new Vector4(outputWidth, outputHeight, 1f / outputWidth, 1f / outputHeight));
            cmd.SetComputeVectorParam(cs, ShaderIDs.UpscaleJitter, new Vector4(jitterPixels.x, jitterPixels.y, 0f, 0f));
            cmd.SetComputeVectorParam(cs, ShaderIDs.UpscaleParams, new Vector4(m_HistoryValid ? 1f : 0f, staticSamples, Mathf.Max(2f, staticSamples * 0.25f), settings.historyClamp));
            cmd.SetComputeVectorParam(cs, ShaderIDs.UpscaleParams2, new Vector4(settings.sharpness, 0f, 0f, 0f));
            cmd.DispatchCompute(cs, kUpscale, (outputWidth + 7) / 8, (outputHeight + 7) / 8, 1);
            m_HistoryIndex = 1 - m_HistoryIndex;
            m_HistoryValid = true;
            if (settings.sharpness <= 0f)
            {
                Release(ref m_Sharpened);
                return m_Upscaled;
            }
            if (m_Sharpened == null || m_Sharpened.width != outputWidth || m_Sharpened.height != outputHeight)
            {
                Release(ref m_Sharpened);
                m_Sharpened = CreateTarget("GRRP Sharpened", outputWidth, outputHeight, GraphicsFormat.R16G16B16A16_SFloat);
            }

            cmd.SetComputeTextureParam(cs, kSharpen, ShaderIDs.Source, m_Upscaled);
            cmd.SetComputeTextureParam(cs, kSharpen, ShaderIDs.Output, m_Sharpened);
            cmd.DispatchCompute(cs, kSharpen, (outputWidth + 7) / 8, (outputHeight + 7) / 8, 1);
            return m_Sharpened;
        }

        void UpdateExposure(CommandBuffer cmd, RenderTexture source, int width, int height, Exposure exposure, float deltaTime)
        {
            var cs = m_Exposure;
            cmd.SetComputeTextureParam(cs, kHistogram, ShaderIDs.Source, source);
            cmd.SetComputeBufferParam(cs, kHistogram, ShaderIDs.Histogram, m_Histogram);
            cmd.SetComputeBufferParam(cs, kAverage, ShaderIDs.Histogram, m_Histogram);
            cmd.SetComputeBufferParam(cs, kAverage, ShaderIDs.Exposure, m_ExposureBuffer);
            cmd.SetComputeVectorParam(cs, ShaderIDs.SourceSize, new Vector4(width, height, 1f / width, 1f / height));
            float minEv = Mathf.Min(exposure.minimumEV.value, exposure.maximumEV.value - 0.5f);
            float maxEv = exposure.maximumEV.value;
            cmd.SetComputeVectorParam(cs, ShaderIDs.ExposureParams, new Vector4(minEv - 3f, maxEv - 3f, exposure.speedUp.value, exposure.speedDown.value));
            cmd.SetComputeVectorParam(cs, ShaderIDs.ExposureParams2, new Vector4(Mathf.Clamp(deltaTime, 0f, 0.25f), exposure.compensation.value, exposure.fixedExposure.value, m_ExposureReset ? 1f : 0f));
            cmd.SetComputeIntParam(cs, ShaderIDs.ExposureMode, exposure.mode.value == ExposureMode.Automatic ? 0 : 1);
            if (exposure.mode.value == ExposureMode.Automatic)
                cmd.DispatchCompute(cs, kHistogram, (width / 4 + 15) / 16, (height / 4 + 15) / 16, 1);
            cmd.DispatchCompute(cs, kAverage, 1, 1, 1);
            m_ExposureReset = false;
        }

        void RenderBloom(CommandBuffer cmd, RenderTexture source, int width, int height, Bloom bloom)
        {
            EnsureBloom(width, height);
            var cs = m_Bloom;
            int w = m_BloomWidth;
            int h = m_BloomHeight;
            cmd.SetComputeTextureParam(cs, kPrefilter, ShaderIDs.Source, source);
            cmd.SetComputeTextureParam(cs, kPrefilter, ShaderIDs.Output, m_Down[0]);
            cmd.SetComputeBufferParam(cs, kPrefilter, ShaderIDs.Exposure, m_ExposureBuffer);
            cmd.SetComputeFloatParam(cs, ShaderIDs.BloomThreshold, bloom.threshold.value);
            cmd.SetComputeVectorParam(cs, ShaderIDs.SourceSize, new Vector4(w, h, 1f / w, 1f / h));
            cmd.DispatchCompute(cs, kPrefilter, (w + 7) / 8, (h + 7) / 8, 1);

            for (int i = 1; i < m_BloomLevels; i++)
            {
                int lw = m_Down[i].width;
                int lh = m_Down[i].height;
                cmd.SetComputeTextureParam(cs, kDownsample, ShaderIDs.Source, m_Down[i - 1]);
                cmd.SetComputeTextureParam(cs, kDownsample, ShaderIDs.Output, m_Down[i]);
                cmd.SetComputeVectorParam(cs, ShaderIDs.SourceSize, new Vector4(lw, lh, 1f / lw, 1f / lh));
                cmd.DispatchCompute(cs, kDownsample, (lw + 7) / 8, (lh + 7) / 8, 1);
            }

            cmd.SetComputeVectorParam(cs, ShaderIDs.BloomParams, new Vector4(bloom.scatter.value, 0f, 0f, 0f));
            RenderTexture lower = m_Down[m_BloomLevels - 1];
            for (int i = m_BloomLevels - 2; i >= 0; i--)
            {
                int lw = m_Up[i].width;
                int lh = m_Up[i].height;
                cmd.SetComputeTextureParam(cs, kUpsample, ShaderIDs.Lower, lower);
                cmd.SetComputeTextureParam(cs, kUpsample, ShaderIDs.Higher, m_Down[i]);
                cmd.SetComputeTextureParam(cs, kUpsample, ShaderIDs.Output, m_Up[i]);
                cmd.SetComputeVectorParam(cs, ShaderIDs.SourceSize, new Vector4(lw, lh, 1f / lw, 1f / lh));
                cmd.DispatchCompute(cs, kUpsample, (lw + 7) / 8, (lh + 7) / 8, 1);
                lower = m_Up[i];
            }
            m_BloomTarget = m_BloomLevels > 1 ? m_Up[0] : m_Down[0];
        }

        RenderTexture Downsample(CommandBuffer cmd, RenderTexture source, int sourceWidth, int sourceHeight, int targetWidth, int targetHeight)
        {
            if (m_Downsampled == null || m_Downsampled.width != targetWidth || m_Downsampled.height != targetHeight)
            {
                Release(ref m_Downsampled);
                m_Downsampled = CreateTarget("GRRP Downsampled", targetWidth, targetHeight, GraphicsFormat.R16G16B16A16_SFloat);
            }
            var cs = m_Upscale;
            cmd.SetComputeTextureParam(cs, kSupersampleDownsample, ShaderIDs.Source, source);
            cmd.SetComputeTextureParam(cs, kSupersampleDownsample, ShaderIDs.Output, m_Downsampled);
            cmd.SetComputeVectorParam(cs, ShaderIDs.InputSize, new Vector4(sourceWidth, sourceHeight, 1f / sourceWidth, 1f / sourceHeight));
            cmd.SetComputeVectorParam(cs, ShaderIDs.UpscaleOutputSize, new Vector4(targetWidth, targetHeight, 1f / targetWidth, 1f / targetHeight));
            cmd.DispatchCompute(cs, kSupersampleDownsample, (targetWidth + 7) / 8, (targetHeight + 7) / 8, 1);
            return m_Downsampled;
        }

        public void Render(CommandBuffer cmd, RenderTexture color, RenderTexture depth, Vector4 frameParams, int width, int height, Vector2Int outputSize, RenderTargetIdentifier target, Rect viewport, bool flipY, bool encodeSRGB,
            bool writeDepth, RenderTexture instanceMap, Vector2Int sceneSize, GraphicsBuffer selection, int selectionCount, float deltaTime, bool resetExposure, bool debug)
        {
            var stack = VolumeManager.instance.stack;
            var exposure = stack.GetComponent<Exposure>();
            var bloom = stack.GetComponent<Bloom>();
            var tonemapping = stack.GetComponent<Tonemapping>();
            var grading = stack.GetComponent<ColorGrading>();
            var vignette = stack.GetComponent<Vignette>();
            var grain = stack.GetComponent<FilmGrain>();
            var chromatic = stack.GetComponent<ChromaticAberration>();

            using (new ProfilingScope(cmd, Profiling.Post))
            {
                int outputWidth = Math.Max(1, outputSize.x);
                int outputHeight = Math.Max(1, outputSize.y);
                if (width > outputWidth || height > outputHeight)
                {
                    color = Downsample(cmd, color, width, height, outputWidth, outputHeight);
                    width = outputWidth;
                    height = outputHeight;
                }
                else
                {
                    Release(ref m_Downsampled);
                }

                if (resetExposure)
                    m_ExposureReset = true;
                UpdateExposure(cmd, color, width, height, exposure, deltaTime);

                bool bloomEnabled = bloom.intensity.value > 0f && width >= 16 && height >= 16;
                if (bloomEnabled)
                    RenderBloom(cmd, color, width, height, bloom);
                else
                    ReleaseBloom();

                var cs = m_Composite;
                if (m_Output == null || m_Output.width != outputWidth || m_Output.height != outputHeight)
                {
                    Release(ref m_Output);
                    m_Output = CreateTarget("GRRP Composite", outputWidth, outputHeight, GraphicsFormat.R16G16B16A16_SFloat);
                }

                Color tint = bloom.tint.value.linear;
                Color filter = grading.colorFilter.value.linear;
                float filterLuma = Mathf.Max(0.0001f, filter.r * 0.2126f + filter.g * 0.7152f + filter.b * 0.0722f);
                cmd.SetComputeVectorParam(cs, ShaderIDs.BloomParams, new Vector4(bloomEnabled ? bloom.intensity.value : 0f, tint.r, tint.g, tint.b));
                cmd.SetComputeFloatParam(cs, ShaderIDs.BloomThreshold, bloomEnabled ? bloom.threshold.value : 0f);
                cmd.SetComputeVectorParam(cs, ShaderIDs.TonemapParams, new Vector4((int)tonemapping.mode.value, tonemapping.punch.value, 0f, 0f));
                cmd.SetComputeVectorParam(cs, ShaderIDs.GradingParams, new Vector4(1f + grading.contrast.value / 100f, 1f + grading.saturation.value / 100f, grading.vibrance.value / 100f, filterLuma));
                cmd.SetComputeVectorParam(cs, ShaderIDs.WhiteBalance, WhiteBalanceCoefficients(grading.temperature.value, grading.tint.value, filter));
                cmd.SetComputeVectorParam(cs, ShaderIDs.VignetteParams, new Vector4(vignette.intensity.value, vignette.smoothness.value, (float)outputWidth / outputHeight, 0f));
                cmd.SetComputeVectorParam(cs, ShaderIDs.VignetteColor, vignette.color.value.linear);
                cmd.SetComputeVectorParam(cs, ShaderIDs.GrainParams, new Vector4(grain.intensity.value, grain.response.value, 0f, 0f));
                cmd.SetComputeVectorParam(cs, ShaderIDs.ChromaticParams, new Vector4(chromatic.intensity.value, 0f, 0f, 0f));
                cmd.SetComputeVectorParam(cs, ShaderIDs.FinalParams, new Vector4(0f, encodeSRGB ? 1f : 0f, debug ? 1f : 0f, 0f));
                cmd.SetComputeVectorParam(cs, ShaderIDs.OutputSize, new Vector4(outputWidth, outputHeight, 1f / outputWidth, 1f / outputHeight));
                cmd.SetComputeVectorParam(cs, ShaderIDs.ScreenSize, new Vector4(sceneSize.x, sceneSize.y, 1f / sceneSize.x, 1f / sceneSize.y));
                cmd.SetComputeVectorParam(cs, ShaderIDs.FrameParams, frameParams);
                cmd.SetComputeVectorParam(cs, ShaderIDs.OutlineColor, new Vector4(1f, 0.55f, 0.1f, 1f));
                cmd.SetComputeIntParam(cs, ShaderIDs.SelectionCount, selection != null ? selectionCount : 0);
                cmd.SetComputeBufferParam(cs, kComposite, ShaderIDs.Exposure, m_ExposureBuffer);
                cmd.SetComputeBufferParam(cs, kComposite, ShaderIDs.SelectionMask, selection != null ? selection : m_ExposureBuffer);
                cmd.SetComputeTextureParam(cs, kComposite, ShaderIDs.Source, color);
                cmd.SetComputeTextureParam(cs, kComposite, ShaderIDs.BloomTexture, m_BloomTarget != null ? (Texture)m_BloomTarget : Texture2D.blackTexture);
                cmd.SetComputeTextureParam(cs, kComposite, ShaderIDs.InstanceMap, instanceMap != null ? instanceMap : m_InstanceFallback);
                cmd.SetComputeTextureParam(cs, kComposite, ShaderIDs.Output, m_Output);
                cmd.DispatchCompute(cs, kComposite, (outputWidth + 7) / 8, (outputHeight + 7) / 8, 1);

                cmd.SetGlobalTexture(ShaderIDs.Source, m_Output);
                cmd.SetGlobalTexture(ShaderIDs.Depth, depth, RenderTextureSubElement.Depth);
                cmd.SetRenderTarget(target);
                cmd.SetViewport(viewport);
                cmd.DrawProcedural(Matrix4x4.identity, m_Final, (writeDepth ? 2 : 0) + (flipY ? 1 : 0), MeshTopology.Triangles, 3);
            }
        }

        public void Blit(CommandBuffer cmd, Texture source, RenderTargetIdentifier target, Rect viewport, bool flipY)
        {
            cmd.SetGlobalTexture(ShaderIDs.Source, source);
            cmd.SetRenderTarget(target);
            cmd.SetViewport(viewport);
            cmd.DrawProcedural(Matrix4x4.identity, m_Final, flipY ? 1 : 0, MeshTopology.Triangles, 3);
        }

        static Vector4 WhiteBalanceCoefficients(float temperature, float tint, Color filter)
        {
            float t1 = temperature / 65f;
            float t2 = tint / 65f;
            float x = 0.31271f - t1 * (t1 < 0f ? 0.1f : 0.05f);
            float standardIlluminantY = 2.87f * x - 3f * x * x - 0.27509507f;
            float y = standardIlluminantY + t2 * 0.05f;
            Vector3 w1 = new Vector3(0.949237f, 1.03542f, 1.08728f);
            float Y = 1f;
            float X = Y * x / y;
            float Z = Y * (1f - x - y) / y;
            float L = 0.7328f * X + 0.4296f * Y - 0.1624f * Z;
            float M = -0.7036f * X + 1.6975f * Y + 0.0061f * Z;
            float S = 0.0030f * X + 0.0136f * Y + 0.9834f * Z;
            float luma = Mathf.Max(0.0001f, filter.r * 0.2126f + filter.g * 0.7152f + filter.b * 0.0722f);
            return new Vector4(w1.x / L * filter.r / luma, w1.y / M * filter.g / luma, w1.z / S * filter.b / luma, 1f);
        }

        public void Dispose()
        {
            for (int i = 0; i < kMaxBloomLevels; i++)
            {
                Release(ref m_Down[i]);
                Release(ref m_Up[i]);
            }
            ReleaseReconstructionHistory();
            m_Histogram.Release();
            Release(ref m_Output);
            Release(ref m_InstanceFallback);
            m_ExposureBuffer.Release();
            CoreUtils.Destroy(m_Final);
        }
    }
}
