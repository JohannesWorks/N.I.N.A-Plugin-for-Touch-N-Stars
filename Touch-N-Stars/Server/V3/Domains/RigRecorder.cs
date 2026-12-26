#region "copyright"

/*
    Copyright © 2026 Christian Palm (christian@palm-family.de)
    This Source Code Form is subject to the terms of the Mozilla Public
    License, v. 2.0. If a copy of the MPL was not distributed with this
    file, You can obtain one at http://mozilla.org/MPL/2.0/.
*/

#endregion "copyright"

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using NINA.Astrometry;
using NINA.Core.Interfaces;
using NINA.Equipment.Equipment;
using NINA.Equipment.Equipment.MyFocuser;
using NINA.Equipment.Equipment.MyGuider;
using NINA.Equipment.Equipment.MyGuider.PHD2.PhdEvents;
using NINA.Equipment.Equipment.MyTelescope;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Equipment.Interfaces.ViewModel;
using OxyPlot;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>Something that happened, named as in the ninaAPI.</summary>
internal sealed record RigEvent([property: JsonPropertyName("id")] long Id, string Event, DateTime Time)
{
    /// <summary>Only with <c>GUIDER-STATE</c>.</summary>
    public string State { get; init; }

    /// <summary>Only with <c>MOUNT-SLEWED</c>.</summary>
    public SlewTarget To { get; init; }
}

internal sealed record SlewTarget(string RAString, string DecString)
{
    public static SlewTarget From(Coordinates target) => target == null ? null : new(target.RAString, target.DecString);
}

/// <summary>One step of the guider. The last three only come from PHD2.</summary>
internal sealed record GuideStepEntry(
    [property: JsonPropertyName("id")] long Id, DateTime Time, double RADistanceRaw, double DECDistanceRaw, double RADuration, double DECDuration,
    double? SNR, double? StarMass, double? HFD);

/// <summary>
/// Writes down what happens to the rig, for the clients that were not there: connections, what mount, guider and autofocus
/// did, and every guide step. Which events there are, and when, as in the ninaAPI, where this is taken from.
/// </summary>
internal sealed class RigRecorder : ITopicSource, ITelescopeConsumer, IFocuserConsumer, IGuiderConsumer
{
    public const int MaximumEvents = 10000;

    /// <summary>About 14 hours with one a second.</summary>
    public const int MaximumGuideSteps = 50000;

    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(1);

    private sealed record Subscription(Action Add, Action Remove);

    private readonly Mediators nina;
    private readonly INinaLog log;
    private readonly Action<string> logWarning;
    private readonly TimeProvider time;
    private readonly PropertyWatch guiderStateWatch;
    private readonly object gate = new();
    private readonly List<Subscription> waiting = new();
    private readonly List<Subscription> active = new();
    private ITimer retry;
    private bool disposed;
    private string guiderState;
    private bool slewing;
    private bool tracking;

    public RigRecorder(Mediators nina, INinaLog log, Action<string> logWarning, TimeProvider time = null)
    {
        this.nina = nina;
        this.log = log;
        this.logWarning = logWarning;
        this.time = time ?? TimeProvider.System;
        guiderStateWatch = new PropertyWatch(nameof(IGuider.State), ReadGuiderState);
        waiting.AddRange(Subscriptions());
    }

    public History<RigEvent> Events { get; } = new(MaximumEvents);
    public History<GuideStepEntry> GuideSteps { get; } = new(MaximumGuideSteps);

    public void Start()
    {
        lock (gate)
        {
            if (!disposed) retry = time.CreateTimer(_ => Subscribe(), null, TimeSpan.Zero, RetryInterval);
        }
    }

    /// <summary>Most mediators throw as long as NINA has not created the part behind them.</summary>
    private void Subscribe()
    {
        lock (gate)
        {
            if (disposed) return;
            foreach (Subscription subscription in waiting.ToArray())
            {
                try
                {
                    subscription.Add();
                }
                catch (Exception)
                {
                    continue;
                }
                waiting.Remove(subscription);
                active.Add(subscription);
            }
            if (waiting.Count == 0) retry.Dispose();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            // NINA may dispose it as a consumer as well
            if (disposed) return;
            disposed = true;
            retry?.Dispose();
            guiderStateWatch.Follow(null);
        }
        foreach (Subscription subscription in active)
        {
            try
            {
                subscription.Remove();
            }
            catch (Exception ex)
            {
                logWarning($"v3: the recorder could not leave an event: {ex}");
            }
        }
    }

