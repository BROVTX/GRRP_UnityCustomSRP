using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    public enum ReflectionTracing
    {
        // Screen space ray marching only; missed rays read the environment.
        ScreenSpace,
        // Distance fields of the shared scene tracing (the same scene GI traces).
        Software,
        // Ray tracing proxies through inline ray queries; falls back to Software when unavailable.
        Hardware
    }

    public enum ReflectionDebug
    {
        None,
        // Where reflected light comes from: red screen, green scene trace, blue environment.
        HitSource,
        // Traced reflections without the material response.
        Reflections,
        // Actual radiance history blend weight after receiver validation.
        HistoryWeight
    }

    [Serializable]
    public sealed class ReflectionDebugParameter : VolumeParameter<ReflectionDebug>
    {
        public ReflectionDebugParameter(ReflectionDebug value, bool overrideState = false) : base(value, overrideState) { }
    }

    [Serializable]
    public sealed class ReflectionTracingParameter : VolumeParameter<ReflectionTracing>
    {
        public ReflectionTracingParameter(ReflectionTracing value, bool overrideState = false) : base(value, overrideState) { }
    }

    // Traced specular reflections. They replace the environment probe in the specular term of
    // surfaces up to Max Roughness, blending to the environment above it.
    [Serializable, VolumeComponentMenu("Lighting/Reflections"), SupportedOnRenderPipeline(typeof(GRRPAsset))]
    public sealed class Reflections : VolumeComponent
    {
        public BoolParameter enabled = new BoolParameter(false);
        [Tooltip("Screen Space marches the depth buffer only. Software and Hardware trace the scene (distance fields or ray tracing proxies) for rays that leave the screen.")]
        public ReflectionTracingParameter tracing = new ReflectionTracingParameter(ReflectionTracing.Software);
        [Tooltip("Software and Hardware: march the screen first and reuse the lit image for visible hits, which keeps small detail that the scene representation lacks.")]
        public BoolParameter useScreenSpace = new BoolParameter(true);
        public ClampedFloatParameter intensity = new ClampedFloatParameter(1f, 0f, 2f);

        [Header("Tracing")]
        [Tooltip("Surfaces rougher than this use the environment probe only.")]
        public ClampedFloatParameter maxRoughness = new ClampedFloatParameter(0.6f, 0.05f, 1f);
        [Tooltip("Maximum length of reflection rays in the scene. Rays that leave it read the environment.")]
        public ClampedFloatParameter traceDistance = new ClampedFloatParameter(200f, 4f, 2000f);
        [Tooltip("Maximum length of the screen space part of a ray.")]
        public ClampedFloatParameter screenTraceDistance = new ClampedFloatParameter(60f, 1f, 500f);
        [Tooltip("Hierarchical steps of the screen space march.")]
        public NoInterpClampedIntParameter screenSteps = new NoInterpClampedIntParameter(96, 8, 256);
        [Tooltip("Assumed thickness of surfaces in the depth buffer, in meters. Rays passing behind a surface closer than this hit it. Larger values find more hits on thin or distant geometry but can reflect objects through gaps.")]
        public ClampedFloatParameter screenThickness = new ClampedFloatParameter(0.25f, 0.01f, 4f);
        [Tooltip("Length of the ray section traced against individual mesh distance fields (Software). The rest uses the merged clipmaps.")]
        public ClampedFloatParameter meshTraceDistance = new ClampedFloatParameter(12f, 1f, 64f);

        [Header("Quality")]
        [Tooltip("Trace one ray per 2x2 pixels, rotating over four frames. Halves the cost at the price of some temporal smearing.")]
        public BoolParameter halfResolution = new BoolParameter(true);

        [Tooltip("Trace one ray per 4x4 pixels, rotating over sixteen frames. Takes priority over Half Resolution.")]
        public BoolParameter quarterResolution = new BoolParameter(false);
        [Tooltip("Weight of reprojected radiance when a matching receiver is available.")]
        public ClampedFloatParameter temporalWeight = new ClampedFloatParameter(0.92f, 0f, 0.99f);
        [Tooltip("Strength of the neighborhood color clamp on reprojected reflections. Lower values preserve more history and can increase ghosting. Zero disables the color clamp.")]
        public ClampedFloatParameter temporalClamp = new ClampedFloatParameter(1f, 0f, 1f);
        [Tooltip("Limits isolated bright ray samples without spatial or temporal support before accumulating them into history.")]
        public BoolParameter suppressFireflies = new BoolParameter(true);
        [Tooltip("Maximum spatial radius in trace pixels. Roughness and reflected hit distance reduce the radius locally. Zero disables spatial filtering.")]
        public NoInterpClampedIntParameter filterRadius = new NoInterpClampedIntParameter(24, 0, 64);
        [Tooltip("Maximum number of à trous passes. Each pass doubles the tap spacing until the maximum spatial radius is reached. Zero disables spatial filtering.")]
        public NoInterpClampedIntParameter filterIterations = new NoInterpClampedIntParameter(5, 0, 7);

        [Header("Debug")]
        public ReflectionDebugParameter debugView = new ReflectionDebugParameter(ReflectionDebug.None);

        public bool IsActive => active && enabled.value && intensity.value > 0f;
    }
}
