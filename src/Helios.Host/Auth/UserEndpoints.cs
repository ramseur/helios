// SPDX-License-Identifier: BUSL-1.1
using System.Security.Claims;

namespace Helios.Host.Auth;

public sealed record CreateUserRequest(string? UserName, string? Password, bool IsAdmin = false);

/// <summary>Admin-only account management over JSON: add, list, remove. The Users page uses the same service.</summary>
public static class UserEndpoints
{
    public static IEndpointRouteBuilder MapUsers(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/users").RequireAuthorization(HeliosClaims.AdminPolicy);

        group.MapGet("/", async (AccountService accounts, CancellationToken ct) =>
            Results.Ok((await accounts.ListUsersAsync(ct)).Select(u => new
            {
                u.Id,
                u.UserName,
                u.IsAdmin,
                u.MustChangePassword,
                u.TermsAccepted,
                u.CreatedAt,
            })));

        group.MapPost("/", async (CreateUserRequest request, AccountService accounts, CancellationToken ct) =>
        {
            var result = await accounts.CreateUserAsync(request.UserName, request.Password, request.IsAdmin, ct);
            return result.Succeeded
                ? Results.Created($"/api/users/{result.User!.Id}", new { result.User.Id, result.User.UserName, result.User.IsAdmin })
                : AccountApiResults.ForFailure(result);
        });

        group.MapDelete("/{id:int}", async (int id, ClaimsPrincipal me, AccountService accounts, CancellationToken ct) =>
        {
            var result = await accounts.RemoveUserAsync(id, me.UserId(), ct);
            return result.Succeeded ? Results.NoContent() : AccountApiResults.ForFailure(result);
        });

        return app;
    }
}
