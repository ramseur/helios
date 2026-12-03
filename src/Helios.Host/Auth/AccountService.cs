// SPDX-License-Identifier: BUSL-1.1
using Helios.Data;
using Helios.Domain;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Helios.Host.Auth;

public enum AccountFailure
{
    None,
    Invalid,
    Conflict,
    WrongPassword,
    NotFound,
    IsSelf,
}

public sealed record AccountResult(
    AccountFailure Failure,
    IReadOnlyDictionary<string, string[]>? Errors = null,
    string? Message = null,
    HostUser? User = null)
{
    public bool Succeeded => Failure == AccountFailure.None;

    public static AccountResult Success(HostUser? user = null) => new(AccountFailure.None, User: user);
    public static AccountResult Invalid(IReadOnlyDictionary<string, string[]> errors) => new(AccountFailure.Invalid, errors);
    public static AccountResult Invalid(string field, string message) =>
        new(AccountFailure.Invalid, new Dictionary<string, string[]> { [field] = [message] });
    public static AccountResult Fail(AccountFailure failure, string message) => new(failure, Message: message);
}

public sealed record UserSummary(int Id, string UserName, bool IsAdmin, bool MustChangePassword, bool TermsAccepted, DateTimeOffset CreatedAt);

/// <summary>
/// Everything about accounts that is not HTTP: setup, sign-in checks, legal acceptance, passwords, and
/// admin user management. The JSON API and the pages both call this, so the rules live in one place.
/// </summary>
public sealed class AccountService(HeliosDbContext db, IPasswordHasher<HostUser> hasher, TimeProvider clock, UserSnapshotCache remembered)
{
    // One process owns the database, so a lock is enough to stop two simultaneous first-run requests.
    private static readonly SemaphoreSlim SetupGate = new(1, 1);

    // Verified against when a user name doesn't exist, so unknown names take as long as wrong passwords.
    private static string? _dummyHash;
    private static readonly HostUser DummyUser = new() { UserName = "-" };

    public Task<bool> IsSetUpAsync(CancellationToken ct) => db.Users.AnyAsync(ct);

    public async Task<AccountResult> CreateFirstAdminAsync(string? userName, string? password, bool acceptTerms, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (!acceptTerms) errors["acceptTerms"] = ["You must accept the Legal Notice to continue."];
        AccountRules.CheckUserName(userName, errors);
        AccountRules.CheckPassword(password, errors);
        if (errors.Count > 0) return AccountResult.Invalid(errors);

        await SetupGate.WaitAsync(ct);
        try
        {
            if (await db.Users.AnyAsync(ct)) return AccountResult.Fail(AccountFailure.Conflict, "This host is already set up.");

            var now = clock.GetUtcNow();
            var user = new HostUser { UserName = AccountRules.NormalizeUserName(userName)!, IsAdmin = true, CreatedAt = now };
            user.PasswordHash = hasher.HashPassword(user, password!);
            db.Users.Add(user);
            await db.SaveChangesAsync(ct);

            db.TermsAcceptances.Add(new TermsAcceptance { UserId = user.Id, UserName = user.UserName, AcceptedAt = now, LegalVersion = LegalNotice.CurrentVersion });
            await db.SaveChangesAsync(ct);
            return AccountResult.Success(user);
        }
        finally
        {
            SetupGate.Release();
        }
    }

    /// <summary>Returns the user if the password is right, otherwise null. Unknown names and wrong passwords look identical.</summary>
    public async Task<HostUser?> VerifyLoginAsync(string? userName, string? password, CancellationToken ct)
    {
        var name = AccountRules.NormalizeUserName(userName) ?? "";
        var attempt = password ?? "";
        var user = await db.Users.SingleOrDefaultAsync(u => u.UserName == name, ct);

        _dummyHash ??= hasher.HashPassword(DummyUser, "timing-equalizer-not-a-real-password");
        var result = hasher.VerifyHashedPassword(user ?? DummyUser, user?.PasswordHash ?? _dummyHash, attempt);
        if (user is null || result == PasswordVerificationResult.Failed) return null;

        if (result == PasswordVerificationResult.SuccessRehashNeeded)
        {
            user.PasswordHash = hasher.HashPassword(user, attempt);
            await db.SaveChangesAsync(ct);
        }

        return user;
    }

