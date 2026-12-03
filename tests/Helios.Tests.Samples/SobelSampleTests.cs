// SPDX-License-Identifier: BUSL-1.1
using System.Security.Cryptography;
using Helios.Apps;

namespace Helios.Tests.Samples;

/// <summary>
/// Stages S1 and S2 of the sample acceptance test (doc/plan.md): MDN's prebuilt "wasm-sobel" WebAssembly example, pinned to one upstream commit, packaged
/// by scripts/make-sample-sobel.ps1 into artifacts/samples/wasm-sobel. If the sample has not been made, these tests FAIL (they never skip), with the
/// command to run, so a green run always means the real sample was checked.
/// </summary>
public sealed class SobelSampleTests : IDisposable
{
    private const string PinnedCommit = "49a0e4ce800c64f5365e56745b53163bc252c25a";
    private readonly string _copy = Directory.CreateTempSubdirectory("helios-sample-").FullName;
    public void Dispose() { try { Directory.Delete(_copy, recursive: true); } catch (IOException) { } }

    internal static string Folder
    {
        get
        {
            var fromEnvironment = Environment.GetEnvironmentVariable("HELIOS_SAMPLE_SOBEL");
            if (!string.IsNullOrWhiteSpace(fromEnvironment)) return fromEnvironment;
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Helios.slnx"))) dir = dir.Parent;
            return Path.Combine(dir?.FullName ?? ".", "artifacts", "samples", "wasm-sobel");
        }
    }

    internal static string Existing()
    {
        Assert.True(Directory.Exists(Folder), $"The sample is not there. Run: pwsh scripts/make-sample-sobel.ps1   (looked in {Folder})");
        return Folder;
    }

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private void CopySample()
    {
        foreach (var file in Directory.EnumerateFiles(Existing(), "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(_copy, Path.GetRelativePath(Existing(), file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    [Fact]
    public void S1_the_packaged_sample_is_a_valid_bundle_with_nothing_to_warn_about()
    {
        var report = BundleValidator.Validate(Existing());

        Assert.True(report.IsValid, string.Join("; ", report.Issues.Select(i => $"{i.Code} [{i.Path}]: {i.Message}")));
        Assert.Empty(report.Issues); // the license notice standard is fully met
        Assert.Equal(8, report.Manifest!.Files.Count);
        Assert.Equal("CC0-1.0 AND MIT", report.Manifest.License.Id);
        Assert.Contains(PinnedCommit, report.Manifest.License.SourceUrl);
        Assert.Equal("app/NOTICES.txt", report.Manifest.Notices);
        Assert.Equal(["wasm32"], report.Manifest.Builds.Select(b => b.Target));
        Assert.Empty(report.Manifest.Network); // it contacts no other site
    }

    [Fact]
    public void S1_the_files_are_exactly_upstreams_at_the_pinned_commit()
    {
        var app = Path.Combine(Existing(), "app");
        Assert.Equal("8d8d34cba98377784b8593a2c1d8ab51c56172bde1bafb6f78556ed198e57cdd", Sha(Path.Combine(app, "change.wasm")));
        Assert.Equal("7fafe1a6daf1869f4e3ebda0046678c60d9a2a7c1c9bb5c9bfc0d7eb1927b63c", Sha(Path.Combine(app, "index.html")));
        Assert.Equal("7647aa78d6575a98198e1634778706f89ea30dea47c62de6ef132c3c01ed5cd1", Sha(Path.Combine(app, "sobel.js")));
        Assert.Equal("025f8c4eea93e390598256414c3ff5a1ed99e37273732b982b194a511c361ebe", Sha(Path.Combine(app, "change.js")));
    }

    [Fact]
    public void S1_the_notices_file_names_every_component_and_carries_the_license_texts()
    {
        var notices = File.ReadAllText(Path.Combine(Existing(), "app", "NOTICES.txt"));

        foreach (var expected in new[] { "WASM Sobel", "Miguel Mota", "Smoothie Charts", "Joe Walnes", "Emscripten", PinnedCommit,
                                          "CC0 1.0 Universal", "Permission is hereby granted, free of charge" })
            Assert.Contains(expected, notices);
        Assert.Contains("NOT itemised", notices); // the known gap is stated, not hidden
    }

    [Fact]
    public void S2_the_gate_asks_for_approval_once_then_opens_and_refuses_a_changed_copy()
    {
        CopySample();

        var first = BundleGate.Check(_copy, approvedFingerprint: null);
        Assert.Equal(GateOutcome.NotApproved, first.Outcome);

        Assert.Equal(GateOutcome.Ok, BundleGate.Check(_copy, first.Fingerprint).Outcome);

        File.AppendAllText(Path.Combine(_copy, "app", "sobel.js"), "\n// changed after approval\n");
        var tampered = BundleGate.Check(_copy, first.Fingerprint);
        Assert.Equal(GateOutcome.Invalid, tampered.Outcome); // the file no longer matches the manifest's hash
        Assert.Contains(tampered.Report.Issues, i => i.Code is "hash-mismatch" or "size-mismatch");
    }

    [Fact]
    public void S2_a_rewritten_copy_is_valid_again_but_is_a_new_build_that_needs_approving()
    {
        CopySample();
        var approved = BundleGate.Check(_copy, null).Fingerprint;

        File.AppendAllText(Path.Combine(_copy, "app", "sobel.js"), "\n// an update\n");
        var repacked = BundlePacker.Pack(_copy, new PackRequest(
            "WASM Sobel (MDN example)", "git-49a0e4c", "MDN contributors", "CC0-1.0 AND MIT",
            "https://example.org/terms", "https://example.org/source", "app/index.html", [new PackBuild("wasm32", "app/change.wasm")], [], "app/NOTICES.txt"));
        Assert.True(repacked.IsValid);

        Assert.Equal(GateOutcome.Changed, BundleGate.Check(_copy, approved).Outcome);
    }
}
