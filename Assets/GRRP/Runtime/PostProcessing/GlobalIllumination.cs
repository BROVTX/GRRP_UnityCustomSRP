using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    public enum GlobalIlluminationDebug
    {
        None,
        DistanceField,
        IndirectLighting,
        HistoryWeight,
        Irradiance,
        ScreenTraces,
        DistanceFieldClipmaps,
        DistanceFieldCoverage,
        RayTracedHitNormals,
        RayTracedHitAlbedo
    }

    public enum GlobalIlluminationTracing
    {
        Software,
        Hardware
    }

    public enum GlobalIlluminationHardwareMode
    {
        ScreenProbes,
        Direct
    }

    [Serializable]
    public sealed class GlobalIlluminationTracingParameter : VolumeParameter<GlobalIlluminationTracing>
    {
        public GlobalIlluminationTracingParameter(GlobalIlluminationTracing value, bool overrideState = false) : base(value, overrideState) { }
    }

    [Serializable]
    public sealed class GlobalIlluminationHardwareModeParameter : VolumeParameter<GlobalIlluminationHardwareMode>
    {
        public GlobalIlluminationHardwareModeParameter(GlobalIlluminationHardwareMode value, bool overrideState = false) : base(value, overrideState) { }
    }

    [Serializable]
    public sealed class GlobalIlluminationDebugParameter : VolumeParameter<GlobalIlluminationDebug>
    {
        public GlobalIlluminationDebugParameter(GlobalIlluminationDebug value, bool overrideState = false) : base(value, overrideState) { }
    }

    [Serializable, VolumeComponentMenu("Lighting/Global Illumination"), SupportedOnRenderPipeline(typeof(GRRPAsset))]
    public sealed class GlobalIllumination : VolumeComponent
    {
        public BoolParameter enabled = new BoolParameter(true);
        public ClampedFloatParameter intensity = new ClampedFloatParameter(1f, 0f, 3f);
        [Tooltip("Software traces mesh distance fields and clipmaps. Hardware traces triangles with DXR inline ray queries and falls back to Software when unsupported.")]
        public GlobalIlluminationTracingParameter tracing = new GlobalIlluminationTracingParameter(GlobalIlluminationTracing.Software);
        [Tooltip("Screen Probes uses Lumen-style octahedral screen probes and World-Space Radiance Cache. Direct traces cosine-weighted rays directly per sample (screen-space trace first to prevent proxy acne/overlap, then DXR) without screen probes.")]
        public GlobalIlluminationHardwareModeParameter hardwareMode = new GlobalIlluminationHardwareModeParameter(GlobalIlluminationHardwareMode.ScreenProbes);
        [Tooltip("Sample spacing in internal-resolution pixels for Hardware Direct RTGI (1 = Full Res, 2 = Half Res, 4 = Quarter Res).")]
        public NoInterpClampedIntParameter directPixelSpacing = new NoInterpClampedIntParameter(2, 1, 4);
        [Tooltip("Cosine-weighted hardware rays traced per sample each frame in Direct RTGI mode.")]
        public NoInterpClampedIntParameter directRaysPerPixel = new NoInterpClampedIntParameter(1, 1, 8);
        [Tooltip("Maximum hardware importance-sampled rays per bright octahedral direction each frame (1 = 1/8 cadence, 2 = 1/4 + bright boost, 3-4 = 1/2 + bright boost).")]
        public NoInterpClampedIntParameter rayTracedRaysPerProbe = new NoInterpClampedIntParameter(2, 1, 8);
        [Tooltip("Maximum hardware ray length. Rays that leave it receive sky light.")]
        public ClampedFloatParameter rayTracedRayLength = new ClampedFloatParameter(256f, 8f, 4096f);
        [Tooltip("Multiplier for bounced light from the main directional light.")]
        public ClampedFloatParameter indirectSunIntensity = new ClampedFloatParameter(1f, 0f, 8f);
        [Tooltip("Multiplier for traced sky light, including sky light bounced from another surface.")]
        public ClampedFloatParameter indirectSkyIntensity = new ClampedFloatParameter(1f, 0f, 8f);
        [Tooltip("Maximum distance from a receiver to a surface that contributes bounced light.")]
        public ClampedFloatParameter traceDistance = new ClampedFloatParameter(12f, 1f, 64f);
        [Tooltip("Length of the ray section traced against individual mesh distance fields. The rest of the ray uses the merged clipmaps, so cost stays flat in dense scenes.")]
        public ClampedFloatParameter meshTraceDistance = new ClampedFloatParameter(3f, 0.5f, 16f);
        [Tooltip("Maximum world-space length of the first screen-space trace. In Hardware RTGI, also resolves near-field contacts against exact rasterized geometry to eliminate proxy mismatch acne and overlap. Zero disables screen traces.")]
        public ClampedFloatParameter screenTraceDistance = new ClampedFloatParameter(8f, 0f, 24f);
        [Tooltip("Minimum half extent of the distance field scene around the camera.")]
        public ClampedFloatParameter sceneRadius = new ClampedFloatParameter(64f, 8f, 256f);
        [Tooltip("Half extent of the outer distance field clipmap. Extends off-screen occlusion for sky and bounced light.")]
        public ClampedFloatParameter farFieldDistance = new ClampedFloatParameter(256f, 16f, 1024f);
        [Tooltip("Lumen-style world-space Radiance Cache (4 clipmaps of 8x8 octahedral probes). Terminates long screen-probe rays early and provides far-field directional radiance.")]
        public BoolParameter radianceCache = new BoolParameter(true);
        [Tooltip("Base cell size of Radiance Cache clipmap 0 near the camera, in meters. Each outer clipmap doubles the cell size.")]
        public ClampedFloatParameter radianceCacheCellSize = new ClampedFloatParameter(2f, 0.5f, 8f);
        [Tooltip("Distance at which screen probe rays hand off to the world-space Radiance Cache.")]
        public ClampedFloatParameter radianceCacheStartDistance = new ClampedFloatParameter(8f, 2f, 32f);
        [Tooltip("Maximum number of world-space Radiance Cache probes updated per frame.")]
        public NoInterpClampedIntParameter radianceCacheUpdateBudget = new NoInterpClampedIntParameter(48, 16, 256);
        [Tooltip("Evaluates L1 directional Spherical Harmonics so normal maps respond to indirect light direction.")]
        public BoolParameter directionalSH = new BoolParameter(true);
        [Tooltip("Caches diffuse surface lighting in world space for screen and off-screen bounces.")]
        public BoolParameter surfaceCache = new BoolParameter(true);
        [Tooltip("World-space irradiance cache filled by GI samples. Pixels that no sample matches (leaves, thin gaps, disocclusions) read it instead of going black.")]
        public BoolParameter irradianceCache = new BoolParameter(true);
        [Tooltip("Irradiance cache cell size near the camera, in meters. Cells double in size with every doubling of distance.")]
        public ClampedFloatParameter irradianceCacheCellSize = new ClampedFloatParameter(0.5f, 0.125f, 2f);
        [Tooltip("Spacing in internal-resolution pixels between screen probes. 6-8 is recommended for crisp Lumen octahedral probes.")]
        public NoInterpClampedIntParameter pixelSpacing = new NoInterpClampedIntParameter(8, 2, 16);
        [Tooltip("Moves each sample to a random pixel of its tile every frame, so the temporal filter accumulates the whole tile instead of a fixed pixel. Smooths thin geometry and leaves at the cost of more reprojection work.")]
        public BoolParameter probeJitter = new BoolParameter(false);
        [Tooltip("Software screen probe ray budget (1 = ~1.15 rays/probe/frame, 2 = ~2.3 + bright boost, 3-4 = ~4.5 + bright boost).")]
        public NoInterpClampedIntParameter raysPerProbe = new NoInterpClampedIntParameter(1, 1, 4);
        [Tooltip("Use nearby GI samples from the current frame when a ray misses all scene geometry.")]
        public BoolParameter rayMissFallback = new BoolParameter(false);
        [Tooltip("Brightness of the replacement color. Zero gives no light from a replaced ray, and one uses the full brightness of the weighted average.")]
        public ClampedFloatParameter rayMissBrightness = new ClampedFloatParameter(1f, 0f, 1f);
        [Tooltip("Weight of valid reprojected illumination. Zero uses the current frame only.")]
        public ClampedFloatParameter temporalWeight = new ClampedFloatParameter(0.95f, 0f, 0.99f);
        [Tooltip("Strength of history correction when neighboring samples agree on a change in light. Zero disables color clamping.")]
        public ClampedFloatParameter temporalClamp = new ClampedFloatParameter(0.35f, 0f, 1f);
        [Tooltip("When no history passes the strict geometry test (leaves, thin gaps), nearby history is searched again with the geometry tolerance multiplied by this value. 1 disables the fallback and resets history there.")]
        public ClampedFloatParameter relaxedHistoryTolerance = new ClampedFloatParameter(3f, 1f, 32f);
        [Tooltip("History length, in frames, kept for history found by the relaxed search. Higher is more stable but can smear.")]
        public ClampedFloatParameter relaxedHistoryFrames = new ClampedFloatParameter(4f, 1f, 32f);
        [Tooltip("Maximum à-trous filter radius in GI samples. Zero disables spatial filtering.")]
        public NoInterpClampedIntParameter filterRadius = new NoInterpClampedIntParameter(5, 0, 15);
        public GlobalIlluminationDebugParameter debugView = new GlobalIlluminationDebugParameter(GlobalIlluminationDebug.None);
        [Tooltip("Display exposure in stops for Indirect Lighting and Irradiance. Applies only to debug views.")]
        public ClampedFloatParameter debugExposure = new ClampedFloatParameter(3f, -8f, 12f);
    }
}
