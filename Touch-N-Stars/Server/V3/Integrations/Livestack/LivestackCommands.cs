using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;

namespace TouchNStars.Server.V3.Integrations.Livestack;

/// <summary>
/// Starting and stopping Livestack, its pictures and the color combinations. It takes no pictures itself: every light and
/// snapshot NINA saves while it runs is stacked, whoever took it, so it keeps nobody from using the camera.
/// </summary>
internal sealed class LivestackCommands(
    Mediators nina, LivestackPlugin plugin, LivestackSource source, Jobs jobs, SemaphoreSlim oneRendering, TimeProvider time = null)
{
    private const string Area = "livestack";
    public const string ResetJob = Area + ".reset";
    public const string CombineJob = Area + ".combine";
    public const string RemoveJob = Area + ".removeCombination";

    /// <summary>Some twenty that fill a screen.</summary>
    private const long ImageBytes = 32 * 1024 * 1024;

    /// <summary>Less than what a client waits for its answer.</summary>
    internal static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(8);

    /// <summary>For the stacker to finish a frame of this target.</summary>
    internal static readonly TimeSpan StackerLimit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);

    /// <summary>The names Livestack gives the colors of a color camera.</summary>
    private static readonly string[] CameraColors = ["R_OSC", "G_OSC", "B_OSC"];

    private readonly TimeProvider time = time ?? TimeProvider.System;
    private readonly RenderCache rendered = new(oneRendering, ImageBytes);
    private readonly ForeignRead<LivestackRun> run = new(plugin.ReadRun, time ?? TimeProvider.System);
    private readonly ForeignRead<CommandResult> refusal = new(plugin.Refuse, time ?? TimeProvider.System);

    /// <summary>Does nothing if it runs already.</summary>
    public async Task<CommandResult> StartAsync()
    {
        if (await RefusePluginAsync().ConfigureAwait(false) is { } notUsable) return notUsable;
        LivestackRun now = await TryReadAsync().ConfigureAwait(false);
        if (now is { IsStopping: true }) return Jobs.Busy(Area, "Livestack is just stopping");
        if (now is { IsRunning: true }) return Devices.Done;
        return await SendAsync(plugin.SendStart(), after => after.IsRunning, "start").ConfigureAwait(false);
    }

    /// <summary>It still works off the frame it has begun; the topic tells when it has stopped.</summary>
    public async Task<CommandResult> StopAsync()
    {
        if (await RefusePluginAsync().ConfigureAwait(false) is { } notUsable) return notUsable;
        return await SendAsync(plugin.SendStop(), after => !after.IsRunning || after.IsStopping, "stop").ConfigureAwait(false);
    }

    /// <summary>A message nobody has taken is an error, and the only way to know is to look at the plugin.</summary>
    private async Task<CommandResult> SendAsync(Task sent, Func<LivestackRun, bool> hasWorked, string what)
    {
        long begin = time.GetTimestamp();
        while (true)
        {
            if (await TryReadAsync().ConfigureAwait(false) is { } now && hasWorked(now)) break;
            if (sent.IsFaulted) return CommandResult.Failed(500, $"{Area}.failed", sent.Exception.InnerException!.Message);
            if (time.GetElapsedTime(begin) >= AnswerLimit)
            {
                return CommandResult.Failed(500, $"{Area}.notResponding", $"Livestack did not {what}");
            }
            await Task.Delay(Interval, time).ConfigureAwait(false);
        }
        await source.RefreshAsync().ConfigureAwait(false);
        return Devices.Done;
    }

    /// <summary>Removes all stacks. Files Livestack has saved stay.</summary>
    public Task<CommandResult> ResetAsync() => StartJobAsync(ResetJob, async job =>
    {
        foreach (LivestackTab tab in (await ReadAsync().ConfigureAwait(false)).Tabs)
        {
            // Livestack may have removed it together with another one
            if (!await IsThereAsync(tab).ConfigureAwait(false)) continue;
            await RemoveAsync(tab, job.Token).ConfigureAwait(false);
        }
    });

    public Task<CommandResult> RemoveCombinationAsync(string target) => StartJobAsync(RemoveJob, async job =>
    {
        if (FindCombination(await ReadAsync().ConfigureAwait(false), target) is { } tab) await RemoveAsync(tab, job.Token).ConfigureAwait(false);
    }, now => FindCombination(now, target) == null ? NoSuchStack($"There is no color combination of {target}") : null);

    /// <summary>Replaces the one this target has.</summary>
    public Task<CommandResult> CombineAsync(string target, ColorFilters filters) => StartJobAsync(CombineJob,
        job => CombineAsync(target, filters, job.Token), now => FindMissing(now, target, filters));

    private async Task CombineAsync(string target, ColorFilters filters, CancellationToken token)
    {
        long begin = time.GetTimestamp();
        LivestackRun now;
        // Not in the middle of a frame
        while ((now = await ReadAsync().ConfigureAwait(false)).Tabs.Any(tab => tab.Target == target && tab.IsLocked))
        {
            if (time.GetElapsedTime(begin) >= StackerLimit) throw new JobFailedException($"{Area}.busy", "Livestack is still stacking a frame of this target");
            await Task.Delay(Interval, time, token).ConfigureAwait(false);
        }
        if (FindMissing(now, target, filters) is { } missing) throw new JobFailedException($"{Area}.noSuchStack", ((ErrorInfo)missing.Body).Message);

        bool areAligned = new[] { filters.Red, filters.Green, filters.Blue }.All(CameraColors.Contains);
        LivestackTab tab = plugin.Combine(nina.Profile, Find(now, target, filters.Red), Find(now, target, filters.Green), Find(now, target, filters.Blue), areAligned);
        await source.MakeColorAsync(tab, token).ConfigureAwait(false);
        if (tab.Image == null) throw new JobFailedException($"{Area}.combineFailed", "Livestack could not combine these stacks. The log of NINA says why");
        // Only now: the old one stays if this fails. Read again, as Livestack makes one itself with the first frame of a color camera
        while (FindCombination(await ReadAsync().ConfigureAwait(false), target) is { } old) await RemoveAsync(old, token).ConfigureAwait(false);
        plugin.Add(tab);
        // Livestack did not know of it yet while its picture was made, so it does not tell of the frames that came meanwhile
        now = await ReadAsync().ConfigureAwait(false);
        bool isOld = Find(now, target, filters.Red)?.Count != tab.RedCount || Find(now, target, filters.Green)?.Count != tab.GreenCount
            || Find(now, target, filters.Blue)?.Count != tab.BlueCount;
        if (isOld) await source.MakeColorAsync(tab, token).ConfigureAwait(false);
    }

    private static LivestackTab Find(LivestackRun now, string target, string filter) =>
        now.Tabs.FirstOrDefault(tab => !tab.IsColor && tab.Target == target && tab.Filter == filter);

    private static LivestackTab FindCombination(LivestackRun now, string target) => now.Tabs.FirstOrDefault(tab => tab.IsColor && tab.Target == target);

    private static CommandResult FindMissing(LivestackRun now, string target, ColorFilters filters) =>
        new[] { filters.Red, filters.Green, filters.Blue }.FirstOrDefault(filter => Find(now, target, filter) == null) is { } missing
            ? NoSuchStack($"There is no stack of {target} with the filter {missing}")
            : null;

    private static CommandResult NoSuchStack(string message) => CommandResult.Failed(409, $"{Area}.noSuchStack", message);

    private async Task RemoveAsync(LivestackTab tab, CancellationToken token)
    {
        await plugin.RemoveAsync(tab).WaitAsync(token).ConfigureAwait(false);
        // Its button does nothing while it is still busy with another tab
        if (await IsThereAsync(tab).ConfigureAwait(false)) throw new JobFailedException($"{Area}.failed", $"Livestack has not removed the stack {tab.Filter} of {tab.Target}");
    }

    private async Task<bool> IsThereAsync(LivestackTab tab) => (await ReadAsync().ConfigureAwait(false)).Tabs.Any(other => ReferenceEquals(other.Tab, tab.Tab));

    private async Task<CommandResult> StartJobAsync(string type, Func<JobContext, Task> work, Func<LivestackRun, CommandResult> refuse = null)
    {
        if (await RefusePluginAsync().ConfigureAwait(false) is { } notUsable) return notUsable;
        if (await TryReadAsync().ConfigureAwait(false) is not { } now) return NotResponding();
        return jobs.Start(new JobPlan(type, [Area], async job =>
        {
            await work(job).ConfigureAwait(false);
            await source.RefreshAsync().ConfigureAwait(false);
            return null;
        }) { Timeout = Timeout }, () => refuse?.Invoke(now));
    }

    /// <summary>Null if there is none, or a newer one has taken its place.</summary>
    public ImageContent FindImage(string id, int? maxDimension, int quality)
    {
        if (source.FindImage(id) == null) return null;
        string key = $"{id} {maxDimension} {quality}";
        // Asked for again when it is its turn: held by all who wait the pictures would fill the memory
        return new ImageContent($"\"{key.Replace(' ', '-')}\"", () => rendered.GetAsync(key,
            () => Task.FromResult(PictureRenderer.Encode(source.FindImage(id) ?? throw new FileNotFoundException(), maxDimension, quality))));
    }

    private Task<LivestackRun> ReadAsync() => run.RunAsync();

    /// <summary>Null if Livestack does not say.</summary>
    private async Task<LivestackRun> TryReadAsync()
    {
        try
        {
            return await ReadAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<CommandResult> RefusePluginAsync()
    {
        try
        {
            return await refusal.RunAsync().ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return NotResponding();
        }
    }

    private static CommandResult NotResponding() => CommandResult.Failed(500, $"{Area}.notResponding", "The plugin Livestack does not respond");
}
