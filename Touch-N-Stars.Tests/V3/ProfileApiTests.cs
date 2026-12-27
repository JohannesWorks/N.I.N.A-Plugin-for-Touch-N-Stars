using System.Text;
using System.Text.Json.Nodes;
using NINA.Core.Model.Equipment;
using NINA.Sequencer.Interfaces.Mediator;
using NINA.Profile;
using TouchNStars.Server;
using TouchNStars.Server.V3.Domains;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>Reading, changing and switching NINA's profiles over HTTP.</summary>
[Collection(HostCollection.Name)]
public class ProfileApiTests : IAsyncLifetime
{
    private RigApi api = null!;
    private FakeRig Rig => api.Rig;
    private FakeProfiles Profiles => api.Rig.Profiles;

    public async Task InitializeAsync() => api = await RigApi.StartAsync();
    public async Task DisposeAsync() => await api.DisposeAsync();

    private Task<(int Status, JsonNode Body)> Set(string path, JsonNode? value) => api.Put("profile/value", new() { ["path"] = path, ["value"] = value });

    private async Task Stored(string path, JsonNode? value, JsonNode? answer = null)
    {
        (int status, JsonNode body) = await Set(path, value);
        Assert.True(status == 200, $"{path}: {body.ToJsonString()}");
        JsonNode? expected = answer ?? value;
        Assert.True((string)body["path"]! == path && JsonNode.DeepEquals(expected, body["value"]), $"{path}: {body.ToJsonString()}");
    }

    private Task<(int Status, JsonNode Body)> Switch(Guid id) => api.Put("profile/active", new() { ["id"] = id.ToString() });

    private async Task<JsonNode> Topic() => (await api.State())["topics"]!["profile"]!; // null at the start

    private static JsonNode? At(JsonNode? node, string path)
    {
        foreach (string name in path.Split('-')) node = int.TryParse(name, out int index) ? node![index] : node![name];
        return node;
    }

    [Fact]
    public async Task The_profile_has_what_the_app_reads()
    {
        Rig.EditFilters(filters => filters[0].FlatWizardFilterSettings.Gain = 5);
        Profiles.Active.WeatherDataSettings.OpenWeatherMapAPIKey = "key";
        Profiles.Active.PlateSolveSettings.AstrometryAPIKey = Profiles.Active.PlateSolveSettings.PinPointAllSkyApiKey = "secret";
        (int status, JsonNode profile) = await api.Send("GET", "profile");
        Assert.Equal(200, status);
        foreach (string path in new[]
        {
            "Name", "Id", "AstrometrySettings-Latitude", "AstrometrySettings-HorizonFilePath", "CameraSettings-PixelSize", "CameraSettings-Id",
            "FilterWheelSettings-FilterWheelFilters-0-FlatWizardFilterSettings-HistogramMeanTarget", "FocuserSettings-AutoFocusStepSize", "GuiderSettings-PHD2Path",
            "ImageFileSettings-FilePattern", "MeridianFlipSettings-MinutesAfterMeridian", "PlateSolveSettings-ExposureTime", "RotatorSettings-RangeType",
            "SequenceSettings-DefaultSequenceFolder", "SnapShotControlSettings-Gain", "TelescopeSettings-FocalLength", "FramingAssistantSettings-CameraWidth",
            "ApplicationSettings-Culture", "AlpacaSettings", "ImageSettings-AutoStretchFactor", "SwitchSettings-Id", "FlatDeviceSettings"
        })
        {
            Assert.True(At(profile, path) != null, path);
        }
        Assert.Equal("L", (string)At(profile, "FilterWheelSettings-FilterWheelFilters-0-Name")!);
        // The app shows this one in its settings; it has no use for the others
        Assert.Equal("key", (string)At(profile, "WeatherDataSettings-OpenWeatherMapAPIKey")!);
        Assert.Null(profile["PluginSettings"]);
        Assert.DoesNotContain("secret", profile.ToJsonString());
        Assert.True(profile["PlateSolveSettings"]!.AsObject().Count > 20);
#if PINS
        Assert.NotNull(profile["GuideCameraSettings"]);
#else
        Assert.Null(profile["GuideCameraSettings"]);
#endif
    }

