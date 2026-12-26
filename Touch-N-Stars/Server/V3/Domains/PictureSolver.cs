#region "copyright"

/*
    Copyright © 2025 Christian Palm (christian@palm-family.de)
    This Source Code Form is subject to the terms of the Mozilla Public
    License, v. 2.0. If a copy of the MPL was not distributed with this
    file, You can obtain one at http://mozilla.org/MPL/2.0/.
*/

#endregion "copyright"

using System;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using NINA.Astrometry;
using NINA.Image.Interfaces;
using NINA.PlateSolving;
using NINA.PlateSolving.Interfaces;
using NINA.Profile.Interfaces;
using TouchNStars.Server.V3.Core;

namespace TouchNStars.Server.V3.Domains;

/// <summary>Where a picture was taken. Everything for the epoch J2000.</summary>
/// <param name="RightAscension">Degrees.</param>
/// <param name="Declination">Degrees.</param>
/// <param name="PositionAngle">Degrees, 0 to 360.</param>
/// <param name="PixelScale">Arcseconds per pixel of the picture, binning included.</param>
/// <param name="Radius">Degrees from the center to the corner; not every solver tells.</param>
internal sealed record SolveResult(
    [property: JsonPropertyName("rightAscension")] double RightAscension,
    [property: JsonPropertyName("declination")] double Declination,
    [property: JsonPropertyName("positionAngle")] double PositionAngle,
    [property: JsonPropertyName("pixelScale")] double PixelScale,
    [property: JsonPropertyName("radius")] double? Radius,
    [property: JsonPropertyName("flipped")] bool Flipped);

/// <summary>Solves a picture with the solver and the settings of the profile. Taken from the ninaAPI by Christian Palm.</summary>
internal sealed class PictureSolver(Mediators nina)
{
    /// <summary>A solver takes all the processors there are.</summary>
    private readonly SemaphoreSlim one = new(1, 1);

    /// <summary>
    /// The guide camera sees through another telescope, or a prism of the main one, and NINA does not know which. The focal
    /// length in the settings of the guider may be missing or belong to another guider.
    /// </summary>
    public static CommandResult Refuse(Picture picture) => picture.Camera == EquipmentController.GuideCamera
        ? CommandResult.Failed(409, "images.guideScopeUnknown", "The focal length in front of the guide camera is not known")
        : null;

    /// <summary>Of the last poll, because asking the driver could hang. Null without a mount: NINA uses the blind solver then.</summary>
    private Coordinates MountCoordinates() => nina.Telescope.GetInfo() is { Connected: true } mount ? mount.Coordinates : null;

    public async Task<SolveResult> SolveAsync(Picture picture, CancellationToken token)
    {
        IImageData data = picture.Data;
        await one.WaitAsync(token).ConfigureAwait(false);
        try
        {
            IProfile profile = nina.Profile.ActiveProfile;
            IPlateSolveSettings settings = profile.PlateSolveSettings;
            double focalLength = profile.TelescopeSettings.FocalLength;
            if (!(focalLength > 0)) throw new JobFailedException("images.noFocalLength", "The profile has no focal length of the telescope");

            var parameter = new PlateSolveParameter
            {
                // Those of the picture, not of the profile: with another binning the image scale would be wrong
                Binning = data.MetaData.Camera.BinX,
                PixelSize = data.MetaData.Camera.PixelSize,
                FocalLength = focalLength,
                Coordinates = data.MetaData.Telescope.Coordinates ?? MountCoordinates(),
                BlindFailoverEnabled = settings.BlindFailoverEnabled,
                DownSampleFactor = settings.DownSampleFactor,
                MaxObjects = settings.MaxObjects,
                Regions = settings.Regions,
                SearchRadius = settings.SearchRadius
            };
            IPlateSolverFactory factory = nina.PlateSolverFactory;
            IImageSolver solver = factory.GetImageSolver(factory.GetPlateSolver(settings), factory.GetBlindSolver(settings));
            PlateSolveResult result = await solver.Solve(data, parameter, Devices.Progress(nina), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (result is not { Success: true, Coordinates: { } center })
            {
                throw new JobFailedException("images.solveFailed", "The plate solver has not found the position");
            }
            return new SolveResult(center.RADegrees, center.Dec, result.PositionAngle, result.Pixscale,
                result.Radius > 0 && double.IsFinite(result.Radius) ? result.Radius : null, result.Flipped);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or JobFailedException))
        {
            // Such as a solver that is not installed
            throw new JobFailedException("images.solveFailed", ex.Message);
        }
        finally
        {
            one.Release();
        }
    }
}
