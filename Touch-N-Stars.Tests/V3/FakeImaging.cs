using System.Reflection;
using NINA.Core.Model;
using NINA.Core.Utility;
using NINA.Equipment.Equipment.MyCamera;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Equipment.Model;
using NINA.Image.ImageAnalysis;
using NINA.Image.ImageData;
using NINA.Image.Interfaces;
using NINA.PlateSolving;
using NINA.PlateSolving.Interfaces;
using NINA.WPF.Base.Interfaces.Mediator;

namespace TouchNStars.Tests.V3;

/// <summary>Pictures as small as the renderer takes them, in NINA's own class.</summary>
internal static class FakePicture
{
    public const int Width = 64;
    public const int Height = 32;

    public static IImageData Create(int width = Width, int height = Height, bool isBayered = false)
    {
        var pixels = new ushort[width * height];
        for (int i = 0; i < pixels.Length; i++) pixels[i] = (ushort)(1000 + i % 500);
        var metaData = new ImageMetaData();
        metaData.Camera.BinX = 2;
        metaData.Camera.PixelSize = 3.75;
        metaData.Camera.Gain = 100;
        metaData.Camera.Offset = 0;
        metaData.Image.ImageType = "SNAPSHOT";
        return new BaseImageData(pixels, width, height, 16, isBayered, metaData, null, Detection, null);
    }

    private static readonly IStarDetection Detection =
        InterfaceFake.Create<IStarDetection>((method, _) => method.Name == "CreateAnalysis" ? new StarDetectionAnalysis() : null);

    public static IExposureData Exposure(IImageData data) =>
        InterfaceFake.Create<IExposureData>((method, _) => method.Name == "ToImageData" ? Task.FromResult(data) : null);
}

/// <summary>Takes pictures as NINA does: shows the exposure in the camera, stops it when canceled, and prepares the picture afterwards.</summary>
internal sealed class FakeImaging
{
    private event EventHandler<ImagePreparedEventArgs>? ImagePrepared;

    public FakeImaging() => Mediator = InterfaceFake.Create<IImagingMediator>((method, args) =>
    {
        switch (method.Name)
        {
            case "add_ImagePrepared":
                if (!HasHandler) throw new NullReferenceException();
                ImagePrepared += (EventHandler<ImagePreparedEventArgs>)args![0]!;
                return null;
            case "remove_ImagePrepared": ImagePrepared -= (EventHandler<ImagePreparedEventArgs>)args![0]!; return null;
            case "CaptureImage": return Capture?.Invoke((CaptureSequence)args![0]!, (CancellationToken)args[1]!, (string)args[3]!);
            case "PrepareImage": return PrepareAsync((IImageData)args![0]!, (PrepareImageParameters)args[1]!);
            default: return null;
        }
    });

    public IImagingMediator Mediator { get; }
    public bool HasHandler { get; set; } = true;
    public int Subscribers => ImagePrepared?.GetInvocationList().Length ?? 0;
    public Func<CaptureSequence, CancellationToken, string, Task<IExposureData?>>? Capture { get; set; }
    public Func<IImageData, PrepareImageParameters, Task>? WhilePreparing { get; set; }

    private async Task<IRenderedImage> PrepareAsync(IImageData data, PrepareImageParameters parameters)
    {
        if (WhilePreparing != null) await WhilePreparing(data, parameters);
        return Prepare(data);
    }

    public IRenderedImage Prepare(IImageData data)
    {
        IRenderedImage image = InterfaceFake.Create<IRenderedImage>((method, _) => method.Name == "get_RawImageData" ? data : null);
        ImagePrepared?.Invoke(this, new ImagePreparedEventArgs { RenderedImage = image });
        return image;
    }
}

