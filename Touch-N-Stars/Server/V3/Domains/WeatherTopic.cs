using System;
using NINA.Equipment.Equipment.MyWeatherData;
using NINA.Equipment.Interfaces.Mediator;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>The <c>weather</c> topic.</summary>
internal sealed class WeatherTopic(WeatherDataInfo info) : DeviceTopic(info, info.SupportedActions)
{
    public double AveragePeriod { get; } = info.AveragePeriod;
    public double CloudCover { get; } = info.CloudCover;
    public double DewPoint { get; } = info.DewPoint;
    public double Humidity { get; } = info.Humidity;
    public double Pressure { get; } = info.Pressure;
    public double RainRate { get; } = info.RainRate;
    public double SkyBrightness { get; } = info.SkyBrightness;
    public double SkyQuality { get; } = info.SkyQuality;
    public double SkyTemperature { get; } = info.SkyTemperature;
    public double StarFWHM { get; } = info.StarFWHM;
    public double Temperature { get; } = info.Temperature;
    public double WindDirection { get; } = info.WindDirection;
    public double WindGust { get; } = info.WindGust;
    public double WindSpeed { get; } = info.WindSpeed;
}

/// <summary>Feeds the <c>weather</c> topic.</summary>
internal sealed class WeatherSource(IWeatherDataMediator weather, LiveState state, Action<string> logWarning)
    : TopicSource<WeatherDataInfo>("weather", state, logWarning), IWeatherDataConsumer
{
    protected override void Register() => weather.RegisterConsumer(this);

    protected override void Unregister() => weather.RemoveConsumer(this);

    protected override object Read(WeatherDataInfo info) => new WeatherTopic(info);
}
