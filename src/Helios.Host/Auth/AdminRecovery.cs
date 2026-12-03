// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Host.Auth;

/// <summary>
/// How an admin who has lost their password gets back in: run Helios with <c>--recover</c> on the PC it runs on. Helios does not start. It gives the oldest
/// admin account a new starter password, writes the password to <c>recovery-password.txt</c> in the data folder (readable only by the account running Helios,
/// never printed or logged), ends that account's sessions, records it in the audit log, and exits. The admin signs in with the starter password and must choose
/// their own at once. There is no page and no code, so nothing on the network can reach any of it; the only way to use it is to run the program on the PC
/// as the account that owns the data folder, who could already edit the database.
/// </summary>
public static class AdminRecovery
{
    public static string PasswordFile(string dataFolder) => Path.Combine(dataFolder, "recovery-password.txt");

    /// <summary>Does the recovery. Returns the process exit code.</summary>
    public static async Task<int> RunAsync(IServiceProvider services, string dataFolder, TextWriter output, CancellationToken ct = default)
    {
        using var scope = services.CreateScope();
        var accounts = scope.ServiceProvider.GetRequiredService<AccountService>();
        var audit = scope.ServiceProvider.GetRequiredService<Helios.Host.Audit.AuditLog>();

        var password = OneTimeCode.Format(OneTimeCode.Generate());
        var file = PasswordFile(dataFolder);
        OneTimeCode.WriteFile(file, password + Environment.NewLine); // first, so a failure to write never leaves an admin with a password nobody knows
        Helios.Domain.HostUser? admin;
        try { admin = await accounts.SetStarterPasswordForFirstAdminAsync(password, ct); }
        catch { OneTimeCode.DeleteFile(file); throw; }

        if (admin is null)
        {
            OneTimeCode.DeleteFile(file);
            output.WriteLine("There is nothing to recover: no admin has been set up yet. Start Helios and open the setup page.");
            return 0;
        }

        await audit.WarnAsync(admin.UserName, Helios.Domain.AuditAreas.Users, "Reset an admin password with --recover",
            "A starter password was written to the data folder; every session for the account was ended");
        output.WriteLine($"The password for the admin \"{admin.UserName}\" was reset. The starter password is in {file}");
        output.WriteLine("Start Helios, sign in with it, and choose a new password. Every earlier sign-in for that account has ended.");
        return 0;
    }

    /// <summary>At a normal start: once no admin has a starter password any more, the file's password means nothing, so it goes.</summary>
    public static async Task RemoveSpentFileAsync(IServiceProvider services, string dataFolder, CancellationToken ct = default)
    {
        var file = PasswordFile(dataFolder);
        if (!File.Exists(file)) return;
        using var scope = services.CreateScope();
        if (!await scope.ServiceProvider.GetRequiredService<AccountService>().AnAdminHasAStarterPasswordAsync(ct)) OneTimeCode.DeleteFile(file);
    }
}
