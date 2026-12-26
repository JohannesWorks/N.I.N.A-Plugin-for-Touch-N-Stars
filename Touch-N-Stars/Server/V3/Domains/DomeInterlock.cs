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

/// <param name="CloseJob">Whether the plugin is at it, also if NINA does not see anything move yet. The same for <paramref name="ParkJob"/>.</param>
/// <param name="CloseSent">Whether that closing has been sent. Before, a shutter that says it is closed may just have begun to open.</param>
internal readonly record struct DomeSituation(bool HasShutter, ShutterState Shutter, bool CloseJob, bool CloseSent, bool ParkJob);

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
        bool closes = (now.CloseJob && !(now.CloseSent && now.Shutter == ShutterState.ShutterClosed)) || now.Shutter == ShutterState.ShutterClosing;
        // NINA closes the shutter of an ASCOM dome at the end of parking, and drivers of INDI can be set to do so
        bool closesOrWill = closes || (now.ParkJob && now.HasShutter);
        return intent switch
        {
            // Also if it ends an opening and with that a closing somebody else has begun: it is sent when nothing moves any more
            DomeIntent.Close => null,
            DomeIntent.Open or DomeIntent.Turn => closes ? ShutterClosing : null,
            DomeIntent.FollowOn when !closesOrWill => now.HasShutter && now.Shutter != ShutterState.ShutterOpen ? ShutterNotOpen : null,
            _ => closesOrWill ? ShutterClosing : null
        };
    }
}
