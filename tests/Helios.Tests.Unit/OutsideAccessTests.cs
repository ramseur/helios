// SPDX-License-Identifier: BUSL-1.1
using Helios.Domain;
using Helios.Host.Library;

namespace Helios.Tests.Unit;

/// <summary>Outside access: what an admin allowed an app to reach, how it is saved and approved, and the security policy built from it. An option that is Off stays blocked; one that is On opens exactly its own kind.</summary>
public sealed class OutsideAccessTests
{
    private const string Portal = "http://localhost:5171";

    private static string Policy(params string[] on) => AppPolicy.ContentSecurityPolicy(OutsideChoices.Of(on), [], Portal);

    private static string Directive(string policy, string name) =>
        policy.Split("; ").Single(d => d.StartsWith(name + " ", StringComparison.Ordinal));

    [Fact]
    public void With_nothing_allowed_the_policy_is_exactly_what_it_always_was()
    {
        Assert.Equal(
            "default-src 'self'; script-src 'self' 'unsafe-inline' 'wasm-unsafe-eval'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; media-src 'self' blob:; font-src 'self' data:; " +
            "worker-src 'self' blob:; connect-src 'self'; form-action 'none'; base-uri 'self'; object-src 'none'; frame-ancestors http://localhost:5171",
            Policy());
    }

    [Theory]
    [InlineData(OutsideOptions.Scripts, "script-src", "'self' 'unsafe-inline' 'wasm-unsafe-eval' https:")]
    [InlineData(OutsideOptions.Styles, "style-src", "'self' 'unsafe-inline' https:")]
    [InlineData(OutsideOptions.Fonts, "font-src", "'self' data: https:")]
    [InlineData(OutsideOptions.Images, "img-src", "'self' data: blob: https:")]
    [InlineData(OutsideOptions.Media, "media-src", "'self' blob: https:")]
    [InlineData(OutsideOptions.Workers, "worker-src", "'self' blob: https:")]
    [InlineData(OutsideOptions.Connect, "connect-src", "'self' https:")]
    [InlineData(OutsideOptions.WebSocket, "connect-src", "'self' wss:")]
    [InlineData(OutsideOptions.Forms, "form-action", "https:")]
    [InlineData(OutsideOptions.Eval, "script-src", "'self' 'unsafe-inline' 'wasm-unsafe-eval' 'unsafe-eval'")]
    public void An_option_that_is_on_opens_exactly_its_own_kind(string option, string directive, string expected)
    {
        var on = Policy(option);

        Assert.Equal($"{directive} {expected}", Directive(on, directive));
        // and nothing else changed: every other directive is what it is with nothing allowed
        var none = Policy();
        foreach (var other in none.Split("; ").Where(d => !d.StartsWith(directive + " ", StringComparison.Ordinal)))
            Assert.Contains(other, on.Split("; "));
    }

    [Fact]
    public void Frames_add_their_own_directive_and_leave_the_rest_alone()
    {
        var on = Policy(OutsideOptions.Frames);

        Assert.Equal("frame-src 'self' https:", Directive(on, "frame-src"));
        Assert.DoesNotContain("frame-src", Policy());
        Assert.Contains("frame-ancestors http://localhost:5171", on);                       // the app is still framed by the portal only
    }

    [Fact]
    public void Running_text_as_code_does_not_open_outside_scripts_and_outside_scripts_do_not_allow_it()
    {
        Assert.DoesNotContain("https:", Directive(Policy(OutsideOptions.Eval), "script-src"));
        Assert.DoesNotContain("'unsafe-eval'", Directive(Policy(OutsideOptions.Scripts), "script-src"));
        Assert.Contains("'unsafe-eval'", Directive(Policy(OutsideOptions.Scripts, OutsideOptions.Eval), "script-src"));
    }

