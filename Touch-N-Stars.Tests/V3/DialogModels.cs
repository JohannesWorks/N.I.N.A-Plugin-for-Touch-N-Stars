using System.Text.Json.Nodes;
using System.Windows.Input;
using NINA.Astrometry;
using NINA.Core.Locale;
using NINA.Core.Model;
using NINA.Equipment.Equipment.MyRotator;
using NINA.PlateSolving;
using NINA.Profile.Interfaces;
using NINA.WPF.Base.Interfaces.Mediator;
using NINA.WPF.Base.ViewModel;
using TouchNStars.Server.V3.Core;
using TouchNStars.Server.V3.Domains;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>NINA's own view models with the values of the fixtures topics/dialogs.open.*.json.</summary>
internal static class DialogModels
{
    public static PlateSolvingStatusVM PlateSolving() => WithoutContext(() => new PlateSolvingStatusVM
    {
        Status = new ApplicationStatus { Status = "Solving" },
        PlateSolveHistory =
        {
            new PlateSolveResult(new DateTime(2026, 12, 25, 21, 30, 0, DateTimeKind.Utc)) { Success = false },
            new PlateSolveResult(new DateTime(2026, 12, 25, 21, 30, 20, DateTimeKind.Utc).ToLocalTime())
            {
                PositionAngle = 12.5,
                Separation = new Separation
                {
                    RA = Angle.ByDegree(0.01), Dec = Angle.ByDegree(-0.0025),
                    Distance = Angle.ByDegree(36.5 / 3600), Bearing = Angle.ByDegree(101.25)
                }
            }
        }
    });

    public static MeridianFlipVM MeridianFlip() => WithoutContext(() =>
    {
        var current = new WorkflowStep("Settle", "Settle", () => Task.FromResult(true));
        return new MeridianFlipVM(Fake<IProfileService>(), null, null, null, null, null, Fake<IApplicationStatusMediator>(), null, null, null)
        {
            Status = new ApplicationStatus { Status = "Waiting" },
            RemainingTime = TimeSpan.FromSeconds(90.9),
            Steps = new AutomatedWorkflow
            {
                new("PassMeridian", "Pass meridian", () => Task.FromResult(true)) { Finished = true },
                current
            }.WithActive(current)
        };
    });

    public static ManualRotator Rotator()
    {
        Loc.Instance.ReloadLocale("en-US");
        return new ManualRotator(Fake<IProfileService>()) { Position = 10, TargetPosition = 45 };
    }

    /// <summary>NINA's collections change on the context of its application, which is none in a test.</summary>
    private static T WithoutContext<T>(Func<T> create)
    {
        SynchronizationContext? context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            return create();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(context);
        }
    }

    private static AutomatedWorkflow WithActive(this AutomatedWorkflow steps, WorkflowStep active)
    {
        steps.ActiveStep = active;
        return steps;
    }

    private static T Fake<T>() where T : class => InterfaceFake.Create<T>((_, _) => null);

    /// <summary>
    /// The dialogs of a host as the contract has them. The host numbers its dialogs itself, so their ids are replaced
    /// by the ones of the fixture.
    /// </summary>
    public static async Task AssertMatchFixture(IDialogHost host)
    {
        string fixture = $"topics/dialogs.open.{ContractFixtures.Platform}.json";
        JsonArray expected = ContractFixtures.Read(fixture).AsArray();
        JsonArray dialogs = JsonNode.Parse(ContractJson.Serialize(await new Dialogs(host, "b1f0c2d4e6a8").ReadAsync()))!.AsArray();
        Assert.Equal(expected.Count, dialogs.Count);
        Assert.Equal(dialogs.Count, dialogs.Select(dialog => (string)dialog!["id"]!).Distinct().Count());
        for (int i = 0; i < dialogs.Count; i++)
        {
            Assert.StartsWith("b1f0c2d4e6a8-", (string)dialogs[i]!["id"]!);
            dialogs[i]!["id"] = (string)expected[i]!["id"]!;
        }
        ContractFixtures.AssertMatches(fixture, dialogs.ToJsonString());
    }

    /// <summary>What a button or the close button of a window service runs.</summary>
    public sealed class Command(Action run) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => run();
    }
}

