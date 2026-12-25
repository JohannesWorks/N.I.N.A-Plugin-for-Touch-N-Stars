using System;
using NINA.Equipment.Equipment.MyCamera;
using NINA.Equipment.Interfaces.Mediator;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>Feeds the <c>camera</c> topic, and on PINS <c>guidecamera</c> from the second camera.</summary>
internal sealed class CameraSource(string topic, ICameraMediator camera, LiveState state, Action<string> logWarning)
    : TopicSource<CameraInfo>(topic, state, logWarning), ICameraConsumer
{
    protected override void Register() => camera.RegisterConsumer(this);

    protected override void Unregister() => camera.RemoveConsumer(this);

    protected override object Read(CameraInfo info) => CameraTopic.From(info, camera);
}
