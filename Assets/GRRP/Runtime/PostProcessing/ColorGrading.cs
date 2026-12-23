using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    [Serializable, VolumeComponentMenu("Post-processing/Color Grading"), SupportedOnRenderPipeline(typeof(GRRPAsset))]
    public sealed class ColorGrading : VolumeComponent
    {
        public ClampedFloatParameter temperature = new ClampedFloatParameter(0f, -100f, 100f);
        public ClampedFloatParameter tint = new ClampedFloatParameter(0f, -100f, 100f);
        public ClampedFloatParameter contrast = new ClampedFloatParameter(0f, -100f, 100f);
        public ClampedFloatParameter saturation = new ClampedFloatParameter(0f, -100f, 100f);
        public ClampedFloatParameter vibrance = new ClampedFloatParameter(0f, -100f, 100f);
        public ColorParameter colorFilter = new ColorParameter(Color.white, false, false, true);
    }
}
