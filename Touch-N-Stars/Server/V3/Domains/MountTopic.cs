using System;
using System.Collections.Generic;
using System.Linq;
using NINA.Astrometry;
using NINA.Core.Enum;
using NINA.Equipment.Equipment.MyTelescope;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>The <c>mount</c> topic.</summary>
internal sealed class MountTopic(TelescopeInfo info) : DeviceTopic(info, info.SupportedActions)
{
    public Position Coordinates { get; } = Position.From(info.Coordinates);
    public double RightAscension { get; } = info.RightAscension;
    public string RightAscensionString { get; } = info.RightAscensionString;
    public double Declination { get; } = info.Declination;
    public string DeclinationString { get; } = info.DeclinationString;
    public Epoch EquatorialSystem { get; } = info.EquatorialSystem;
    public bool HasUnknownEpoch { get; } = info.HasUnknownEpoch;
    public double Altitude { get; } = info.Altitude;
    public string AltitudeString { get; } = info.AltitudeString;
    public double Azimuth { get; } = info.Azimuth;
    public string AzimuthString { get; } = info.AzimuthString;
    public PierSide SideOfPier { get; } = info.SideOfPier;

    public double SiderealTime { get; } = info.SiderealTime;
    public string SiderealTimeString { get; } = info.SiderealTimeString;
    public string HoursToMeridianString { get; } = info.HoursToMeridianString;
    public double TimeToMeridianFlip { get; } = info.TimeToMeridianFlip;
    public string TimeToMeridianFlipString { get; } = info.TimeToMeridianFlipString;

    /// <summary>The clock of the mount; null and therefore left out when it has none.</summary>
    public DateTime? UTCDate { get; } = AsUtc(info.UTCDate);

    public bool Slewing { get; } = info.Slewing;
    public Position TargetCoordinates { get; } = Position.From(info.TargetCoordinates);
    public PierSide? TargetSideOfPier { get; } = info.TargetSideOfPier;
    public bool AtPark { get; } = info.AtPark;
    public bool AtHome { get; } = info.AtHome;
    public bool IsPulseGuiding { get; } = info.IsPulseGuiding;

    public bool TrackingEnabled { get; } = info.TrackingEnabled;

    /// <summary>
    /// The ninaAPI asks the driver; every driver of NINA answers with the mode of the rate it was polled for. Without a
    /// mount the rate says "Sidereal", which is only the default of the struct.
    /// </summary>
    public TrackingMode? TrackingMode { get; } = info.Connected ? info.TrackingRate.TrackingMode : null;

    /// <summary>TrackingRate and the axis rates are empty objects in the ninaAPI, which does not serialize fields.</summary>
    public Rate TrackingRate { get; } = info.Connected ? new Rate(info.TrackingRate) : null;
    public IReadOnlyList<TrackingMode> TrackingModes { get; } = info.TrackingModes?.ToArray();
    public IReadOnlyList<AxisRate> PrimaryAxisRates { get; } = AxisRates(info.PrimaryAxisRates);
    public IReadOnlyList<AxisRate> SecondaryAxisRates { get; } = AxisRates(info.SecondaryAxisRates);
    public double GuideRateRightAscensionArcsecPerSec { get; } = info.GuideRateRightAscensionArcsecPerSec;
    public double GuideRateDeclinationArcsecPerSec { get; } = info.GuideRateDeclinationArcsecPerSec;

    public double SiteLatitude { get; } = info.SiteLatitude;
    public double SiteLongitude { get; } = info.SiteLongitude;
    public double SiteElevation { get; } = info.SiteElevation;
    public AlignmentMode AlignmentMode { get; } = info.AlignmentMode;

    public bool CanFindHome { get; } = info.CanFindHome;
    public bool CanPark { get; } = info.CanPark;
    public bool CanSetPark { get; } = info.CanSetPark;
    public bool CanSetTrackingEnabled { get; } = info.CanSetTrackingEnabled;
    public bool CanSetDeclinationRate { get; } = info.CanSetDeclinationRate;
    public bool CanSetRightAscensionRate { get; } = info.CanSetRightAscensionRate;
    public bool CanMovePrimaryAxis { get; } = info.CanMovePrimaryAxis;
    public bool CanMoveSecondaryAxis { get; } = info.CanMoveSecondaryAxis;
    public bool CanPulseGuide { get; } = info.CanPulseGuide;
    public bool CanSetPierSide { get; } = info.CanSetPierSide;
    public bool CanSlew { get; } = info.CanSlew;
    public bool CanSlewAltAz { get; } = info.CanSlewAltAz;

    private static IReadOnlyList<AxisRate> AxisRates(IEnumerable<(double Minimum, double Maximum)> rates) =>
        rates?.Select(rate => new AxisRate(rate.Minimum, rate.Maximum)).ToArray();

    // Drivers deliver UTC, but often without saying so; it would be taken for local time.
    private static DateTime? AsUtc(DateTime time) =>
        time == DateTime.MinValue ? null : time.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : time;

    internal sealed record Rate(TrackingMode TrackingMode, double? CustomRightAscensionRate, double? CustomDeclinationRate)
    {
        public Rate(TrackingRate rate) : this(rate.TrackingMode, rate.CustomRightAscensionRate, rate.CustomDeclinationRate)
        {
        }
    }

    internal sealed record AxisRate(double Minimum, double Maximum);

    /// <summary>A copy of NINA's Coordinates, which are mutable.</summary>
    internal sealed record Position(double RA, string RAString, double RADegrees, double Dec, string DecString, Epoch Epoch, Clock DateTime)
    {
        public static Position From(Coordinates source)
        {
            if (source == null) return null;
            DateTime now = source.DateTime.UtcNow;
            return new Position(source.RA, source.RAString, source.RADegrees, source.Dec, source.DecString, source.Epoch, new Clock(now, now));
        }
    }

    /// <summary>
    /// When the coordinates were read, by the clock of the computer, not of the mount. The ninaAPI delivers the time of
    /// the request here.
    /// </summary>
    internal sealed record Clock(DateTime Now, DateTime UtcNow);
}

/// <summary>Feeds the <c>mount</c> topic.</summary>
internal sealed class MountSource(ITelescopeMediator mount, LiveState state, Action<string> logWarning)
    : TopicSource<TelescopeInfo>("mount", state, logWarning), ITelescopeConsumer
{
    protected override void Register() => mount.RegisterConsumer(this);

    protected override void Unregister() => mount.RemoveConsumer(this);

    protected override object Read(TelescopeInfo info) => new MountTopic(info);
}
