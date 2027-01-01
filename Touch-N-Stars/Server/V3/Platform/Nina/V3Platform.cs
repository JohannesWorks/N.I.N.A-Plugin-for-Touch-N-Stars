using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using NINA.Equipment.Equipment.MyCamera;
using NINA.Equipment.Equipment.MyFocuser;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Profile.Interfaces;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;

namespace TouchNStars.Server.V3.Platform;

/// <summary>What differs between NINA and PINS; this is the NINA side.</summary>
internal static class V3Platform
{
    public const string HostName = "NINA";

    /// <summary>
    /// The least threads the pool may create at once: one for each of the twelve devices, and some more for everybody else.
    /// Many ASCOM drivers block theirs while they connect or move.
    /// </summary>
    public const int MinThreads = 32;

    /// <summary>The features a client may offer on this rig.</summary>
    public static readonly IReadOnlyDictionary<string, bool> Capabilities = new Dictionary<string, bool>
    {
        ["nativeGuider"] = false,
        ["guideCamera"] = false,
        // NINA shows both itself, without a way for plugins to read them
        ["messages"] = false,
        ["progress"] = false,
        // /api/nina and /ws/nina, /ws/mount, and whether a move there names its rate
        ["ninaApi"] = true,
        ["manualSlew"] = true,
        ["manualSlewRate"] = true
    };

    /// <summary>NINA keeps the flag in its view model and does not pass it on. Null if a version does not have it.</summary>
    public static bool? TempChangeRunning(ICameraMediator camera)
    {
        try
        {
            return NinaViewModel.Value<bool>(camera, "TempChangeRunning");
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>As the ninaAPI for NINA has it.</summary>
    public static bool AtTargetTemp(CameraInfo info, bool? tempChangeRunning) => info.Temperature == info.TemperatureSetPoint;

    public static PinsFocuserFields PinsFields(FocuserInfo info) => null;

    public static ICameraSettings GuideCameraSettings(IProfile profile) => null;

    /// <summary>NINA has one camera only.</summary>
    public static ICameraMediator GuideCamera(Mediators nina) => null;

    /// <summary>Only the focusers of PINS have these. False if it cannot be done.</summary>
    public static bool SetReverse(IFocuserMediator focuser, bool reverse) => false;

    public static bool SetMaxStep(IFocuserMediator focuser, int maxStep) => false;

    /// <summary>Ends a start of guiding, with the slew before it, that did not come over this contract.</summary>
    public static void CancelGuidingStart()
    {
    }

    /// <summary>Movements of the plugin that are no jobs of this contract; only PINS has some.</summary>
    public static bool MovesMount => false;

    public static void StopMovingMount(Action<string> logWarning)
    {
    }

    /// <summary>Whether a device NINA lists can work on this computer.</summary>
    public static bool CanUse(IDevice device) => true;

    /// <summary>What the application itself reports, apart from the dialogs.</summary>
    public static IEnumerable<ITopicSource> ApplicationSources(LiveState state, Action<string> logWarning) => [];

    public static ISlewableMount CreateSlewableMount(Mediators nina) => new MediatorMount(nina.Telescope);

    public static IDialogHost CreateDialogHost(Action<string> logWarning) => new DialogHost(
        Application.Current?.Dispatcher,
        () => Application.Current.Windows.OfType<Window>().Where(window => DialogHost.IsDialog(window, Application.Current.MainWindow)),
        logWarning);
}
