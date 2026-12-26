using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NINA.Equipment.Interfaces.Mediator;

namespace TouchNStars.Server.V3.Domains;

/// <summary>
/// NINA's mount for one job: everything as it is, but nothing is sent to the mount any more once the job was told to stop.
/// NINA's centering does not look at that between a sync and the next slew.
/// </summary>
/// <remarks><see cref="Send"/> gets every command on its way: it may refuse it and check what has become of it.</remarks>
internal class MountCalls : DispatchProxy
{
    public delegate Task<bool> Send(string command, object[] args, Func<Task<bool>> call);

    private ITelescopeMediator telescope;
    private Send send;
    private CancellationToken token;
    private int underWay;

    public static ITelescopeMediator Of(ITelescopeMediator telescope, Send send, CancellationToken token)
    {
        ITelescopeMediator proxy = Create<ITelescopeMediator, MountCalls>();
        var calls = (MountCalls)(object)proxy;
        calls.telescope = telescope;
        calls.send = send;
        calls.token = token;
        return proxy;
    }

    /// <summary>Whether NINA has not returned from a command yet, so that a movement may still begin.</summary>
    public bool IsUnderWay => Volatile.Read(ref underWay) > 0;

    // Everything that moves the mount, or tells it where it is, has this type and nothing else has
    protected override object Invoke(MethodInfo method, object[] args) =>
        method.ReturnType == typeof(Task<bool>) ? SendAsync(method, args) : Forward(method, args);

    private async Task<bool> SendAsync(MethodInfo method, object[] args)
    {
        // Counted before the check: a stop then either is seen here or sees this
        Interlocked.Increment(ref underWay);
        try
        {
            token.ThrowIfCancellationRequested();
            return await send(method.Name, args, () => (Task<bool>)Forward(method, args)).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref underWay);
        }
    }

    private object Forward(MethodInfo method, object[] args) => method.Invoke(telescope, BindingFlags.DoNotWrapExceptions, null, args, null);
}
