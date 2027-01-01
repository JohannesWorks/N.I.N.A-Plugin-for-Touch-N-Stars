using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NINA.Equipment.Equipment.MyCamera;
using NINA.Equipment.Equipment.MyFocuser;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Profile.Interfaces;
using TouchNStars.ConeError.Session;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;

namespace TouchNStars.Server.V3.Platform;

/// <summary>What differs between NINA and PINS; this is the PINS side.</summary>
internal static class V3Platform
{
    public const string HostName = "PINS";

    /// <summary>
    /// 0 leaves the thread pool as .NET sets it up. The guide loop of PINS has a thread of its own, so a larger pool does not
    /// help it, but on the four cores of a Raspberry Pi more busy threads would take processor time from it.
    /// </summary>
    public const int MinThreads = 0;

    /// <summary>The features a client may offer on this rig.</summary>
    public static readonly IReadOnlyDictionary<string, bool> Capabilities = new Dictionary<string, bool>
    {
        // IAdvancedGuider and IGuideCameraMediator, which PINS always exports to plugins
        ["nativeGuider"] = true,
        ["guideCamera"] = true,
        ["messages"] = true,
        ["progress"] = true,
        // /api/nina and /ws/nina, /ws/mount, and whether a move there names its rate
        ["ninaApi"] = true,
        ["manualSlew"] = true,
        ["manualSlewRate"] = false
    };

    public static bool? TempChangeRunning(ICameraMediator camera) => camera.TempChangeRunning;

    /// <summary>
    /// As the ninaAPI for PINS has it: 1 °C is what NINA's cooling counts as reached, and during a ramp the set point
    /// moves along with the temperature, so being close to it means nothing.
    /// </summary>
    public static bool AtTargetTemp(CameraInfo info, bool? tempChangeRunning) =>
        info.CoolerOn && tempChangeRunning != true && Math.Abs(info.Temperature - info.TemperatureSetPoint) <= 1;

    public static PinsFocuserFields PinsFields(FocuserInfo info) => new(info.CanReverse, info.Reverse, info.CanSetMaxStep, info.MaxStep);

    public static ICameraSettings GuideCameraSettings(IProfile profile) => profile.GuideCameraSettings;

    public static ICameraMediator GuideCamera(Mediators nina) => nina.GuideCamera;

    /// <summary>False if the focuser cannot do it, where PINS would do nothing.</summary>
    public static bool SetReverse(IFocuserMediator focuser, bool reverse)
    {
        if (!focuser.GetInfo().CanReverse) return false;
        focuser.SetReverse(reverse);
        return true;
    }

    public static bool SetMaxStep(IFocuserMediator focuser, int maxStep)
    {
        if (!focuser.GetInfo().CanSetMaxStep) return false;
        focuser.SetMaxStep(maxStep);
        return true;
    }

    /// <summary>Ends a start of guiding, with the slew before it, that did not come over this contract.</summary>
    public static void CancelGuidingStart() => InternalGuiderService.Instance.CancelGuidingStart();

    /// <summary>Movements of the plugin that are no jobs of this contract: the slew to a calibration position and the cone error measurement.</summary>
    public static bool MovesMount => InternalGuiderService.Instance.CalibrationSlewInProgress || ConeErrorService.Instance.MovesMount;

    /// <summary>Gives them up. Returns at once, whatever the drivers do.</summary>
    public static void StopMovingMount(Action<string> logWarning)
    {
        InternalGuiderService.Instance.CancelCalibrationSlew();
        _ = Task.Run(() =>
        {
            try
            {
                ConeErrorService.Instance.StopMoving();
            }
            catch (Exception ex)
            {
                logWarning($"v3: stopping the cone error measurement failed: {ex}");
            }
        });
    }

    // MetaGuide needs user32.dll, SkyGuard a program that only exists for Windows, the Spike-a-Flat a Windows library
    private static readonly string[] WindowsOnly = ["MetaGuideGuider", "SkyGuardGuider", "AllProSpikeAFlat"];

    /// <summary>PINS lists the drivers of NINA that need Windows as well.</summary>
    public static bool CanUse(IDevice device) => OperatingSystem.IsWindows() || !WindowsOnly.Contains(device.GetType().Name);

    /// <summary>What the application itself reports, apart from the dialogs.</summary>
    public static IEnumerable<ITopicSource> ApplicationSources(LiveState state, Action<string> logWarning) =>
    [
        new MessagesSource(state, logWarning),
        new PollingSource("progress", ProgressTopic.Read, state, logWarning)
    ];

    public static ISlewableMount CreateSlewableMount(Mediators nina) => new PinsMount(nina);

    public static IDialogHost CreateDialogHost(Action<string> logWarning) => new DialogHost(logWarning);
}
