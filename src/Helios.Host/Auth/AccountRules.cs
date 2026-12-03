// SPDX-License-Identifier: BUSL-1.1
using System.Text.RegularExpressions;

namespace Helios.Host.Auth;

/// <summary>Input rules shared by setup, user creation, and password change.</summary>
public static partial class AccountRules
{
    public const int MinPasswordLength = 12;
    public const int MaxPasswordLength = 128;

    [GeneratedRegex("^[A-Za-z0-9._-]{3,64}$")]
    private static partial Regex UserNamePattern();

    public static string? NormalizeUserName(string? value) => value?.Trim();

    public static void CheckUserName(string? value, IDictionary<string, string[]> errors, string key = "userName")
    {
        if (value is null || !UserNamePattern().IsMatch(value.Trim()))
            errors[key] = ["Use 3-64 letters, numbers, dots, dashes, or underscores."];
    }

    public static void CheckPassword(string? value, IDictionary<string, string[]> errors, string key = "password")
    {
        if (value is null || value.Length < MinPasswordLength || value.Length > MaxPasswordLength)
            errors[key] = [$"Use {MinPasswordLength}-{MaxPasswordLength} characters."];
    }
}
