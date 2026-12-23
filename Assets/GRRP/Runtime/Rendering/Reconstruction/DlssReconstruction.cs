#if GRRP_NVIDIA_MODULE && (UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR))
#define GRRP_DLSS
#endif
using UnityEngine;
using UnityEngine.Rendering;
#if GRRP_DLSS
using System;
using NVIDIA = UnityEngine.NVIDIA;
#endif

namespace GRRP
{
    sealed class DlssReconstruction
    {
#if GRRP_DLSS
        static readonly NVIDIA.DLSSPreset? s_PresetL = FindPreset("Preset_L");
        static readonly NVIDIA.DLSSPreset? s_PresetM = FindPreset("Preset_M");
        static NVIDIA.GraphicsDevice s_Device;
        static bool s_DeviceChecked;

        NVIDIA.DLSSContext m_Context;
        Vector2Int m_QueriedOutput, m_PreferredInput;
        ReconstructionQuality m_QueriedQuality;
        bool m_QueryValid;
        Vector2Int m_Input, m_Output;
        NVIDIA.DLSSQuality m_Quality;
        NVIDIA.DLSSPreset m_Preset;
        bool m_CreateRequested;

        static NVIDIA.DLSSPreset? FindPreset(string name) =>
            Enum.TryParse(name, out NVIDIA.DLSSPreset preset) ? preset : null;

        static NVIDIA.GraphicsDevice GetDevice()
        {
            if (s_DeviceChecked)
                return s_Device;
            s_DeviceChecked = true;

            GraphicsDeviceType api = SystemInfo.graphicsDeviceType;
            if ((api != GraphicsDeviceType.Direct3D12 && api != GraphicsDeviceType.Direct3D11) ||
                SystemInfo.graphicsDeviceVendorID != 0x10de)
                return null;

            try
            {
                NativeFrameGen.EnsureInitialized();
                if (!NVIDIA.NVUnityPlugin.IsLoaded() || NVIDIA.GraphicsDevice.version != 0x06)
                    return null;
                var device = NVIDIA.GraphicsDevice.device ?? NVIDIA.GraphicsDevice.CreateGraphicsDevice();
                if (device != null && device.IsFeatureAvailable(NVIDIA.GraphicsDeviceFeature.DLSS))
                    s_Device = device;
            }
            catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException || e is InvalidOperationException)
            {
                Debug.LogWarning($"GRRP DLSS is unavailable. {e.Message}");
            }
            return s_Device;
        }

        static ReconstructionQuality EffectiveQuality(in ReconstructionFrame frame)
        {
            if (frame.OutputSize == frame.DisplaySize)
                return frame.Quality;
            float ratio = Mathf.Max(
                (float)frame.OutputSize.x / Mathf.Max(1, frame.InputSize.x),
                (float)frame.OutputSize.y / Mathf.Max(1, frame.InputSize.y));
            if (ratio <= 1.05f)
                return ReconstructionQuality.Native;
            if (ratio <= 1.6f)
                return ReconstructionQuality.Quality;
            if (ratio <= 1.85f)
                return ReconstructionQuality.Balanced;
            if (ratio <= 2.25f)
                return ReconstructionQuality.Performance;
            return ReconstructionQuality.UltraPerformance;
        }

        static NVIDIA.DLSSQuality GetQuality(ReconstructionQuality quality) => quality switch
        {
            ReconstructionQuality.Native => NVIDIA.DLSSQuality.DLAA,
            ReconstructionQuality.Balanced => NVIDIA.DLSSQuality.Balanced,
            ReconstructionQuality.Performance => NVIDIA.DLSSQuality.MaximumPerformance,
            ReconstructionQuality.UltraPerformance => NVIDIA.DLSSQuality.UltraPerformance,
            _ => NVIDIA.DLSSQuality.MaximumQuality
        };

        static NVIDIA.DLSSPreset GetPreset(ReconstructionQuality quality, DLSSModel model) => model switch
        {
            DLSSModel.CNN => NVIDIA.DLSSPreset.Preset_F,
            DLSSModel.TransformerJ => NVIDIA.DLSSPreset.Preset_J,
            DLSSModel.TransformerK => NVIDIA.DLSSPreset.Preset_K,
            DLSSModel.TransformerL when s_PresetL.HasValue => s_PresetL.Value,
            DLSSModel.TransformerM when s_PresetM.HasValue => s_PresetM.Value,
            _ => quality switch
            {
                ReconstructionQuality.Performance => s_PresetM ?? NVIDIA.DLSSPreset.Preset_K,
                ReconstructionQuality.UltraPerformance => s_PresetL ?? NVIDIA.DLSSPreset.Preset_F,
                _ => NVIDIA.DLSSPreset.Preset_K
            }
        };
#endif

        public bool IsActive
        {
            get
            {
#if GRRP_DLSS
                return m_Context != null;
#else
                return false;
#endif
            }
        }

