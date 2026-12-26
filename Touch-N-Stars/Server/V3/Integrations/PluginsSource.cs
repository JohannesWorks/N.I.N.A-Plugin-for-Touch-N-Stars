using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Integrations;

/// <summary>The topic <c>plugins</c>: every plugin of others we have an adapter for, by name.</summary>
internal sealed class PluginsSource(IReadOnlyList<ForeignPlugin> plugins, LiveState state, Action<string> logWarning, TimeProvider time = null) : ITopicSource
{
    private readonly PollingSource polling = new("plugins", ReadAll(plugins, time ?? TimeProvider.System), state, logWarning, time);

    public void Start() => polling.Start();

    public void Dispose() => polling.Dispose();

    private static Func<Task<object>> ReadAll(IReadOnlyList<ForeignPlugin> plugins, TimeProvider time)
    {
        var reads = plugins.Select(plugin => (plugin.Name, Read: new ForeignRead<PluginInfo>(plugin.Read, time))).ToArray();
        // One that hangs must not hide what is known of the others
        var known = new PluginInfo[reads.Length];
        return async () =>
        {
            await Task.WhenAll(reads.Select(async (plugin, i) =>
            {
                Task<PluginInfo> read = plugin.Read.RunAsync();
                try
                {
                    known[i] = await read.ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    known[i] = new PluginInfo(true, known[i]?.Version, PluginInfo.Incompatible) { Message = ex.Message };
                }
            })).ConfigureAwait(false);
            return reads.Select((plugin, i) => (plugin.Name, Info: known[i])).ToDictionary(entry => entry.Name, entry => entry.Info);
        };
    }
}
