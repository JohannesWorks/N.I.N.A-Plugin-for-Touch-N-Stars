using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using TouchNStars.Server.Services;

namespace TouchNStars.Server.V3.Domains;

internal interface INinaLog
{
    /// <summary>Every line NINA logs, a moment later. A listener only takes it over.</summary>
    event Action<string> Logged;

    /// <summary>Hands over what has been written but not been noticed yet.</summary>
    void CatchUp();
}

internal sealed class NinaLog : INinaLog
{
    public event Action<string> Logged
    {
        add => BackgroundWorker.LineRead += value;
        remove => BackgroundWorker.LineRead -= value;
    }

    public void CatchUp() => BackgroundWorker.CatchUp();
}

/// <summary>
/// Why a device could not be connected. NINA only answers "no"; the reason is in a message on its screen, which plugins do
/// not get, and in its log. Errors of the view model of the device count first. Those of a driver do not say which device
/// they belong to, so they only count while no other device is being connected.
/// </summary>
internal sealed partial class ConnectErrors(INinaLog log)
{
    private readonly INinaLog log = log;
    private readonly object gate = new();
    private readonly List<Watch> watches = new();

    /// <summary>Listens until it is disposed.</summary>
    /// <param name="ignored">A message that says nothing.</param>
    public Watch Listen(IReadOnlyCollection<string> files, string ignored = null)
    {
        // What was logged before does not belong to it
        log.CatchUp();
        var watch = new Watch(this, files, ignored);
        lock (gate)
        {
            foreach (Watch other in watches)
            {
                // The guide camera of PINS is a camera, and both write the same
                string[] both = files.Intersect(other.Files).ToArray();
                watch.Share(both);
                other.Share(both);
                watch.IsAlone = other.IsAlone = false;
            }
            watches.Add(watch);
        }
        log.Logged += watch.Logged;
        return watch;
    }

    [GeneratedRegex(@"^[\w.]+Exception(\s\([^)]*\))?: ")]
    private static partial Regex ExceptionName();

    internal sealed class Watch(ConnectErrors owner, IReadOnlyCollection<string> files, string ignored) : IDisposable
    {
        private readonly object gate = new();
        private string own;
        private string any;
        private HashSet<string> shared = [];

        public IReadOnlyCollection<string> Files => files;

        // An exception without a text of its own is logged in the next line
        private bool awaitsException;
        private bool awaitsOwn;

        public bool IsAlone { get; set; } = true;

        /// <summary>From now on an error in one of these files may be about the other device.</summary>
        public void Share(IEnumerable<string> names)
        {
            lock (gate) shared.UnionWith(names);
        }

        /// <summary>The last error of the view model so far, null if there is none.</summary>
        public string OwnReason
        {
            get
            {
                owner.log.CatchUp();
                lock (gate) return own;
            }
        }

        /// <summary>That, or else the last error of anybody.</summary>
        public string Reason => OwnReason ?? (IsAlone ? any : null);

        public void Logged(string line)
        {
            lock (gate)
            {
                if (!AutofocusRuns.IsRecord(line))
                {
                    if (awaitsException) Take(ExceptionName().Replace(line.Trim(), ""), awaitsOwn);
                    awaitsException = false;
                    return;
                }
                awaitsException = false;
                string[] parts = line.Split('|', 6);
                if (parts[1] != "ERROR") return;
                string file = parts[2][(parts[2].LastIndexOfAny(['/', '\\']) + 1)..];
                bool isOwn = files.Contains(file) && !shared.Contains(file);
                if (parts.Length == 6 && parts[5].Trim() is { Length: > 0 } message)
                {
                    Take(message, isOwn);
                    return;
                }
                awaitsException = true;
                awaitsOwn = isOwn;
            }
        }

        private void Take(string message, bool isOwn)
        {
            if (message.Length == 0 || message == ignored) return;
            if (message.Length > 300) message = message[..300];
            any = message;
            if (isOwn) own = message;
        }

        public void Dispose()
        {
            owner.log.Logged -= Logged;
            lock (owner.gate) owner.watches.Remove(this);
        }
    }
}
