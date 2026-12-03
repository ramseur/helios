// SPDX-License-Identifier: BUSL-1.1
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Helios.Apps;

namespace Helios.Tests.Unit;

/// <summary>An admin approves a build once, by its fingerprint. Before each open Helios checks again: a build that changed is not served until it is approved again.</summary>
public sealed class BundleGateTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("helios-gate-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } }

    private static string Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>A small valid bundle whose page says <paramref name="marker"/>, so each marker is a different build.</summary>
    private void Write(string marker)
    {
        var files = new Dictionary<string, byte[]>
        {
            ["wasm/app.wasm"] = [0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00],
            ["app/index.html"] = Encoding.UTF8.GetBytes($"<title>{marker}</title>"),
        };
        foreach (var (rel, bytes) in files)
        {
            var path = Path.Combine(_dir, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
        }

        var manifest = new
        {
            schemaVersion = 1, name = "Gate", version = "1", license = new { id = "MIT" }, runtime = "wasm", entry = "app/index.html",
            builds = new[] { new { target = "wasm32", file = "wasm/app.wasm" } },
            files = files.Select(f => new { path = f.Key, size = f.Value.LongLength, sha256 = Hex(f.Value) }).ToArray(),
        };
        File.WriteAllText(Path.Combine(_dir, "build.json"), JsonSerializer.Serialize(manifest));
    }

    [Fact]
    public void A_build_nobody_has_approved_shows_the_fingerprint_to_approve()
    {
        Write("v1");
        var result = BundleGate.Check(_dir, approvedFingerprint: null);

        Assert.Equal(GateOutcome.NotApproved, result.Outcome);
        Assert.Equal(64, result.Fingerprint!.Length);
    }

    [Fact]
    public void A_build_with_the_approved_fingerprint_may_be_opened()
    {
        Write("v1");
        var shown = BundleGate.Check(_dir, null).Fingerprint;

        var result = BundleGate.Check(_dir, shown);

        Assert.Equal(GateOutcome.Ok, result.Outcome);
        Assert.Equal(shown, result.Fingerprint);
    }

    [Fact]
    public void The_approved_fingerprint_is_compared_without_regard_to_case()
    {
        Write("v1");
        var shown = BundleGate.Check(_dir, null).Fingerprint!;
        Assert.Equal(GateOutcome.Ok, BundleGate.Check(_dir, shown.ToUpperInvariant()).Outcome);
    }

    [Fact]
    public void A_build_that_changed_after_approval_is_refused_until_it_is_approved_again()
    {
        Write("v1");
        var approved = BundleGate.Check(_dir, null).Fingerprint;

        Write("v2"); // the files and the manifest are rewritten consistently, so the bundle is still valid: only its fingerprint moved
        var changed = BundleGate.Check(_dir, approved);

        Assert.Equal(GateOutcome.Changed, changed.Outcome);
        Assert.NotEqual(approved, changed.Fingerprint);
        Assert.Equal(GateOutcome.Ok, BundleGate.Check(_dir, changed.Fingerprint).Outcome); // approving the new fingerprint opens it
    }

    [Fact]
    public void A_file_changed_behind_the_manifests_back_is_invalid_and_never_opens_even_when_approved()
    {
        Write("v1");
        var approved = BundleGate.Check(_dir, null).Fingerprint;

        File.WriteAllText(Path.Combine(_dir, "app", "index.html"), "<title>tampered</title>");
        var result = BundleGate.Check(_dir, approved);

        Assert.Equal(GateOutcome.Invalid, result.Outcome);
        Assert.Null(result.Fingerprint);
        Assert.Contains(result.Report.Issues, i => i.Code is "hash-mismatch" or "size-mismatch");
    }

    [Fact]
    public void A_missing_folder_is_invalid()
    {
        var result = BundleGate.Check(Path.Combine(_dir, "gone"), "a");
        Assert.Equal(GateOutcome.Invalid, result.Outcome);
    }
}
