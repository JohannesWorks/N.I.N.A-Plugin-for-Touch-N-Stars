#region "copyright"

/*
    Copyright © 2025 Christian Palm (christian@palm-family.de)
    This Source Code Form is subject to the terms of the Mozilla Public
    License, v. 2.0. If a copy of the MPL was not distributed with this
    file, You can obtain one at http://mozilla.org/MPL/2.0/.
*/

#endregion "copyright"

using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using NINA.Core.Locale;
using NINA.Core.Utility.WindowService;
using NINA.WPF.Base.Interfaces.ViewModel;
using NINA.WPF.Base.Utility.AutoFocus;
using TouchNStars.Server.Infrastructure;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>
/// Runs an autofocus the way NINA's own button does: with the factory of NINA, which knows whether Hocus Focus has taken
/// over, in a window that closes afterwards, and with a point in the image history. Taken from the ninaAPI by Christian Palm.
/// </summary>
internal sealed class AutofocusStarter(Mediators nina, AutofocusSource source)
{
    private static readonly TimeSpan WindowStays = TimeSpan.FromSeconds(10);

    /// <summary>After the end NINA moves the focuser back, restores the filter and gives guiding a minute to start again.</summary>
    public static readonly TimeSpan CleanUp = TimeSpan.FromMinutes(3);

    private static CancellationTokenSource current;

    /// <summary>One that was started here, until the focuser is back, the filter restored and the camera free. Survives a restart of the server.</summary>
    public static bool IsActive => Volatile.Read(ref current) != null;

    /// <summary>For the parts of the plugin that stop an autofocus over the ninaAPI, which does not know about this one.</summary>
    /// <returns>Whether there was one.</returns>
    public static bool CancelCurrent()
    {
        if (Volatile.Read(ref current) is not { } running) return false;
        try
        {
            _ = running.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // Just ended
        }
        return true;
    }

    /// <summary>One that is running, whoever started it.</summary>
    public bool IsRunning => IsActive || source.IsRunning;

    /// <summary>Whether somebody takes pictures. A sequence may only be waiting, so with it the exposure alone counts.</summary>
    public CommandResult CheckCamera()
    {
        if (nina.Camera.GetInfo()?.IsExposing == true) return Jobs.Busy("camera", "The camera is exposing");
        return IsSequenceRunning || nina.Camera.IsFreeToCapture(this) ? null : Jobs.Busy("camera", "Something else in NINA takes pictures");
    }

    private bool IsSequenceRunning =>
        nina.Sequence?.IsAdvancedSequenceRunning() == true || NinaViewModel.IsSimpleSequenceRunning(nina.Sequence);

    /// <summary>False if it ended without a result.</summary>
    public async Task<bool> RunAsync(JobContext job)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(job.Token);
        Volatile.Write(ref current, cancellation);
        try
        {
            TakeCamera();
            return await FocusAsync(cancellation).ConfigureAwait(false);
        }
        finally
        {
            nina.Camera.ReleaseCaptureBlock(this);
            Volatile.Write(ref current, null);
        }
    }

    /// <summary>Keeps NINA from taking pictures meanwhile, as its own button does. A running sequence has done so already.</summary>
    private void TakeCamera()
    {
        if (IsSequenceRunning) return;
        try
        {
            nina.Camera.RegisterCaptureBlock(this);
        }
        catch (Exception ex)
        {
            // Somebody was faster
            throw new JobFailedException("camera.busy", ex.Message);
        }
    }

    private async Task<bool> FocusAsync(CancellationTokenSource cancellation)
    {
        TellOldEndpoints(running: true);
        IWindowService window = null;
        int before = source.Started;
        bool succeeded = false;
        try
        {
            window = nina.WindowFactory.Create();
            IAutoFocusVM autofocus = nina.AutofocusFactory.Create();
            window.Show(autofocus, Loc.Instance["LblAutoFocus"], ResizeMode.CanResize, WindowStyle.ToolWindow);
            AutoFocusReport report = await autofocus
                .StartAutoFocus(nina.FilterWheel.GetInfo()?.SelectedFilter, cancellation.Token, Devices.Progress(nina)).ConfigureAwait(false);
            cancellation.Token.ThrowIfCancellationRequested();
            // After several attempts NINA also returns the report of one it has rejected
            succeeded = source.Finish(before, canceled: false) && report != null;
            if (!succeeded) return false;
            nina.ImageHistory?.AppendAutoFocusPoint(report);
            return true;
        }
        finally
        {
            if (!succeeded) source.Finish(before, cancellation.IsCancellationRequested);
            TellOldEndpoints(running: false);
            window?.DelayedClose(WindowStays);
        }
    }

    /// <summary>What an older app and the jobs of the plugin look at; the ninaAPI would have been asked by the old endpoint.</summary>
    private static void TellOldEndpoints(bool running)
    {
        lock (DataContainer.lockObj)
        {
            DataContainer.afRun = running;
            if (!running)
            {
                DataContainer.RequestAutofocus(null);
                return;
            }
            DataContainer.newAfGraph = false;
            DataContainer.afError = false;
            DataContainer.afErrorText = string.Empty;
            DataContainer.RequestAutofocus("app");
        }
    }
}
