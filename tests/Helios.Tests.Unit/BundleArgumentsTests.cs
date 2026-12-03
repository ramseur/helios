// SPDX-License-Identifier: BUSL-1.1
using System.Text;
using System.Text.Json;
using Helios.Apps;
using Helios.Host.Library;

namespace Helios.Tests.Unit;

/// <summary>Start-up arguments in <c>build.json</c> (plan W16 step 1): checked when packing and validating, covered by the fingerprint, and written into the entry page as text only.</summary>
public sealed class BundleArgumentsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("helios-args-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private BundleReport Pack(string name, IReadOnlyList<string>? arguments)
    {
        var folder = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.Combine(folder, "app"));
        File.WriteAllBytes(Path.Combine(folder, "app", "module.wasm"), [0x00, 0x61, 0x73, 0x6D, 1, 0, 0, 0]);
        File.WriteAllText(Path.Combine(folder, "app", "index.html"), "<html><head></head><body></body></html>");
        return BundlePacker.Pack(folder, new PackRequest("T", "1", "P", "MIT", "https://example.org/t", "https://example.org/s", "app/index.html",
            [new PackBuild("wasm32", "app/module.wasm")], [], null, Arguments: arguments));
    }

    [Fact]
    public void A_build_with_arguments_keeps_them_in_order_and_a_build_without_has_none()
    {
        var with = Pack("with", ["-set", "basedir", "/data", "-fullscreen"]);
        Assert.True(with.IsValid, with.Describe());
        Assert.Equal(["-set", "basedir", "/data", "-fullscreen"], with.Manifest!.Arguments);
        Assert.Contains("\"arguments\":[\"-set\",\"basedir\",\"/data\",\"-fullscreen\"]", File.ReadAllText(Path.Combine(_dir, "with", "build.json")));

        var without = Pack("without", null);
        Assert.True(without.IsValid);
        Assert.Null(without.Manifest!.Arguments);
        Assert.DoesNotContain("arguments", File.ReadAllText(Path.Combine(_dir, "without", "build.json")));
    }

    [Fact]
    public void The_fingerprint_changes_with_the_arguments_so_a_changed_list_has_to_be_approved_again()
    {
        var a = Pack("a", ["-x"]).Fingerprint;
        var other = Pack("b", ["-y"]).Fingerprint;
        var none = Pack("c", null).Fingerprint;
        Assert.NotNull(a);
        Assert.NotEqual(a, other);
        Assert.NotEqual(a, none);

        // editing the list in build.json after approval is caught when the folder is checked against the approved fingerprint
        var folder = Path.Combine(_dir, "a");
        Assert.Equal(GateOutcome.Ok, BundleGate.Check(folder, a).Outcome);
        var path = Path.Combine(folder, "build.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("[\"-x\"]", "[\"-x\",\"--evil\"]"));
        Assert.Equal(GateOutcome.Changed, BundleGate.Check(folder, a).Outcome);
    }

    [Theory]
    [InlineData("")]
    [InlineData("line\nbreak")]
    [InlineData("tab\there")]
    [InlineData("nul\0char")]
    public void An_empty_argument_or_one_with_a_control_character_is_refused(string argument)
    {
        var report = Pack("bad", [argument]);
        Assert.False(report.IsValid);
        Assert.Contains(report.Issues, i => i.Code == "arguments-invalid" && i.IsError);
    }

    [Fact]
    public void Too_many_arguments_or_too_long_ones_are_refused_and_the_limits_themselves_pass()
    {
        Assert.True(Pack("many-ok", Enumerable.Repeat("a", BundleValidator.MaxArguments).ToList()).IsValid);
        Assert.False(Pack("many", Enumerable.Repeat("a", BundleValidator.MaxArguments + 1).ToList()).IsValid);
        Assert.True(Pack("long-ok", [new string('a', BundleValidator.MaxArgumentLength)]).IsValid);
        Assert.False(Pack("long", [new string('a', BundleValidator.MaxArgumentLength + 1)]).IsValid);
        // 64 arguments of 100 characters is 6,400 in all: each is fine, together they are over the 4,096 limit
        Assert.False(Pack("total", Enumerable.Repeat(new string('a', 100), 64).ToList()).IsValid);
    }

    [Theory]
    [InlineData("\"arguments\":\"not a list\"")]
    [InlineData("\"arguments\":[1,2]")]
    [InlineData("\"arguments\":[\"ok\",null]")]
    public void Arguments_in_build_json_that_are_not_a_list_of_text_are_refused(string fragment)
    {
        var folder = Path.Combine(_dir, "raw");
        Assert.True(Pack("raw", null).IsValid);
        var path = Path.Combine(folder, "build.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"files\":", fragment + ",\"files\":"));
        var parsed = BundleManifest.Parse(File.ReadAllText(path));
        Assert.Null(parsed.Manifest);
        Assert.Contains(parsed.Problems, p => p.Message.Contains("arguments"));
    }

    [Fact]
    public void The_entry_page_gets_the_arguments_as_text_only_and_nothing_when_there_are_none()
    {
        var page = "<html><head><title>x</title></head><body></body></html>"u8.ToArray();
        string[] tricky = ["+set", "</script><script>alert(1)</script>", "a\"b", "it's", "x&y", "\u2028line", "caf\u00e9"];
        var served = Encoding.UTF8.GetString(FrameProbe.Inject(page, arguments: tricky)!);

        Assert.DoesNotContain("</script><script>alert", served);          // nothing in an argument can close the script
        var start = served.IndexOf("self.__heliosArgs=", StringComparison.Ordinal);
        Assert.True(start > 0);
        var json = served[(start + "self.__heliosArgs=".Length)..served.IndexOf(";</script>", start, StringComparison.Ordinal)];
        Assert.Equal(tricky, JsonSerializer.Deserialize<string[]>(json));    // and the page reads back exactly what was written
        Assert.DoesNotContain('\u2028', served);

        Assert.DoesNotContain("__heliosArgs", Encoding.UTF8.GetString(FrameProbe.Inject(page)!));
        Assert.DoesNotContain("__heliosArgs", Encoding.UTF8.GetString(FrameProbe.Inject(page, arguments: [])!));
    }
}
