using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    [Serializable, VolumeComponentMenu("Post-processing/Bloom"), SupportedOnRenderPipeline(typeof(GRRPAsset))]
    public sealed class Bloom : VolumeComponent
    {
        [Tooltip("Energy-conserving blend of the blurred image.")]
        public ClampedFloatParameter intensity = new ClampedFloatParameter(0.04f, 0f, 1f);
        [Tooltip("Minimum peak RGB brightness for bloom after exposure, in linear HDR units. Zero lets all brightness levels contribute.")]
        public MinFloatParameter threshold = new MinFloatParameter(0f, 0f);
        [Tooltip("Spread of the glow between mip levels.")]
        public ClampedFloatParameter scatter = new ClampedFloatParameter(0.7f, 0f, 1f);
        public ColorParameter tint = new ColorParameter(Color.white, false, false, true);
    }
}
