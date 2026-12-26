using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using NINA.Core.Model.Equipment;
using NINA.Profile.Interfaces;

namespace TouchNStars.Server.V3.Domains;

/// <summary>One value of the profile, by its path in the answer of <c>GET /profile</c>, such as <c>CameraSettings-PixelSize</c>.</summary>
internal sealed class ProfileSetting
{
    /// <summary>What NINA itself does not check, with wide limits: they only keep out what can never be meant.</summary>
    private static readonly Dictionary<string, (double Minimum, double Maximum)> Limits = new()
    {
        ["AstrometrySettings-Latitude"] = (-90, 90),
        ["AstrometrySettings-Longitude"] = (-180, 180),
        ["AstrometrySettings-Elevation"] = (-1000, 10000),
        ["CameraSettings-PixelSize"] = (0, 1000),
        ["CameraSettings-BitDepth"] = (1, 64),
        ["CameraSettings-BinningX"] = (1, 100),
        ["CameraSettings-BinningY"] = (1, 100),
        ["CameraSettings-Temperature"] = (-273, 100),
        ["CameraSettings-CoolingDuration"] = (0, 1440),
        ["CameraSettings-WarmingDuration"] = (0, 1440),
        ["CameraSettings-MinFlatExposureTime"] = (0, 86400),
        ["CameraSettings-MaxFlatExposureTime"] = (0, 86400),
        ["FlatWizardSettings-FlatCount"] = (0, 100000),
        ["FlatWizardSettings-DarkFlatCount"] = (0, 100000),
        ["FlatWizardSettings-HistogramMeanTarget"] = (0, 1),
        ["FlatWizardSettings-HistogramTolerance"] = (0, 1),
        ["FocuserSettings-AutoFocusExposureTime"] = (0, 86400),
        ["FocuserSettings-AutoFocusInnerCropRatio"] = (0, 1),
        ["FocuserSettings-AutoFocusOuterCropRatio"] = (0, 1),
        ["FocuserSettings-RSquaredThreshold"] = (0, 1),
        ["FocuserSettings-AutoFocusTimeoutSeconds"] = (0, 86400),
        ["FocuserSettings-FocuserSettleTime"] = (0, 86400),
        ["FocuserSettings-BacklashIn"] = (0, int.MaxValue),
        ["FocuserSettings-BacklashOut"] = (0, int.MaxValue),
        ["GuiderSettings-PHD2ServerPort"] = (1, 65535),
        ["GuiderSettings-PHD2ROIPct"] = (0, 100),
        ["GuiderSettings-SettleTime"] = (0, 86400),
        ["GuiderSettings-SettleTimeout"] = (0, 86400),
        ["GuiderSettings-AutoRetryStartGuidingTimeoutSeconds"] = (0, 86400),
        // 0 would make NINA divide by it
        ["GuiderSettings-PHD2HistorySize"] = (1, 1000000),
        ["MeridianFlipSettings-SettleTime"] = (0, 86400),
        ["PlateSolveSettings-ExposureTime"] = (0, 86400),
        ["PlateSolveSettings-SearchRadius"] = (0, 360),
        ["PlateSolveSettings-RotationTolerance"] = (0, 360),
        ["TelescopeSettings-FocalLength"] = (0, 1000000),
        ["TelescopeSettings-FocalRatio"] = (0, 10000),
        ["TelescopeSettings-SettleTime"] = (0, 86400)
    };

    private readonly IProfile profile;
    private readonly string path;
    private readonly object owner;
    private readonly PropertyInfo property;

    private ProfileSetting(IProfile profile, string path, object owner, PropertyInfo property)
    {
        this.profile = profile;
        this.path = path;
        this.owner = owner;
        this.property = property;
    }

    public object Value => property.GetValue(owner);

    public void Set(object value) => property.SetValue(owner, value);

