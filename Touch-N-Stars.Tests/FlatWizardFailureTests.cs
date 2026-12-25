using System.Reflection;
using NINA.Core.Locale;
using NINA.Image.ImageData;
using NINA.Image.Interfaces;
using NINA.WPF.Base.Interfaces.Mediator;
using TouchNStars.Server.Services;
using Xunit;

namespace TouchNStars.Tests;

[Collection(MediatorsCollection.Name)]
public class FlatWizardFailureTests
{
    [Theory]
    [InlineData("LblExposureOverMax", "dim")]
    [InlineData("LblExposureUnderMin", "bright")]
    public void SkyFlatLimitNamesTheDirection(string key, string expected)
    {
        Assert.Equal(expected, FlatWizardService.ClassifySkyFlatLimit(string.Format(Loc.Instance[key], 12.34)));
    }

    [Fact]
    public void OtherSkyFlatFailuresHaveNoDirection()
    {
        Assert.Null(FlatWizardService.ClassifySkyFlatLimit("Camera disconnected"));
        Assert.Null(FlatWizardService.ClassifySkyFlatLimit(null));
    }

    [Fact]
    public async Task AFrameNinaCouldNotSaveCountsUntilTheRunIsOver()
    {
        Func<object, ImageSaveFailedEventArgs, Task>? raise = null;
        var attached = new List<string>();
        var saves = InterfaceFake.Create<IImageSaveMediator>((method, args) =>
        {
            if (method.Name == "add_ImageSaveFailed") raise = (Func<object, ImageSaveFailedEventArgs, Task>)args![0]!;
            if (method.Name.StartsWith("add_")) attached.Add(method.Name["add_".Length..]);
            if (method.Name.StartsWith("remove_")) attached.Remove(method.Name["remove_".Length..]);
            return null;
        });
        var metaData = new ImageMetaData();
        metaData.Image.ImageType = "FLAT";
        var frame = InterfaceFake.Create<IImageData>((method, _) => method.Name == "get_MetaData" ? metaData : null);

        using var mediators = new MediatorsScope(saves);
        FieldInfo states = Field("filterStates");
        object noStates = states.GetValue(null)!;
        try
        {
            object state = Activator.CreateInstance(states.FieldType.GetGenericArguments()[0], nonPublic: true)!;
            object one = Activator.CreateInstance(states.FieldType)!;
            ((System.Collections.IList)one).Add(state);
            states.SetValue(null, one);
            Field("currentIndex").SetValue(null, 0);
            Field("phase").SetValue(null, "flats");
            Field("running").SetValue(null, true);
            FlatWizardService.AttachImageHooks();

            Assert.NotNull(raise);
            await raise!(this, new ImageSaveFailedEventArgs(frame, "", "", ImageSaveFailureStage.SaveToDisk, new IOException("folder is read-only")));

            Assert.Equal(1, state.GetType().GetField("SaveFailed")!.GetValue(state));
            Assert.Equal("folder is read-only", state.GetType().GetField("SaveError")!.GetValue(state));

            string? run = (string?)Field("runId").GetValue(null);
            FlatWizardService.DetachImageHooks(run);
            Assert.Equal(3, attached.Count); // still running

            Field("running").SetValue(null, false);
            FlatWizardService.DetachImageHooks(run);
            Assert.Empty(attached);
        }
        finally
        {
            Field("running").SetValue(null, false);
            Field("hooksAttached").SetValue(null, false);
            Field("phase").SetValue(null, "idle");
            Field("currentIndex").SetValue(null, -1);
            states.SetValue(null, noStates);
        }
    }

    private static FieldInfo Field(string name) =>
        typeof(FlatWizardService).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!;
}
