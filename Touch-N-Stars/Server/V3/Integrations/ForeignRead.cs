using System;
using System.Threading.Tasks;

namespace TouchNStars.Server.V3.Integrations;

/// <summary>
/// Asks foreign code for something, one call at a time and with a limit: code that hangs costs one thread and nobody else.
/// Throws a <see cref="TimeoutException"/> while it does.
/// </summary>
internal sealed class ForeignRead<T>(Func<T> read, TimeProvider time)
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    private readonly object gate = new();
    private Task<T> running;

    public Task<T> RunAsync()
    {
        lock (gate)
        {
            if (running is not { IsCompleted: false }) running = Task.Run(read);
            return running.WaitAsync(Limit, time);
        }
    }
}
