using System;

namespace TouchNStars.Server.Infrastructure;

internal static class DataContainer {
    internal static object lockObj = new object();
    internal static bool afRun = false;
    // Set by AutofocusWatcher.AutoFocusRunStarting (mediator broadcast fired by both built-in NINA
    // AF and HocusFocus once a run has actually claimed its in-progress guard). Consumers reset it
    // before triggering an AF to detect whether the trigger was silently rejected.
    internal static bool afStartConfirmed = false;
    internal static bool afError = false;
    internal static string afErrorText = string.Empty;
    internal static bool newAfGraph = false;

    // Who asked for the autofocus that is about to start, for the v3 topic: the run itself does not know.
    private static string afRequestedBy;
    private static long afRequestedAt;

    /// <summary>Null takes a request back.</summary>
    internal static void RequestAutofocus(string by) {
        lock (lockObj) {
            afRequestedBy = by;
            afRequestedAt = Environment.TickCount64;
        }
    }

    /// <summary>The request the run that starts now belongs to; an old one never led to a run.</summary>
    internal static string TakeAutofocusRequest() {
        lock (lockObj) {
            string by = Environment.TickCount64 - afRequestedAt < 60_000 ? afRequestedBy : null;
            afRequestedBy = null;
            return by;
        }
    }
}
