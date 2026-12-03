// SPDX-License-Identifier: BUSL-1.1
using System.Text.RegularExpressions;

namespace Helios.Host.Acme;

/// <summary>
/// Answers the certificate authority's check, and keeps the challenge port to that one job. Anyone may ask (the authority is not signed in), but only
/// for an answer Helios is waiting on right now. On the challenge port nothing else is served: every other path is a plain 404, so opening that
/// port to the internet exposes none of Helios.
/// </summary>
public sealed partial class AcmeChallengeMiddleware(RequestDelegate next, AcmeChallenges challenges, AcmeOptions options)
{
    private const string Prefix = "/.well-known/acme-challenge";

    [GeneratedRegex("^[A-Za-z0-9_-]{8,128}$")]
    private static partial Regex TokenShape();

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Path.StartsWithSegments(Prefix, out var rest))
        {
            var token = rest.Value?.Trim('/') ?? "";
            if (HttpMethods.IsGet(context.Request.Method) && TokenShape().IsMatch(token) && challenges.Find(token) is { } answer)
            {
                context.Response.ContentType = "text/plain";
                await context.Response.WriteAsync(answer);
            }
            else
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
            }

            return;
        }

        if (options.IsChallengePort(context.Connection))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await next(context);
    }
}
