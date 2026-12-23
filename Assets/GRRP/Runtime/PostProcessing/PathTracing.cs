using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    public enum PathTracingDebug
    {
        None,
        DiffuseAlbedo,
        SpecularAlbedo,
        NormalRoughness,
        SpecularHitDistance,
        DirectLighting,
        IndirectLighting,
        DemodulatedDiffuse,
        DemodulatedSpecular,
        HistoryLength,
        Variance,
        DirectShadow
    }

    [Serializable]
    public sealed class PathTracingDebugParameter : VolumeParameter<PathTracingDebug>
    {
        public PathTracingDebugParameter(PathTracingDebug value, bool overrideState = false) : base(value, overrideState) { }
    }

    [Serializable, VolumeComponentMenu("Lighting/Path Tracing"), SupportedOnRenderPipeline(typeof(GRRPAsset))]
    public sealed class PathTracing : VolumeComponent
    {
        public BoolParameter enabled = new BoolParameter(false);

        [Tooltip("Number of camera-to-scene paths traced per internal-resolution pixel each frame. 1-2 is recommended with denoising or DLSS Ray Reconstruction.")]
        public NoInterpClampedIntParameter samplesPerPixel = new NoInterpClampedIntParameter(1, 1, 16);

        [Tooltip("Maximum number of indirect bounces per path.")]
        public NoInterpClampedIntParameter maxBounces = new NoInterpClampedIntParameter(3, 1, 12);

        [Tooltip("Maximum world-space distance a ray travels before evaluating sky radiance.")]
        public ClampedFloatParameter maxRayDistance = new ClampedFloatParameter(512f, 16f, 4096f);

        [Tooltip("Angular diameter of the directional sun disk in degrees for physically soft sun shadows. Zero gives a sharp point sun.")]
        public ClampedFloatParameter sunAngularDiameter = new ClampedFloatParameter(0.53f, 0f, 5f);

        [Tooltip("Multiplier applied to indirect multi-bounce lighting.")]
        public ClampedFloatParameter indirectIntensity = new ClampedFloatParameter(1f, 0f, 4f);

        [Tooltip("Multiplier applied to sky and environment radiance sampled by missed rays.")]
        public ClampedFloatParameter skyIntensity = new ClampedFloatParameter(1f, 0f, 4f);

        [Tooltip("Multiplier applied to emissive surfaces seen directly or through bounces.")]
        public ClampedFloatParameter emissiveIntensity = new ClampedFloatParameter(1f, 0f, 8f);

        [Tooltip("Maximum indirect sample luminance before firefly clamping. Lower values stabilize glossy metals and small bright lights.")]
        public ClampedFloatParameter fireflyClamp = new ClampedFloatParameter(16f, 1f, 256f);

        [Tooltip("Bounce index where Russian Roulette starts terminating low-throughput paths.")]
        public NoInterpClampedIntParameter russianRouletteBounce = new NoInterpClampedIntParameter(2, 1, 8);

        [Tooltip("Uses the rasterized GRRP G-buffer for primary hits (preserves visibility clusters, tessellation, normal maps, voxel foliage, skinned meshes, and exact motion vectors). Disable to trace primary rays directly against the DXR TLAS and heightfield terrain.")]
        public BoolParameter useGBufferPrimary = new BoolParameter(true);

        [Tooltip("Runs a short hierarchical screen-space pre-trace on G-buffer primary hits to capture fine contact detail and advance DXR rays past coarse proxy shells that would otherwise cause dark patches.")]
        public BoolParameter screenSpacePreTrace = new BoolParameter(true);

        [Tooltip("Maximum world-space distance in meters for primary screen-space pre-tracing of shadows and first bounces.")]
        public ClampedFloatParameter screenTraceDistance = new ClampedFloatParameter(0.75f, 0.05f, 4f);

        [Tooltip("Maximum hierarchical depth-pyramid steps per primary screen-space pre-trace ray.")]
        public NoInterpClampedIntParameter screenTraceSteps = new NoInterpClampedIntParameter(16, 4, 48);

        [Tooltip("Near-field distance in meters within which opaque proxy backface hits are skipped on primary rays when hardware ray tracing uses proxy meshes. Zero disables backface skipping.")]
        public ClampedFloatParameter proxyBackfaceWindow = new ClampedFloatParameter(0.35f, 0f, 1.5f);

        [Tooltip("Enables the built-in NRD-style demodulated spatiotemporal and À-Trous denoiser. Automatically disabled when camera-level DLSS Ray Reconstruction is active.")]
        public BoolParameter denoise = new BoolParameter(true);

        [Tooltip("Separates direct sun shadow visibility from indirect GI so wide GI À-Trous iterations never blur crisp direct shadows or bleed sunlit GI across shadow edges.")]
        public BoolParameter separateDirectShadow = new BoolParameter(true);

        [Tooltip("Maximum temporal history weight for the separated direct sun shadow channel during motion.")]
        public ClampedFloatParameter shadowTemporalWeight = new ClampedFloatParameter(0.90f, 0f, 0.98f);

        [Tooltip("Number of contact-hardening À-Trous passes applied to direct sun shadows (piggybacked on the first GI passes with zero extra dispatches).")]
        public NoInterpClampedIntParameter shadowFilterIterations = new NoInterpClampedIntParameter(2, 0, 4);

        [Tooltip("Penumbra filter width multiplier for separated direct sun shadows. Lower values keep shadow edges tighter.")]
        public ClampedFloatParameter shadowPenumbraScale = new ClampedFloatParameter(1f, 0.1f, 3f);

        [Tooltip("Normal edge-stopping sharpness for separated direct sun shadows. Higher values stop shadows from bleeding across normal-mapped details and geometry edges; zero disables normal weighting.")]
        public ClampedFloatParameter shadowSigmaNormal = new ClampedFloatParameter(128f, 0f, 512f);

        [Tooltip("Shadow value (visibility/color) edge-stopping strength for separated direct sun shadows. Higher values keep crisp near shadows from blurring inside soft distant penumbras; zero disables color weighting.")]
        public ClampedFloatParameter shadowSigmaColor = new ClampedFloatParameter(12f, 0f, 64f);

        [Tooltip("Reprojects and accumulates demodulated diffuse and specular lighting across frames using motion vectors, virtual specular hit-distance parallax, and geometry validation.")]
        public BoolParameter temporalAccumulation = new BoolParameter(true);

        [Tooltip("Maximum blend weight given to reprojected diffuse history during real-time motion. Higher values reduce noise at the cost of slower lighting response.")]
        public ClampedFloatParameter temporalWeight = new ClampedFloatParameter(0.92f, 0f, 0.98f);

        [Tooltip("Maximum blend weight given to reprojected specular history during real-time motion.")]
        public ClampedFloatParameter specularTemporalWeight = new ClampedFloatParameter(0.88f, 0f, 0.98f);

        [Tooltip("Strength of variance-guided neighborhood clamping applied to reprojected history while moving. Higher values reduce ghosting on dynamic shadows and lights.")]
        public ClampedFloatParameter temporalClamp = new ClampedFloatParameter(0.45f, 0f, 1f);

        [Tooltip("Strictness of the plane-distance disocclusion test. Lower values keep more history during fast camera motion; higher values reject occluded background surfaces sooner.")]
        public ClampedFloatParameter disocclusionSensitivity = new ClampedFloatParameter(1f, 0.25f, 4f);

        [Tooltip("Tolerance multiplier for grass and foliage during reprojection and spatial filtering to eliminate shimmering and false disocclusion on thin swaying blades.")]
        public ClampedFloatParameter foliageDisocclusionRelax = new ClampedFloatParameter(2.5f, 1f, 6f);

        [Tooltip("Suppresses isolated single-sample fireflies against the geometry-consistent 3x3 neighborhood before temporal accumulation.")]
        public BoolParameter fireflySuppression = new BoolParameter(true);

        [Tooltip("Runs an NRD-style sparse bilateral pre-filter on freshly disoccluded pixels with low history length before À-Trous filtering.")]
        public BoolParameter historyFix = new BoolParameter(true);

        [Tooltip("Maximum accumulated frame count below which History Fix sparse pre-filtering is applied.")]
        public NoInterpClampedIntParameter historyFixFrames = new NoInterpClampedIntParameter(4, 1, 8);

        [Tooltip("Number of multi-scale À-Trous spatial filter passes over demodulated diffuse and specular lighting. Zero disables spatial filtering.")]
        public NoInterpClampedIntParameter spatialIterations = new NoInterpClampedIntParameter(5, 0, 8);

        [Tooltip("Multiplier for À-Trous filter kernel spacing. Higher values widen the effective spatial radius across iterations.")]
        public ClampedFloatParameter spatialRadiusScale = new ClampedFloatParameter(1f, 0.5f, 3f);

        [Tooltip("Variance-guided luminance edge-stopping tolerance for the À-Trous filter. Higher values smooth more aggressively across noisy regions.")]
        public ClampedFloatParameter atrousSigmaLuminance = new ClampedFloatParameter(1.8f, 0.2f, 8f);

        [Tooltip("Normal edge-stopping sharpness exponent for opaque surfaces in the À-Trous filter.")]
        public ClampedFloatParameter atrousSigmaNormal = new ClampedFloatParameter(64f, 8f, 256f);

        [Tooltip("Plane-distance depth edge-stopping tolerance scale in the À-Trous filter.")]
        public ClampedFloatParameter atrousSigmaDepth = new ClampedFloatParameter(1.5f, 0.25f, 6f);

        [Tooltip("Spatial filtering strength for demodulated specular reflections. Automatically tapered on mirror-like surfaces by roughness and hit distance.")]
        public ClampedFloatParameter specularFilterStrength = new ClampedFloatParameter(0.85f, 0f, 1f);

        [Tooltip("Continues progressive unbiased accumulation while the camera is stationary and automatically tapers off spatial filtering as samples converge.")]
        public BoolParameter staticAccumulation = new BoolParameter(true);

        [Tooltip("Maximum number of accumulated frames when Static Accumulation is active.")]
        public NoInterpClampedIntParameter maxAccumulatedSamples = new NoInterpClampedIntParameter(256, 1, 4096);

        [Tooltip("Diagnostic visualization of path tracing components, demodulated channels, direct sun shadow, history length, variance, and guide buffers.")]
        public PathTracingDebugParameter debugView = new PathTracingDebugParameter(PathTracingDebug.None);

        public bool IsActive => active && enabled.value && RayTracingScene.Supported;
    }
}
