using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    [Serializable, VolumeComponentMenu("Post-processing/Vignette"), SupportedOnRenderPipeline(typeof(GRRPAsset))]
    public sealed class Vignette : VolumeComponent
    {
        public ClampedFloatParameter intensity = new ClampedFloatParameter(0f, 0f, 1f);
        public ClampedFloatParameter smoothness = new ClampedFloatParameter(0.4f, 0.01f, 1f);
        public ColorParameter color = new ColorParameter(Color.black, false, false, true);
    }
}
