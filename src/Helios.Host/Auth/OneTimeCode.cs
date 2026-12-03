// SPDX-License-Identifier: BUSL-1.1
using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Helios.Host.Auth;

/// <summary>Random codes for the host owner (setup and recovery): long enough that guessing is hopeless, easy to read out and type.</summary>
public static class OneTimeCode
{
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // no 0/O or 1/I
    public const int Length = 20; // 32 letters and digits each: 100 bits

    /// <summary>A new code without dashes, from the operating system's random source.</summary>
    public static string Generate()
    {
        var chars = new char[Length];
        for (var i = 0; i < chars.Length; i++) chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return new string(chars);
    }

    /// <summary>XXXX-XXXX-XXXX-XXXX-XXXX, the way it is shown.</summary>
    public static string Format(string code) => string.Join('-', Enumerable.Range(0, code.Length / 4).Select(i => code.Substring(i * 4, 4)));

    /// <summary>What was typed, reduced to letters and digits in capitals, so case, dashes and spaces don't matter.</summary>
    public static string Clean(string? typed) => typed is null ? "" : new string(typed.Where(char.IsAsciiLetterOrDigit).ToArray()).ToUpperInvariant();

    public static bool Matches(string code, string? typed) =>
        CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(Clean(typed)), System.Text.Encoding.ASCII.GetBytes(code));

    /// <summary>
    /// Writes a code file only the account running Helios can read (mode 600 on Linux, only that account on Windows). If the file can't be
    /// written the console line is still there, so this never throws.
    /// </summary>
    public static void WriteFile(string path, string text)
    {
        try
        {
            File.Delete(path); // so the permissions below apply to a new file, not an old one
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(path, options))
            using (var writer = new StreamWriter(stream)) writer.Write(text);
            if (OperatingSystem.IsWindows()) OwnerOnly(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static void DeleteFile(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void OwnerOnly(string path)
    {
        try
        {
            var info = new FileInfo(path);
            var security = info.GetAccessControl();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false); // no rules from the folder
            if (WindowsIdentity.GetCurrent().User is { } me)
                security.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl, AccessControlType.Allow));
            info.SetAccessControl(security);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or PlatformNotSupportedException) { }
    }
}
