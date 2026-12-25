using System.Collections.Generic;
using NINA.Equipment.Equipment.MyCamera;
using NINA.Equipment.Equipment.MyFocuser;
using NINA.Equipment.Interfaces.Mediator;
using TouchNStars.Server.V3.Domains;

namespace TouchNStars.Server.V3.Platform;

/// <summary>What differs between NINA and PINS; this is the NINA side.</summary>
internal static class V3Platform
{
    /// <summary>The features a client may offer on this rig.</summary>
    public static readonly IReadOnlyDictionary<string, bool> Capabilities = new Dictionary<string, bool>
    {
        ["nativeGuider"] = false,
        ["guideCamera"] = false
    };

    /// <summary>NINA keeps the flag in its view model and does not pass it on.</summary>
    public static bool? TempChangeRunning(ICameraMediator camera) => null;

    /// <summary>As the ninaAPI for NINA has it.</summary>
    public static bool AtTargetTemp(CameraInfo info, bool? tempChangeRunning) => info.Temperature == info.TemperatureSetPoint;

    public static PinsFocuserFields PinsFields(FocuserInfo info) => null;

    /// <summary>NINA has one camera only.</summary>
    public static ICameraMediator GuideCamera(Mediators nina) => null;
}
