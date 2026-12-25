using System.Collections.Generic;
using System.Linq;
using NINA.Equipment.Equipment;

namespace TouchNStars.Server.V3.Domains;

/// <summary>
/// What the topics of all devices have in common: an immutable copy of NINA's <see cref="DeviceInfo"/>, with the names
/// and values the ninaAPI delivers under <c>/v2/api/equipment/&lt;device&gt;/info</c>. In the derived classes too, a
/// field without a comment is the property of the same name; units and deviations are in CONTRACT.md.
/// </summary>
internal abstract class DeviceTopic(DeviceInfo info, IEnumerable<string> supportedActions)
{
    public bool Connected { get; } = info.Connected;
    public string Name { get; } = info.Name;
    public string DisplayName { get; } = info.DisplayName;
    public string Description { get; } = info.Description;
    public string DriverInfo { get; } = info.DriverInfo;
    public string DriverVersion { get; } = info.DriverVersion;
    public string DeviceId { get; } = info.DeviceId;
    public IReadOnlyList<string> SupportedActions { get; } = supportedActions?.ToArray();
}
