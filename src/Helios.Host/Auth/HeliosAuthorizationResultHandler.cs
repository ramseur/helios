// SPDX-License-Identifier: BUSL-1.1
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;

namespace Helios.Host.Auth;

/// <summary>
/// A signed-in person who hasn't yet accepted the current Legal Notice, or still has a starter password, is sent
/// to the page that fixes that instead of seeing "access denied". The JSON API keeps plain status codes.
/// </summary>
public sealed class HeliosAuthorizationResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult result)
    {
        if (result.Forbidden
            && context.User.Identity?.IsAuthenticated == true
            && !context.Request.Path.StartsWithSegments("/api"))
        {
            if (!context.User.Is(HeliosClaims.TermsOk))
            {
                context.Response.Redirect("/Account/Terms");
                return Task.CompletedTask;
            }

            if (context.User.Is(HeliosClaims.MustChange))
            {
                context.Response.Redirect("/Account/Password");
                return Task.CompletedTask;
            }
        }

        return _default.HandleAsync(next, context, policy, result);
    }
}
