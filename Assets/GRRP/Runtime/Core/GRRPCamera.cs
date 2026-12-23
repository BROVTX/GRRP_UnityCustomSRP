using System;
using UnityEngine;

namespace GRRP
{
    public enum AntialiasingMode
    {
        None,
        Temporal,
        TemporalSuperResolution,
        DLSS,
        [InspectorName("FSR 3.1")] FSR3
    }

    public enum UpscalingQuality
    {
        Native,
        Quality,
        Balanced,
        Performance,
        UltraPerformance,
        Custom
    }

    public enum ReconstructionQuality
    {
        Native,
        Quality,
        Balanced,
        Performance,
        UltraPerformance
    }

    public enum DLSSModel
    {
        Recommended,
        CNN,
        TransformerJ,
        TransformerK,
        TransformerL,
        TransformerM
    }

    public enum DLSSRRPreset
    {
        Default,
        [InspectorName("Preset D")] PresetD,
        [InspectorName("Preset E (Transformer)")] PresetE,
        [InspectorName("Preset F (Latest)")] PresetF
    }

    public enum FrameGenResolutionPreset
    {
        [InspectorName("1280 x 720 (720p)")] R720p,
        [InspectorName("1600 x 900 (900p)")] R900p,
        [InspectorName("1920 x 1080 (1080p)")] R1080p,
        [InspectorName("2560 x 1440 (1440p)")] R1440p,
        [InspectorName("3840 x 2160 (2160p)")] R2160p,
        Custom
    }

    [Serializable]
    public sealed class DLSSSettings
    {
        public ReconstructionQuality quality = ReconstructionQuality.Quality;
        public DLSSModel model = DLSSModel.Recommended;
        [Tooltip("Uses NVIDIA DLSS Ray Reconstruction (Streamline D3D12) as a unified neural denoiser and upscaler for both Deferred and Path Traced rendering. Automatically disables all built-in denoisers and bilaterally interpolates low-resolution effects to full resolution.")]
        public bool rayReconstruction;
        [Tooltip("NVIDIA DLSS Ray Reconstruction model preset. Preset E and Preset F use the Transformer denoiser models (Preset F is the latest model in Streamline 2.14+).")]
        public DLSSRRPreset rayReconstructionPreset = DLSSRRPreset.Default;
    }

    [Serializable]
    public sealed class FSR3Settings
    {
        public ReconstructionQuality quality = ReconstructionQuality.Quality;
        [Range(0f, 1f)] public float sharpness = 0.25f;
    }

    [Serializable]
    public sealed class FrameGenSettings
    {
        public const int MinCustomDimension = 320;
        public const int MaxCustomDimension = 7680;

        public FrameGenBackend backend = FrameGenBackend.Off;
        [Range(1, 3)] public int dlssMultiFrame = 1;
        public FrameGenResolutionPreset resolutionPreset = FrameGenResolutionPreset.R1080p;
        [Range(MinCustomDimension, MaxCustomDimension)] public int customWidth = 1920;
        [Range(MinCustomDimension, MaxCustomDimension)] public int customHeight = 1080;
        public bool vsync;
        public bool topmost = true;
        public bool renderUI = true;
        public bool forwardInput = true;
        public bool enableInBuild = true;

        public Vector2Int GetResolution()
        {
            return resolutionPreset switch
            {
                FrameGenResolutionPreset.R720p => new Vector2Int(1280, 720),
                FrameGenResolutionPreset.R900p => new Vector2Int(1600, 900),
                FrameGenResolutionPreset.R1080p => new Vector2Int(1920, 1080),
                FrameGenResolutionPreset.R1440p => new Vector2Int(2560, 1440),
                FrameGenResolutionPreset.R2160p => new Vector2Int(3840, 2160),
                _ => new Vector2Int(
                    Mathf.Clamp(customWidth, MinCustomDimension, MaxCustomDimension),
                    Mathf.Clamp(customHeight, MinCustomDimension, MaxCustomDimension))
            };
        }
    }

