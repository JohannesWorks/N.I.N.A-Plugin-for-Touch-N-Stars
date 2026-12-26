using NINA.Core.Model;
using NINA.Core.Utility;
using NINA.Profile;
using NINA.Profile.Interfaces;

namespace TouchNStars.Tests.V3;

/// <summary>NINA's profile service with profiles of NINA's own class, which are not saved.</summary>
internal sealed class FakeProfiles
{
    private readonly object sender;
    private readonly Dictionary<Guid, Profile> loaded = new();

    public FakeProfiles(object sender)
    {
        this.sender = sender;
        Active = Create("Default");
        List[0].IsActive = true;
        Service = InterfaceFake.Create<IProfileService>((method, args) =>
        {
            if (!method.Name.Contains('_')) lock (Calls) Calls.Add($"{method.Name} {args?.FirstOrDefault() switch { ProfileMeta meta => meta.Name, { } value => value, _ => "" }}".Trim());
            WhenCalled(method.Name);
            switch (method.Name)
            {
                case "get_ActiveProfile": return Active;
                case "get_Profiles": return List;
                case "add_ProfileChanged": Changed += (EventHandler)args![0]!; return null;
                case "remove_ProfileChanged":
                    if (((FakeRig)sender).UnsubscribingFails) throw new InvalidOperationException("driver gone");
                    Changed -= (EventHandler)args![0]!;
                    return null;
                case "Add": Create("New"); return null;
                case "Clone":
                    if (IsLocked) return false;
                    Create($"{((ProfileMeta)args![0]!).Name} Copy");
                    return true;
                case "RemoveProfile":
                    if (IsLocked) return false;
                    FakeRig.OutsideOfTheUI(() => List.Remove((ProfileMeta)args![0]!));
                    return true;
                case "SelectProfile":
                    if (IsLocked) return false;
                    Active = loaded[((ProfileMeta)args![0]!).Id];
                    foreach (ProfileMeta meta in List) meta.IsActive = meta.Id == Active.Id;
                    ReportChange();
                    return !FailsHalfway;
                case "ChangeLatitude": Active.AstrometrySettings.Latitude = (double)args![0]!; return null;
                case "ChangeLongitude": Active.AstrometrySettings.Longitude = (double)args![0]!; return null;
                case "ChangeElevation": Active.AstrometrySettings.Elevation = (double)args![0]!; return null;
                case "ChangeHorizon":
                    string file = (string)args![0]!;
                    Active.AstrometrySettings.HorizonFilePath = file;
                    Active.AstrometrySettings.Horizon = string.IsNullOrEmpty(file) ? null : CustomHorizon.FromFilePath(file);
                    return null;
                default: return null;
            }
        });
    }

    public IProfileService Service { get; }
    public Profile Active { get; private set; }
    public AsyncObservableCollection<ProfileMeta> List { get; } = new();
    public List<string> Calls { get; } = new();

    /// <summary>Gets the name of every method before it runs.</summary>
    public Action<string> WhenCalled { get; set; } = _ => { };

    /// <summary>Whether another NINA has the file of a profile.</summary>
    public bool IsLocked { get; set; }

    /// <summary>Whether a part of NINA throws when it is told of the new profile.</summary>
    public bool FailsHalfway { get; set; }

    private event EventHandler? Changed;
    public int Subscribers => Changed?.GetInvocationList().Length ?? 0;
    public void ReportChange() => Changed?.Invoke(sender, EventArgs.Empty);

    /// <summary>A profile with an id that counts from 1, and its entry in the list.</summary>
    public Profile Create(string name)
    {
        var profile = new Profile(name) { Id = new Guid(loaded.Count + 1, 0, 0, new byte[8]) };
        loaded[profile.Id] = profile;
        FakeRig.OutsideOfTheUI(() => List.Add(new ProfileMeta { Id = profile.Id, Name = name, Description = "", LastUsed = new DateTime(2026, 12, 25, 21, 30, 0, DateTimeKind.Utc) }));
        return profile;
    }
}
