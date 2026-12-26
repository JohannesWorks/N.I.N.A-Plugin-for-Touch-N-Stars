using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using NINA.Profile.Interfaces;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>The <c>profile</c> topic: which one is active, and whether it has to be read again.</summary>
internal sealed record ProfileTopic(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("revision")] long Revision);

/// <summary>
/// Counts the changes of the active profile and of the list of profiles, whoever makes them. The poll brings many changes
/// in a row together.
/// </summary>
internal sealed class ProfileSource : ITopicSource
{
    private const string Topic = "profile";

    private readonly IProfileService profiles;
    private readonly Action<string> logWarning;
    private readonly PollingSource source;
    private readonly object gate = new();
    private IProfile followed;
    private ProfileTopic last;
    private long revision = 1;
    private long lastChange;
    private bool subscribed;
    private bool disposed;

    public ProfileSource(IProfileService profiles, LiveState state, Action<string> logWarning, TimeProvider time = null)
    {
        this.profiles = profiles;
        this.logWarning = logWarning;
        source = new PollingSource(Topic, () => Task.FromResult<object>(Read()), state, logWarning, time);
    }

    public long Revision => Interlocked.Read(ref revision);

    /// <summary>Since the last change of a value, whoever made it.</summary>
    public TimeSpan Unchanged => Interlocked.Read(ref lastChange) is var last and not 0 ? Stopwatch.GetElapsedTime(last) : TimeSpan.MaxValue;

    public void Start() => source.Start();

    private ProfileTopic Read()
    {
        lock (gate)
        {
            if (!subscribed && !disposed)
            {
                profiles.ProfileChanged += OnProfileChanged;
                profiles.Profiles.CollectionChanged += OnListChanged;
                subscribed = true;
            }
            Follow();
            var topic = new ProfileTopic(followed.Id, followed.Name, Revision);
            return last = topic == last ? last : topic;
        }
    }

    /// <summary>The caller holds the lock.</summary>
    private void Follow()
    {
        IProfile active = disposed ? null : profiles.ActiveProfile;
        if (ReferenceEquals(active, followed)) return;
        if (followed != null) followed.PropertyChanged -= OnValueChanged;
        followed = active;
        if (followed != null) followed.PropertyChanged += OnValueChanged;
    }

    private void OnProfileChanged(object sender, EventArgs e)
    {
        Interlocked.Increment(ref revision);
        // At once, or the first changes of the new one would go unnoticed
        lock (gate) Follow();
    }

    private void OnListChanged(object sender, NotifyCollectionChangedEventArgs e) => Interlocked.Increment(ref revision);

    private void OnValueChanged(object sender, PropertyChangedEventArgs e)
    {
        Interlocked.Exchange(ref lastChange, Stopwatch.GetTimestamp());
        Interlocked.Increment(ref revision);
    }

    public void Dispose()
    {
        source.Dispose();
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            Follow();
            if (!subscribed) return;
        }
        try
        {
            profiles.Profiles.CollectionChanged -= OnListChanged;
            profiles.ProfileChanged -= OnProfileChanged;
        }
        catch (Exception ex)
        {
            logWarning($"v3: the topic '{Topic}' could not be unregistered: {ex}");
        }
    }
}
