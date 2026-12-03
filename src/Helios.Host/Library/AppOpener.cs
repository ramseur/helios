// SPDX-License-Identifier: BUSL-1.1
using Helios.Domain;
using Helios.Host.Audit;

namespace Helios.Host.Library;

/// <summary>How a request to open an app ended.</summary>
public enum OpenOutcome { Opened, NotFound, NeedsStatement, NotOpenable }

public sealed record OpenResult(OpenOutcome Outcome, ItemRow? Row);

/// <summary>
/// Opens an app for a person: records a session (ending their other one) and writes the audit entry. Used by the Library's card (Open) and by the statement page, so that
/// "Confirm and open" opens the app straight away.
/// </summary>
public sealed class AppOpener(LibraryService library, StatementService statements, SessionService sessions, AuditLog audit)
{
    public async Task<OpenResult> OpenAsync(int userId, string? userName, int appId, CancellationToken ct)
    {
        var row = await library.FindItemAsync(appId, ct);
        if (row is null) return new OpenResult(OpenOutcome.NotFound, null);
        if (!await statements.HasActiveAsync(appId, userId, ct)) return new OpenResult(OpenOutcome.NeedsStatement, row);
        if (!row.Status.Playable) return new OpenResult(OpenOutcome.NotOpenable, row);

        var (_, replaced) = await sessions.OpenAsync(userId, appId, row.Item.BuildFingerprint, ct);
        foreach (var ended in replaced)
            await audit.OkAsync(userName, AuditAreas.Apps, "Ended a session", $"{ended.AppName}: {SessionService.Replaced.ToLowerInvariant()}");
        await audit.OkAsync(userName, AuditAreas.Apps, "Opened an app",
            $"{row.Item.Name}, runs with {row.RunsWithName}{(row.Item.BuildFingerprint is { } f ? $", build {f[..8]}" : "")}");
        return new OpenResult(OpenOutcome.Opened, row);
    }
}
