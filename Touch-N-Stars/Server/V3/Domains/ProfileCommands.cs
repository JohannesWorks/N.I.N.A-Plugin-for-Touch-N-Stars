using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using NINA.Core.Model;
using NINA.Profile;
using NINA.Profile.Interfaces;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

internal sealed record ProfileResult([property: JsonPropertyName("id")] Guid Id);

/// <summary>What was stored, as <c>GET /profile</c> shows it. Null for no filter or for what is left to the driver.</summary>
internal sealed record ProfileValue(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("value"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] object Value);

/// <summary>Reading and changing NINA's profiles.</summary>
internal sealed class ProfileCommands(Mediators nina, Jobs jobs, OtherUsers others, ProfileSource source, Action<string> logWarning)
{
    public const string Topic = "profile";
    public const string SwitchJob = Topic + ".switch";

    /// <summary>NINA loads a file and tells everybody, which then look for their devices. Far above that.</summary>
    private static readonly TimeSpan SwitchTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Less than what a client waits for its answer.</summary>
    private static readonly TimeSpan WaitForOthers = TimeSpan.FromSeconds(8);

    /// <summary>NINA saves one second after the last change, and drops what it has not saved when it switches.</summary>
    private static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(1.5);

    private static readonly TimeSpan SaveLimit = TimeSpan.FromSeconds(30);

    // NINA waits for its user interface while it tells of a change
    private readonly DriverCalls calls = new(logWarning, who: "NINA");

    /// <summary>One change at a time: a value must not go into a profile that is just being left.</summary>
    private readonly SemaphoreSlim changing = new(1, 1);

    /// <summary>The profile NINA is only half in, see <see cref="SwitchAsync"/>.</summary>
    private Guid? halfActive;

    private IProfileService Profiles => nina.Profile;

    public ProfileContent Read()
    {
        long revision = source.Revision;
        return new ProfileContent(Profiles.ActiveProfile, revision);
    }

    public ProfileList List() => new(Profiles.Profiles.ToArray().Select(ProfileEntry.From).ToArray());

    public HorizonPoints Horizon() => HorizonPoints.From(Profiles.ActiveProfile.AstrometrySettings.Horizon);

    public Task<CommandResult> SetValueAsync(string path, JsonElement value) => ChangeAsync(() =>
    {
        if (ProfileSetting.Find(Profiles.ActiveProfile, path) is not { } setting)
        {
            return CommandResult.Failed(404, $"{Topic}.noSuchSetting", $"The profile has no value \"{path}\" that can be set");
        }
        object converted;
        try
        {
            converted = setting.Convert(value);
        }
        catch (FormatException ex)
        {
            return CommandResult.Failed(400, "request.invalid", ex.Message);
        }
        return Store(path, setting, converted) ?? new CommandResult(200, new ProfileValue(path, setting.Value));
    });

    /// <summary>With the location and the horizon NINA has to tell others, which it only does this way.</summary>
    /// <returns>Null if it worked.</returns>
    private CommandResult Store(string path, ProfileSetting setting, object value)
    {
        switch (path)
        {
            case "AstrometrySettings-Latitude": Profiles.ChangeLatitude((double)value); break;
            case "AstrometrySettings-Longitude": Profiles.ChangeLongitude((double)value); break;
            case "AstrometrySettings-Elevation": Profiles.ChangeElevation((double)value); break;
            case "AstrometrySettings-HorizonFilePath": return StoreHorizon((string)value);
            // NINA watches these two folders and ends itself with an error that nobody catches if there is none
            case "SequenceSettings-SequencerTargetsFolder" or "SequenceSettings-SequencerTemplatesFolder" when !Directory.Exists((string)value):
                return CommandResult.Failed(409, $"{Topic}.folderNotFound", "The folder does not exist");
            default: setting.Set(value); break;
        }
        return null;
    }

    private CommandResult StoreHorizon(string file)
    {
        // NINA would drop the present horizon and only show a message
        if (!string.IsNullOrWhiteSpace(file))
        {
            try
            {
                CustomHorizon.FromFilePath(file);
            }
            catch (Exception ex)
            {
                return CommandResult.Failed(409, $"{Topic}.horizonNotLoaded", ex.Message);
            }
        }
        Profiles.ChangeHorizon(file);
        return null;
    }