    [Serializable]
    public sealed class TemporalSuperResolutionSettings
    {
        [Tooltip("Internal render resolution relative to the output resolution.")]
        public UpscalingQuality quality = UpscalingQuality.Quality;
        [Tooltip("Internal render resolution in percent of the output resolution.")]
        [Range(25f, 100f)] public float screenPercentage = 67f;
        [Tooltip("Contrast adaptive sharpening applied after upscaling.")]
        [Range(0f, 1f)] public float sharpness = 0.25f;
        [Tooltip("Maximum number of accumulated samples per output pixel when the image is static. Higher values resolve more detail but react slower.")]
        [Range(4f, 64f)] public float maxSamples = 24f;
        [Tooltip("Width of the neighborhood color box that rejects stale history, in standard deviations. Lower values reduce ghosting but flicker more.")]
        [Range(0.5f, 3f)] public float historyClamp = 1.25f;

        public float ScreenPercentage => GetScreenPercentage(quality, screenPercentage);

        internal static float GetScreenPercentage(UpscalingQuality quality, float customPercentage) => quality switch
        {
            UpscalingQuality.Native => 100f,
            UpscalingQuality.Quality => 67f,
            UpscalingQuality.Balanced => 58f,
            UpscalingQuality.Performance => 50f,
            UpscalingQuality.UltraPerformance => 33f,
            _ => Mathf.Clamp(customPercentage, 25f, 100f)
        };
    }

    [Serializable]
    public sealed class TemporalAntialiasingSettings
    {
        [Tooltip("Weight of the current frame when the image is static. Lower values are smoother but resolve detail more slowly.")]
        [Range(0.02f, 0.5f)] public float staticBlend = 0.08f;
        [Tooltip("Weight of the current frame under fast motion. Higher values reduce ghosting.")]
        [Range(0.05f, 1f)] public float motionBlend = 0.25f;
        [Tooltip("Width of the neighborhood color box used to reject stale history, in standard deviations. Lower values reduce ghosting but flicker more.")]
        [Range(0.5f, 3f)] public float historyClamp = 1.25f;
        [Tooltip("Scale of the sub-pixel projection jitter. Lower values are sharper but alias more.")]
        [Range(0f, 1f)] public float jitterScale = 1f;
    }

    [DisallowMultipleComponent, RequireComponent(typeof(Camera)), AddComponentMenu("")]
    public sealed class GRRPCamera : MonoBehaviour
    {
        public const float MinUpscaleOutputScale = 1f;
        public const float MaxUpscaleOutputScale = 2f;
        public const int MaxUpscaleDimension = 7680;

        public AntialiasingMode antialiasing = AntialiasingMode.Temporal;
        [Tooltip("Scales only the upscaler output resolution above display resolution while keeping internal input resolution unchanged, then downsamples back to display resolution. Applies to DLSS, FSR 3.1, and Temporal Super Resolution.")]
        [Range(MinUpscaleOutputScale, MaxUpscaleOutputScale)] public float upscaleOutputScale = 1f;
        public TemporalAntialiasingSettings temporal = new TemporalAntialiasingSettings();
        public TemporalSuperResolutionSettings superResolution = new TemporalSuperResolutionSettings();
        public DLSSSettings dlss = new DLSSSettings();
        public FSR3Settings fsr3 = new FSR3Settings();
        public FrameGenSettings frameGen = new FrameGenSettings();
        [Range(0, 240)] public int targetFrameRate;

        public float ClampedUpscaleOutputScale => upscaleOutputScale > 0f
            ? Mathf.Clamp(upscaleOutputScale, MinUpscaleOutputScale, MaxUpscaleOutputScale)
            : MinUpscaleOutputScale;

        internal static readonly TemporalAntialiasingSettings DefaultTemporal = new TemporalAntialiasingSettings();
        internal static readonly TemporalSuperResolutionSettings DefaultSuperResolution = new TemporalSuperResolutionSettings();
        internal static readonly DLSSSettings DefaultDLSS = new DLSSSettings();
        internal static readonly FSR3Settings DefaultFSR3 = new FSR3Settings();
        internal static readonly FrameGenSettings DefaultFrameGen = new FrameGenSettings();

        internal uint HistoryVersion { get; private set; }

        public void ResetTemporalHistory() => HistoryVersion++;

        void OnValidate()
        {
            hideFlags |= HideFlags.HideInInspector;
            upscaleOutputScale = ClampedUpscaleOutputScale;
        }

        void Reset() => hideFlags |= HideFlags.HideInInspector;
    }
}