    [Fact]
    public void An_option_that_is_not_a_kind_of_content_never_widens_the_policy()
    {
        // building with no WebAssembly file and the unbuilt device and download options change nothing here
        Assert.Equal(Policy(), Policy(OutsideOptions.NoWasm));
        Assert.Equal(Policy(), Policy(OutsideOptions.Camera, OutsideOptions.Location, OutsideOptions.Usb, OutsideOptions.Download));
    }

    [Fact]
    public void The_manifests_network_hosts_stay_in_connect_src_with_or_without_the_connections_option()
    {
        var withHosts = AppPolicy.ContentSecurityPolicy(OutsideChoices.None, ["rt.example.org"], Portal);
        Assert.Equal("connect-src 'self' https://rt.example.org", Directive(withHosts, "connect-src"));
        Assert.Equal("connect-src 'self' https://rt.example.org https: wss:", Directive(AppPolicy.ContentSecurityPolicy(OutsideChoices.Of([OutsideOptions.Connect, OutsideOptions.WebSocket]), ["rt.example.org"], Portal), "connect-src"));
    }

    [Fact]
    public void What_is_stored_can_never_open_more_than_the_options_define()
    {
        Assert.True(OutsideChoices.Parse(null).IsEmpty);
        Assert.True(OutsideChoices.Parse("not json").IsEmpty);
        Assert.Equal(["scripts"], OutsideChoices.Parse("""["scripts","made-up","camera","download"]""").Options);   // unknown and not-yet-built options are dropped
        Assert.True(OutsideChoices.FromForm(new Dictionary<string, string> { ["scripts"] = "off", ["styles"] = "ask", ["fonts"] = "on", ["eval"] = "ON" }).Options.SequenceEqual(["eval", "fonts"]));   // only "on" allows anything
        Assert.True(OutsideChoices.FromForm(null).IsEmpty);
    }

    [Fact]
    public void An_option_set_is_stored_in_a_fixed_order_and_compared_as_a_set()
    {
        var a = OutsideChoices.Of(["styles", "scripts"]);
        var b = OutsideChoices.Of(["scripts", "styles"]);

        Assert.Equal("[\"scripts\",\"styles\"]", a.ToStored());
        Assert.Equal(a.ToStored(), b.ToStored());
        Assert.True(a.SameAs(b));
        Assert.False(a.SameAs(OutsideChoices.Of(["scripts"])));
        Assert.Null(OutsideChoices.None.ToStored());
    }

    [Fact]
    public void The_approved_fingerprint_is_unchanged_with_nothing_allowed_and_changes_with_any_option()
    {
        var build = new string('a', 64);

        Assert.Equal(build, OutsideChoices.None.ApprovalFor(build));                          // an app approved before outside access existed stays approved
        var scripts = OutsideChoices.Of(["scripts"]).ApprovalFor(build);
        Assert.NotEqual(build, scripts);
        Assert.NotEqual(scripts, OutsideChoices.Of(["scripts", "styles"]).ApprovalFor(build));
        Assert.NotEqual(scripts, OutsideChoices.Of(["scripts"]).ApprovalFor(new string('b', 64)));
        Assert.Equal(scripts, OutsideChoices.Of(["scripts"]).ApprovalFor(build));
        Assert.Equal(64, scripts.Length);
    }

    [Fact]
    public void Every_option_that_can_be_set_is_listed_once_in_a_group_and_the_unbuilt_ones_are_marked()
    {
        Assert.Equal(OutsideOptions.All.Count, OutsideOptions.All.Select(o => o.Id).Distinct().Count());
        Assert.All(OutsideOptions.All, o => Assert.False(string.IsNullOrWhiteSpace(o.Description)));
        Assert.DoesNotContain(OutsideOptions.All, o => o.Description.Contains("://"));   // kinds of access, never addresses
        Assert.Equal([OutsideOptions.Download, OutsideOptions.Camera, OutsideOptions.Location, OutsideOptions.Usb], OutsideOptions.All.Where(o => !o.Built).Select(o => o.Id).ToArray());
        Assert.Equal([OutsideOptions.Eval], OutsideOptions.All.Where(o => o.Strong).Select(o => o.Id).ToArray());
    }
}
