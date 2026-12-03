// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Host.Auth;

/// <summary>
/// The first visitor to a new host creates the admin, so setting up needs a one-time code that only someone who can read this PC's data folder has.
/// Helios makes the code when it starts with no admin yet (first run) and writes it to <c>setup-code.txt</c> in the data folder, readable only by the account
/// running Helios. The code is never printed or logged (a console or a log can be recorded or shared); the console only says where the file is.
/// The file is removed once the admin exists. A new code is made each time Helios starts before setup is done.
/// </summary>
public sealed class SetupCode(string dataFolder, ILogger<SetupCode> log)
{
    private readonly object _gate = new();
    private string? _code;

    public string FilePath => Path.Combine(dataFolder, "setup-code.txt");

    /// <summary>Whether this visit has to type the code: every real visit does. Only a visit with no address at all (the tests, in-process) is exempt.</summary>
    public static bool RequiredFor(System.Net.IPAddress? peer) => peer is not null;

    /// <summary>Makes the code if there isn't one and writes it where the owner can find it. Says where the file is, not what is in it.</summary>
    public void Ensure()
    {
        lock (_gate)
        {
            if (_code is not null) return;
            _code = OneTimeCode.Generate();
            OneTimeCode.WriteFile(FilePath, OneTimeCode.Format(_code) + Environment.NewLine);
            Console.WriteLine($"This host isn't set up yet. Setting it up needs the setup code in {FilePath}");
            log.LogInformation("Waiting for the first admin to be set up. The setup code is in {File}.", FilePath);
        }
    }

    public bool Matches(string? typed)
    {
        string? code;
        lock (_gate) code = _code;
        return code is not null && OneTimeCode.Matches(code, typed);
    }

    /// <summary>The admin exists: the code is no longer needed anywhere.</summary>
    public void Clear()
    {
        lock (_gate) _code = null;
        OneTimeCode.DeleteFile(FilePath);
    }
}
