#region "copyright"

/*
    Copyright © 2026 Christian Palm (christian@palm-family.de)
    This Source Code Form is subject to the terms of the Mozilla Public
    License, v. 2.0. If a copy of the MPL was not distributed with this
    file, You can obtain one at http://mozilla.org/MPL/2.0/.
*/

#endregion "copyright"

using System;
using System.Globalization;

namespace TouchNStars.Server.V3.Domains;

/// <summary>
/// What NINA only tells in its log: plate solving, centering and why an autofocus failed. Taken from the ninaAPI. NINA logs
/// it with the level Info, so with a higher one there is nothing to find.
/// </summary>
/// <param name="found">The name of the event and when it was logged.</param>
internal sealed class LogEvents(Action<string, DateTime> found)
{
    // Pairing of the plate solve lines, see SolveStarted
    private bool solveOpen;
    private string openSolveFailoverParameters;
    private bool resultEchoPending;

    public void Logged(string line)
    {
        // The message itself may contain '|'
        string[] parts = line.Split('|', 6);
        if (parts.Length != 6 || parts[1] is "DEBUG" or "TRACE") return;
        if (!DateTime.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTime time)) return;
        string message = parts[5];
        if (Begins("Platesolving with parameters:")) SolveStarted(message, time);
        else if (Begins("Platesolve successful:")) SolveFinished("PLATESOLVE-SUCCESS", time);
        else if (message.Trim().Equals("Platesolve failed", StringComparison.OrdinalIgnoreCase)) SolveFinished("PLATESOLVE-FAILED", time);
        else if (Begins("Starting Category: Telescope, Item: Center, ")) found("MOUNT-CENTER", time);
        else if (Begins("ASTAP - Plate solve failed.")) found("ERROR-PLATESOLVE", time);
        else if (Begins("Autofocus failed to run")) found("ERROR-AF", time);

        bool Begins(string text) => message.StartsWith(text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// With blind failover NINA solves again when the solve with coordinates fails. That failure is only logged as Debug;
    /// the blind solve logs its start and result, and then the outer one the same result again. So the failure is reported
    /// when the blind solve starts and the repeated result is dropped: every start is followed by one result. The lines do
    /// not say which solve they belong to; two at the same time can be mixed up.
    /// </summary>
    private void SolveStarted(string message, DateTime time)
    {
        int coordinatesAt = message.IndexOf("Reference Coordinates", StringComparison.Ordinal);
        resultEchoPending = solveOpen && openSolveFailoverParameters != null && coordinatesAt < 0
            && message.TrimEnd() == openSolveFailoverParameters;
        if (resultEchoPending) found("PLATESOLVE-FAILED", time);
        solveOpen = true;
        openSolveFailoverParameters = coordinatesAt >= 0 && message.Contains("BlindFailoverEnabled: True")
            ? message[..coordinatesAt].TrimEnd()
            : null;
        found("PLATESOLVE-START", time);
    }

    private void SolveFinished(string name, DateTime time)
    {
        if (!solveOpen && resultEchoPending)
        {
            resultEchoPending = false;
            return;
        }
        solveOpen = false;
        found(name, time);
    }
}
