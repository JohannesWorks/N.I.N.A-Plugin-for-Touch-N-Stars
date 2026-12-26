using System;
using System.Collections.Generic;
using System.Linq;
using NINA.Core.Model.Equipment;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

internal sealed record FilterResult([property: JsonPropertyName("filter")] int Filter);

/// <summary>Changing the filter, and the list of filters in the profile. A filter is named by its position in the wheel.</summary>
internal sealed class FilterWheelCommands(Mediators nina, Jobs jobs, OtherUsers others)
{
    private const string Topic = "filterwheel";
    public const string ChangeFilterJob = Topic + ".changeFilter";

    /// <summary>NINA itself gives up after 5 minutes.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(6);

    private readonly object editing = new();

    private IList<FilterInfo> Filters => nina.Profile.ActiveProfile.FilterWheelSettings.FilterWheelFilters;

    public CommandResult ChangeFilter(int position)
    {
        // With offsets NINA moves the focuser along
        bool movesFocuser = nina.Profile.ActiveProfile.FocuserSettings?.UseFilterWheelOffsets == true;
        string[] uses = movesFocuser ? [Topic, "focuser"] : [Topic];
        return jobs.Start(new JobPlan(ChangeFilterJob, uses, job => ChangeAsync(position, job))
        {
            Timeout = Timeout,
            // One after the other, as in NINA: a wheel cannot be stopped halfway, and the last choice has to win
            WaitsFor = movesFocuser ? [ChangeFilterJob, FocuserCommands.MoveJob] : [ChangeFilterJob]
        }, () =>
        {
            if (!IsConnected) return Devices.NotConnected(Topic);
            if (Find(position) == null) return NoSuchFilter(position);
            return others.Refuse(Topic, RigDevices.FilterWheel);
        });
    }

    private bool IsConnected => nina.FilterWheel.GetInfo()?.Connected == true;

    private FilterInfo Find(int position) => Filters.ToArray().FirstOrDefault(filter => filter?.Position == position);

    private static CommandResult NoSuchFilter(int position) =>
        CommandResult.Failed(409, $"{Topic}.noSuchFilter", $"The profile has no filter {position}");

    private async Task<object> ChangeAsync(int position, JobContext job)
    {
        FilterInfo filter = Find(position) ?? throw new JobFailedException($"{Topic}.noSuchFilter", $"The profile has no filter {position}");
        FilterInfo reached = await nina.FilterWheel.ChangeFilter(filter, job.Token, Devices.Progress(nina)).ConfigureAwait(false);
        if (reached?.Position == position) return new FilterResult(position);

        // NINA does not throw if the wheel has no such position, was disconnected or did not get there in time
        job.Token.ThrowIfCancellationRequested();
        throw IsConnected
            ? new JobFailedException($"{Topic}.notReached", $"The wheel did not get to filter {position}")
            : Devices.ConnectionLost(Topic);
    }

    /// <summary>Adds one after the last position.</summary>
    public CommandResult AddFilter()
    {
        lock (editing)
        {
            int position = Filters.Select(filter => filter.Position + 1).DefaultIfEmpty(0).Max();
            Filters.Add(new FilterInfo($"Filter{position + 1}", 0, (short)position, -1, new BinningMode(1, 1), -1, -1));
            return new CommandResult(200, new FilterResult(position));
        }
    }

    /// <summary>Removes one; those behind it move up.</summary>
    public CommandResult RemoveFilter(int position)
    {
        lock (editing)
        {
            if (Find(position) is not { } filter) return NoSuchFilter(position);
            if (jobs.UserOf(Topic) is { } job) return Jobs.Busy(Topic, $"{job} is running");
            Filters.Remove(filter);
            foreach (FilterInfo later in Filters.Where(other => other.Position > position)) later.Position--;
            return Devices.Done;
        }
    }
}
