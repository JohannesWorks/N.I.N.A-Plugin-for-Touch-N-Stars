using System.Runtime.InteropServices;
using Xunit;

namespace TouchNStars.Tests.V3;

/// <summary>PINS renders with OpenCV, whose native library a computer that only builds may not have.</summary>
internal static class Rendering
{
#if PINS
    public static string? Missing { get; } =
        NativeLibrary.TryLoad("OpenCvSharpExtern", typeof(OpenCvSharp.Mat).Assembly, null, out _) ? null : "OpenCvSharpExtern is not on this computer";
#else
    public static string? Missing => null;
#endif
}

public sealed class RenderingFactAttribute : FactAttribute
{
    public RenderingFactAttribute() => Skip = Rendering.Missing;
}

public sealed class RenderingTheoryAttribute : TheoryAttribute
{
    public RenderingTheoryAttribute() => Skip = Rendering.Missing;
}