public class DialogContentTests
{
    private readonly List<string> log = new();

    private OpenDialog Describe(object model) =>
        new DialogContent(log.Add).Describe(new OpenDialog("1", model.GetType().FullName!, "Title", null, [], true), model);

    private sealed record WithMessage(string Message, ApplicationStatus Status);
    private sealed record WithStatus(ApplicationStatus Status);
    private sealed record WithUnknownStatus(TimeSpan Status);

    [Fact]
    public void The_text_comes_from_whatever_the_view_model_calls_it()
    {
        Assert.Equal("Continue?", Describe(new WithMessage("Continue?", new ApplicationStatus { Status = "other" })).Text);
        Assert.Equal("Solving", Describe(new WithMessage(" ", new ApplicationStatus { Status = "Solving" })).Text);
        Assert.Equal("Solving", Describe(new WithStatus(new ApplicationStatus { Status = "Solving" })).Text);
        Assert.Null(Describe(new WithStatus(null!)).Text);
        // Not the name of a type
        Assert.Null(Describe(new WithUnknownStatus(TimeSpan.Zero)).Text);
        Assert.Null(Describe(new object()).Text);
        Assert.Empty(log);
    }

    [Fact]
    public void The_text_of_the_host_counts_for_a_view_model_without_one_only()
    {
        Assert.Equal("From the host", Text(new object()));
        Assert.Equal("From the host", Text(new WithUnknownStatus(TimeSpan.Zero)));
        Assert.Equal("Solving", Text(new WithStatus(new ApplicationStatus { Status = "Solving" })));
        // It had one when it opened, and that is what the host still has
        Assert.Null(Text(new WithStatus(new ApplicationStatus { Status = "" })));

        string? Text(object model) => new DialogContent(log.Add).Describe(new OpenDialog("1", "Type", "Title", "From the host", [], true), model).Text;
    }

    [Fact]
    public void An_error_that_is_not_known_is_left_out()
    {
        var solving = DialogModels.PlateSolving();
        solving.PlateSolveHistory[1].Separation.RA = Angle.ByDegree(double.NaN);
        solving.PlateSolveHistory[1].Separation.Distance = Angle.ByDegree(double.PositiveInfinity);
        Solve solve = Describe(solving).PlateSolving.Solves[1];
        Assert.Null(solve.RaError);
        Assert.Null(solve.Distance);
        Assert.Equal(-9, solve.DecError);
    }

    [Fact]
    public void The_target_of_the_rotator_is_an_angle_of_the_sky()
    {
        ManualRotator rotator = DialogModels.Rotator();
        rotator.TargetPosition = -45;
        ManualRotatorDetails details = Describe(rotator).ManualRotator;
        Assert.Equal((315, 55), (details.TargetPosition, details.Rotation));
    }

    private sealed class Broken
    {
        public string Message => throw new InvalidOperationException("driver gone");
    }

    [Fact]
    public void A_view_model_that_fails_loses_its_details_only_and_is_logged_once()
    {
        var content = new DialogContent(log.Add);
        var dialog = new OpenDialog("1", "Broken", "Title", null, [new DialogButton("OK", "OK", true, false)], true);
        Assert.Equal(dialog, content.Describe(dialog, new Broken()));
        Assert.Equal(dialog, content.Describe(dialog, new Broken()));
        Assert.Single(log);
    }

    [Fact]
    public void A_flip_before_its_first_step_has_none()
    {
        var flip = DialogModels.MeridianFlip();
        flip.Steps = null;
        flip.RemainingTime = TimeSpan.FromSeconds(-3);
        MeridianFlipDetails details = Describe(flip).MeridianFlip;
        Assert.Empty(details.Steps);
        Assert.Equal(0, details.RemainingSeconds);
    }
}
