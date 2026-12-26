using System;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using NINA.Equipment.Equipment.MyFlatDevice;
using NINA.Equipment.Interfaces;
using TouchNStars.Server.Services;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

internal sealed record BrightnessResult([property: JsonPropertyName("brightness")] int Brightness);

/// <summary>Light and cover of the flat panel. The cover closes in front of the telescope.</summary>
internal sealed class FlatDeviceCommands(Mediators nina, Jobs jobs, OtherUsers others)
{
    private const string Topic = "flatdevice";
    public const string OpenJob = Topic + ".open";
    public const string CloseJob = Topic + ".close";
    public const string LightJob = Topic + ".light";
    public const string BrightnessJob = Topic + ".brightness";

    /// <summary>Light and cover do not get in each other's way.</summary>
    public const string Light = Topic + ".light";

    /// <summary>The slowest drivers give up after two minutes; NINA then waits as long as the profile says.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    /// <summary>NINA asks the device every few seconds. As long as the shutdown at the end of the night waits.</summary>
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan LookInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>Every question goes to the device, which often hangs on a slow serial port.</summary>
    private static readonly TimeSpan AskInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>The last question to the driver. While it hangs there is no other: each would take another thread.</summary>
    private Task<CoverState> asking = Task.FromResult(CoverState.Unknown);

    private FlatDeviceInfo Info => nina.FlatDevice.GetInfo();

    private bool IsConnected => Info?.Connected == true;

    public CommandResult Open() => MoveCover(OpenJob, replaces: CloseJob, job => StoppableWork.CoverOpening.RunAsync(job.Token, token =>
    {
        // While it waited for the end of a closing, the shutdown at the end of the night could not see it
        others.ThrowIfBusy(Topic, RigDevices.FlatPanel);
        return ReachAsync(CoverState.Open, nina.FlatDevice.OpenCover, token);
    }));

    public CommandResult Close() => MoveCover(CloseJob, replaces: OpenJob, job =>
    {
        // One from before a restart of this server is no job any more
        StoppableWork.CoverOpening.Stop();
        return ReachAsync(CoverState.Closed, nina.FlatDevice.CloseCover, job.Token);
    });

    /// <summary>NINA itself would open and close at the same time.</summary>
    private CommandResult MoveCover(string type, string replaces, Func<JobContext, Task<object>> move) => jobs.Start(
        new JobPlan(type, [Topic], move) { Timeout = Timeout, Replaces = [replaces] },
        () => Refuse(info => info.SupportsOpenClose ? null : Devices.NotSupported(Topic, "move a cover")));

    private async Task<object> ReachAsync(
        CoverState target, Func<IProgress<NINA.Core.Model.ApplicationStatus>, CancellationToken, Task> move, CancellationToken token)
    {
        // NINA returns without a word when the driver fails, the cover gets stuck, the connection is lost or it is canceled
        await move(Devices.Progress(nina), token).ConfigureAwait(false);
        CoverState? last = null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(SettleTime);
        try
        {
            while (IsConnected)
            {
                last = await AskCoverAsync(limit.Token).ConfigureAwait(false);
                if (last == target) return null;
                await Task.Delay(AskInterval, limit.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
        }
        if (!IsConnected) throw Devices.ConnectionLost(Topic);
        throw new JobFailedException($"{Topic}.notReached", last == null ? "The driver does not say where the cover is" : $"The cover stopped at {last}");
    }

    /// <summary>
    /// NINA's info may be older than the command, so only the driver itself knows whether the cover has got there.
    /// Null if it could not say.
    /// </summary>
    private async Task<CoverState?> AskCoverAsync(CancellationToken token)
    {
        try
        {
            if (!asking.IsCompleted) await asking.WaitAsync(token).ConfigureAwait(false);
            if (nina.FlatDevice.GetDevice() is not IFlatDevice device) return null;
            asking = Task.Run(() => device.CoverState, CancellationToken.None);
            return await asking.WaitAsync(token).ConfigureAwait(false);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>One after the other with the brightness: both are the same value for many drivers, and the last one has to win.</summary>
    public CommandResult SetLight(bool on) => SetLight(LightJob, async job =>
    {
        await nina.FlatDevice.ToggleLight(on, Devices.Progress(nina), job.Token).ConfigureAwait(false);
        await VerifyAsync(info => info.LightOn == on, () => $"The light is still {(on ? "off" : "on")}", job.Token).ConfigureAwait(false);
        return null;
    });

    public CommandResult SetBrightness(int brightness) => SetLight(BrightnessJob, async job =>
    {
        int before = Info.Brightness;
        await nina.FlatDevice.SetBrightness(brightness, Devices.Progress(nina), job.Token).ConfigureAwait(false);
        // Some drivers round it, so any change will do; the result says what it is now
        await VerifyAsync(info => info.Brightness == brightness || info.Brightness != before, () => $"The brightness is still {before}", job.Token).ConfigureAwait(false);
        return new BrightnessResult(Info.Brightness);
    }, info =>
    {
        // NINA would take the nearest one without a word. 0 switches the light off
        int minimum = Math.Max(1, info.MinBrightness);
        return brightness == 0 || (brightness >= minimum && brightness <= info.MaxBrightness)
            ? null
            : CommandResult.Failed(409, $"{Topic}.outOfRange", $"The panel takes 0 and {minimum} to {info.MaxBrightness}");
    });

    private CommandResult SetLight(string type, Func<JobContext, Task<object>> set, Func<FlatDeviceInfo, CommandResult> refuse = null) => jobs.Start(
        new JobPlan(type, [Light], set) { Timeout = Timeout, Replaces = [type], WaitsFor = [LightJob, BrightnessJob] },
        () => Refuse(info => info.SupportsOnOff ? refuse?.Invoke(info) : Devices.NotSupported(Topic, "switch a light")));

    private CommandResult Refuse(Func<FlatDeviceInfo, CommandResult> refuse) =>
        !IsConnected ? Devices.NotConnected(Topic) : refuse(Info) ?? others.Refuse(Topic, RigDevices.FlatPanel);

    private async Task VerifyAsync(Func<FlatDeviceInfo, bool> isReached, Func<string> message, CancellationToken token)
    {
        if (await BecomesAsync(isReached, token).ConfigureAwait(false)) return;
        // NINA says yes whatever the driver did
        throw IsConnected ? new JobFailedException($"{Topic}.notReached", message()) : Devices.ConnectionLost(Topic);
    }

    private async Task<bool> BecomesAsync(Func<FlatDeviceInfo, bool> isReached, CancellationToken token)
    {
        for (int looks = (int)(SettleTime / LookInterval); looks > 0 && IsConnected; looks--)
        {
            if (isReached(Info)) return true;
            await Task.Delay(LookInterval, token).ConfigureAwait(false);
        }
        return false;
    }
}
