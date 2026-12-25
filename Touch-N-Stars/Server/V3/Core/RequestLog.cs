using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace TouchNStars.Server.V3.Core;

/// <summary>What a command answers: the HTTP status with the result, or with an <see cref="ErrorInfo"/>.</summary>
internal sealed record CommandResult(int Status, object Body)
{
    public static CommandResult Failed(int status, string code, string message) => new(status, new ErrorInfo(code, message));
}

/// <summary>
/// Executes every command once. A client that got no answer may send it again with the same requestId and gets the
/// first result, also while the command is still running.
/// </summary>
internal sealed class RequestLog(Action<string> logWarning)
{
    public const int Capacity = 1000;

    private readonly object gate = new();
    private readonly Dictionary<string, (string Command, Task<CommandResult> Result)> requests = new();
    private readonly Queue<string> oldestFirst = new();

    /// <param name="command">The command with everything that belongs to it, to recognize a reused requestId.</param>
    public Task<CommandResult> RunOnce(string requestId, string command, Func<Task<CommandResult>> run)
    {
        lock (gate)
        {
            if (requests.TryGetValue(requestId, out var known))
            {
                return known.Command == command
                    ? known.Result
                    : Task.FromResult(CommandResult.Failed(400, "request.invalid", "This requestId was used for a different command"));
            }

            // Not on this thread: the lock must not be held while NINA works
            Task<CommandResult> result = Task.Run(() => Guarded(command, run));
            requests.Add(requestId, (command, result));
            oldestFirst.Enqueue(requestId);
            if (oldestFirst.Count > Capacity) requests.Remove(oldestFirst.Dequeue());
            return result;
        }
    }

    private async Task<CommandResult> Guarded(string command, Func<Task<CommandResult>> run)
    {
        try
        {
            return await run().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logWarning($"v3: the command '{command}' failed: {ex}");
            return CommandResult.Failed(500, "server.unexpected", ex.Message);
        }
    }
}