/// <summary>
/// An exposure that lasts until the test ends it or it is canceled. As in NINA the camera goes on being shown as exposing
/// when it fails, until somebody aborts it.
/// </summary>
internal sealed class FakeExposure(FakeCamera camera)
{
    public TaskCompletionSource<IImageData?> End { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public List<CaptureSequence> Started { get; } = new();
    public string? TargetName { get; private set; }
    public int Aborts;

    /// <summary>A driver that does not care that it was told to stop.</summary>
    public bool IgnoresCancellation { get; set; }

    /// <summary>Whoever has started it aborts it after a cancellation. NINA does that for the main camera.</summary>
    public bool IsAbortedByNina { get; set; } = true;

    public async Task<IExposureData?> Run(CaptureSequence sequence, CancellationToken token, string targetName = "")
    {
        TaskCompletionSource<IImageData?> end = End;
        lock (Started) Started.Add(sequence);
        TargetName = targetName;
        camera.Info.ExposureEndTime = DateTime.Now.AddSeconds(sequence.ExposureTime);
        camera.Info.IsExposing = true;
        await using CancellationTokenRegistration _ = token.Register(() =>
        {
            if (!IgnoresCancellation) end.TrySetCanceled(token);
        });
        try
        {
            IImageData? data = await end.Task;
            camera.Info.IsExposing = false;
            return data == null ? null : FakePicture.Exposure(data);
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref Aborts);
            if (IsAbortedByNina) camera.Info.IsExposing = false;
            throw;
        }
    }
}

internal sealed class FakeSolver
{
    public FakeSolver()
    {
        IImageSolver solver = InterfaceFake.Create<IImageSolver>((method, args) => method.Name != "Solve" ? null
            : Solve((IImageData)args![0]!, (PlateSolveParameter)args[1]!, (CancellationToken)args[3]!));
        ICenteringSolver centering = InterfaceFake.Create<ICenteringSolver>((_, args) =>
            Center?.Invoke((CenterSolveParameter)args![1]!, (IProgress<ApplicationStatus>)args[3]!, (CancellationToken)args[4]!));
        ICaptureSolver capture = InterfaceFake.Create<ICaptureSolver>((_, args) => Capture?.Invoke((CancellationToken)args![4]!));
        Factory = InterfaceFake.Create<IPlateSolverFactory>((method, args) =>
        {
            if (method.Name == "GetCenteringSolver") Telescope = args!.OfType<ITelescopeMediator>().Single();
            return method.Name switch
            {
                "GetImageSolver" => solver,
                "GetCenteringSolver" => centering,
                "GetCaptureSolver" => capture,
                _ => null
            };
        });
    }

    public IPlateSolverFactory Factory { get; }

    /// <summary>Taking pictures, solving them and slewing until the target is in the middle.</summary>
    public Func<CenterSolveParameter, IProgress<ApplicationStatus>, CancellationToken, Task<PlateSolveResult>>? Center { get; set; }

    /// <summary>What NINA's centering moves the mount with.</summary>
    public ITelescopeMediator? Telescope { get; private set; }

    /// <summary>Taking one picture and solving it.</summary>
    public Func<CancellationToken, Task<PlateSolveResult>>? Capture { get; set; }

    public Func<IImageData, PlateSolveParameter, CancellationToken, Task<PlateSolveResult>> Solve { get; set; } = (_, _, _) =>
        Task.FromResult(new PlateSolveResult { Coordinates = FakeRig.Position(20.75, 44.5), PositionAngle = 90.25, Pixscale = 3.25, Radius = 1.5 });
}

/// <summary>Reads image files.</summary>
internal sealed class FakeFiles
{
    public FakeFiles() => Factory = InterfaceFake.Create<IImageDataFactory>((method, args) =>
    {
        if (method.Name != "CreateFromFile") return null;
        string path = (string)args![0]!;
        lock (Read) Read.Add(path);
        if (!File.Exists(path)) throw new FileNotFoundException();
        return Task.FromResult(Load(path));
    });

    public IImageDataFactory Factory { get; }
    public List<string> Read { get; } = new();
    public Func<string, IImageData> Load { get; set; } = _ => FakePicture.Create();
}

/// <summary>A camera driver that keeps what it is told.</summary>
internal sealed class FakeCameraDriver
{
    private readonly Dictionary<string, object?> values = new() { ["BinX"] = (short)1, ["BinY"] = (short)1 };

    public FakeCameraDriver() => Camera = InterfaceFake.Create<ICamera>((MethodInfo method, object?[]? args) =>
    {
        if (method.Name.StartsWith("get_")) return values.GetValueOrDefault(method.Name[4..]);
        if (method.Name.StartsWith("set_")) values[method.Name[4..]] = args![0];
        return null;
    });

    public ICamera Camera { get; }

    public object? this[string name]
    {
        get => values.GetValueOrDefault(name);
        set => values[name] = value;
    }
}
