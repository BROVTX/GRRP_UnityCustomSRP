using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    [Serializable, VolumeComponentMenu("Environment/Wind"), SupportedOnRenderPipeline(typeof(GRRPAsset))]
    public sealed class Wind : VolumeComponent
    {
        [Tooltip("Enables global world-space wind for vegetation and any shader reading GRRP wind globals.")]
        public BoolParameter enabled = new BoolParameter(true);

        [Tooltip("World-space wind direction azimuth in degrees (0 = +X, 90 = +Z, 180 = -X, 270 = -Z).")]
        public ClampedFloatParameter direction = new ClampedFloatParameter(22f, 0f, 360f);

        [Tooltip("Global wind strength multiplier applied to all wind-driven materials and shaders.")]
        public MinFloatParameter strength = new MinFloatParameter(1f, 0f);

        [Tooltip("Global wind wave speed multiplier.")]
        public MinFloatParameter speed = new MinFloatParameter(1f, 0f);

        [Tooltip("Global leaf and tip turbulence multiplier.")]
        public MinFloatParameter turbulence = new MinFloatParameter(1f, 0f);

        [Tooltip("Maximum distance from the camera in meters where wind WPO is evaluated (0 = infinite).")]
        public MinFloatParameter maxDistance = new MinFloatParameter(60f, 0f);

        public Vector2 WorldDirectionXZ
        {
            get
            {
                float rad = direction.value * Mathf.Deg2Rad;
                return new Vector2(Mathf.Cos(rad), Mathf.Sin(rad));
            }
        }
    }
}
