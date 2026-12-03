// SPDX-License-Identifier: BUSL-1.1
using Helios.Domain;
using Helios.Host.Auth;

namespace Helios.Host;

/// <param name="SetupCode">The one-time code in the host's data folder (setup-code.txt).</param>
public sealed record SetupRequest(string? UserName, string? Password, bool AcceptTerms, string? SetupCode = null);

public static class SetupEndpoints
{
    public static IEndpointRouteBuilder MapSetup(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/setup").AllowAnonymous();

        group.MapGet("/status", async (AccountService accounts, CancellationToken ct) =>
            Results.Ok(new { setupComplete = await accounts.IsSetUpAsync(ct), legalVersion = LegalNotice.CurrentVersion }));

        group.MapPost("/", async (SetupRequest request, AccountService accounts, SetupCode setupCode, HttpContext http, CancellationToken ct) =>
        {
            // The same rule as the Setup page: the one-time code is needed, or anyone who can reach this host could become the admin.
            if (SetupCode.RequiredFor(http.Connection.RemoteIpAddress))
            {
                setupCode.Ensure();
                if (!setupCode.Matches(request.SetupCode))
                    return Results.Json(new { error = "A setup code is needed to set this host up. It is in setup-code.txt in Helios's data folder, on the PC where it runs." }, statusCode: StatusCodes.Status403Forbidden);
            }

            var result = await accounts.CreateFirstAdminAsync(request.UserName, request.Password, request.AcceptTerms, ct);
            if (!result.Succeeded) return AccountApiResults.ForFailure(result);
            setupCode.Clear();

            // Sign the new admin in so setup lands on the library, not a login page.
            await http.SignInHeliosAsync(result.User!, termsAccepted: true);
            return Results.Created("/api/setup/status", new { userName = result.User!.UserName });
        }).RequireRateLimiting("login");

        return app;
    }
}
