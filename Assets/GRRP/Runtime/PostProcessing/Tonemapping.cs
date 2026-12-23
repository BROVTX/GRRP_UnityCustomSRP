using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    [Serializable, VolumeComponentMenu("Post-processing/Tonemapping"), SupportedOnRenderPipeline(typeof(GRRPAsset))]
    public sealed class Tonemapping : VolumeComponent
    {
        public TonemappingModeParameter mode = new TonemappingModeParameter(TonemappingMode.AgX);
        [Tooltip("AgX look contrast; 0 is the base look.")]
        public ClampedFloatParameter punch = new ClampedFloatParameter(0.15f, 0f, 1f);
    }
}