        public static bool ModuleAvailable
        {
            get
            {
#if GRRP_DLSS
                return true;
#else
                return false;
#endif
            }
        }

        public static bool IsModelAvailable(DLSSModel model)
        {
#if GRRP_DLSS
            if (model == DLSSModel.TransformerL)
                return s_PresetL.HasValue;
            if (model == DLSSModel.TransformerM)
                return s_PresetM.HasValue;
            return true;
#else
            return model == DLSSModel.Recommended;
#endif
        }

        public bool TryGetInputSize(Vector2Int output, ReconstructionQuality quality, out Vector2Int input)
        {
            input = output;
#if GRRP_DLSS
            var device = GetDevice();
            if (device == null)
                return false;

            if (m_QueriedOutput != output || m_QueriedQuality != quality)
            {
                m_QueriedOutput = output;
                m_QueriedQuality = quality;
                m_QueryValid = device.GetOptimalSettings((uint)output.x, (uint)output.y, GetQuality(quality), out var settings);
                m_PreferredInput = quality == ReconstructionQuality.Native ? output :
                    new Vector2Int((int)settings.outRenderWidth, (int)settings.outRenderHeight);
                m_QueryValid &= m_PreferredInput.x >= 8 && m_PreferredInput.y >= 8 &&
                    m_PreferredInput.x <= output.x && m_PreferredInput.y <= output.y;
            }
            input = m_PreferredInput;
            return m_QueryValid;
#else
            return false;
#endif
        }

        public bool TryPrepare(CommandBuffer cmd, in ReconstructionFrame frame, ref bool reset)
        {
#if GRRP_DLSS
            ReconstructionQuality effectiveQuality = EffectiveQuality(frame);
            NVIDIA.DLSSQuality quality = GetQuality(effectiveQuality);
            NVIDIA.DLSSPreset preset = GetPreset(effectiveQuality, frame.Model);
            if (!m_CreateRequested || frame.InputSize != m_Input || frame.OutputSize != m_Output || quality != m_Quality || preset != m_Preset)
            {
                Release(cmd);
                m_Input = frame.InputSize;
                m_Output = frame.OutputSize;
                m_Quality = quality;
                m_Preset = preset;
                m_CreateRequested = true;

                var settings = new NVIDIA.DLSSCommandInitializationData
                {
                    inputRTWidth = (uint)m_Input.x,
                    inputRTHeight = (uint)m_Input.y,
                    outputRTWidth = (uint)m_Output.x,
                    outputRTHeight = (uint)m_Output.y,
                    quality = quality,
                    presetDlaaMode = preset,
                    presetQualityMode = preset,
                    presetBalancedMode = preset,
                    presetPerformanceMode = preset,
                    presetUltraPerformanceMode = preset
                };
                settings.SetFlag(NVIDIA.DLSSFeatureFlags.IsHDR, true);
                settings.SetFlag(NVIDIA.DLSSFeatureFlags.MVLowRes, true);
                settings.SetFlag(NVIDIA.DLSSFeatureFlags.DepthInverted, SystemInfo.usesReversedZBuffer);
                try
                {
                    m_Context = s_Device.CreateFeature(cmd, settings);
                }
                catch (InvalidOperationException e)
                {
                    Debug.LogWarning($"GRRP DLSS could not create a context. {e.Message}");
                }
                reset = true;
            }
            return m_Context != null;
#else
            return false;
#endif
        }

        public void Render(CommandBuffer cmd, RenderTexture color, RenderTexture depth, RenderTexture velocity,
            RenderTexture output, Vector2 jitterPixels, bool reset)
        {
#if GRRP_DLSS
            // GRRP velocity is unjittered current-minus-previous UV. Unity's DLSS
            // backend uses the inverse displacement in render-resolution pixels.
            m_Context.executeData.mvScaleX = -m_Input.x;
            m_Context.executeData.mvScaleY = -m_Input.y;
            m_Context.executeData.jitterOffsetX = jitterPixels.x;
            m_Context.executeData.jitterOffsetY = jitterPixels.y;
            m_Context.executeData.invertYAxis = 1u;
            m_Context.executeData.subrectWidth = (uint)m_Input.x;
            m_Context.executeData.subrectHeight = (uint)m_Input.y;
            m_Context.executeData.preExposure = 1f;
            m_Context.executeData.reset = reset ? 1 : 0;
            s_Device.ExecuteDLSS(cmd, m_Context, new NVIDIA.DLSSTextureTable
            {
                colorInput = color,
                colorOutput = output,
                depth = depth,
                motionVectors = velocity
            });
#endif
        }

        public void Release(CommandBuffer cmd)
        {
#if GRRP_DLSS
            if (m_Context != null)
            {
                s_Device.DestroyFeature(cmd, m_Context);
                m_Context = null;
            }
            m_CreateRequested = false;
#endif
        }
    }
}
