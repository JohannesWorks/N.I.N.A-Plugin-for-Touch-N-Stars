using System;
using NINA.Equipment.Interfaces.Mediator;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>
/// NINA's own lock for whoever takes pictures: its buttons, the flat wizard, the plate solver and the sequences take it, and
/// on PINS the guider that of the guide camera.
/// </summary>
/// <param name="isSequenceRunning">A sequence holds the lock from its start to its end, although it may only be waiting.</param>
internal sealed class CameraBlock(string topic, ICameraMediator camera, Func<bool> isSequenceRunning)
{
    /// <summary>Whether somebody takes pictures. With a sequence the exposure alone counts.</summary>
    public CommandResult Check()
    {
        if (camera.GetInfo()?.IsExposing == true) return Jobs.Busy(topic, "The camera is exposing");
        return isSequenceRunning() || camera.IsFreeToCapture(this) ? null : Jobs.Busy(topic, "Something else in NINA takes pictures");
    }

    /// <summary>Keeps NINA from taking pictures and from starting a sequence. A running one has the lock already.</summary>
    public void Take()
    {
        if (isSequenceRunning()) return;
        try
        {
            camera.RegisterCaptureBlock(this);
        }
        catch (Exception ex)
        {
            // Somebody was faster
            throw new JobFailedException($"{topic}.busy", ex.Message);
        }
    }

    /// <summary>Does nothing if it is not held.</summary>
    public void Release() => camera.ReleaseCaptureBlock(this);
}
