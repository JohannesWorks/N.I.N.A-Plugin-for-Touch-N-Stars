using System.Reflection;
using System.Text.Json.Nodes;
using TouchNStars.ConeError.Session;
using TouchNStars.Server.Services;
using TouchNStars.Tests.ConeError;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>The stop of the mount also ends the movements of the plugin that are no jobs of the contract.</summary>
[Collection(HostCollection.Name)]
public sealed class MountStopTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)] // as NINA: a slew that was stopped has succeeded, whatever became of the token
    public async Task A_stop_ends_the_slew_to_the_calibration_position(bool listensToCancellation)
    {
        await using RigApi api = await RigApi.StartAsync();
        var mount = new FakeMount(api.Rig);
        using var mediators = new MediatorsScope(api.Rig.Mediators);
        api.Rig.Mount.Info.SiteLatitude = 48;
        mount.Travel = async token =>
        {
            while (mount.Moving) await Task.Delay(10, listensToCancellation ? token : CancellationToken.None);
        };
        InternalGuiderService guider = InternalGuiderService.Instance;
        Assert.True(guider.StartGuidingInBackground(true, CalibrationSlewSide.East));
        await RigApi.Until(() => mount.Movements.Any(call => call.StartsWith("slew")));

        (int status, JsonNode _) = await api.Post("mount/stop");

        Assert.Equal(200, status);
        // The next movement may begin
        Assert.False(guider.CalibrationSlewInProgress);
        string[] calls = mount.Movements;
        Assert.Single(calls, call => call.StartsWith("slew"));
        await Task.Delay(500);
        Assert.Equal(calls, mount.Movements);
        await RigApi.Until(() => !guider.GuidingStartInProgress);
    }

    [Fact]
    public async Task A_stop_ends_a_cone_error_measurement_and_waits_for_its_end()
    {
        await using RigApi api = await RigApi.StartAsync();
        _ = new FakeMount(api.Rig);
        using var mediators = new MediatorsScope(api.Rig.Mediators);
        using var rig = new AutoRig();
        rig.Store.SaveSettings(new ConeErrorSettings { VerifiedPierLabels = { "test|Fake mount" } });
        var slewing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Mount.OnSlew = async (_, token) => { slewing.TrySetResult(); await Task.Delay(Timeout.Infinite, token); };
        using var host = new ConeErrorApiHost(rig);
        FieldInfo instance = typeof(ConeErrorService).GetField("instance", BindingFlags.NonPublic | BindingFlags.Static)!;
        object? before = instance.GetValue(null);
        instance.SetValue(null, host.Service);
        try
        {
            var plan = (await host.Post("auto/plan", new { dovetailMm = 200.0, repetitions = 3 })).Json;
            Assert.Equal(200, (await host.Post("auto/start", new { planId = (string)plan["response"]!["planId"]! })).Status);
            await slewing.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(200, (await api.Post("mount/stop")).Status);

            Assert.False(host.Service.IsActive);
            Assert.Equal(SessionPhase.Aborted, host.Service.Status().Phase);
            Assert.Single(rig.Mount.Slews);
        }
        finally
        {
            instance.SetValue(null, before);
        }
    }
}
