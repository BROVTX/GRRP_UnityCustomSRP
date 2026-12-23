using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    [Serializable, VolumeComponentMenu("Post-processing/Exposure"), SupportedOnRenderPipeline(typeof(GRRPAsset))]
    public sealed class Exposure : VolumeComponent
    {
        public ExposureModeParameter mode = new ExposureModeParameter(ExposureMode.Automatic);
        [Tooltip("Exposure value used in Fixed mode.")]
        public FloatParameter fixedExposure = new FloatParameter(0f);
        [Tooltip("Additional exposure in EV applied after metering.")]
        public FloatParameter compensation = new FloatParameter(0f);
        public FloatParameter minimumEV = new FloatParameter(-6f);
        public FloatParameter maximumEV = new FloatParameter(14f);
        [Tooltip("Adaptation speed when the scene gets brighter.")]
        public MinFloatParameter speedUp = new MinFloatParameter(3f, 0.01f);
        [Tooltip("Adaptation speed when the scene gets darker.")]
        public MinFloatParameter speedDown = new MinFloatParameter(1f, 0.01f);
    }
}
