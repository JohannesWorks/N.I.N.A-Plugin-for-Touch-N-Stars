using System;
using NINA.Equipment.Equipment.MyCamera;
using NINA.Equipment.Interfaces.Mediator;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>Feeds the <c>camera</c> topic from NINA's camera mediator while it is registered there.</summary>
internal sealed class CameraSource : ICameraConsumer
{
    public const string Topic = "camera";

    private readonly ICameraMediator camera;
    private readonly LiveState state;
    private readonly Action<string> logError;
    private readonly object gate = new();
    private bool failed;

    public CameraSource(ICameraMediator camera, LiveState state, Action<string> logError)
    {
        this.camera = camera;
        this.state = state;
        this.logError = logError;
    }

    /// <summary>The mediator answers with the current camera right away.</summary>
    public void Start() => camera.RegisterConsumer(this);

    public void Dispose() => camera.RemoveConsumer(this);

    public void UpdateDeviceInfo(CameraInfo deviceInfo)
    {
        // NINA calls this from its poll and from the thread of an exposure. Without the lock an older copy could be
        // handed over after a newer one.
        lock (gate)
        {
            try
            {
                state.Set(Topic, CameraTopic.From(deviceInfo, camera));
                failed = false;
            }
            catch (Exception ex)
            {
                // Once, not with every poll
                if (!failed) logError($"v3: the camera could not be read: {ex}");
                failed = true;
                state.Set(Topic, TopicError.ReadFailed(Topic, ex.Message));
            }
        }
    }
}
