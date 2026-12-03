// SPDX-License-Identifier: BUSL-1.1
using System.Security.Claims;
using Helios.Domain;

namespace Helios.Host.Auth;

public sealed record LoginRequest(string? UserName, string? Password);
public sealed record AcceptTermsRequest(bool Accept);
public sealed record ChangePasswordRequest(string? NewPassword, string? CurrentPassword = null);

/// <summary>The JSON sign-in API. The pages use the same <see cref="AccountService"/>.</summary>
public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuth(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/auth");

        group.MapPost("/login", async (LoginRequest request, AccountService accounts, Helios.Host.Audit.AuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            var user = await accounts.VerifyLoginAsync(request.UserName, request.Password, ct);
            if (user is null)
            {
                await audit.BadAsync(null, Helios.Domain.AuditAreas.SignIns, "Failed sign-in", $"User name \"{Helios.Host.Audit.AuditLog.Clean(request.UserName, 40)}\", from {Helios.Host.Audit.ClientAddress.Describe(http.Connection.RemoteIpAddress)}");
                return Results.Json(new { error = "Invalid user name or password." }, statusCode: StatusCodes.Status401Unauthorized);
            }

            var termsAccepted = await accounts.HasAcceptedCurrentTermsAsync(user.Id, ct);
            await http.SignInHeliosAsync(user, termsAccepted);
            await audit.OkAsync(user.UserName, Helios.Domain.AuditAreas.SignIns, "Signed in", $"From {Helios.Host.Audit.ClientAddress.Describe(http.Connection.RemoteIpAddress)}");
            return Results.Ok(Me(HeliosClaims.Build(user, termsAccepted)));
        }).AllowAnonymous().RequireRateLimiting("login");

        group.MapPost("/logout", async (HttpContext http) =>
        {
            await http.SignOutHeliosAsync();
            return Results.NoContent();
        }).AllowAnonymous();

        group.MapGet("/me", (ClaimsPrincipal user) => Results.Ok(Me(user))).RequireAuthorization();

        group.MapPost("/accept-terms", async (AcceptTermsRequest request, ClaimsPrincipal user, AccountService accounts, CancellationToken ct) =>
        {
            var result = await accounts.AcceptTermsAsync(user.UserId(), request.Accept, ct);
            return result.Succeeded ? Results.NoContent() : AccountApiResults.ForFailure(result);
        }).RequireAuthorization();

        group.MapPost("/password", async (ChangePasswordRequest request, ClaimsPrincipal principal, AccountService accounts, HttpContext http, CancellationToken ct) =>
        {
            var result = await accounts.ChangePasswordAsync(principal.UserId(), request.NewPassword, request.CurrentPassword, ct);
            if (!result.Succeeded) return AccountApiResults.ForFailure(result);

            // Keep this session alive with the new stamp.
            await http.SignInHeliosAsync(result.User!, await accounts.HasAcceptedCurrentTermsAsync(result.User!.Id, ct));
            return Results.NoContent();
        }).RequireAuthorization().RequireRateLimiting("login"); // guessing the current password is slowed like guessing at sign-in

        return app;
    }

    private static object Me(ClaimsPrincipal user) => new
    {
        userName = user.Identity!.Name,
        isAdmin = user.Is(HeliosClaims.IsAdmin),
        termsAccepted = user.Is(HeliosClaims.TermsOk),
        mustChangePassword = user.Is(HeliosClaims.MustChange),
        legalVersion = LegalNotice.CurrentVersion,
    };
}
