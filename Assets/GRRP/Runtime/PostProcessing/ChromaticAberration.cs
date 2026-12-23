using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    [Serializable, VolumeComponentMenu("Post-processing/Chromatic Aberration"), SupportedOnRenderPipeline(typeof(GRRPAsset))]
    public sealed class ChromaticAberration : VolumeComponent
    {
        public ClampedFloatParameter intensity = new ClampedFloatParameter(0f, 0f, 1f);
    }
}
