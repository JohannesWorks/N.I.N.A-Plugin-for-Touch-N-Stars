using System;
using System.Linq;
using System.Threading.Tasks;
using NINA.Equipment.Interfaces;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>Setting the switches. Not kept from anything by a running sequence, as in NINA.</summary>
internal sealed class SwitchCommands(Mediators nina, Jobs jobs)
{
    private const string Topic = "switch";
    private const string SetJob = Topic + ".set";

    /// <summary>NINA itself gives up after four of its polls.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    private bool IsConnected => nina.Switch.GetInfo()?.Connected == true;

    private IWritableSwitch[] Switches => nina.Switch.GetInfo()?.WritableSwitches?.ToArray() ?? [];

    /// <summary>A newer value for the same switch replaces the one before; other switches do not matter.</summary>
    public CommandResult Set(int id, double value) => jobs.Start(
        new JobPlan(SetJob, [$"{Topic}.{id}"], job => SetAsync(id, value, job)) { Timeout = Timeout, Replaces = [SetJob] }, () =>
        {
            if (!IsConnected) return Devices.NotConnected(Topic);
            IWritableSwitch target = Switches.FirstOrDefault(known => known.Id == id);
            if (target == null) return CommandResult.Failed(409, $"{Topic}.noSuchSwitch", $"There is no writable switch {id}");
            if (value < target.Minimum || value > target.Maximum)
            {
                return CommandResult.Failed(409, $"{Topic}.outOfRange", $"\"{target.Name}\" takes {target.Minimum} to {target.Maximum}");
            }
            return null;
        });

    private async Task<object> SetAsync(int id, double value, JobContext job)
    {
        int index = Array.FindIndex(Switches, known => known.Id == id);
        // NINA would only log it
        if (index < 0) throw new JobFailedException($"{Topic}.{(IsConnected ? "noSuchSwitch" : "notConnected")}", $"The switch {id} is gone");
        // By the position in the list: the newer call by id refuses a switch if a read-only one has the same id
#pragma warning disable CS0618
        await nina.Switch.SetSwitchValue((short)index, value, Devices.Progress(nina), job.Token).ConfigureAwait(false);
#pragma warning restore CS0618
        return null;
    }
}