    private IEnumerable<Subscription> Subscriptions()
    {
        var logEvents = new LogEvents((name, at) => Record(name, at));
        List<Subscription> all =
        [
            new(() => log.Logged += logEvents.Logged, () => log.Logged -= logEvents.Logged),
            .. Connections(nina.Camera, "CAMERA"),
            .. Connections(nina.Telescope, "MOUNT"),
            .. Connections(nina.Focuser, "FOCUSER"),
            .. Connections(nina.FilterWheel, "FILTERWHEEL"),
            .. Connections(nina.Rotator, "ROTATOR"),
            .. Connections(nina.Dome, "DOME"),
            .. Connections(nina.Switch, "SWITCH"),
            .. Connections(nina.FlatDevice, "FLAT"),
            .. Connections(nina.WeatherData, "WEATHER"),
            .. Connections(nina.SafetyMonitor, "SAFETY"),
            .. Connections(nina.Guider, "GUIDER"),
            .. Connections(Platform.V3Platform.GuideCamera(nina), "GUIDECAMERA")
        ];
        if (nina.Telescope is { } mount)
        {
            Func<object, EventArgs, Task> parked = On("MOUNT-PARKED"), unparked = On("MOUNT-UNPARKED");
            // Wrapped, not assigned: a handler of another delegate type makes every later subscription of another plugin fail
            Func<object, EventArgs, Task> before = On("MOUNT-BEFORE-FLIP"), after = On("MOUNT-AFTER-FLIP");
            Func<object, BeforeMeridianFlipEventArgs, Task> beforeFlip = (sender, e) => before(sender, e);
            Func<object, AfterMeridianFlipEventArgs, Task> afterFlip = (sender, e) => after(sender, e);
            all.Add(new(() => mount.Parked += parked, () => mount.Parked -= parked));
            all.Add(new(() => mount.Unparked += unparked, () => mount.Unparked -= unparked));
            all.Add(new(() => mount.BeforeMeridianFlip += beforeFlip, () => mount.BeforeMeridianFlip -= beforeFlip));
            all.Add(new(() => mount.AfterMeridianFlip += afterFlip, () => mount.AfterMeridianFlip -= afterFlip));
            all.Add(new(() => mount.Slewed += OnSlewed, () => mount.Slewed -= OnSlewed));
            all.Add(new(() => mount.RegisterConsumer(this), () => mount.RemoveConsumer(this)));
        }
        if (nina.Focuser is { } focuser) all.Add(new(() => focuser.RegisterConsumer(this), () => focuser.RemoveConsumer(this)));
        if (nina.Guider is { } guider)
        {
            Func<object, EventArgs, Task> started = On("GUIDER-START"), stopped = On("GUIDER-STOP"), dithered = On("GUIDER-DITHER");
            all.Add(new(() => guider.GuidingStarted += started, () => guider.GuidingStarted -= started));
            all.Add(new(() => guider.GuidingStopped += stopped, () => guider.GuidingStopped -= stopped));
            all.Add(new(() => guider.AfterDither += dithered, () => guider.AfterDither -= dithered));
            all.Add(new(() => guider.GuideEvent += OnGuideStep, () => guider.GuideEvent -= OnGuideStep));
            all.Add(new(() => guider.RegisterConsumer(this), () => guider.RemoveConsumer(this)));
        }
        return all;
    }

    private IEnumerable<Subscription> Connections<THandler, TConsumer, TInfo>(IDeviceMediator<THandler, TConsumer, TInfo> device, string name)
        where THandler : IDeviceVM<TInfo>
        where TConsumer : IDeviceConsumer<TInfo>
        where TInfo : DeviceInfo
    {
        if (device == null) yield break;
        Func<object, EventArgs, Task> connected = On($"{name}-CONNECTED"), disconnected = On($"{name}-DISCONNECTED");
        yield return new(() => device.Connected += connected, () => device.Connected -= connected);
        yield return new(() => device.Disconnected += disconnected, () => device.Disconnected -= disconnected);
    }

    private Func<object, EventArgs, Task> On(string name) => (_, _) =>
    {
        Record(name);
        return Task.CompletedTask;
    };

    private void Record(string name, DateTime? at = null, string state = null, SlewTarget to = null)
    {
        DateTime when = (at ?? Now).ToUniversalTime();
        Events.Add(id => new RigEvent(id, name, when) { State = state, To = to });
    }

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>Every goto over NINA. The mount itself is only asked now and then, so a short slew has no start and stop.</summary>
    private Task OnSlewed(object sender, MountSlewedEventArgs e)
    {
        Record("MOUNT-SLEWED", to: SlewTarget.From(e.To));
        return Task.CompletedTask;
    }

    public void UpdateDeviceInfo(TelescopeInfo info)
    {
        lock (gate)
        {
            // A connection that was lost has an event of its own
            bool isConnected = info?.Connected == true;
            if (isConnected && info.Slewing != slewing) Record(info.Slewing ? "MOUNT-SLEW-START" : "MOUNT-SLEW-STOP");
            if (isConnected && info.TrackingEnabled != tracking) Record(info.TrackingEnabled ? "MOUNT-TRACKING-START" : "MOUNT-TRACKING-STOP");
            slewing = isConnected && info.Slewing;
            tracking = isConnected && info.TrackingEnabled;
        }
    }

    public void AutoFocusRunStarting() => Record("AUTOFOCUS-STARTING");

    public void NewAutoFocusPoint(DataPoint dataPoint) => Record("AUTOFOCUS-POINT-ADDED");

    public void UpdateEndAutoFocusRun(AutoFocusInfo info) => Record("AUTOFOCUS-FINISHED");

    public void UpdateUserFocused(FocuserInfo info)
    {
    }

    public void UpdateDeviceInfo(FocuserInfo info)
    {
    }

    /// <summary>NINA does not report what the guider does; only the guider itself tells it.</summary>
    public void UpdateDeviceInfo(GuiderInfo info)
    {
        lock (gate)
        {
            if (disposed) return;
            if (info?.Connected != true) guiderState = null;
            guiderStateWatch.Follow(nina.Guider.GetDevice() as IGuider);
            if (info?.Connected == true) ReadGuiderState();
        }
    }

    private void ReadGuiderState()
    {
        lock (gate)
        {
            string state = (nina.Guider.GetDevice() as IGuider)?.State;
            if (disposed || string.IsNullOrEmpty(state) || state == guiderState) return;
            guiderState = state;
            Record("GUIDER-STATE", state: state);
        }
    }

    private void OnGuideStep(object sender, IGuideStep step)
    {
        var phd2 = step as PhdEventGuideStep;
        DateTime now = Now;
        GuideSteps.Add(id => new GuideStepEntry(id, now, step.RADistanceRaw, step.DECDistanceRaw, step.RADuration, step.DECDuration,
            phd2?.SNR, phd2?.StarMass, phd2?.HFD));
    }
}
