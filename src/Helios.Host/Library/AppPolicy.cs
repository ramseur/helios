// SPDX-License-Identifier: BUSL-1.1
using Helios.Domain;

namespace Helios.Host.Library;

/// <summary>
/// The Content-Security-Policy an app's own address sends. Every source list starts as what an app may always use (its own files, and a few local forms) and an option
/// that an admin turned On adds exactly its own kind: <c>https:</c> for content, <c>wss:</c> for WebSockets, and so on. Nothing here is ever widened by anything the app says.
/// </summary>
public static class AppPolicy
{
    public static string ContentSecurityPolicy(OutsideChoices allowed, IReadOnlyList<string> network, string portalOrigin)
    {
        static string Sources(string start, bool outside, string add = "https:") => outside ? start + " " + add : start;

        var connect = string.Join(" ", network.Select(h => "https://" + h).Prepend("'self'"));
        if (allowed.IsOn(OutsideOptions.Connect)) connect += " https:";
        if (allowed.IsOn(OutsideOptions.WebSocket)) connect += " wss:";

        var script = "'self' 'unsafe-inline' 'wasm-unsafe-eval'";
        if (allowed.IsOn(OutsideOptions.Eval)) script += " 'unsafe-eval'";
        if (allowed.IsOn(OutsideOptions.Scripts)) script += " https:";

        var policy = new List<string>
        {
            "default-src 'self'",
            $"script-src {script}",
            $"style-src {Sources("'self' 'unsafe-inline'", allowed.IsOn(OutsideOptions.Styles))}",
            $"img-src {Sources("'self' data: blob:", allowed.IsOn(OutsideOptions.Images))}",
            $"media-src {Sources("'self' blob:", allowed.IsOn(OutsideOptions.Media))}",
            $"font-src {Sources("'self' data:", allowed.IsOn(OutsideOptions.Fonts))}",
            $"worker-src {Sources("'self' blob:", allowed.IsOn(OutsideOptions.Workers))}",
            $"connect-src {connect}",
            $"form-action {(allowed.IsOn(OutsideOptions.Forms) ? "https:" : "'none'")}",
            "base-uri 'self'",
            "object-src 'none'",
        };
        if (allowed.IsOn(OutsideOptions.Frames)) policy.Add("frame-src 'self' https:");   // without it, frames fall back to default-src and only the app's own pages may be framed
        policy.Add($"frame-ancestors {portalOrigin}");
        return string.Join("; ", policy);
    }
}
