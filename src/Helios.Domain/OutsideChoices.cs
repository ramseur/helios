// SPDX-License-Identifier: BUSL-1.1
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Helios.Domain;

/// <summary>One kind of outside access an admin can allow for an app. The options are about kinds of access, never about addresses: Helios cannot know in advance where an app's content comes from.</summary>
/// <param name="Built">False for an option that is drawn but not built yet. It behaves as Off and cannot be set.</param>
/// <param name="Strong">True for an option with a stronger warning (running text as code).</param>
public sealed record OutsideOption(string Id, string Group, string Title, string Description, bool Built = true, bool Strong = false);

public static class OutsideOptions
{
    public const string Scripts = "scripts", Styles = "styles", Fonts = "fonts", Images = "images", Media = "media", Workers = "workers", Frames = "frames",
        Corp = "corp", Connect = "connect", WebSocket = "websocket", Download = "download", Forms = "forms", Eval = "eval", NoWasm = "nowasm",
        Camera = "camera", Location = "location", Usb = "usb";

    public const string GroupContent = "Content from outside addresses", GroupConnections = "Connections and downloads", GroupCode = "Running code", GroupDevices = "Device features";

    public static readonly IReadOnlyList<OutsideOption> All =
    [
        new(Scripts, GroupContent, "Outside scripts", "Load scripts from outside addresses."),
        new(Styles, GroupContent, "Outside styles", "Load style sheets from outside addresses."),
        new(Fonts, GroupContent, "Outside fonts", "Load fonts from outside addresses."),
        new(Images, GroupContent, "Outside images", "Load pictures from outside addresses."),
        new(Media, GroupContent, "Outside audio and video", "Load sound and video from outside addresses."),
        new(Workers, GroupContent, "Outside workers", "Run background workers loaded from outside addresses."),
        new(Frames, GroupContent, "Outside frames", "Show pages from outside addresses inside the app."),
        new(Corp, GroupContent, "Outside files without a resource policy", "Use outside files that do not say they may be used by other sites (the browser's credentialless mode)."),
        new(Connect, GroupConnections, "Connections", "Connect to outside addresses while it runs, over https."),
        new(WebSocket, GroupConnections, "WebSockets", "Open WebSocket connections (wss) to outside addresses."),
        new(Download, GroupConnections, "Downloads", "Download large content while it runs. The person is told before a large download begins and can stop it; it is kept in their browser, counted in the app's storage, and cleared by Erase.", Built: false),
        new(Forms, GroupConnections, "Sending forms", "Submit forms to outside addresses."),
        new(Eval, GroupCode, "Run text as code", "Let the app build code from text (eval). Anything it fetches could then run as part of it. Only an admin can turn it on.", Strong: true),
        new(NoWasm, GroupCode, "Build with no WebAssembly file", "Accept a build that has no WebAssembly file of its own because it loads its engine from outside."),
        new(Camera, GroupDevices, "Camera and microphone", "Ask the person for their camera or microphone.", Built: false),
        new(Location, GroupDevices, "Location", "Ask the person for their location.", Built: false),
        new(Usb, GroupDevices, "USB and other devices", "Connect to USB and similar devices.", Built: false),
    ];

    public static OutsideOption? Find(string? id) => All.FirstOrDefault(o => string.Equals(o.Id, id, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// What an admin allowed an app to reach outside Helios: the options that are On, and nothing else. An option that is not here is Off, so an app with nothing here is
/// blocked from every outside address, which is how Helios behaves without this feature. It is saved with the app and is part of what the admin approves.
/// </summary>
public sealed class OutsideChoices
{
    public const string On = "on";

    private readonly SortedSet<string> _on;

    public static readonly OutsideChoices None = new([]);

    private OutsideChoices(IEnumerable<string> on) => _on = new SortedSet<string>(on, StringComparer.Ordinal);

    public bool IsOn(string option) => _on.Contains(option);
    public bool IsEmpty => _on.Count == 0;
    public IReadOnlyCollection<string> Options => _on;

    /// <summary>Reads what is stored (a JSON list of option ids). Anything unknown or not built is dropped, so a stored value can never open more than the options define.</summary>
    public static OutsideChoices Parse(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return None;
        try { return Of(JsonSerializer.Deserialize<List<string>>(stored) ?? []); }
        catch (JsonException) { return None; }
    }

    public static OutsideChoices Of(IEnumerable<string> options) =>
        new(options.Select(o => OutsideOptions.Find(o)).Where(o => o is { Built: true }).Select(o => o!.Id));

    /// <summary>What a form sent: a value per option id, where only "on" allows anything.</summary>
    public static OutsideChoices FromForm(IReadOnlyDictionary<string, string>? chosen) =>
        chosen is null ? None : Of(chosen.Where(c => string.Equals(c.Value, On, StringComparison.OrdinalIgnoreCase)).Select(c => c.Key));

    /// <summary>The text that is saved on the app; null when nothing is allowed.</summary>
    public string? ToStored() => IsEmpty ? null : JsonSerializer.Serialize(_on);

    public bool SameAs(OutsideChoices other) => _on.SetEquals(other._on);

    /// <summary>
    /// The fingerprint an admin approves: the build's fingerprint, joined with these options when there are any, so changing an option needs a new approval exactly as changing a
    /// file does. With no options it is the build's fingerprint unchanged, so every app approved before this existed stays approved.
    /// </summary>
    public string ApprovalFor(string buildFingerprint) =>
        IsEmpty ? buildFingerprint : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(buildFingerprint + "\noutside-access\n" + string.Join(',', _on)))).ToLowerInvariant();
}
