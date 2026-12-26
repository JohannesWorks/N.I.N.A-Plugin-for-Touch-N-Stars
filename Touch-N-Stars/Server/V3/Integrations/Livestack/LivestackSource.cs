using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Integrations.Livestack;

/// <summary>The topic <c>livestack</c>.</summary>
internal sealed record LivestackTopic(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("targets")] IReadOnlyList<StackedTarget> Targets)
{
    /// <summary>See the topic <c>plugins</c>.</summary>
    public const string NotAvailable = "notAvailable";
    public const string Stopped = "stopped";
    public const string Running = "running";

    /// <summary>It works off the frame it has begun.</summary>
    public const string Stopping = "stopping";
}

/// <param name="Suggested">The filters for a color combination, as Livestack's own assistant would choose them.</param>
internal sealed record StackedTarget(
    [property: JsonPropertyName("target")] string Target,
    [property: JsonPropertyName("stacks")] IReadOnlyList<StackInfo> Stacks,
    [property: JsonPropertyName("suggested")] ColorFilters Suggested);

internal sealed record ColorFilters(
    [property: JsonPropertyName("red")] string Red, [property: JsonPropertyName("green")] string Green, [property: JsonPropertyName("blue")] string Blue);

/// <param name="ImageId">Another one whenever the picture is another one. Null as long as there is none.</param>
internal sealed record StackInfo(
    [property: JsonPropertyName("filter")] string Filter,
    [property: JsonPropertyName("isColor")] bool IsColor,
    [property: JsonPropertyName("imageId")] string ImageId)
{
    /// <summary>Of one filter.</summary>
    [JsonPropertyName("count")] public int? Count { get; init; }

    // Of a color combination
    [JsonPropertyName("redCount")] public int? RedCount { get; init; }
    [JsonPropertyName("greenCount")] public int? GreenCount { get; init; }
    [JsonPropertyName("blueCount")] public int? BlueCount { get; init; }
}

/// <summary>
/// The topic <c>livestack</c>, whoever started it. It also has Livestack make the picture of a color combination again:
/// some versions only do so while its tab is in front in NINA.
/// </summary>
internal sealed class LivestackSource : ITopicSource
{
    /// <summary>What we remember of a tab.</summary>
    private sealed class Known
    {
        public BitmapSource Image;
        public string ImageId;

        /// <summary>For how many reads in a row a color combination has waited for a new picture.</summary>
        public int Waiting;

        /// <summary>The frames in its stacks when we last had the picture made, so that one that fails is not tried forever.</summary>
        public int TriedWith = -1;
    }

    /// <summary>Livestack may just be about to do it itself.</summary>
    private const int ReadsBeforeRefresh = 2;

    private static readonly TimeSpan RefreshLimit = TimeSpan.FromMinutes(5);

    private readonly LivestackPlugin plugin;
    private readonly Action<string> logWarning;
    private readonly string session;
    private readonly PollingSource polling;
    private readonly SemaphoreSlim makingColor = new(1, 1);

    /// <summary>By the object of Livestack. Replaced with every read, never changed.</summary>
    private volatile IReadOnlyDictionary<object, Known> known = new Dictionary<object, Known>();
    private int lastImage;

    public LivestackSource(LivestackPlugin plugin, LiveState state, Action<string> logWarning, TimeProvider time = null)
    {
        this.plugin = plugin;
        this.logWarning = logWarning;
        session = state.Session;
        var read = new ForeignRead<LivestackTopic>(Read, time ?? TimeProvider.System);
        polling = new PollingSource("livestack", async () => await read.RunAsync().ConfigureAwait(false), state, logWarning, time);
    }

    public void Start() => polling.Start();

    public void Dispose() => polling.Dispose();

    public Task RefreshAsync() => polling.RefreshAsync();

    /// <summary>Null if there is none, or a newer one has taken its place.</summary>
    public BitmapSource FindImage(string id) => known.Values.FirstOrDefault(tab => tab.ImageId == id)?.Image;

    /// <summary>One picture in color at a time: it takes several times the memory of the stacks, and Livestack does not check it.</summary>
    public async Task MakeColorAsync(LivestackTab tab, CancellationToken token)
    {
        await makingColor.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await tab.RefreshAsync(token).WaitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            makingColor.Release();
        }
    }

    private LivestackTopic Read()
    {
        if (!plugin.Read().IsUsable)
        {
            known = new Dictionary<object, Known>();
            return new LivestackTopic(LivestackTopic.NotAvailable, []);
        }

        LivestackRun run = plugin.ReadRun();
        var now = new Dictionary<object, Known>(ReferenceEqualityComparer.Instance);
        var targets = new List<StackedTarget>();
        foreach (IGrouping<string, LivestackTab> target in run.Tabs.GroupBy(tab => tab.Target))
        {
            StackInfo[] stacks = target.Select(tab => ReadStack(tab, now)).ToArray();
            targets.Add(new StackedTarget(target.Key, stacks, Suggest(stacks)));
            RefreshColor(target.ToArray(), now);
        }
        known = now;
        return new LivestackTopic(run.IsStopping ? LivestackTopic.Stopping : run.IsRunning ? LivestackTopic.Running : LivestackTopic.Stopped, targets);
    }

    private StackInfo ReadStack(LivestackTab tab, Dictionary<object, Known> now)
    {
        Known entry = now[tab.Tab] = known.GetValueOrDefault(tab.Tab) ?? new Known();
        // The counts first: a picture that is newer than they are is told of again with the next read
        var stack = new StackInfo(tab.Filter, tab.IsColor, null);
        stack = tab.IsColor
            ? stack with { RedCount = tab.RedCount, GreenCount = tab.GreenCount, BlueCount = tab.BlueCount }
            : stack with { Count = tab.Count };
        BitmapSource image = tab.Image;
        if (!ReferenceEquals(image, entry.Image))
        {
            // Not changed in place: whoever looks for a picture would find the wrong one
            now[tab.Tab] = entry = new Known
            {
                Image = image, ImageId = image == null ? null : $"{session}-{++lastImage}", Waiting = entry.Waiting, TriedWith = entry.TriedWith
            };
        }
        return stack with { ImageId = entry.ImageId };
    }

    private static ColorFilters Suggest(StackInfo[] stacks)
    {
        string[] filters = stacks.Where(stack => !stack.IsColor).Select(stack => stack.Filter).ToArray();
        (string red, string green, string blue) = ColorCombinationDefaults.Suggest(filters);
        return red == null ? null : new ColorFilters(red, green, blue);
    }

    private void RefreshColor(LivestackTab[] tabs, Dictionary<object, Known> now)
    {
        if (tabs.FirstOrDefault(tab => tab.IsColor) is not { } color) return;
        Known entry = now[color.Tab];
        int frames = tabs.Where(tab => !tab.IsColor).Sum(tab => tab.Count);
        if (!color.NeedsRefresh || entry.TriedWith == frames || tabs.Any(tab => tab.IsLocked))
        {
            entry.Waiting = 0;
            return;
        }
        if (++entry.Waiting < ReadsBeforeRefresh || makingColor.CurrentCount == 0) return;
        entry.Waiting = 0;
        entry.TriedWith = frames;
        _ = Task.Run(async () =>
        {
            using var limit = new CancellationTokenSource(RefreshLimit);
            try
            {
                await MakeColorAsync(color, limit.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logWarning($"v3: the color combination of {color.Target} could not be made: {ex.Message}");
            }
        });
    }
}
