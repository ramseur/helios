// SPDX-License-Identifier: BUSL-1.1
using Microsoft.AspNetCore.Components;

namespace Helios.Host;

/// <summary>
/// The address a page uses for one of the portal's own files (plan W15, step 3). The pages are mapped with <c>WithStaticAssets</c>, which gives them the list of the files that
/// were compressed at build time and the name each has with its content's fingerprint in it (<c>css/site.css</c> becomes <c>css/site.&lt;fingerprint&gt;.css</c>). That address can
/// be kept by the browser for a year, and it is always the content that was built: a file that changes after the build gets no new address until the next build, so what
/// the browser keeps can never be an old file under a new name (which a hash computed from the file on disk, as <c>asp-append-version</c> does, could be).
/// </summary>
public static class PortalAssets
{
    /// <summary>The fingerprinted address of <paramref name="path"/> (relative to wwwroot, for example <c>js/prefs.js</c>), or the plain address when the page has no list.</summary>
    public static string AssetUrl(this HttpContext context, string path)
    {
        var assets = context.GetEndpoint()?.Metadata.GetMetadata<ResourceAssetCollection>();
        return "/" + (assets is null ? path : assets[path]).TrimStart('/');
    }
}
