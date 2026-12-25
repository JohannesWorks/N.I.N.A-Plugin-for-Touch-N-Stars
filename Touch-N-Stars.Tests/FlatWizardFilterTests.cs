using NINA.Core.Model.Equipment;
using NINA.Core.Utility;
using NINA.Equipment.Equipment.MyFilterWheel;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Profile.Interfaces;
using NINA.Sequencer.SequenceItem.FilterWheel;
using TouchNStars.Server.Services;
using Xunit;

namespace TouchNStars.Tests;

/// <summary>Flats with the host's real SwitchFilter instruction.</summary>
public class FlatWizardFilterTests
{
    [Fact]
    public async Task Flats_without_a_filter_change_leave_the_wheel_where_it_is()
    {
        var filters = new ObserveAllCollection<FilterInfo>(new List<FilterInfo>
        {
            new() { Name = "L", Position = 0 },
            new() { Name = "R", Position = 1 },
            new() { Name = "Ha", Position = 2 }
        });
        var settings = InterfaceFake.Create<IFilterWheelSettings>((method, _) => method.Name == "get_FilterWheelFilters" ? filters : null);
        var profile = InterfaceFake.Create<IProfile>((method, _) => method.Name == "get_FilterWheelSettings" ? settings : null);
        var profiles = InterfaceFake.Create<IProfileService>((method, _) => method.Name == "get_ActiveProfile" ? profile : null);
        var changedTo = new List<int>();
        var wheel = InterfaceFake.Create<IFilterWheelMediator>((method, args) =>
        {
            if (method.Name == "GetInfo") return new FilterWheelInfo { Connected = true, SelectedFilter = filters[2] };
            if (method.Name != "ChangeFilter") return null;
            var filter = (FilterInfo)args![0]!;
            changedTo.Add(filter.Position);
            return Task.FromResult(filter);
        });

        var switchFilter = new SwitchFilter(profiles, wheel);
        FlatWizardService.ApplyFilter(switchFilter, null);
        await switchFilter.Execute(new Progress<NINA.Core.Model.ApplicationStatus>(), CancellationToken.None);

        Assert.Equal([2], changedTo);
    }
}
