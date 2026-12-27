using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NINA.Astrometry;
using NINA.Core.Locale;
using NINA.Core.Model;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Sequencer.SequenceItem.Platesolving;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>
/// NINA's own instructions "Slew and center" and "Slew, center and rotate", outside of a sequence; the approach follows the ninaAPI by Christian Palm.
/// They stop guiding, let the dome follow and start guiding again.
/// </summary>
internal static class Centering
{
    private static readonly TimeSpan GuiderStopsWithin = TimeSpan.FromSeconds(10);

    /// <summary>NINA only tells its status bar what it does, in its language.</summary>
    private static readonly Dictionary<string, string> Steps = new()
    {
        ["LblSlew"] = "slewing",
        ["LblCameraStateExposing"] = "solving",
        ["LblPlateSolving"] = "solving",
        ["LblPlateSolveNotInsideToleranceSyncing"] = "centering",
        ["LblPlateSolveNotInsideToleranceReslew"] = "centering",
        ["LblRotating"] = "rotating"
    };

    /// <param name="telescope">What moves the mount.</param>
    /// <param name="log">The errors of the mount since the beginning.</param>
    public static async Task RunAsync(Mediators nina, ITelescopeMediator telescope, Coordinates target, double? positionAngle, Action<string> report, ConnectErrors.Watch log, CancellationToken token)
    {
        IGuiderMediator guider = GuiderCalls.Of(nina.Guider);
        Center instruction = positionAngle is { } angle
            ? new CenterAndRotate(nina.Profile, telescope, nina.Imaging, nina.Rotator, nina.FilterWheel, guider, nina.Dome, nina.DomeFollower,
                nina.PlateSolverFactory, nina.WindowFactory) { PositionAngle = angle }
            : new Center(nina.Profile, telescope, nina.Imaging, nina.FilterWheel, guider, nina.Dome, nina.DomeFollower, nina.PlateSolverFactory, nina.WindowFactory);
        instruction.Coordinates.Coordinates = target;
        using var statusLine = new Devices.StatusLine(nina);
        try
        {
            // Not Run, which keeps the reason to itself
            await instruction.Execute(new StepProgress(statusLine, report), token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or JobFailedException) && !token.IsCancellationRequested && nina.Telescope.GetInfo()?.Connected == true)
        {
            throw ex.Message switch
            {
                var text when text == Loc.Instance["LblSlewFailed"] => new JobFailedException("mount.slewFailed", log.OwnReason ?? text),
                var text when text == Loc.Instance["LblTelescopeParkedWarning"] => new JobFailedException("mount.parked", text),
                var text when text == Loc.Instance["LblPlatesolveFailed"] => new JobFailedException("mount.solveFailed", text),
                var text => new JobFailedException("mount.notReached", text)
            };
        }
        finally
        {
            // PHD2 would go on with a start that NINA no longer waits for, and move the mount for its calibration
            if (token.IsCancellationRequested && ((GuiderCalls)(object)guider).HasStarted) await StopGuidingAsync(nina).ConfigureAwait(false);
        }
    }

    private static async Task StopGuidingAsync(Mediators nina)
    {
        using var timeout = new CancellationTokenSource(GuiderStopsWithin);
        try
        {
            await nina.Guider.StopGuiding(timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The mount stands in any case, and that is what the job tells
        }
    }

    /// <summary>NINA's guider for one job; remembers whether it was started.</summary>
    internal class GuiderCalls : DispatchProxy
    {
        private IGuiderMediator guider;

        public static IGuiderMediator Of(IGuiderMediator guider)
        {
            IGuiderMediator proxy = Create<IGuiderMediator, GuiderCalls>();
            ((GuiderCalls)(object)proxy).guider = guider;
            return proxy;
        }

        public bool HasStarted { get; private set; }

        protected override object Invoke(MethodInfo method, object[] args)
        {
            HasStarted |= method.Name == nameof(IGuiderMediator.StartGuiding);
            return method.Invoke(guider, BindingFlags.DoNotWrapExceptions, null, args, null);
        }
    }

    private sealed class StepProgress(IProgress<ApplicationStatus> statusBar, Action<string> report) : IProgress<ApplicationStatus>
    {
        private string last;
        private bool hasSolved;

        public void Report(ApplicationStatus status)
        {
            statusBar.Report(status);
            foreach ((string label, string name) in Steps)
            {
                if (status.Status != Loc.Instance[label]) continue;
                hasSolved |= name == "solving";
                // From then on a slew only corrects
                string step = hasSolved && name == "slewing" ? "centering" : name;
                if (Interlocked.Exchange(ref last, step) != step) report(step);
                return;
            }
        }
    }
}
