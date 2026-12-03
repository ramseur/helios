// SPDX-License-Identifier: BUSL-1.1
using System.Security.Claims;
using Helios.Host.Auth;
using Helios.Providers.Runtime;
using Helios.Providers.Runtime.Install;

namespace Helios.Host;

public sealed record PrepareRequest(string? Version);
public sealed record CommitRequest(bool Approve);
public sealed record SetCurrentRequest(string? Version);

/// <summary>Admin-only provider installs: prepare (download and check), commit (approve, unpack, switch), cancel, roll back.</summary>
public static class ProviderInstallEndpoints
{
    public static IEndpointRouteBuilder MapProviderInstall(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/providers").RequireAuthorization(HeliosClaims.AdminPolicy);

        group.MapPost("/{id}/prepare", async (
            string id, PrepareRequest? request, IReadOnlyList<LoadedProvider> providers, ProviderInstaller installer, CancellationToken ct) =>
        {
            var provider = providers.FirstOrDefault(p => p.Manifest.Id == id);
            if (provider is null) return Results.NotFound();
            if (!provider.IsCompatible)
                return Results.Json(new { error = "This provider can't be installed here.", problems = provider.Problems }, statusCode: StatusCodes.Status422UnprocessableEntity);

            return await Run(async () =>
            {
                var info = await installer.PrepareAsync(provider.Manifest, ProviderManifestLoader.CurrentPlatform(), request?.Version, ct);
                return Results.Ok(new
                {
                    preparedId = info.PreparedId,
                    providerId = info.ProviderId,
                    version = info.Version,
                    asset = info.AssetName,
                    size = info.Size,
                    sha256 = info.Sha256,
                    integrity = info.Integrity.ToString(),
                    requiresApproval = info.RequiresApproval,
                    warnings = info.Warnings,
                });
            });
        });

        group.MapPost("/prepared/{preparedId}/commit", async (
            string preparedId, CommitRequest request, ClaimsPrincipal user, ProviderInstaller installer, CancellationToken ct) =>
            await Run(async () =>
            {
                var installed = await installer.CommitAsync(preparedId, request.Approve, user.UserId(), ct);
                return Results.Created($"/api/providers/{installed.ProviderId}", new
                {
                    providerId = installed.ProviderId,
                    version = installed.Version,
                    integrity = installed.Integrity.ToString(),
                    current = installed.IsCurrent,
                });
            }));

        group.MapDelete("/prepared/{preparedId}", (string preparedId, ProviderInstaller installer) =>
        {
            installer.Cancel(preparedId);
            return Results.NoContent();
        });

        group.MapPost("/{id}/current", async (string id, SetCurrentRequest request, ProviderInstaller installer, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Version))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["version"] = ["Choose a version."] });

            return await Run(async () =>
            {
                await installer.SetCurrentAsync(id, request.Version, ct);
                return Results.NoContent();
            });
        });

        return app;
    }

    private static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (InstallException ex)
        {
            var status = ex.Failure switch
            {
                InstallFailure.NotFound => StatusCodes.Status404NotFound,
                InstallFailure.ApprovalRequired => StatusCodes.Status400BadRequest,
                InstallFailure.AlreadyInstalled => StatusCodes.Status409Conflict,
                _ => StatusCodes.Status422UnprocessableEntity,
            };
            return Results.Json(new { error = ex.Message, kind = ex.Failure.ToString() }, statusCode: status);
        }
        catch (HttpRequestException)
        {
            return Results.Json(new { error = "Couldn't reach the download site. Check the connection and try again." }, statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
