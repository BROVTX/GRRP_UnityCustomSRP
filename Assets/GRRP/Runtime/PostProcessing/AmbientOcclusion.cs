using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    public enum AmbientOcclusionMode
    {
        Overlay = 0,
        [InspectorName("GI Injection")] GIInjection = 1
    }

    [Serializable]
    public sealed class AmbientOcclusionModeParameter : VolumeParameter<AmbientOcclusionMode>
    {
        public AmbientOcclusionModeParameter(AmbientOcclusionMode value, bool overrideState = false) : base(value, overrideState) { }
    }

    public enum AmbientOcclusionDebug
    {
        None,
        Occlusion,
        HistoryWeight
    }

    [Serializable]
    public sealed class AmbientOcclusionDebugParameter : VolumeParameter<AmbientOcclusionDebug>
    {
        public AmbientOcclusionDebugParameter(AmbientOcclusionDebug value, bool overrideState = false) : base(value, overrideState) { }
    }

    [Serializable, VolumeComponentMenu("Lighting/Ambient Occlusion"), SupportedOnRenderPipeline(typeof(GRRPAsset))]
    public sealed class AmbientOcclusion : VolumeComponent
    {
        public BoolParameter enabled = new BoolParameter(true);
        public ClampedFloatParameter intensity = new ClampedFloatParameter(1f, 0f, 2f);
        [Tooltip("Maximum world-space distance used to search for nearby occluders.")]
        public ClampedFloatParameter radius = new ClampedFloatParameter(0.5f, 0.05f, 4f);
        [Tooltip("Overlay applies contact shadows to lit opaque surfaces. GI Injection applies them to indirect lighting.")]
        public AmbientOcclusionModeParameter mode = new AmbientOcclusionModeParameter(AmbientOcclusionMode.Overlay);
        [Tooltip("Trace at half resolution. Disable for wider coverage of thin geometry.")]
        public BoolParameter halfResolution = new BoolParameter(true);
        [Tooltip("Number of rotated horizon slices integrated per sample.")]
        public NoInterpClampedIntParameter slices = new NoInterpClampedIntParameter(2, 1, 4);
        [Tooltip("Number of depth samples on each side of a horizon slice.")]
        public NoInterpClampedIntParameter steps = new NoInterpClampedIntParameter(4, 2, 8);
        [Tooltip("Maximum weight of valid history after warm-up. Zero uses the current frame only.")]
        public ClampedFloatParameter temporalWeight = new ClampedFloatParameter(0.94f, 0f, 0.99f);
        [Tooltip("Strength of history correction where neighboring samples agree. Zero disables clamping.")]
        public ClampedFloatParameter temporalClamp = new ClampedFloatParameter(0.25f, 0f, 1f);
        [Tooltip("Spatial filter radius in AO samples. Zero disables the spatial pass.")]
        public NoInterpClampedIntParameter filterRadius = new NoInterpClampedIntParameter(1, 0, 3);
        public AmbientOcclusionDebugParameter debugView = new AmbientOcclusionDebugParameter(AmbientOcclusionDebug.None);
    }
}
