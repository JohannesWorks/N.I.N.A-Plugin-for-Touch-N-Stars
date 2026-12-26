using System.Reflection;
using System.Windows.Input;
using NINA.Equipment.Equipment;
using NINA.Equipment.Interfaces.ViewModel;
using NINA.WPF.Base.Mediator;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>
/// The names the plugin uses by reflection, against the classes of the NINA and the PINS it is built for. Not against the
/// installed version: that needs a look at the running application.
/// </summary>
public class NinaViewModelTests
{
    private static readonly Dictionary<string, string[]> Used = new()
    {
        ["Camera"] = [nameof(FakeConnection.CancelCoolCamCommand)],
        ["Telescope"] = [],
        ["Focuser"] = [nameof(FakeConnection.HaltFocuserCommand)],
        ["FilterWheel"] = [],
        ["Rotator"] = [nameof(FakeConnection.HaltCommand)],
        ["Dome"] = [nameof(FakeConnection.FindHomeCommand), nameof(FakeConnection.ParkCommand)],
        ["Switch"] = [],
        ["FlatDevice"] = [],
        ["WeatherData"] = [],
        ["SafetyMonitor"] = [],
        ["Guider"] = [nameof(FakeConnection.ClearGraphCommand)],
#if PINS
        ["GuideCamera"] = [nameof(FakeConnection.CancelCoolCamCommand)]
#endif
    };

    public static IEnumerable<object[]> Kinds => Used.Keys.Select(kind => new object[] { kind });

    [Fact]
    public void The_guider_has_its_graph()
    {
        Type guider = Assert.Single(typeof(DeviceMediator<,,>).Assembly.GetTypes(), type => type.Name == "GuiderVM");
        Assert.Equal(typeof(GuideStepsHistory), guider.GetProperty(nameof(FakeConnection.GuideStepsHistory))?.PropertyType);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void The_view_model_has_what_the_plugin_uses(string kind)
    {
        Type[] types = typeof(DeviceMediator<,,>).Assembly.GetTypes();
        Type viewModel = Assert.Single(types, type => type.Name == $"{kind}VM" && type.IsClass);
        Assert.Equal(typeof(IDeviceChooserVM), viewModel.GetProperty("DeviceChooserVM")?.PropertyType);
        foreach (string command in Used[kind].Append("CancelConnectCommand"))
        {
            Type? property = viewModel.GetProperty(command)?.PropertyType;
            Assert.True(typeof(ICommand).IsAssignableFrom(property), $"{viewModel.Name}.{command} is {property?.Name ?? "missing"}");
        }

        if (kind.EndsWith("Camera"))
        {
            Assert.Equal(typeof(bool), viewModel.GetProperty(nameof(FakeConnection.TempChangeRunning))?.PropertyType);
            Assert.Equal(typeof(double), viewModel.GetProperty(nameof(FakeConnection.CoolingDuration))?.PropertyType);
            Assert.Equal(typeof(double), viewModel.GetProperty(nameof(FakeConnection.WarmingDuration))?.PropertyType);
            Assert.Equal(typeof(NINA.Equipment.Interfaces.ICamera), viewModel.GetProperty(nameof(FakeConnection.Cam))?.PropertyType);
        }

        Type mediator = Assert.Single(types, type => type.Name == $"{kind}Mediator" && type.IsClass);
        Type? field = mediator.GetField("handler", BindingFlags.Instance | BindingFlags.NonPublic)?.FieldType;
        Assert.True(field?.IsAssignableFrom(viewModel), $"The field of {mediator.Name} is {field?.Name ?? "missing"}");
    }
}