    public static IEnumerable<object[]> Fixtures => ContractCommands.Of("profile");

    [Theory]
    [MemberData(nameof(Fixtures))]
    public async Task The_commands_match_the_fixtures(string name)
    {
        Profiles.Create("Travel");
        Profiles.Active.AstrometrySettings.Horizon = NINA.Core.Model.CustomHorizon.FromReader_Standard(new StringReader("0 20\n90 15.5\n359 20"));
        await ContractCommands.AssertAnswer(api, name);
    }

    /// <summary>Every path the app writes, from its source at the time of the contract.</summary>
    [Fact]
    public void Every_path_of_the_app_exists()
    {
        var profile = new Profile("Paths");
        FakeRig.Edit((FilterWheelSettings)profile.FilterWheelSettings, filters => filters.Add(new FilterInfo("L", 0, 0)));
        var sections = new Dictionary<string, string>
        {
            [""] = "Name",
            ["AstrometrySettings"] = "Elevation HorizonFilePath Latitude Longitude",
            ["CameraSettings"] = "Id BinningX BinningY BitDepth BitScaling CoolingDuration Gain MaxFlatExposureTime MinFlatExposureTime Offset PixelSize "
                + "ReadoutModeForNormalImages ReadoutModeForSnapImages Temperature USBLimit WarmingDuration",
            ["FilterWheelSettings"] = "Id FilterWheelFilters-0-Name FilterWheelFilters-0-FocusOffset FilterWheelFilters-0-AutoFocusExposureTime "
                + "FilterWheelFilters-0-AutoFocusFilter FilterWheelFilters-0-FlatWizardFilterSettings-Gain "
                + "FilterWheelFilters-0-FlatWizardFilterSettings-HistogramMeanTarget FilterWheelFilters-0-FlatWizardFilterSettings-MaxFlatExposureTime",
            ["FlatWizardSettings"] = "DarkFlatCount FlatCount HistogramMeanTarget HistogramTolerance",
            ["FocuserSettings"] = "Id AutoFocusBinning AutoFocusCurveFitting AutoFocusDisableGuiding AutoFocusExposureTime AutoFocusInitialOffsetSteps "
                + "AutoFocusInnerCropRatio AutoFocusNumberOfFramesPerPoint AutoFocusOuterCropRatio AutoFocusStepSize AutoFocusTimeoutSeconds "
                + "AutoFocusTotalNumberOfAttempts AutoFocusUseBrightestStars BacklashIn BacklashOut BacklashCompensationModel FocuserSettleTime "
                + "RSquaredThreshold UseFilterWheelOffsets",
            ["FramingAssistantSettings"] = "CameraHeight CameraWidth LastSelectedImageSource",
            ["GuiderSettings"] = "AutoRetryStartGuiding AutoRetryStartGuidingTimeoutSeconds DitherPixels DitherRAOnly MaxY PHD2GuiderScale PHD2HistorySize "
                + "PHD2Path PHD2ROIPct PHD2ServerPort PHD2ServerUrl SettlePixels SettleTime SettleTimeout GuiderName",
            ["ImageFileSettings"] = "FilePath FilePattern FilePatternBIAS FilePatternDARK FilePatternFLAT FileType",
            ["ImageSettings"] = "AutoStretchFactor BlackClipping DebayerImage DebayeredHFR UnlinkedStretch",
            ["MeridianFlipSettings"] = "AutoFocusAfterFlip MaxMinutesAfterMeridian MinutesAfterMeridian PauseTimeBeforeMeridian Recenter RotateImageAfterFlip SettleTime UseSideOfPier",
            ["PlateSolveSettings"] = "ASTAPLocation Binning BlindFailoverEnabled ExposureTime Filter Gain MaxObjects NumberOfAttempts ReattemptDelay RotationTolerance SearchRadius Threshold",
            ["RotatorSettings"] = "Id RangeStartMechanicalPosition RangeType",
            ["SequenceSettings"] = "DefaultSequenceFolder",
            ["SnapShotControlSettings"] = "Gain Save",
            ["TelescopeSettings"] = "Id FocalLength FocalRatio Name PrimaryReversed SecondaryReversed SettleTime TelescopeLocationSyncDirection TimeSync",
            ["WeatherDataSettings"] = "Id OpenWeatherMapAPIKey TheWeatherCompanyAPIKey WeatherUndergroundAPIKey",
            ["DomeSettings"] = "Id",
            ["SwitchSettings"] = "Id",
            ["FlatDeviceSettings"] = "Id",
            ["SafetyMonitorSettings"] = "Id",
#if PINS
            ["GuideCameraSettings"] = "Id Gain BinningX PixelSize IndiDriver"
#endif
        };
#if PINS
        foreach (string section in "CameraSettings TelescopeSettings FocuserSettings FilterWheelSettings RotatorSettings DomeSettings SwitchSettings WeatherDataSettings FlatDeviceSettings SafetyMonitorSettings".Split(' '))
        {
            sections[section] += " IndiDriver";
        }
        
        sections["FilterWheelSettings"] += " SlotNum";
        sections["FocuserSettings"] += " Reverse";
        sections["GuiderSettings"] += " PHD2Camera PHD2CameraId";
        sections["RotatorSettings"] += " Overshoot OvershootAngle OvershootDirection";
        sections["SwitchSettings"] += " IndiPreConnectDelay";
        sections["TelescopeSettings"] += " IndiMaxSlewRateDps SerialBaudRate SerialPort";
#endif
        string[] missing = sections.SelectMany(section => section.Value.Split(' ').Select(name => section.Key == "" ? name : $"{section.Key}-{name}"))
            .Where(path => ProfileSetting.Find(profile, path) == null).ToArray();
        Assert.True(missing.Length == 0, string.Join(", ", missing));
    }

