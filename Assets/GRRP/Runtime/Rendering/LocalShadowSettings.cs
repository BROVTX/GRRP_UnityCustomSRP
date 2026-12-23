using System;
using UnityEngine;
using UnityEngine.Serialization;

namespace GRRP
{
    public enum LocalShadowResolution { UsePipeline = 0, R128 = 128, R256 = 256, R512 = 512, R1024 = 1024, R2048 = 2048 }
    public enum LocalShadowFilter { PCF, PCSS, RayTraced }
    public enum LocalShadowRayTracingMode { Local, Global }
    public enum LocalShadowRayTracingModeOverride { UsePipeline, Local, Global }
    public enum LocalShadowOverride { UsePipeline, RayTraced }
    public enum LocalShadowRayTracingResolution { Full = 1, Half = 2, Quarter = 4, Eighth = 8, Sixteenth = 16 }

    [Serializable]
    public sealed class LocalShadowSettings
    {
        public bool enabled = true;
        [SerializeField, HideInInspector, FormerlySerializedAs("resolution")]
        LocalShadowResolution m_LegacyFaceResolution = LocalShadowResolution.R512;
        [Tooltip("Size of the shared point/area depth atlas in pixels.")]
        public ShadowResolution atlasSize = ShadowResolution._2048;
        [Range(1, 8)] public int maxShadowedLights = 3;
        public LocalShadowFilter filter = LocalShadowFilter.PCSS;
        [SerializeField, HideInInspector, FormerlySerializedAs("sourceRadius")]
        float m_LegacySourceRadius = 0.08f;
        [Tooltip("PCF blur radius in shadow-map texels.")]
        [Range(0f, 8f)] public float pcfBlurRadius = 1f;
        [Tooltip("Offsets PCSS taps each frame and accumulates their visibility on matching opaque surfaces.")]
        public bool pcssTemporalAccumulation;
        [Range(0f, 0.95f)] public float pcssHistoryWeight = 0.85f;
        [Range(0f, 4f)] public float depthBias = 0.5f;
        [Range(0f, 4f)] public float normalBias = 1f;
        [Range(4, 24)] public int blockerSamples = 8;
        [Range(4, 32)] public int filterSamples = 12;
        [Range(2f, 32f)] public float maxFilterRadius = 12f;
        [Tooltip("Distance in meters from the blocker before PCSS penumbra starts to blur.")]
        [Range(0f, 5f)] public float penumbraOffset = 0f;
        [Tooltip("Local traces dedicated rays per light outside the global budget. Global uses a fixed per-pixel ray budget with importance sampling (MegaLights-style).")]
        public LocalShadowRayTracingMode rayTracingMode = LocalShadowRayTracingMode.Local;
        internal const int MaxRayTracedSamples = 16;
        internal const int MaxRayTracedDenoiseIterations = 5;

        [Tooltip("Rays per pixel traced for each Local RT light (outside the global budget).")]
        [Range(1, MaxRayTracedSamples)] public int rayTracedLocalSamples = 1;
        [Tooltip("Fixed ray budget per pixel shared across all Global RT lights via importance sampling.")]
        [Range(1, MaxRayTracedSamples)] public int rayTracedGlobalSamples = 2;
        [Range(0f, 0.99f)] public float rayTracedTemporalWeight = 0.92f;
        [Range(0f, 1f)] public float rayTracedTemporalClamp = 0.35f;
        [Tooltip("Number of A-Trous spatial filter iterations for diffuse shadows (0 = off, 1..5 = steps up to 1..16 px).")]
        [Range(0, MaxRayTracedDenoiseIterations)] public int rayTracedDenoiseIterations = 3;
        [Tooltip("Number of A-Trous spatial filter iterations for specular highlight shadows (0 = off, 1..5 = steps up to 1..16 px).")]
        [Range(0, MaxRayTracedDenoiseIterations)] public int rayTracedSpecDenoiseIterations = 2;
        [Tooltip("Resolution divisor for ray tracing local shadows before full-resolution temporal and spatial upscaling.")]
        public LocalShadowRayTracingResolution rayTracedResolution = LocalShadowRayTracingResolution.Full;

        internal int RayTracedStride => rayTracedResolution switch
        {
            LocalShadowRayTracingResolution.Half => 2,
            LocalShadowRayTracingResolution.Quarter => 4,
            LocalShadowRayTracingResolution.Eighth => 8,
            LocalShadowRayTracingResolution.Sixteenth => 16,
            _ => 1
        };

        internal bool IsRayTracingSelected(GRRPLocalLight lightSettings) =>
            (lightSettings != null && lightSettings.shadowFilter == LocalShadowOverride.RayTraced) ||
            ((lightSettings == null || lightSettings.shadowFilter == LocalShadowOverride.UsePipeline) && filter == LocalShadowFilter.RayTraced);

        internal bool UsesRayTracing(GRRPLocalLight lightSettings, out LocalShadowRayTracingMode mode)
        {
            mode = rayTracingMode;
            if (!RayTracingScene.Supported || !IsRayTracingSelected(lightSettings))
                return false;
            if (lightSettings != null && lightSettings.rayTracingMode != LocalShadowRayTracingModeOverride.UsePipeline)
                mode = lightSettings.rayTracingMode == LocalShadowRayTracingModeOverride.Global
                    ? LocalShadowRayTracingMode.Global
                    : LocalShadowRayTracingMode.Local;
            return true;
        }

        // Preserve existing lights that inherited their defaults from an older asset.
        internal int DefaultFaceResolution => m_LegacyFaceResolution != LocalShadowResolution.UsePipeline
            ? (int)m_LegacyFaceResolution : (int)LocalShadowResolution.R512;
        internal float DefaultPointRadius => Mathf.Max(0f, m_LegacySourceRadius);

        internal static int FaceSize(int value) => Mathf.ClosestPowerOfTwo(Mathf.Clamp(value, 128, 2048));
    }
}
