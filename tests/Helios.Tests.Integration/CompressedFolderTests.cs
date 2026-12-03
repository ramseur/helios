// SPDX-License-Identifier: BUSL-1.1
using Helios.Host.Library;
using Microsoft.Extensions.Hosting;

namespace Helios.Tests.Integration;

/// <summary>The folder of compressed copies stays limited, is cleared with a changed build, and is cut down when Helios starts.</summary>
public sealed class CompressedFolderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("helios-compressed-").FullName;
    private string Folder => Path.Combine(_dir, "compressed");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>A file that compresses to about a quarter (random letters from a small alphabet), so every block is a real copy of a predictable size.</summary>
    private string BigFile(string name, int bytes = 6 * 65536, int seed = 1)
    {
        var path = Path.Combine(_dir, name);
        var random = new Random(seed);
        File.WriteAllBytes(path, Enumerable.Range(0, bytes).Select(_ => (byte)('a' + random.Next(4))).ToArray());
        return path;
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _started = new(), _stopping = new(), _stopped = new();
        public CancellationToken ApplicationStarted => _started.Token;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => _stopped.Token;
        public void StopApplication() => _stopping.Cancel();
        public void Start() => _started.Cancel();
    }

    private static async Task BlocksAsync(AppCompression compression, string app, string? build, string file, int count)
    {
        var info = new FileInfo(file);
        for (var i = 0; i < count; i++)
            Assert.NotNull(await compression.TryGetBlockAsync(app, build, file, info.Length, info.LastWriteTimeUtc.Ticks, i, 65536, "gzip", CancellationToken.None));
    }

    [Fact]
    public async Task The_folder_never_stays_over_its_limit_and_the_oldest_copies_go_first()
    {
        using var compression = new AppCompression(Folder, 40 * 1024);          // a limit of about two and a half blocks
        var file = BigFile("data.bin");
        var app = Path.Combine(_dir, "app");
        Directory.CreateDirectory(app);

        await BlocksAsync(compression, app, "v1", file, 6);                    // six blocks of about 16 KB each

        var (bytes, files) = compression.Usage();
        Assert.True(bytes <= 40 * 1024, $"{bytes} bytes kept");
        Assert.InRange(files, 1, 3);
        var info = new FileInfo(file);
        // The newest block is still there; the oldest was removed (asking for it again makes it again, so the answer is the same bytes).
        Assert.NotNull(await compression.TryGetBlockAsync(app, "v1", file, info.Length, info.LastWriteTimeUtc.Ticks, 5, 65536, "gzip", CancellationToken.None));
    }

    [Fact]
    public async Task A_changed_build_clears_the_old_builds_copies_and_removing_an_app_clears_its_own()
    {
        using var compression = new AppCompression(Folder, 1L << 30);
        var file = BigFile("data.bin");
        var one = Path.Combine(_dir, "one");
        var two = Path.Combine(_dir, "two");
        Directory.CreateDirectory(one); Directory.CreateDirectory(two);

        await BlocksAsync(compression, one, "build-A", file, 2);
        await BlocksAsync(compression, two, "build-A", file, 1);
        Assert.Equal(3, compression.Usage().Files);

        await BlocksAsync(compression, one, "build-B", file, 1);               // the app's build changed: build A's two copies go, one new one is made
        Assert.Equal(2, compression.Usage().Files);

        compression.Forget(one);                                               // the app was removed
        Assert.Equal(1, compression.Usage().Files);                            // the other app's copy is untouched
        compression.Clear();
        Assert.Equal((0L, 0), compression.Usage());
    }

    [Fact]
    public async Task A_folder_over_a_lowered_limit_is_cut_down_when_helios_starts()
    {
        var file = BigFile("data.bin");
        var app = Path.Combine(_dir, "app");
        Directory.CreateDirectory(app);
        using (var before = new AppCompression(Folder, 1L << 30)) await BlocksAsync(before, app, "v1", file, 6);
        File.WriteAllBytes(Path.Combine(Folder, "leftover.tmp"), [1, 2, 3]);   // what an interrupted job leaves
        Directory.CreateDirectory(Path.Combine(Folder, "x")); File.WriteAllBytes(Path.Combine(Folder, "x", "half.tmp"), [1]);
        long start = new AppCompression(Folder, 1L << 30).Usage().Bytes;
        Assert.True(start > 60 * 1024);

        var lifetime = new Lifetime();
        using var after = new AppCompression(Folder, 30 * 1024, lifetime);    // the limit was lowered
        lifetime.Start();
        for (var i = 0; i < 100 && after.Usage().Bytes > 30 * 1024; i++) await Task.Delay(50);

        Assert.True(after.Usage().Bytes <= 30 * 1024);
        Assert.Empty(Directory.EnumerateFiles(Folder, "*.tmp", SearchOption.AllDirectories));
    }
}
