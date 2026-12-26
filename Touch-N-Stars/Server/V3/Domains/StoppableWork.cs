using System;
using System.Threading;
using System.Threading.Tasks;
using TouchNStars.Server.Services;

namespace TouchNStars.Server.V3.Domains;

/// <summary>
/// Work of a job that the shutdown at the end of the night has to stop before it moves anything. Static like its list, so
/// that it also finds what was started before a restart of this server.
/// </summary>
internal sealed class StoppableWork(string activity)
{
    /// <summary>With the main camera. NINA itself does not know of it, so the old addresses have to look here.</summary>
    public static readonly StoppableWork Capture = new(ActivityNames.Capture);
    public static readonly StoppableWork CoverOpening = new(ActivityNames.CoverOpening);

    /// <summary>From the moment it is accepted, also while it still waits for a home.</summary>
    public static readonly StoppableWork DomeOpening = new(ActivityNames.DomeOpening);
    public static readonly StoppableWork GuidingStart = new(ActivityNames.GuidingStart);

    /// <summary>A slew, a park or a way home; <see cref="Centering"/> also takes pictures.</summary>
    public static readonly StoppableWork MountMove = new(ActivityNames.MountMove);
    public static readonly StoppableWork Centering = new(ActivityNames.Centering);
    public static readonly StoppableWork PolarAlignment = new(ActivityNames.PolarAlignment);

    private CancellationTokenSource current;

    /// <summary>One of <see cref="ActivityNames"/>.</summary>
    public string Activity => activity;

    public bool IsRunning => Volatile.Read(ref current) != null;

    public async Task<T> RunAsync<T>(CancellationToken token, Func<CancellationToken, Task<T>> work)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        Volatile.Write(ref current, cancellation);
        try
        {
            return await work(cancellation.Token).ConfigureAwait(false);
        }
        finally
        {
            // Not if a newer one has begun beside a driver that hung
            Interlocked.CompareExchange(ref current, null, cancellation);
        }
    }

    public void Stop()
    {
        try
        {
            _ = Volatile.Read(ref current)?.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // Just ended
        }
    }
}