    /// <summary>Null if there is none, or none that a client may set.</summary>
    public static ProfileSetting Find(IProfile profile, string path)
    {
        string[] names = path.Split('-');
        object owner = profile;
        if (names.Length == 1)
        {
            if (path is not (nameof(IProfile.Name) or nameof(IProfile.Description))) return null;
        }
        else
        {
            // What cannot be read cannot be written either
            if (typeof(ProfileContent).GetProperty(names[0]) is not { PropertyType.IsInterface: true }) return null;
            if (ProfileContent.Secrets.Contains(path)) return null;
            owner = typeof(IProfile).GetProperty(names[0])?.GetValue(profile);
            foreach (string name in names[1..^1]) owner = Step(owner, name);
        }
        PropertyInfo property = Property(owner, names[^1]);
        return property?.GetSetMethod() != null && property.CanRead && IsSimple(property.PropertyType) ? new(profile, path, owner, property) : null;
    }

    private static object Step(object owner, string name)
    {
        if (owner is not IList list) return Property(owner, name)?.GetValue(owner);
        return int.TryParse(name, out int index) && index >= 0 && index < list.Count ? list[index] : null;
    }

    /// <summary>Without the indexers, which are properties as well.</summary>
    private static PropertyInfo Property(object owner, string name) =>
        owner?.GetType().GetProperties().FirstOrDefault(property => property.Name == name && property.GetIndexParameters().Length == 0);

    private static bool IsSimple(Type type) =>
        Nullable.GetUnderlyingType(type) is { } inner ? IsSimple(inner)
            : type.IsEnum || type == typeof(FilterInfo) || type == typeof(string) || type == typeof(bool) || IsNumber(type);

    private static bool IsNumber(Type type) => type.IsPrimitive && type != typeof(bool) && type != typeof(char);

    /// <summary>The value as NINA stores it. Throws a <see cref="FormatException"/> with what is wrong with it.</summary>
    public object Convert(JsonElement value)
    {
        Type type = property.PropertyType;
        if (type == typeof(FilterInfo)) return Filter(value);
        if (Nullable.GetUnderlyingType(type) is { } inner)
        {
            // Left to the driver, such as the gain
            if (value.ValueKind == JsonValueKind.Null) return null;
            type = inner;
        }
        if (type.IsEnum) return Name(type, value);
        if (type == typeof(string))
        {
            if (value.ValueKind != JsonValueKind.String) throw Wrong("a text");
            string text = value.GetString();
            return path == nameof(IProfile.Name) && string.IsNullOrWhiteSpace(text) ? throw Wrong("a text that is not empty") : text;
        }
        if (type == typeof(bool)) return value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : throw Wrong("true or false");

        string kind = type == typeof(double) || type == typeof(float) || type == typeof(decimal) ? "a number" : "a whole number";
        object number;
        try
        {
            number = value.Deserialize(type);
        }
        catch (JsonException)
        {
            throw Wrong(kind);
        }
        double size = System.Convert.ToDouble(number);
        if (!double.IsFinite(size)) throw Wrong(kind);
        if (Limits.TryGetValue(path, out var limits) && (size < limits.Minimum || size > limits.Maximum))
        {
            throw Wrong($"{kind} from {limits.Minimum} to {limits.Maximum}");
        }
        return number;
    }

    private object Name(Type type, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String && Enum.IsDefined(type, value.GetString())) return Enum.Parse(type, value.GetString());
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) && Enum.IsDefined(type, Enum.ToObject(type, number))) return Enum.ToObject(type, number);
        throw Wrong($"one of {string.Join(", ", Enum.GetNames(type))}");
    }

    /// <summary>One of the profile by its name or position, null for none.</summary>
    private FilterInfo Filter(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        FilterInfo[] filters = profile.FilterWheelSettings.FilterWheelFilters.ToArray();
        FilterInfo filter = value.ValueKind switch
        {
            JsonValueKind.String => filters.FirstOrDefault(known => known.Name == value.GetString()),
            JsonValueKind.Number when value.TryGetInt32(out int position) => filters.FirstOrDefault(known => known.Position == position),
            _ => null
        };
        return filter ?? throw Wrong("the name or the position of a filter of the profile, or null");
    }

    private FormatException Wrong(string takes) => new($"{path} takes {takes}");
}