    /// <summary>A new one with NINA's defaults.</summary>
    public Task<CommandResult> AddAsync() => ChangeAsync(() => Added(() =>
    {
        Profiles.Add();
        return true;
    }));

    public Task<CommandResult> CloneAsync(Guid id) => ChangeAsync(() =>
        Find(id) is { } profile ? Added(() => Profiles.Clone(profile)) : NotFound());

    /// <summary>NINA does not say which one it has added.</summary>
    private CommandResult Added(Func<bool> add)
    {
        HashSet<Guid> before = Profiles.Profiles.ToArray().Select(profile => profile.Id).ToHashSet();
        if (!add()) return InUse();
        ProfileMeta added = Profiles.Profiles.ToArray().LastOrDefault(profile => !before.Contains(profile.Id));
        return added == null
            ? CommandResult.Failed(500, $"{Topic}.failed", "NINA has not added a profile")
            : new CommandResult(200, new ProfileResult(added.Id));
    }

    public Task<CommandResult> RemoveAsync(Guid id) => ChangeAsync(() =>
    {
        if (Find(id) is not { } profile) return NotFound();
        if (Profiles.ActiveProfile.Id == id) return CommandResult.Failed(409, $"{Topic}.isActive", "The active profile cannot be removed");
        return Profiles.RemoveProfile(profile) ? Devices.Done : InUse();
    });

    public CommandResult Switch(Guid id) => jobs.Start(
        new JobPlan(SwitchJob, [Topic], job => SwitchAsync(id, job)) { Timeout = SwitchTimeout, CanCancel = false }, () =>
        {
            if (Find(id) == null) return NotFound();
            if (nina.Sequence?.IsAdvancedSequenceRunning() == true || NinaViewModel.IsSimpleSequenceRunning(nina.Sequence))
            {
                return Jobs.Busy(Topic, "A sequence is running");
            }
            if (jobs.Running(except: SwitchJob) is { } running) return Jobs.Busy(Topic, $"{running} is running");
            return others.Refuse(Topic, RigDevices.All);
        });

    private async Task<object> SwitchAsync(Guid id, JobContext job)
    {
        await changing.WaitAsync(job.Token).ConfigureAwait(false);
        try
        {
            if (Profiles.ActiveProfile.Id == id) return halfActive == id ? throw HalfActive() : new ProfileResult(id);
            await WaitUntilSavedAsync(job.Token).ConfigureAwait(false);
            ProfileMeta profile = Find(id) ?? throw new JobFailedException($"{Topic}.notFound", "The profile is gone");
            // NINA logs the reason, but does not tell it
            if (!Profiles.SelectProfile(profile))
            {
                if (Profiles.ActiveProfile.Id == id)
                {
                    halfActive = id;
                    throw HalfActive();
                }
                throw new JobFailedException($"{Topic}.notLoaded", "NINA could not load the profile. It may be open in another NINA, or its file is damaged");
            }
            halfActive = null;
            return new ProfileResult(id);
        }
        finally
        {
            changing.Release();
        }
    }

    private async Task WaitUntilSavedAsync(CancellationToken token)
    {
        var waiting = Stopwatch.StartNew();
        while (SaveDelay - source.Unchanged is { Ticks: > 0 } rest)
        {
            if (waiting.Elapsed > SaveLimit) throw new JobFailedException($"{Topic}.busy", "The profile is being changed all the time");
            await Task.Delay(rest, token).ConfigureAwait(false);
        }
    }

    /// <summary>A part of NINA threw when it was told of the new profile. NINA does not save changes of it then.</summary>
    private static JobFailedException HalfActive() => new($"{Topic}.failed",
        "NINA has switched the profile, but not all of its parts have followed, and changes are not saved. Restart NINA");

    private ProfileMeta Find(Guid id) => Profiles.Profiles.ToArray().FirstOrDefault(profile => profile.Id == id);

    private static CommandResult NotFound() => CommandResult.Failed(404, $"{Topic}.notFound", "There is no such profile");

    private static CommandResult InUse() => CommandResult.Failed(409, $"{Topic}.inUse", "The profile is open in another NINA");

    private Task<CommandResult> ChangeAsync(Func<CommandResult> change) => calls.RunAsync(Topic, async () =>
    {
        if (!await changing.WaitAsync(WaitForOthers).ConfigureAwait(false)) return Jobs.Busy(Topic, "The profile is being changed");
        try
        {
            return change();
        }
        finally
        {
            changing.Release();
        }
    });
}
