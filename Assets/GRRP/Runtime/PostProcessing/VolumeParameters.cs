using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace GRRP
{
    public enum ExposureMode
    {
        Automatic,
        Fixed
    }

    public enum TonemappingMode
    {
        AgX,
        ACES,
        Neutral,
        None
    }

    [Serializable] public sealed class ExposureModeParameter : VolumeParameter<ExposureMode> { public ExposureModeParameter(ExposureMode value, bool overrideState = false) : base(value, overrideState) { } }
    [Serializable] public sealed class TonemappingModeParameter : VolumeParameter<TonemappingMode> { public TonemappingModeParameter(TonemappingMode value, bool overrideState = false) : base(value, overrideState) { } }
}
