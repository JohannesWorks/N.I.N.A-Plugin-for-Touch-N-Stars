using NINA.Equipment.Interfaces.Mediator;
using NINA.Profile.Interfaces;
using NINA.Sequencer.SequenceItem.Imaging;
using TouchNStars.Server.Controllers;
using Xunit;

namespace TouchNStars.Tests;

/// <summary>Values whose meaning only NINA knows.</summary>
public class BackendValuesTests
{
    [Fact]
    public void The_gain_of_the_camera_is_a_value_that_was_taken()
    {
        var exposure = new TakeExposure(InterfaceFake.Create<IProfileService>((_, _) => null), InterfaceFake.Create<ICameraMediator>((_, _) => null), null, null, null);
        var gain = typeof(TakeExposure).GetProperty(nameof(TakeExposure.Gain))!;
        exposure.Gain = 50;
        Assert.Equal(50, exposure.Gain);
        Assert.False(SequenceController.IsLeftToDefault(exposure, gain, 60));
        Assert.False(SequenceController.IsLeftToDefault(exposure, gain, -1));
        exposure.Gain = -1;
        Assert.True(SequenceController.IsLeftToDefault(exposure, gain, -1));
        Assert.False(SequenceController.IsLeftToDefault(exposure, gain, 60));
        Assert.False(SequenceController.IsLeftToDefault(new object(), gain, -1));
    }

    [Theory]
    [InlineData(null, null, "guide-pc", 4412)]
    // What the app has always sent
    [InlineData("localhost", 1u, "guide-pc", 4412)]
    [InlineData("localhost", 2u, "localhost", 4401)]
    [InlineData("192.0.2.7", null, "192.0.2.7", 4400)]
    [InlineData("192.0.2.7", 3u, "192.0.2.7", 4402)]
    public void PHD2_is_where_the_profile_says(string? hostname, uint? instance, string host, int port)
    {
        var settings = InterfaceFake.Create<IGuiderSettings>((method, _) => method.Name switch
        {
            "get_PHD2ServerUrl" => "guide-pc",
            "get_PHD2ServerPort" => 4412,
            _ => null
        });
        Assert.Equal((host, (ushort)port), PHD2Controller.PHD2Address(hostname, instance, settings));
    }
}