    [Fact]
    public async Task A_value_is_stored_and_the_answer_says_what()
    {
        await Stored("CameraSettings-PixelSize", 3.76);
        Assert.Equal(3.76, Profiles.Active.CameraSettings.PixelSize);
        await Stored("TelescopeSettings-FocalLength", 530);
        await Stored("CameraSettings-Id", "ASCOM.Simulator.Camera");
        await Stored("FocuserSettings-UseFilterWheelOffsets", true);
        await Stored("ImageFileSettings-FileType", "XISF");
        // Also by number, as the profile itself shows some of them
        await Stored("ImageFileSettings-FileType", (int)NINA.Core.Enum.FileTypeEnum.FITS, "FITS");
        await Stored("CameraSettings-Gain", 100);
        Assert.Equal(100, Profiles.Active.CameraSettings.Gain);
        await Stored("CameraSettings-Gain", null);
        Assert.Null(Profiles.Active.CameraSettings.Gain);
        await Stored("FilterWheelSettings-FilterWheelFilters-1-Name", "Ha 3nm");
        Assert.Equal("Ha 3nm", Rig.FilterSettings.FilterWheelFilters[1].Name);
        await Stored("Name", "Travel");
        Assert.Equal("Travel", Profiles.Active.Name);
    }

    [Fact]
    public async Task A_filter_is_named_by_name_or_position()
    {
        Assert.Equal("Ha", (string)(await Set("PlateSolveSettings-Filter", "Ha")).Body["value"]!["Name"]!);
        Assert.Same(Rig.FilterSettings.FilterWheelFilters[1], Profiles.Active.PlateSolveSettings.Filter);
        Assert.Equal("L", (string)(await Set("PlateSolveSettings-Filter", 0)).Body["value"]!["Name"]!);
        (int status, JsonNode answer) = await Set("PlateSolveSettings-Filter", null);
        Assert.Equal(200, status);
        Assert.True(answer.AsObject().ContainsKey("value") && answer["value"] == null);
        Assert.Null(Profiles.Active.PlateSolveSettings.Filter);
        RigApi.AssertError(await Set("PlateSolveSettings-Filter", "OIII"), 400, "request.invalid");
        RigApi.AssertError(await Set("PlateSolveSettings-Filter", 7), 400, "request.invalid");
    }