    /// <summary>The person's most recent Legal Notice acceptance (of any version), or null if they have none.</summary>
    public async Task<TermsAcceptance?> GetLatestAcceptanceAsync(int userId, CancellationToken ct) =>
        // SQLite can't sort DateTimeOffset, and a person has only a handful of acceptances, so order after loading.
        (await db.TermsAcceptances.AsNoTracking().Where(t => t.UserId == userId).ToListAsync(ct))
            .OrderByDescending(t => t.AcceptedAt).FirstOrDefault();

    public Task<bool> HasAcceptedCurrentTermsAsync(int userId, CancellationToken ct) =>
        db.TermsAcceptances.AnyAsync(t => t.UserId == userId && t.LegalVersion == LegalNotice.CurrentVersion, ct);

    public async Task<AccountResult> AcceptTermsAsync(int userId, bool accept, CancellationToken ct)
    {
        if (!accept) return AccountResult.Invalid("accept", "You must accept the Legal Notice to continue.");

        if (!await HasAcceptedCurrentTermsAsync(userId, ct))
        {
            var name = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.UserName).FirstOrDefaultAsync(ct) ?? "";
            db.TermsAcceptances.Add(new TermsAcceptance { UserId = userId, UserName = name, AcceptedAt = clock.GetUtcNow(), LegalVersion = LegalNotice.CurrentVersion });
            await db.SaveChangesAsync(ct);
        }

