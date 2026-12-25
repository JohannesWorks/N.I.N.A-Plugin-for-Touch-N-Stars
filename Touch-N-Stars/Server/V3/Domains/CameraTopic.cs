using System;
using System.Collections.Generic;
using System.Linq;
using NINA.Core.Enum;
using NINA.Equipment.Equipment.MyCamera;
using NINA.Equipment.Interfaces.Mediator;
using TouchNStars.Server.V3.Platform;

namespace TouchNStars.Server.V3.Domains;

/// <summary>
/// The <c>camera</c> topic: an immutable copy of NINA's <see cref="CameraInfo"/>, with the names and values the ninaAPI
/// delivers under <c>/v2/api/equipment/camera/info</c>. Fields without a comment are the CameraInfo property of the
/// same name.
/// </summary>
internal sealed record CameraTopic
{
    public bool Connected { get; init; }
    public string Name { get; init; }
    public string DisplayName { get; init; }
    public string Description { get; init; }
    public string DriverInfo { get; init; }
    public string DriverVersion { get; init; }
    public string DeviceId { get; init; }
    public IReadOnlyList<string> SupportedActions { get; init; }

    public CameraStates CameraState { get; init; }
    public bool IsExposing { get; init; }
    public DateTime ExposureEndTime { get; init; }
    public double LastDownloadTime { get; init; }
    public double ExposureMin { get; init; }
    public double ExposureMax { get; init; }

    public double Temperature { get; init; }
    public double TemperatureSetPoint { get; init; }
    public bool CanSetTemperature { get; init; }
    public bool CoolerOn { get; init; }
    public double CoolerPower { get; init; }
    public bool HasDewHeater { get; init; }
    public bool DewHeaterOn { get; init; }

    /// <summary>
    /// Target of NINA's cooling control, from the mediator. Cooling to another temperature (CoolCamera) does not
    /// update it; <see cref="TemperatureSetPoint"/> is what the camera really holds.
    /// </summary>
    public double TargetTemp { get; init; }

    /// <summary>
    /// Calculated like the ninaAPI of the platform does, see <see cref="V3Platform.AtTargetTemp"/>. Not the mediator's
    /// AtTargetTemp, which compares with <see cref="TargetTemp"/>.
    /// </summary>
    public bool AtTargetTemp { get; init; }

    /// <summary>
    /// A cooling or warming ramp is running. Only PINS can tell, through the mediator (CameraInfo has a field of that
    /// name there, but nothing sets it); null and therefore left out on NINA.
    /// </summary>
    public bool? TempChangeRunning { get; init; }

    public int Gain { get; init; }
    public int DefaultGain { get; init; }
    public int GainMin { get; init; }
    public int GainMax { get; init; }
    public bool CanGetGain { get; init; }
    public bool CanSetGain { get; init; }
    public IReadOnlyList<int> Gains { get; init; }
    public int Offset { get; init; }
    public int DefaultOffset { get; init; }
    public int OffsetMin { get; init; }
    public int OffsetMax { get; init; }
    public bool CanSetOffset { get; init; }
    public int USBLimit { get; init; }
    public int USBLimitMin { get; init; }
    public int USBLimitMax { get; init; }
    public bool CanSetUSBLimit { get; init; }
    public double ElectronsPerADU { get; init; }

    public short BinX { get; init; }
    public short BinY { get; init; }
    public IReadOnlyList<Binning> BinningModes { get; init; }
    public short ReadoutMode { get; init; }
    public short ReadoutModeForSnapImages { get; init; }
    public short ReadoutModeForNormalImages { get; init; }
    public IReadOnlyList<string> ReadoutModes { get; init; }

    public int XSize { get; init; }
    public int YSize { get; init; }
    public double PixelSize { get; init; }
    public int BitDepth { get; init; }
    public SensorType SensorType { get; init; }
    public short BayerOffsetX { get; init; }
    public short BayerOffsetY { get; init; }
    public bool CanSubSample { get; init; }
    public bool IsSubSampleEnabled { get; init; }
    public int SubSampleX { get; init; }
    public int SubSampleY { get; init; }
    public int SubSampleWidth { get; init; }
    public int SubSampleHeight { get; init; }

