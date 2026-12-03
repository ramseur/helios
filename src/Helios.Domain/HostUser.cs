// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Domain;

public sealed class HostUser
{
    public int Id { get; set; }
    public string UserName { get; set; } = "";

    /// <summary>Salted, slow hash from ASP.NET Core's password hasher. The password itself is never stored.</summary>
    public string PasswordHash { get; set; } = "";

    public bool IsAdmin { get; set; }

    /// <summary>Set for accounts an admin created: the user must choose their own password at first sign-in.</summary>
    public bool MustChangePassword { get; set; }

    /// <summary>Changes whenever the password changes, which signs out every other session of this user.</summary>
    public string SecurityStamp { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>"light", "dark", or empty to match the device.</summary>
    public string Theme { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }
}
