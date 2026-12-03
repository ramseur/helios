// SPDX-License-Identifier: BUSL-1.1
using Helios.Apps;

namespace Helios.Host.Library;

/// <summary>A test app that ships with Helios and can be added with one click.</summary>
public sealed record SampleOffer(string Name, string Description, string License, string Folder, string Fingerprint);

/// <summary>
/// The Helios Check test app: built from <c>samples/helios-check</c> with Helios's own Build from source and shipped beside Helios in
/// <c>samples/helios-check</c>. It is Helios's own work under CC0, not a third party's app. The admin still adds it (and approves its fingerprint) like any
/// other app; it is never added without being asked. Its folder is the one place outside an app's own folder that may be an app folder even when Helios
/// is installed in a protected location, because Helios put it there.
/// </summary>
public sealed class SampleApps(string folder)
{
    public const string HeliosCheckName = "Helios Check";

    public string HeliosCheckFolder => Path.GetFullPath(folder);

    /// <summary>The offer, or null if the shipped copy is missing or doesn't validate (then nothing is shown).</summary>
    public SampleOffer? HeliosCheck()
    {
        if (!Directory.Exists(HeliosCheckFolder)) return null;
        var gate = BundleGate.Check(HeliosCheckFolder, null);
        return gate.Outcome != GateOutcome.NotApproved || gate.Fingerprint is null
            ? null
            : new SampleOffer(HeliosCheckName,
                "A small app that shows whether this browser and this host can run apps well: a picture drawn by WebAssembly, threads, SIMD and large memory, and live keyboard, mouse and controller input. It uses no camera, no microphone and no network.",
                "CC0-1.0", HeliosCheckFolder, gate.Fingerprint);
    }
}
