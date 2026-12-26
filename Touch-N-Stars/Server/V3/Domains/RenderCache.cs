using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TouchNStars.Server.V3.Domains;

/// <summary>Too many others were to be rendered first.</summary>
internal sealed class RenderBusyException() : Exception("Too many other pictures are being rendered");

/// <summary>
/// Renders one picture after the other, as each takes several times the memory of the raw picture, and never the same one
/// twice. The last results stay for the next client.
/// </summary>
/// <param name="one">Lets one in at a time; shared by all who render.</param>
/// <param name="patience">How long a picture may wait for its turn, a minute unless a test says otherwise.</param>
internal sealed class RenderCache(SemaphoreSlim one, long maximumBytes, TimeSpan? patience = null)
{
    /// <summary>The web server does not notice that a client is gone. After this time none is still waiting.</summary>
    private readonly TimeSpan patience = patience ?? TimeSpan.FromMinutes(1);

    private readonly object gate = new();
    private readonly Dictionary<string, Task<byte[]>> running = new();

    /// <summary>The last used last.</summary>
    private readonly List<(string Key, byte[] Image)> finished = new();

    /// <param name="key">Everything the result depends on.</param>
    /// <param name="render">Fetches the raw picture itself: held by all who wait it would fill the memory.</param>
    public Task<byte[]> GetAsync(string key, Func<Task<byte[]>> render)
    {
        lock (gate)
        {
            int known = finished.FindIndex(entry => entry.Key == key);
            if (known >= 0)
            {
                (string, byte[] Image) entry = finished[known];
                finished.RemoveAt(known);
                finished.Add(entry);
                return Task.FromResult(entry.Image);
            }
            if (running.TryGetValue(key, out Task<byte[]> same)) return same;
            Task<byte[]> rendering = Task.Run(() => RenderAsync(key, render));
            running.Add(key, rendering);
            return rendering;
        }
    }

    private async Task<byte[]> RenderAsync(string key, Func<Task<byte[]>> render)
    {
        byte[] image = null;
        bool entered = false;
        try
        {
            entered = await one.WaitAsync(patience).ConfigureAwait(false);
            if (!entered) throw new RenderBusyException();
            return image = await render().ConfigureAwait(false);
        }
        finally
        {
            if (entered) one.Release();
            lock (gate)
            {
                running.Remove(key);
                if (image != null) finished.Add((key, image));
                while (finished.Sum(entry => (long)entry.Image.Length) > maximumBytes) finished.RemoveAt(0);
            }
        }
    }
}
