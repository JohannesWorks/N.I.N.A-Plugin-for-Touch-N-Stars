using System;
using System.Collections.Generic;
using System.Linq;
using NINA.Core.Model.Equipment;
using NINA.Equipment.Equipment.MyFilterWheel;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Profile.Interfaces;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>The <c>filterwheel</c> topic.</summary>
/// <param name="filters">The filters of the active profile, which are there without a filter wheel too.</param>
internal sealed class FilterWheelTopic(FilterWheelInfo info, IEnumerable<FilterInfo> filters) : DeviceTopic(info, info.SupportedActions)
{
    public bool IsMoving { get; } = info.IsMoving;

    /// <summary>Null and therefore left out while unknown: not connected, or on the way between two filters.</summary>
    public Filter SelectedFilter { get; } = info.Connected && info.SelectedFilter is { } filter ? new Filter(filter.Name, filter.Position) : null;

    public IReadOnlyList<Filter> AvailableFilters { get; } = Copy(filters);

    internal sealed record Filter(string Name, int Id);

    /// <summary>
    /// The user interface may change the list during the copy. One that grew makes ToArray throw, one that shrank leaves
    /// null at the end. Either is over at once, so the next attempt succeeds.
    /// </summary>
    private static Filter[] Copy(IEnumerable<FilterInfo> filters)
    {
        const int attempts = 5;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return filters.ToArray().Select(f => new Filter(f.Name, f.Position)).ToArray();
            }
            catch (Exception ex) when (attempt < attempts && ex is ArgumentException or NullReferenceException)
            {
                // Once more
            }
        }
    }
}

/// <summary>Feeds the <c>filterwheel</c> topic, also when only the filters in the profile change.</summary>
internal sealed class FilterWheelSource : TopicSource<FilterWheelInfo>, IFilterWheelConsumer
{
    private readonly IFilterWheelMediator filterWheel;
    private readonly IProfileService profile;
    private readonly PropertyWatch filters;

    public FilterWheelSource(IFilterWheelMediator filterWheel, IProfileService profile, LiveState state, Action<string> logWarning)
        : base("filterwheel", state, logWarning)
    {
        this.filterWheel = filterWheel;
        this.profile = profile;
        // Raised for changes of the list and of every filter in it
        filters = new PropertyWatch(nameof(IFilterWheelSettings.FilterWheelFilters), Refresh);
    }

    protected override void Register()
    {
        profile.ProfileChanged += OnProfileChanged;
        filterWheel.RegisterConsumer(this);
    }

    protected override void Unregister()
    {
        filterWheel.RemoveConsumer(this);
        profile.ProfileChanged -= OnProfileChanged;
        filters.Follow(null);
    }

    protected override object Read(FilterWheelInfo info)
    {
        IFilterWheelSettings settings = profile.ActiveProfile.FilterWheelSettings;
        filters.Follow(settings);
        return new FilterWheelTopic(info, settings.FilterWheelFilters);
    }

    private void OnProfileChanged(object sender, EventArgs e) => Refresh();
}
