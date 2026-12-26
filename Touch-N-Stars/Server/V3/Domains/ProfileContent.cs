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
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using NINA.Core.Enum;
using NINA.Core.Model;
using NINA.Profile;
using NINA.Profile.Interfaces;
using TouchNStars.Server.V3.Platform;

namespace TouchNStars.Server.V3.Domains;

/// <summary>
/// The active profile with the fields of the ninaAPI, taken from there. The parts are NINA's own objects; the whole
/// profile holds more than can be written as JSON, such as brushes and the settings of all plugins.
/// </summary>
internal sealed class ProfileContent(IProfile profile, long revision)
{
    /// <summary>The app does not use them, so they do not leave the computer. The paths of <c>PUT /profile/value</c>.</summary>
    public static readonly IReadOnlyCollection<string> Secrets =
        [Path(nameof(IPlateSolveSettings.AstrometryAPIKey)), Path(nameof(IPlateSolveSettings.PinPointAllSkyApiKey))];

    private static string Path(string name) => $"{nameof(PlateSolveSettings)}-{name}";

    /// <summary>That of the topic, from before the profile was read.</summary>
    [JsonPropertyName("revision")] public long Revision { get; } = revision;

    public string Name { get; } = profile.Name;
    public string Description { get; } = profile.Description;
    public Guid Id { get; } = profile.Id;
    public DateTime LastUsed { get; } = profile.LastUsed;

    public ApplicationPart ApplicationSettings { get; } = profile.ApplicationSettings is { } application ? new(application) : null;
    public IAstrometrySettings AstrometrySettings { get; } = profile.AstrometrySettings;
    public ICameraSettings CameraSettings { get; } = profile.CameraSettings;
    public ICameraSettings GuideCameraSettings { get; } = V3Platform.GuideCameraSettings(profile);
    public ColorSchemaPart ColorSchemaSettings { get; } = profile.ColorSchemaSettings is { } colors ? new(colors) : null;
    public IDomeSettings DomeSettings { get; } = profile.DomeSettings;
    public IFilterWheelSettings FilterWheelSettings { get; } = profile.FilterWheelSettings;
    public IFlatWizardSettings FlatWizardSettings { get; } = profile.FlatWizardSettings;
    public IFocuserSettings FocuserSettings { get; } = profile.FocuserSettings;
    public IFramingAssistantSettings FramingAssistantSettings { get; } = profile.FramingAssistantSettings;
    public IGuiderSettings GuiderSettings { get; } = profile.GuiderSettings;
    public IImageFileSettings ImageFileSettings { get; } = profile.ImageFileSettings;
    public IImageSettings ImageSettings { get; } = profile.ImageSettings;
    public IMeridianFlipSettings MeridianFlipSettings { get; } = profile.MeridianFlipSettings;
    public IPlanetariumSettings PlanetariumSettings { get; } = profile.PlanetariumSettings;
    [JsonConverter(typeof(WithoutSecrets))]
    public IPlateSolveSettings PlateSolveSettings { get; } = profile.PlateSolveSettings;
    public IRotatorSettings RotatorSettings { get; } = profile.RotatorSettings;
    public IFlatDeviceSettings FlatDeviceSettings { get; } = profile.FlatDeviceSettings;
    public ISequenceSettings SequenceSettings { get; } = profile.SequenceSettings;
    public ISwitchSettings SwitchSettings { get; } = profile.SwitchSettings;
    public ITelescopeSettings TelescopeSettings { get; } = profile.TelescopeSettings;
    public IWeatherDataSettings WeatherDataSettings { get; } = profile.WeatherDataSettings;
    public ISnapShotControlSettings SnapShotControlSettings { get; } = profile.SnapShotControlSettings;
    public ISafetyMonitorSettings SafetyMonitorSettings { get; } = profile.SafetyMonitorSettings;
    public IAlpacaSettings AlpacaSettings { get; } = profile.AlpacaSettings;
    public IImageHistorySettings ImageHistorySettings { get; } = profile.ImageHistorySettings;

    private sealed class WithoutSecrets : JsonConverter<IPlateSolveSettings>
    {
        public override IPlateSolveSettings Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, IPlateSolveSettings value, JsonSerializerOptions options)
        {
            JsonObject settings = JsonSerializer.SerializeToNode(value, options).AsObject();
            foreach (string path in Secrets) settings.Remove(path[(path.IndexOf('-') + 1)..]);
            settings.WriteTo(writer, options);
        }
    }

    internal sealed class ApplicationPart(IApplicationSettings settings)
    {
        public string Culture { get; } = settings.Culture;
        public double DevicePollingInterval { get; } = settings.DevicePollingInterval;
        public int PageSize { get; } = settings.PageSize;
        public LogLevelEnum LogLevel { get; } = settings.LogLevel;
    }

    internal sealed class ColorSchemaPart(IColorSchemaSettings settings)
    {
        public string AltColorSchema { get; } = settings.AltColorSchema?.Name;
        public string ColorSchema { get; } = settings.ColorSchema?.Name;
    }
}

/// <summary>One of NINA's profiles; the names are those of the ninaAPI.</summary>
internal sealed record ProfileEntry(Guid Id, string Name, string Description, bool IsActive, DateTime LastUsed)
{
    public static ProfileEntry From(ProfileMeta profile) =>
        new(profile.Id, profile.Name, profile.Description, profile.IsActive, profile.LastUsed);
}

internal sealed record ProfileList([property: JsonPropertyName("profiles")] IReadOnlyList<ProfileEntry> Profiles);

/// <summary>The points of the horizon in degrees; empty without one.</summary>
internal sealed record HorizonPoints(double[] Azimuths, double[] Altitudes)
{
    /// <summary>NINA tells the altitude at an azimuth, but not where the points are, which somebody may want to edit.</summary>
    public static HorizonPoints From(CustomHorizon horizon) =>
        horizon == null ? new([], []) : new(Read(horizon, "azimuths"), Read(horizon, "altitudes"));

    private static double[] Read(CustomHorizon horizon, string field) =>
        typeof(CustomHorizon).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(horizon) as double[]
            ?? throw new InvalidOperationException($"The horizon has no {field} in this version of NINA");
}