    public bool HasShutter { get; init; }

    /// <summary>The ninaAPI forgets to copy this one and always says false; here it is the real value.</summary>
    public bool HasBattery { get; init; }
    public int Battery { get; init; }
    public bool CanShowLiveView { get; init; }
    public bool LiveViewEnabled { get; init; }

    /// <summary>A copy of NINA's BinningMode, which is mutable.</summary>
    internal sealed record Binning(string Name, short X, short Y);

    /// <summary>
    /// Copies everything, lists included: NINA keeps one CameraInfo and goes on changing it after the callback.
    /// </summary>
    public static CameraTopic From(CameraInfo info, ICameraMediator camera)
    {
        // Read once: a ramp that ends in between must not leave the two fields contradicting each other.
        bool? tempChangeRunning = V3Platform.TempChangeRunning(camera);
        return new CameraTopic
        {
            Connected = info.Connected,
            Name = info.Name,
            DisplayName = info.DisplayName,
            Description = info.Description,
            DriverInfo = info.DriverInfo,
            DriverVersion = info.DriverVersion,
            DeviceId = info.DeviceId,
            SupportedActions = info.SupportedActions?.ToArray(),
            CameraState = info.CameraState,
            IsExposing = info.IsExposing,
            ExposureEndTime = info.ExposureEndTime,
            LastDownloadTime = info.LastDownloadTime,
            ExposureMin = info.ExposureMin,
            ExposureMax = info.ExposureMax,
            Temperature = info.Temperature,
            TemperatureSetPoint = info.TemperatureSetPoint,
            CanSetTemperature = info.CanSetTemperature,
            CoolerOn = info.CoolerOn,
            CoolerPower = info.CoolerPower,
            HasDewHeater = info.HasDewHeater,
            DewHeaterOn = info.DewHeaterOn,
            TargetTemp = camera.TargetTemp,
            AtTargetTemp = V3Platform.AtTargetTemp(info, tempChangeRunning),
            TempChangeRunning = tempChangeRunning,
            Gain = info.Gain,
            DefaultGain = info.DefaultGain,
            GainMin = info.GainMin,
            GainMax = info.GainMax,
            CanGetGain = info.CanGetGain,
            CanSetGain = info.CanSetGain,
            Gains = info.Gains?.ToArray(),
            Offset = info.Offset,
            DefaultOffset = info.DefaultOffset,
            OffsetMin = info.OffsetMin,
            OffsetMax = info.OffsetMax,
            CanSetOffset = info.CanSetOffset,
            USBLimit = info.USBLimit,
            USBLimitMin = info.USBLimitMin,
            USBLimitMax = info.USBLimitMax,
            CanSetUSBLimit = info.CanSetUSBLimit,
            ElectronsPerADU = info.ElectronsPerADU,
            BinX = info.BinX,
            BinY = info.BinY,
            BinningModes = info.BinningModes?.Select(mode => new Binning(mode.Name, mode.X, mode.Y)).ToArray(),
            ReadoutMode = info.ReadoutMode,
            ReadoutModeForSnapImages = info.ReadoutModeForSnapImages,
            ReadoutModeForNormalImages = info.ReadoutModeForNormalImages,
            ReadoutModes = info.ReadoutModes?.ToArray(),
            XSize = info.XSize,
            YSize = info.YSize,
            PixelSize = info.PixelSize,
            BitDepth = info.BitDepth,
            SensorType = info.SensorType,
            BayerOffsetX = info.BayerOffsetX,
            BayerOffsetY = info.BayerOffsetY,
            CanSubSample = info.CanSubSample,
            IsSubSampleEnabled = info.IsSubSampleEnabled,
            SubSampleX = info.SubSampleX,
            SubSampleY = info.SubSampleY,
            SubSampleWidth = info.SubSampleWidth,
            SubSampleHeight = info.SubSampleHeight,
            HasShutter = info.HasShutter,
            HasBattery = info.HasBattery,
            Battery = info.Battery,
            CanShowLiveView = info.CanShowLiveView,
            LiveViewEnabled = info.LiveViewEnabled
        };
    }
}