    [Theory]
    [InlineData("CameraSettings-PixelSize", "\"3.76\"")]
    [InlineData("CameraSettings-PixelSize", "\"NaN\"")]
    [InlineData("CameraSettings-PixelSize", "-1")]
    [InlineData("CameraSettings-PixelSize", "1e999")]
    [InlineData("CameraSettings-PixelSize", "null")]
    [InlineData("CameraSettings-PixelSize", "true")]
    [InlineData("CameraSettings-BinningX", "1.5")]
    [InlineData("CameraSettings-Gain", "1.5")]
    [InlineData("CameraSettings-Gain", "99999999999")]
    [InlineData("AstrometrySettings-Latitude", "90.1")]
    [InlineData("AstrometrySettings-Longitude", "-180.5")]
    [InlineData("GuiderSettings-PHD2HistorySize", "0")]
    [InlineData("FocuserSettings-UseFilterWheelOffsets", "1")]
    [InlineData("FocuserSettings-UseFilterWheelOffsets", "\"true\"")]
    [InlineData("ImageFileSettings-FileType", "\"GIF\"")]
    [InlineData("ImageFileSettings-FileType", "999")]
    [InlineData("CameraSettings-Id", "5")]
    [InlineData("CameraSettings-Id", "null")]
    [InlineData("Name", "\" \"")]
    [InlineData("CameraSettings-PixelSize", "{}")]
    [InlineData("CameraSettings-PixelSize", "[1]")]
    public async Task A_wrong_value_is_told_and_nothing_is_stored(string path, string value)
    {
        string before = (await api.Send("GET", "profile")).Body.ToJsonString();
        HttpResponseMessage response = await api.Http.PutAsync("api/v3/profile/value",
            new StringContent($$"""{"requestId":"{{Guid.NewGuid()}}","path":"{{path}}","value":{{value}}}""", Encoding.UTF8, "application/json"));
        Assert.Equal(400, (int)response.StatusCode);
        Assert.Equal("request.invalid", (string?)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["code"]);
        Assert.Equal(before, (await api.Send("GET", "profile")).Body.ToJsonString());
    }

    [Fact]
    public async Task The_error_of_a_path_matches_the_fixture() =>
        ContractCommands.AssertError(await Set("CameraSettings-Pixelsize", 3.76), 404, "profile.noSuchSetting");

    [Theory]
    [InlineData("CameraSettings")]
    [InlineData("CameraSettings-")]
    [InlineData("CameraSettings-PixelSize-Value")]
    [InlineData("NoSettings-Id")]
    [InlineData("Id")]
    [InlineData("LastUsed")]
    [InlineData("Location")]
    [InlineData("FilterWheelSettings-FilterWheelFilters")]
    [InlineData("FilterWheelSettings-FilterWheelFilters-2-Name")]
    [InlineData("FilterWheelSettings-FilterWheelFilters--1-Name")]
    [InlineData("FilterWheelSettings-FilterWheelFilters-Count")]
    [InlineData("PluginSettings-Settings")]
    [InlineData("FilterWheelSettings-FilterWheelFilters-Item")]
    [InlineData("FilterWheelSettings-FilterWheelFilters-Item-Name")]
    [InlineData("CameraSettings-Id-Chars")]
    [InlineData("CameraSettings-Id-Chars-Length")]
    [InlineData("PlateSolveSettings-AstrometryAPIKey")]
    [InlineData("PlateSolveSettings-PinPointAllSkyApiKey")]
    [InlineData("ApplicationSettings-Culture")]
    [InlineData("ColorSchemaSettings-ColorSchema")]
    public async Task A_path_that_does_not_exist_is_an_error(string path) =>
        RigApi.AssertError(await Set(path, "x"), 404, "profile.noSuchSetting");

