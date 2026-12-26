using System;
using System.Threading;
using System.Threading.Tasks;
using NINA.Equipment.Equipment.MyRotator;
using NINA.Equipment.Interfaces;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>Turning the rotator.</summary>
internal sealed class RotatorCommands(Mediators nina, Jobs jobs, DriverCalls drivers, OtherUsers others)
{
    private const string Topic = "rotator";
    private const string MoveJob = Topic + ".move";
    private const string MoveMechanicalJob = Topic + ".moveMechanical";

    /// <summary>NINA waits without end for a rotator that does not get there.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);

    /// <summary>A rotator runs on for a moment after the move that a new target replaces was halted.</summary>
    private static readonly TimeSpan ComesToRest = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan RestInterval = TimeSpan.FromMilliseconds(100);

    private static readonly TimeSpan ReverseInterval = TimeSpan.FromMilliseconds(250);
    private const int ReverseLooks = 12;

    private bool IsConnected => nina.Rotator.GetInfo()?.Connected == true;

    /// <summary>To a position on the sky, which NINA knows only once the rotator is synchronized.</summary>
    public CommandResult Move(float position) => Start(MoveJob, position, nina.Rotator.Move, info => info.Synced
        ? null
        : CommandResult.Failed(409, $"{Topic}.notSynced", "The position on the sky is not known until the rotator was synchronized by a plate solve"));

    public CommandResult MoveMechanical(float position) => Start(MoveMechanicalJob, position, nina.Rotator.MoveMechanical, _ => null);

    /// <summary>A newer target replaces the one before.</summary>
    private CommandResult Start(string type, float position, Func<float, CancellationToken, Task<float>> move, Func<RotatorInfo, CommandResult> check) =>
        jobs.Start(new JobPlan(type, [Topic], async job =>
        {
            // Two moves at once would leave NINA waiting for the first one without end
            for (long since = Environment.TickCount64; nina.Rotator.GetInfo().IsMoving && nina.Rotator.GetDevice() is IRotator { IsMoving: true };)
            {
                if (Environment.TickCount64 - since > ComesToRest.TotalMilliseconds)
                {
                    throw new JobFailedException($"{Topic}.busy", "The rotator is being moved by something else");
                }
                await Task.Delay(RestInterval, job.Token).ConfigureAwait(false);
            }
            float reached = await Devices.WhileConnected(Topic, () => IsConnected, () => move(position, job.Token)).ConfigureAwait(false);
            // NINA keeps a cancellation to itself, also one on the computer
            if (float.IsNaN(reached)) throw new OperationCanceledException();
            return new PositionResult(Math.Round(reached, 3));
        }) { Timeout = Timeout, Replaces = [MoveJob, MoveMechanicalJob] }, () =>
        {
            if (!IsConnected) return Devices.NotConnected(Topic);
            // Of what the plugin does only that counts which uses all devices, such as the shutdown at the end of the night
            return check(nina.Rotator.GetInfo()) ?? others.Refuse(Topic, RigDevices.None);
        });

    /// <summary>Stops every move, whoever started it.</summary>
    public Task<CommandResult> StopAsync()
    {
        jobs.CancelTypes(MoveJob, MoveMechanicalJob);
        return drivers.RunAsync(Topic, () =>
        {
            if (!IsConnected || nina.Rotator.GetDevice() is not IRotator rotator) return Task.FromResult(Devices.NotConnected(Topic));
            try
            {
                rotator.Halt();
            }
            finally
            {
                // NINA's own button ends the moves of everybody, but keeps the errors of the driver to itself
                NinaViewModel.Execute(nina.Rotator, "HaltCommand");
            }
            return Task.FromResult(Devices.Done);
        }, urgent: true);
    }

    /// <summary>Not with NINA's own button, which keeps the errors of the driver to itself.</summary>
    public Task<CommandResult> SetReverseAsync(bool enabled) => drivers.RunAsync(Topic, () => jobs.HoldAsync($"{Topic}.reverse", Topic, async () =>
    {
        if (!IsConnected || nina.Rotator.GetDevice() is not IRotator rotator) return Devices.NotConnected(Topic);
        if (!nina.Rotator.GetInfo().CanReverse) return Devices.NotSupported(Topic, "reverse its direction");
        if (others.Refuse(Topic, RigDevices.None) is { } refusal) return refusal;
        rotator.Reverse = enabled;
        // Some drivers of NINA only log an error, those of INDI answer a moment later
        for (int i = 0; rotator.Reverse != enabled; i++)
        {
            if (i == ReverseLooks) return CommandResult.Failed(500, $"{Topic}.failed", "The rotator did not change its direction");
            await Task.Delay(ReverseInterval).ConfigureAwait(false);
        }
        nina.Profile.ActiveProfile.RotatorSettings.Reverse2 = enabled;
        return Devices.Done;
    }));
}
