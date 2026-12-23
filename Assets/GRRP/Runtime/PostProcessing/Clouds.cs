using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    // Ray marched volumetric cloud layer over the physical sky.
    [Serializable, VolumeComponentMenu("Environment/Clouds"), SupportedOnRenderPipeline(typeof(GRRPAsset))]
    public sealed class Clouds : VolumeComponent
    {
        public BoolParameter enabled = new BoolParameter(false);

        [Header("Shape")]
        [Tooltip("Share of the sky covered by clouds.")]
        public ClampedFloatParameter coverage = new ClampedFloatParameter(0.45f, 0f, 1f);
        [Tooltip("Optical density of the clouds. Higher values make them more opaque and darker at the base.")]
        public ClampedFloatParameter density = new ClampedFloatParameter(1f, 0f, 4f);
        [Tooltip("Height of the cloud base above world zero, in meters.")]
        public MinFloatParameter baseAltitude = new MinFloatParameter(1500f, 0f);
        [Tooltip("Vertical extent of the cloud layer, in meters.")]
        public MinFloatParameter thickness = new MinFloatParameter(1800f, 50f);
        [Tooltip("Size of the large cloud shapes, in meters.")]
        public MinFloatParameter shapeSize = new MinFloatParameter(9000f, 100f);
        [Tooltip("Size of the small erosion detail, in meters.")]
        public MinFloatParameter detailSize = new MinFloatParameter(700f, 10f);
        [Tooltip("How much the detail noise erodes the cloud edges.")]
        public ClampedFloatParameter detailStrength = new ClampedFloatParameter(0.35f, 0f, 1f);

        [Header("Wind")]
        [Tooltip("Direction the clouds move toward, in degrees around the up axis.")]
        public ClampedFloatParameter windDirection = new ClampedFloatParameter(30f, 0f, 360f);
        [Tooltip("Speed of the clouds, in meters per second.")]
        public MinFloatParameter windSpeed = new MinFloatParameter(12f, 0f);

        [Header("Lighting")]
        [Tooltip("Scales the sun light inside the clouds.")]
        public MinFloatParameter sunIntensity = new MinFloatParameter(1f, 0f);
        [Tooltip("Scales the sky light inside the clouds.")]
        public MinFloatParameter ambientIntensity = new MinFloatParameter(1f, 0f);
        [Tooltip("Forward scattering: how bright the clouds glow around the sun.")]
        public ClampedFloatParameter silverLining = new ClampedFloatParameter(0.6f, 0f, 0.95f);

        [Header("Scene Lighting")]
        [Tooltip("Clouds cast shadows from the sun on the scene and dim the sky light.")]
        public BoolParameter affectLighting = new BoolParameter(true);
        [Tooltip("Strength of the cloud shadows on the scene.")]
        public ClampedFloatParameter shadowStrength = new ClampedFloatParameter(0.9f, 0f, 1f);
        [Tooltip("Size of the area around the camera that receives cloud shadows, in meters.")]
        public MinFloatParameter shadowDistance = new MinFloatParameter(8000f, 500f);
        [Tooltip("How much full cover dims the sky light on the scene.")]
        public ClampedFloatParameter ambientDimming = new ClampedFloatParameter(0.5f, 0f, 1f);

        [Header("Quality")]
        [Tooltip("Ray march steps through the cloud layer. Temporal accumulation smooths the remaining noise.")]
        public ClampedIntParameter steps = new ClampedIntParameter(48, 8, 160);
        [Tooltip("Distance beyond which clouds are not drawn, in meters.")]
        public MinFloatParameter maxDistance = new MinFloatParameter(40000f, 1000f);

        public bool IsActive => active && enabled.value && coverage.value > 0f && density.value > 0f;
    }
}
