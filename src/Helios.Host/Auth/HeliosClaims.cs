// SPDX-License-Identifier: BUSL-1.1
using System.Security.Claims;
using Helios.Domain;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Helios.Host.Auth;

/// <summary>Claims carried in the session cookie. They are rebuilt from the database on every request.</summary>
public static class HeliosClaims
{
    public const string Stamp = "helios:stamp";
    public const string IsAdmin = "helios:admin";
    public const string TermsOk = "helios:terms_ok";
    public const string MustChange = "helios:must_change";

    public const string MemberPolicy = "Member";
    public const string AdminPolicy = "Admin";

    public static ClaimsPrincipal Build(HostUser user, bool termsAccepted)
    {
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim(ClaimTypes.Name, user.UserName),
            new Claim(Stamp, user.SecurityStamp),
            new Claim(IsAdmin, Flag(user.IsAdmin)),
            new Claim(TermsOk, Flag(termsAccepted)),
            new Claim(MustChange, Flag(user.MustChangePassword)),
        ], CookieAuthenticationDefaults.AuthenticationScheme);

        return new ClaimsPrincipal(identity);
    }

    public static int UserId(this ClaimsPrincipal user) => int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public static bool Is(this ClaimsPrincipal user, string claim) => user.FindFirstValue(claim) == "true";

    private static string Flag(bool value) => value ? "true" : "false";
}
