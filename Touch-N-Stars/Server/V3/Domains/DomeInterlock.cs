using NINA.Equipment.Interfaces;

namespace TouchNStars.Server.V3.Domains;

/// <summary>What somebody wants from the dome. <c>Turn</c> is every motion, <c>Cancel</c> the end of any job of the dome.</summary>
internal enum DomeIntent
{
    Open,
    Close,
    Turn,
    FollowOn,
    FollowOff,
    Cancel
}

/// <param name="OpenJob">Whether the plugin is at it, also if NINA does not see anything move yet. The same for the others.</param>
internal readonly record struct DomeSituation(bool HasShutter, ShutterState Shutter, bool OpenJob, bool CloseJob, bool ParkJob);

/// <summary>
/// What may happen to a dome now. Whatever ends a slew sends an ASCOM dome <c>AbortSlew</c>, which stops its shutter as well,
/// and the roof would stay half open. So nothing is ended while the shutter closes; only the stop command always works and
/// does not ask here. NINA itself also sends one when it begins to park or to look for the home position, up to one of its looks
/// at the dome after the command; so a closing waits for the end of these jobs. That two jobs cannot use the same part of the dome is up to <see cref="Core.Jobs"/>.
/// </summary>
internal static class DomeInterlock
{
    public const string ShutterClosing = "shutterClosing";
    public const string ShutterNotOpen = "shutterNotOpen";

    /// <summary>The code of the reason why not, null if it may.</summary>
    public static string Refuses(DomeIntent intent, DomeSituation now)
    {
        // Once it is closed the job only waits for the settle time of the profile
        bool closes = (now.CloseJob && now.Shutter != ShutterState.ShutterClosed) || now.Shutter == ShutterState.ShutterClosing;
        // NINA closes the shutter of an ASCOM dome at the end of parking, and drivers of INDI can be set to do so
        bool closesOrWill = closes || (now.ParkJob && now.HasShutter);
        return intent switch
        {
            // It would end the opening, and with it the closing somebody else has begun
            DomeIntent.Close => now.OpenJob && now.Shutter == ShutterState.ShutterClosing ? ShutterClosing : null,
            DomeIntent.Open or DomeIntent.Turn => closes ? ShutterClosing : null,
            DomeIntent.FollowOn when !closesOrWill => now.HasShutter && now.Shutter != ShutterState.ShutterOpen ? ShutterNotOpen : null,
            _ => closesOrWill ? ShutterClosing : null
        };
    }
}