    [Theory]
    [InlineData("PUT", "profile/value", """{"path":"Name"}""")]
    [InlineData("PUT", "profile/value", """{"value":1}""")]
    [InlineData("PUT", "profile/active", "{}")]
    [InlineData("PUT", "profile/active", """{"id":"Default"}""")]
    [InlineData("POST", "profile/clone", """{"id":5}""")]
    public async Task What_can_never_be_right_is_refused(string method, string path, string body) =>
        RigApi.AssertError(await api.Send(method, path, JsonNode.Parse(body)!.AsObject()), 400, "request.invalid");

    [Fact]
    public async Task The_location_goes_through_NINA_which_tells_others()
    {
        await Stored("AstrometrySettings-Latitude", 48.125);
        await Stored("AstrometrySettings-Longitude", 11.5);
        await Stored("AstrometrySettings-Elevation", 520);
        lock (Profiles.Calls) Assert.Equal(["ChangeLatitude 48.125", "ChangeLongitude 11.5", "ChangeElevation 520"], Profiles.Calls);
    }

    [Fact]
    public async Task A_horizon_that_cannot_be_read_does_not_replace_the_present_one()
    {
        string folder = Directory.CreateTempSubdirectory("tns-horizon").FullName;
        try
        {
            string good = Path.Combine(folder, "good.hrz"), bad = Path.Combine(folder, "bad.hrz");
            await File.WriteAllTextAsync(good, "0 20\n90 15.5\n359 20\n");
            await File.WriteAllTextAsync(bad, "nothing\n");
            await Stored("AstrometrySettings-HorizonFilePath", good);
            ContractCommands.AssertError(await Set("AstrometrySettings-HorizonFilePath", bad), 409, "profile.horizonNotLoaded");
            RigApi.AssertError(await Set("AstrometrySettings-HorizonFilePath", Path.Combine(folder, "none.hrz")), 409, "profile.horizonNotLoaded");
            JsonNode horizon = (await api.Send("GET", "profile/horizon")).Body;
            Assert.Equal("[20,15.5,20]", string.Join(",", horizon["Altitudes"]!.ToJsonString().Split(',').Take(3)).TrimEnd(']') + "]");
            await Stored("AstrometrySettings-HorizonFilePath", "");
            Assert.Equal("""{"Azimuths":[],"Altitudes":[]}""", (await api.Send("GET", "profile/horizon")).Body.ToJsonString());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("SequenceSettings-SequencerTargetsFolder")]
    [InlineData("SequenceSettings-SequencerTemplatesFolder")]
    public async Task A_folder_of_the_sequencer_has_to_exist(string path)
    {
        string folder = Directory.CreateTempSubdirectory("tns-targets").FullName;
        await Stored(path, folder);
        ContractCommands.AssertError(await Set(path, Path.Combine(folder, "none")), 409, "profile.folderNotFound");
        RigApi.AssertError(await Set(path, ""), 409, "profile.folderNotFound");
        await Stored(path, folder);
        Directory.Delete(folder);
    }

    [Fact]
    public async Task Profiles_are_added_cloned_and_removed()
    {
        Guid first = Profiles.Active.Id;
        string added = (string)(await api.Post("profile/add")).Body["id"]!;
        string cloned = (string)(await api.Post("profile/clone", new() { ["id"] = first.ToString() })).Body["id"]!;
        JsonArray list = (await api.Send("GET", "profile/list")).Body["profiles"]!.AsArray();
        Assert.Equal([$"{first} Default True", $"{added} New False", $"{cloned} Default Copy False"], list.Select(p => $"{p!["Id"]} {p["Name"]} {(bool)p["IsActive"]!}"));

        Assert.Equal((200, "{}"), await Removed(added));
        ContractCommands.AssertError(await api.Send("DELETE", $"profile/{added}"), 404, "profile.notFound");
        ContractCommands.AssertError(await api.Send("DELETE", $"profile/{first}"), 409, "profile.isActive");
        RigApi.AssertError(await api.Send("DELETE", "profile/Default"), 404, "request.unknownAddress");
        ContractCommands.AssertError(await api.Post("profile/clone", new() { ["id"] = added }), 404, "profile.notFound");
        Profiles.IsLocked = true;
        ContractCommands.AssertError(await api.Send("DELETE", $"profile/{cloned}"), 409, "profile.inUse");
        ContractCommands.AssertError(await api.Post("profile/clone", new() { ["id"] = cloned }), 409, "profile.inUse");
        Assert.Equal(2, Profiles.List.Count);

        async Task<(int, string)> Removed(string id)
        {
            (int status, JsonNode body) = await api.Send("DELETE", $"profile/{id}");
            return (status, body.ToJsonString());
        }
    }

    [Fact]
    public async Task The_same_request_adds_only_one()
    {
        JsonObject Body() => new() { ["requestId"] = "twice" };
        (int Status, JsonNode Body)[] answers = await Task.WhenAll(api.Post("profile/add", Body()), api.Post("profile/add", Body()));
        Assert.Equal(answers[0].Body.ToJsonString(), answers[1].Body.ToJsonString());
        Assert.Equal(2, Profiles.List.Count);
    }

    [Fact]
    public async Task Switching_is_a_job()
    {
        Guid travel = Profiles.Create("Travel").Id;
        JsonNode job = await api.RunJob("profile/active", new() { ["id"] = travel.ToString() }, "PUT");
        RigApi.AssertSucceeded(job, $$"""{"id":"{{travel}}"}""");
        Assert.Equal("Travel", (string)(await api.Send("GET", "profile")).Body["Name"]!);
        await RigApi.Until(async () => (string)(await Topic())["name"]! == "Travel");
        // Nothing to do, and nothing said to NINA
        int calls = Profiles.Calls.Count;
        RigApi.AssertSucceeded(await api.RunJob("profile/active", new() { ["id"] = travel.ToString() }, "PUT"), $$"""{"id":"{{travel}}"}""");
        Assert.Equal(calls, Profiles.Calls.Count);
    }

    [Fact]
    public async Task A_switch_NINA_refuses_silently_fails()
    {
        Guid travel = Profiles.Create("Travel").Id;
        ContractCommands.AssertError(await Switch(Guid.NewGuid()), 404, "profile.notFound");
        Profiles.IsLocked = true;
        JsonNode job = await api.RunJob("profile/active", new() { ["id"] = travel.ToString() }, "PUT");
        RigApi.AssertFailed(job, "profile.notLoaded");
        ContractFixtures.AssertMatches("errors/profile.notLoaded.json", job["error"]!.ToJsonString());
        Assert.Equal("Default", Profiles.Active.Name);
    }

    /// <summary>NINA saves a second after the last change; what it has not saved is lost with the switch.</summary>
    [Theory]
    [InlineData("PUT", "profile/value", """{"path":"TelescopeSettings-FocalLength","value":777}""")]
    [InlineData("POST", "flats/add-trained-setting", "{}")]
    public async Task A_switch_waits_until_the_last_change_is_saved(string method, string path, string body)
    {
        Guid travel = Profiles.Create("Travel").Id;
        await RigApi.Until(async () => (await Topic())?["id"] != null);
        long switched = 0;
        Profiles.WhenCalled = name =>
        {
            if (name == "SelectProfile") switched = System.Diagnostics.Stopwatch.GetTimestamp();
        };
        Assert.Equal(200, (await api.Send(method, path, JsonNode.Parse(body)!.AsObject())).Status);
        long changed = System.Diagnostics.Stopwatch.GetTimestamp();
        string id = await api.StartJob("profile/active", new() { ["id"] = travel.ToString() }, "PUT");
        RigApi.AssertError(await api.Post("flats/add-trained-setting"), 409, "flats.busy", "profile.switch is running");
        Assert.Equal("succeeded", (string?)(await api.Ended(id))["state"]);
        Assert.InRange(System.Diagnostics.Stopwatch.GetElapsedTime(changed, switched).TotalSeconds, 1.2, 10);
    }

    [Fact]
    public async Task A_switch_that_only_half_worked_is_told_as_that()
    {
        Guid travel = Profiles.Create("Travel").Id;
        Profiles.FailsHalfway = true;
        JsonObject Body(Guid id) => new() { ["id"] = id.ToString() };
        JsonNode job = await api.RunJob("profile/active", Body(travel), "PUT");
        RigApi.AssertFailed(job, "profile.failed");
        Assert.Contains("Restart NINA", (string)job["error"]!["message"]!);
        // Asked again it is still not right
        RigApi.AssertFailed(await api.RunJob("profile/active", Body(travel), "PUT"), "profile.failed");
        Profiles.FailsHalfway = false;
        Assert.Equal("succeeded", (string?)(await api.RunJob("profile/active", Body(Profiles.List[0].Id), "PUT"))["state"]);
        Assert.Equal("succeeded", (string?)(await api.RunJob("profile/active", Body(travel), "PUT"))["state"]);
    }

    [Fact]
    public async Task Nobody_switches_while_something_runs()
    {
        Guid travel = Profiles.Create("Travel").Id;
        api.BusyReason = "The end-of-night shutdown is running";
        RigApi.AssertError(await Switch(travel), 409, "profile.busy", "The end-of-night shutdown is running");
        api.BusyReason = null;
        var end = new TaskCompletionSource<bool>();
        Rig.Dome.Connection.Connecting = () => end.Task;
        Rig.Dome.Use(false);
        Rig.Dome.Connection.Selected = Rig.Dome.Connection.Listed[1];
        string connecting = await api.StartJob("dome/connect");
        RigApi.AssertError(await Switch(travel), 409, "profile.busy", "dome.connect is running");
        end.SetResult(true);
        await api.Ended(connecting);
        Assert.Equal(202, (await Switch(travel)).Status);
    }

    [Fact]
    public async Task Nobody_switches_while_a_sequence_runs()
    {
        Guid travel = Profiles.Create("Travel").Id;
        var field = typeof(Mediators).GetField(nameof(Mediators.Sequence))!;
        field.SetValue(Rig.Mediators, InterfaceFake.Create<ISequenceMediator>((method, _) => method.Name is "IsAdvancedSequenceRunning" or "get_Initialized" ? true : null));
        ContractCommands.AssertError(await Switch(travel), 409, "profile.busy");
        Assert.Equal("Default", Profiles.Active.Name);
    }

    /// <summary>NINA waits for its user interface, which may be blocked by a message.</summary>
    [Fact]
    public async Task While_NINA_hangs_nobody_changes_and_everybody_is_told()
    {
        Guid travel = Profiles.Create("Travel").Id;
        using var release = new ManualResetEventSlim();
        Profiles.WhenCalled = name =>
        {
            if (name == "SelectProfile") release.Wait();
        };
        string id = await api.StartJob("profile/active", new() { ["id"] = travel.ToString() }, "PUT");
        RigApi.AssertError(await Switch(travel), 409, "profile.busy");
        RigApi.AssertError(await api.Send("DELETE", $"jobs/{id}"), 409, "jobs.cannotCancel");
        RigApi.AssertError(await Set("TelescopeSettings-FocalLength", 500), 409, "profile.busy");
        // Reading and the devices go on
        Assert.Equal(200, (await api.Send("GET", "profile")).Status);
        Assert.Equal(202, (await api.Post("dome/close")).Status);
        release.Set();
        Assert.Equal("succeeded", (string?)(await api.Ended(id))["state"]);
        await Stored("TelescopeSettings-FocalLength", 500);
        Assert.Equal(500, Profiles.Active.TelescopeSettings.FocalLength);
    }

    [Fact]
    public async Task What_NINA_throws_reaches_the_client()
    {
        Profiles.WhenCalled = name =>
        {
            if (name is "Add" or "SelectProfile") throw new InvalidOperationException("disk full");
        };
        RigApi.AssertError(await api.Post("profile/add"), 500, "profile.failed", "disk full");
        Guid travel = Profiles.Create("Travel").Id;
        RigApi.AssertFailed(await api.RunJob("profile/active", new() { ["id"] = travel.ToString() }, "PUT"), "profile.failed", "disk full");
        await Stored("TelescopeSettings-FocalLength", 500);
    }

    [Fact]
    public async Task The_topic_tells_every_change()
    {
        await RigApi.Until(async () => (await Topic())?["id"] != null);
        ContractFixtures.AssertMatches("topics/profile.active.json", (await Topic()).ToJsonString());
        long revision = await Revision();
        Profiles.Active.TelescopeSettings.FocalLength = 777; // on the computer
        revision = await Newer(revision);
        await Stored("CameraSettings-Gain", 100);
        revision = await Newer(revision);
        Profiles.Create("Travel");
        revision = await Newer(revision);
        Rig.ChangeProfile(FakeRig.Filters("R"));
        revision = await Newer(revision);
        // The one that was read is at least as old as what it contains
        Assert.Equal(revision, (long)(await api.Send("GET", "profile")).Body["revision"]!);
        await Task.Delay(1200);
        Assert.Equal(revision, await Revision());

        async Task<long> Revision() => (long)(await Topic())["revision"]!;

        async Task<long> Newer(long than)
        {
            await RigApi.Until(async () => await Revision() > than);
            return await Revision();
        }
    }

    [Fact]
    public async Task A_profile_that_cannot_be_read_is_an_error_of_the_topic()
    {
        await RigApi.Until(async () => (await Topic())?["id"] != null);
        Profiles.WhenCalled = name =>
        {
            if (name == "get_ActiveProfile") throw new InvalidOperationException("driver gone");
        };
        await RigApi.Until(async () => (await Topic())?["error"] != null);
        ContractFixtures.AssertMatches("topics/profile.error.json", (await Topic()).ToJsonString());
        Profiles.WhenCalled = _ => { };
        await RigApi.Until(async () => (await Topic())?["id"] != null);
    }

    [Fact]
    public async Task After_a_switch_the_changes_of_the_new_one_count()
    {
        Profile old = Profiles.Active;
        Profile travel = Profiles.Create("Travel");
        await RigApi.Until(async () => (await Topic())?["id"] != null);
        FakeRig.OutsideOfTheUI(() => Profiles.Service.SelectProfile(Profiles.List[1]));
        await RigApi.Until(async () => (string)(await Topic())["name"]! == "Travel");
        // A poll may see the new profile just before NINA tells of it
        await Task.Delay(1200);
        long revision = (long)(await Topic())["revision"]!;
        old.TelescopeSettings.FocalLength = 777;
        await Task.Delay(1200);
        Assert.Equal(revision, (long)(await Topic())["revision"]!);
        travel.TelescopeSettings.FocalLength = 778;
        await RigApi.Until(async () => (long)(await Topic())["revision"]! == revision + 1);
    }
}

/// <summary>The commands in the fixtures of the contract, sent as they are.</summary>
internal static class ContractCommands
{
    public static IEnumerable<object[]> Of(string area) => Directory.GetFiles(ContractFixtures.Path("commands"), $"{area}.*.json")
        .Select(file => new object[] { Path.GetFileNameWithoutExtension(file) });

    /// <param name="adapt">Replaces what is different with every run, such as times.</param>
    public static async Task AssertAnswer(RigApi api, string name, Action<JsonNode>? adapt = null)
    {
        JsonNode fixture = ContractFixtures.Read($"commands/{name}.json");
        var request = new HttpRequestMessage(new HttpMethod((string)fixture["method"]!), ((string)fixture["path"]!).TrimStart('/'));
        if (fixture["body"] is { } body) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await api.Http.SendAsync(request);
        JsonNode answer = JsonNode.Parse((await response.Content.ReadAsStringAsync()).Replace(api.Session, "b1f0c2d4e6a8"))!;
        adapt?.Invoke(answer);
        Assert.True((int)fixture["status"]! == (int)response.StatusCode, answer.ToJsonString());
        Assert.True(JsonNode.DeepEquals(fixture["answer"], answer), answer.ToJsonString());
    }

    /// <summary>The error of a fixture, which has the text of one case.</summary>
    public static void AssertError((int Status, JsonNode Body) answer, int status, string code)
    {
        Assert.True(status == answer.Status, answer.Body.ToJsonString());
        ContractFixtures.AssertMatches($"errors/{code}.json", answer.Body.ToJsonString());
    }
}
