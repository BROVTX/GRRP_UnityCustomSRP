using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    [Serializable, VolumeComponentMenu("Post-processing/Film Grain"), SupportedOnRenderPipeline(typeof(GRRPAsset))]
    public sealed class FilmGrain : VolumeComponent
    {
        public ClampedFloatParameter intensity = new ClampedFloatParameter(0f, 0f, 1f);
        [Tooltip("How much the grain fades in highlights.")]
        public ClampedFloatParameter response = new ClampedFloatParameter(0.8f, 0f, 1f);
    }
}