        return AccountResult.Success();
    }

    /// <summary>
    /// Changes the signed-in person's own password and signs out their other sessions. A person who is still on a starter password (an admin chose it,
    /// and they have just signed in with it) is not asked for it again; everyone else must give the current password, so a stolen session
    /// cookie alone can't take the account over. The new one must be strong and different from the current one. Returns the updated user.
    /// </summary>
    public async Task<AccountResult> ChangePasswordAsync(int userId, string? newPassword, string? currentPassword, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        AccountRules.CheckPassword(newPassword, errors, "newPassword");
        if (errors.Count > 0) return AccountResult.Invalid(errors);

        var user = await db.Users.SingleAsync(u => u.Id == userId, ct);
        if (!user.MustChangePassword && hasher.VerifyHashedPassword(user, user.PasswordHash, currentPassword ?? "") == PasswordVerificationResult.Failed)
            return AccountResult.Invalid("currentPassword", "That isn't your current password.");
        if (hasher.VerifyHashedPassword(user, user.PasswordHash, newPassword!) != PasswordVerificationResult.Failed)
            return AccountResult.Invalid("newPassword", "Choose a password you haven't used just now.");

        user.PasswordHash = hasher.HashPassword(user, newPassword!);
        user.MustChangePassword = false;
        user.SecurityStamp = Guid.NewGuid().ToString("N"); // signs out this user's other sessions
        await db.SaveChangesAsync(ct);
        return AccountResult.Success(user);
    }

    /// <summary>
    /// Only <c>--recover</c> calls this. Gives the oldest admin a starter password (they must replace it at sign-in) and ends every session the account has.
    /// Returns that admin, or null when no admin exists.
    /// </summary>
    public async Task<HostUser?> SetStarterPasswordForFirstAdminAsync(string starterPassword, CancellationToken ct)
    {
        var user = await db.Users.Where(u => u.IsAdmin).OrderBy(u => u.Id).FirstOrDefaultAsync(ct);
        if (user is null) return null;

        user.PasswordHash = hasher.HashPassword(user, starterPassword);
        user.MustChangePassword = true;
        user.SecurityStamp = Guid.NewGuid().ToString("N");
        await db.SaveChangesAsync(ct);
        return user;
    }

    public Task<bool> AnAdminHasAStarterPasswordAsync(CancellationToken ct) => db.Users.AnyAsync(u => u.IsAdmin && u.MustChangePassword, ct);

    public static readonly IReadOnlyList<string> Themes = ["", "light", "dark"];

    /// <summary>How this person wants Helios to look. Every page asks, and the request's own sign-in check has just read the person, so what it remembered is used (W15 step 4).</summary>
    public async Task<string> GetThemeAsync(int userId, CancellationToken ct) =>
        remembered.TryGet(userId, out var known, out _)
            ? known.Theme ?? ""
            : await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Theme).SingleOrDefaultAsync(ct) ?? "";

    /// <summary>Saves how this person wants Helios to look: "light", "dark", or empty to match their device.</summary>
    public async Task<bool> SetThemeAsync(int userId, string? theme, CancellationToken ct)
    {
        theme ??= "";
        if (!Themes.Contains(theme)) return false;
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return false;
        user.Theme = theme;   // a tracked save, not a bulk update, so it passes the hook that forgets what is remembered about people (W15 step 4)
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<UserSummary>> ListUsersAsync(CancellationToken ct)
    {
        var users = await db.Users.AsNoTracking().OrderBy(u => u.Id).ToListAsync(ct);
        var accepted = (await db.TermsAcceptances.AsNoTracking()
            .Where(t => t.LegalVersion == LegalNotice.CurrentVersion)
            .Select(t => t.UserId).ToListAsync(ct)).ToHashSet();

        return users.Select(u => new UserSummary(u.Id, u.UserName, u.IsAdmin, u.MustChangePassword, accepted.Contains(u.Id), u.CreatedAt)).ToList();
    }

    /// <summary>
    /// The admin chooses a starting password and tells the person. They must replace it at first sign-in. The admin also chooses the role: a member (the default)
    /// or another admin; any number of people can be admins.
    /// </summary>
    public async Task<AccountResult> CreateUserAsync(string? userName, string? password, bool isAdmin, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        AccountRules.CheckUserName(userName, errors);
        AccountRules.CheckPassword(password, errors);
        if (errors.Count > 0) return AccountResult.Invalid(errors);

        var name = AccountRules.NormalizeUserName(userName)!;
        if (await db.Users.AnyAsync(u => u.UserName == name, ct))
            return AccountResult.Fail(AccountFailure.Conflict, "That user name is taken.");

        var user = new HostUser { UserName = name, IsAdmin = isAdmin, MustChangePassword = true, CreatedAt = clock.GetUtcNow() };
        user.PasswordHash = hasher.HashPassword(user, password!);
        db.Users.Add(user);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear(); // the same name was added at the same moment
            return AccountResult.Fail(AccountFailure.Conflict, "That user name is taken.");
        }
        return AccountResult.Success(user);
    }

    /// <summary>
    /// Makes someone an admin or an ordinary member. Roles are read from the database on every request, so it applies at once.
    /// You can't change your own role, so there is always at least one admin.
    /// </summary>
    public async Task<AccountResult> SetAdminAsync(int id, bool isAdmin, int actingUserId, CancellationToken ct)
    {
        if (id == actingUserId) return AccountResult.Fail(AccountFailure.IsSelf, "You can't change your own role. Ask another admin.");

        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == id, ct);
        if (user is null) return AccountResult.Fail(AccountFailure.NotFound, "No such user.");

        user.IsAdmin = isAdmin;
        await db.SaveChangesAsync(ct);
        return AccountResult.Success(user);
    }

    /// <summary>Ends every session this person has, on every device, by replacing their security stamp.</summary>
    public async Task<AccountResult> SignOutEverywhereAsync(int id, CancellationToken ct)
    {
        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == id, ct);
        if (user is null) return AccountResult.Fail(AccountFailure.NotFound, "No such user.");

        user.SecurityStamp = Guid.NewGuid().ToString("N");
        await db.SaveChangesAsync(ct);
        return AccountResult.Success(user);
    }

    public async Task<AccountResult> RemoveUserAsync(int id, int actingUserId, CancellationToken ct)
    {
        if (id == actingUserId) return AccountResult.Fail(AccountFailure.IsSelf, "You can't remove your own account.");

        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == id, ct);
        if (user is null) return AccountResult.Fail(AccountFailure.NotFound, "No such user.");

        // What they stated and accepted is kept, with their name on it: it is the record of who said what. Their statements end here, since nobody can use them.
        var now = clock.GetUtcNow();
        await db.AppStatements.Where(s => s.UserId == id && s.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now).SetProperty(x => x.EndReason, "The person was removed"), ct);
        db.Users.Remove(user); // sessions end with them; their statements and acceptances stay, no longer linked to an account
        await db.SaveChangesAsync(ct);
        return AccountResult.Success(user);
    }
}
