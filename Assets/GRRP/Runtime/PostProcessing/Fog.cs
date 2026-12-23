using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    [Serializable, VolumeComponentMenu("Environment/Fog"), SupportedOnRenderPipeline(typeof(GRRPAsset))]
    public sealed class Fog : VolumeComponent
    {
        public BoolParameter enabled = new BoolParameter(false);
        [Tooltip("Integrates directional lighting and shadows along camera-aligned depth slices.")]
        public BoolParameter volumetric = new BoolParameter(true);
        [Tooltip("Distance in meters covered by the volumetric grid. Analytic height fog continues beyond it.")]
        public MinFloatParameter volumetricDistance = new MinFloatParameter(200f, 1f);
        [Tooltip("Internal render pixels per fog column.")]
        public NoInterpClampedIntParameter tileSize = new NoInterpClampedIntParameter(16, 8, 64);
        [Tooltip("Number of integration slices per column, distributed more densely near the camera.")]
        public NoInterpClampedIntParameter depthSlices = new NoInterpClampedIntParameter(32, 12, 64);
        [Tooltip("Extinction at the base height per kilometre.")]
        public MinFloatParameter density = new MinFloatParameter(0.6f, 0f);
        public FloatParameter baseHeight = new FloatParameter(0f);
        [Tooltip("Height over which the density falls off by e.")]
        public MinFloatParameter heightFalloff = new MinFloatParameter(80f, 0.1f);
        public MinFloatParameter startDistance = new MinFloatParameter(20f, 0f);
        public ColorParameter albedo = new ColorParameter(new Color(0.62f, 0.72f, 0.86f), false, false, true);
        [Tooltip("Forward scattering towards the sun.")]
        public ClampedFloatParameter anisotropy = new ClampedFloatParameter(0.6f, 0f, 0.95f);
        [Tooltip("Amount of ambient sky light in the fog.")]
        public ClampedFloatParameter ambient = new ClampedFloatParameter(1f, 0f, 2f);
    }
}
