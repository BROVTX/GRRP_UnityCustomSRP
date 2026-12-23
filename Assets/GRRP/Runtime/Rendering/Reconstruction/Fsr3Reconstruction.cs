using FidelityFX;
using FidelityFX.FSR3;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GRRP
{
    sealed class Fsr3Reconstruction
    {
        static readonly int s_OpaqueColor = Shader.PropertyToID("_GRRPFsrOpaqueColor");
        static readonly int s_ReactiveMask = Shader.PropertyToID("_GRRPFsrReactiveMask");
        static Fsr3UpscalerShaders s_Shaders;
        static bool s_Checked;

        readonly Fsr3Upscaler.DispatchDescription m_Dispatch = new Fsr3Upscaler.DispatchDescription();
        readonly Fsr3Upscaler.GenerateReactiveDescription m_Reactive = new Fsr3Upscaler.GenerateReactiveDescription
        {
            Flags = Fsr3Upscaler.GenerateReactiveFlags.ApplyTonemap | Fsr3Upscaler.GenerateReactiveFlags.UseComponentsMax,
            Scale = 0.5f
        };
        Fsr3UpscalerContext m_Context;
        Vector2Int m_Input, m_Output;
        bool m_CapturedOpaque;

        static bool Initialize()
        {
            if (s_Checked)
                return s_Shaders != null;
            s_Checked = true;

            if (!SystemInfo.supportsComputeShaders ||
                !SystemInfo.IsFormatSupported(GraphicsFormat.R8_UNorm, GraphicsFormatUsage.LoadStore) ||
                !SystemInfo.IsFormatSupported(GraphicsFormat.R16_SFloat, GraphicsFormatUsage.LoadStore) ||
                !SystemInfo.IsFormatSupported(GraphicsFormat.R16G16_SFloat, GraphicsFormatUsage.LoadStore) ||
                !SystemInfo.IsFormatSupported(GraphicsFormat.R16G16B16A16_SFloat, GraphicsFormatUsage.LoadStore))
                return false;

            var shaders = new Fsr3UpscalerShaders
            {
                prepareInputsPass = Load("prepare_inputs_pass"),
                lumaPyramidPass = Load("luma_pyramid_pass"),
                shadingChangePyramidPass = Load("shading_change_pyramid_pass"),
                shadingChangePass = Load("shading_change_pass"),
                prepareReactivityPass = Load("prepare_reactivity_pass"),
                lumaInstabilityPass = Load("luma_instability_pass"),
                accumulatePass = Load("accumulate_pass"),
                sharpenPass = Load("rcas_pass"),
                autoGenReactivePass = Load("autogen_reactive_pass"),
                tcrAutoGenPass = Load("tcr_autogen_pass"),
                debugViewPass = Load("debug_view_pass")
            };
            if (shaders.prepareInputsPass == null || shaders.lumaPyramidPass == null || shaders.shadingChangePyramidPass == null ||
                shaders.shadingChangePass == null || shaders.prepareReactivityPass == null || shaders.lumaInstabilityPass == null ||
                shaders.accumulatePass == null || shaders.sharpenPass == null || shaders.autoGenReactivePass == null ||
                shaders.tcrAutoGenPass == null || shaders.debugViewPass == null)
                return false;

            s_Shaders = shaders;
            return true;
        }

        static ComputeShader Load(string name)
        {
            var shader = Resources.Load<ComputeShader>("GRRP/FSR3/ffx_fsr3upscaler_" + name);
            return shader != null && shader.HasKernel("CS") && shader.IsSupported(shader.FindKernel("CS")) ? shader : null;
        }

        public static bool IsSupported(Camera camera, Vector2Int input)
        {
            // The SDK's depth reconstruction is perspective. SPD needs six bound mips.
            return !camera.orthographic && Mathf.Min(input.x, input.y) >= 32 && Mathf.Max(input.x, input.y) >= 64 && Initialize();
        }

        public void CaptureOpaque(CommandBuffer cmd, RenderTexture color)
        {
            if ((SystemInfo.copyTextureSupport & CopyTextureSupport.Basic) == 0)
                return;
            cmd.GetTemporaryRT(s_OpaqueColor, color.width, color.height, 0, FilterMode.Point, color.graphicsFormat);
            cmd.CopyTexture(color, s_OpaqueColor);
            m_CapturedOpaque = true;
        }

        public void Render(CommandBuffer cmd, Camera camera, in ReconstructionFrame frame, RenderTexture color, RenderTexture depth,
            RenderTexture velocity, RenderTexture output, Vector2 jitterPixels, float deltaTime, float sharpness, bool reset)
        {
            if (m_Context == null || m_Input != frame.InputSize || m_Output != frame.OutputSize)
            {
                Release();
                m_Input = frame.InputSize;
                m_Output = frame.OutputSize;
                var flags = Fsr3Upscaler.InitializationFlags.EnableHighDynamicRange | Fsr3Upscaler.InitializationFlags.EnableAutoExposure;
                if (SystemInfo.usesReversedZBuffer)
                    flags |= Fsr3Upscaler.InitializationFlags.EnableDepthInverted;
                m_Context = new Fsr3UpscalerContext();
                m_Context.Create(new Fsr3Upscaler.ContextDescription
                {
                    Shaders = s_Shaders,
                    Flags = flags,
                    MaxRenderSize = m_Input,
                    MaxUpscaleSize = m_Output
                });
                reset = true;
            }

            m_Dispatch.Color = new ResourceView(color);
            m_Dispatch.Depth = new ResourceView(depth, RenderTextureSubElement.Depth);
            m_Dispatch.MotionVectors = new ResourceView(velocity);
            m_Dispatch.Output = new ResourceView(output);
            m_Dispatch.JitterOffset = jitterPixels;
            m_Dispatch.MotionVectorScale = new Vector2(-m_Input.x, -m_Input.y);
            m_Dispatch.RenderSize = m_Input;
            m_Dispatch.UpscaleSize = m_Output;
            m_Dispatch.FrameTimeDelta = Mathf.Max(0f, deltaTime);
            m_Dispatch.PreExposure = 1f;
            m_Dispatch.CameraNear = SystemInfo.usesReversedZBuffer ? camera.farClipPlane : camera.nearClipPlane;
            m_Dispatch.CameraFar = SystemInfo.usesReversedZBuffer ? camera.nearClipPlane : camera.farClipPlane;
            m_Dispatch.CameraFovAngleVertical = 2f * Mathf.Atan(1f / Mathf.Max(0.001f, Mathf.Abs(camera.projectionMatrix.m11)));
            m_Dispatch.ViewSpaceToMetersFactor = 1f;
            m_Dispatch.EnableSharpening = sharpness > 0f;
            m_Dispatch.Sharpness = Mathf.Clamp01(sharpness);
            m_Dispatch.Reset = reset;
            m_Dispatch.Reactive = ResourceView.Unassigned;
            if (m_CapturedOpaque)
            {
                cmd.GetTemporaryRT(s_ReactiveMask, m_Input.x, m_Input.y, 0, FilterMode.Point, GraphicsFormat.R8_UNorm, 1, true);
                m_Reactive.RenderSize = m_Input;
                m_Reactive.ColorOpaqueOnly = new ResourceView(s_OpaqueColor);
                m_Reactive.ColorPreUpscale = m_Dispatch.Color;
                m_Reactive.OutReactive = new ResourceView(s_ReactiveMask);
                m_Context.GenerateReactiveMask(m_Reactive, cmd);
                m_Dispatch.Reactive = m_Reactive.OutReactive;
            }

            m_Context.Dispatch(m_Dispatch, cmd);
            if (m_CapturedOpaque)
            {
                cmd.ReleaseTemporaryRT(s_ReactiveMask);
                cmd.ReleaseTemporaryRT(s_OpaqueColor);
                m_CapturedOpaque = false;
            }
        }

        public void Release()
        {
            m_Context?.Destroy();
            m_Context = null;
        }
    }
}
