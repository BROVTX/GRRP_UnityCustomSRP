using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    public enum SkyMode
    {
        Automatic,
        Physical,
        SkyboxMaterial
    }

    [Serializable] public sealed class SkyModeParameter : VolumeParameter<SkyMode> { public SkyModeParameter(SkyMode value, bool overrideState = false) : base(value, overrideState) { } }

    [Serializable, VolumeComponentMenu("Environment/Sky"), SupportedOnRenderPipeline(typeof(GRRPAsset))]
    public sealed class Sky : VolumeComponent
    {
        [Tooltip("Automatic uses the physical sky when no skybox material is assigned in the Lighting window.")]
        public SkyModeParameter mode = new SkyModeParameter(SkyMode.Automatic);
        public MinFloatParameter intensity = new MinFloatParameter(1f, 0f);
        [Tooltip("Observer altitude above sea level in metres.")]
        public MinFloatParameter altitude = new MinFloatParameter(200f, 1f);
        public ClampedFloatParameter groundAlbedo = new ClampedFloatParameter(0.25f, 0f, 1f);
        [Tooltip("Angular size multiplier of the visible sun disk.")]
        public ClampedFloatParameter sunSize = new ClampedFloatParameter(1f, 0f, 10f);
        [Tooltip("Filters the sun light through the physical atmosphere along its direction: warm and dim at sunrise and sunset, white at noon, and off once the sun has set, leaving the night dark. Use a white sun light; its color and temperature still tint the result. Physical sky only.")]
        public BoolParameter atmosphericSunColor = new BoolParameter(true);
    }
}
