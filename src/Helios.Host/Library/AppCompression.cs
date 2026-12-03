// SPDX-License-Identifier: BUSL-1.1
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace Helios.Host.Library;

/// <summary>
/// Compressed copies of an app's downloads, so a big module or data file crosses the network in a fraction of its size. Two kinds: whole files (WebAssembly,
/// scripts, pages, styles) and blocks of a big file that a client reads in fixed-size pieces (<c>helios-cache.js</c>), each block a whole answer of its own.
/// Never done while a whole-file request waits: the first request for a file is answered as it is and starts a background job; once the copy is ready and has been
/// checked, later requests get it. A block is made when it is asked for. A copy is made from the file on disk, so it is exactly as trustworthy as the file, and it
/// is checked before use: it is decoded again and must hash to exactly the bytes that were read. Copies live in the data folder, outside the app's folder, so the
/// app's build and its fingerprint are untouched. Files are never compressed while a range of them is asked for (ranges and <c>Content-Encoding</c> do not mix).
/// <para>
/// The folder is limited: it is measured when Helios starts and after every copy is made, and when it passes its limit the oldest copies go until it is under nine
/// tenths of it. Each app has a folder of its own inside it, marked with the build it was made for, so a changed build clears its old copies the next time it is
/// asked for, and removing an app removes its copies (<see cref="Forget"/>). An admin can see the size and empty it (<see cref="Usage"/>, <see cref="Clear"/>).
/// </para>
/// </summary>
public sealed class AppCompression : IDisposable
{
    public const string Brotli = "br", Gzip = "gzip";

    /// <summary>Under this a file is sent as it is: the saving is smaller than the cost of a second variant.</summary>
    public const long MinBytes = 1024;
    /// <summary>A copy that is not at least this much smaller than the original is not kept (an already compressed file), and the file is not tried again.</summary>
    private const double MustBeAtMost = 0.92;
    /// <summary>The smallest and largest block a client may ask for (see <see cref="TryGetBlockAsync"/>).</summary>
    public const int MinBlockBytes = 64 * 1024, MaxBlockBytes = 32 * 1024 * 1024;
    private const string BuildMarker = "build.txt";

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wasm", ".js", ".mjs", ".html", ".htm", ".css", ".json", ".svg", ".txt", ".xml", ".map", ".wat", ".glsl", ".wgsl", ".frag", ".vert",
    };

    private readonly string _folder;
    private readonly long _maxBytes;
    private readonly ILogger? _log;
    private readonly ConcurrentDictionary<string, byte> _queued = new();
    private readonly ConcurrentDictionary<string, string> _areas = new(StringComparer.OrdinalIgnoreCase);   // app folder -> the build its area was last checked for
    private const int MaxTargets = 4096;
    private readonly ConcurrentDictionary<(string Folder, string Build, string Source, long Length, long Ticks, string Encoding), string> _targets = new();   // where each file's copy lives
    private const int MaxNotes = 256;
    private readonly ConcurrentDictionary<string, BlockNotes> _notes = new();   // per big file: which blocks were found not to shrink
    private readonly Channel<Job> _jobs = Channel.CreateUnbounded<Job>();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _blockWork = new(2);   // two blocks being compressed at once, so a burst of reads cannot take every core
    private readonly object _gate = new();               // guards the folder's size and pruning
    private long _total = -1;                            // bytes in the folder; -1 until measured
    private int _started;

    private sealed record Job(string Source, long Length, long Ticks, string Encoding, string Target);

    /// <summary>
    /// The blocks of one big file (for one build, block size and coding) that were tried and did not shrink, so they are sent as they are and not tried again. It used to be an empty
    /// file for every such block (a 100 GB file of noise left about 25,000); it is one small file per big file now, one bit a block (3 KB for 100 GB at 4 MB), written whole each
    /// time a block is added. A note that is lost (pruned, or a failed write) only means a block is tried once more.
    /// </summary>
    private sealed class BlockNotes
    {
        private readonly object _lock = new();
        private readonly string _path;
        private readonly byte[] _bits;

        public BlockNotes(string path, int blocks)
        {
            _path = path;
            var size = (blocks + 7) / 8;
            byte[]? saved = null;
            try { if (File.Exists(path)) saved = File.ReadAllBytes(path); } catch (IOException) { }
            _bits = saved is { } b && b.Length == size ? b : new byte[size];
        }

        public bool Has(int index) { lock (_lock) return index >= 0 && index >> 3 < _bits.Length && (_bits[index >> 3] & (1 << (index & 7))) != 0; }

        public void Add(int index)
        {
            lock (_lock)
            {
                if (index < 0 || index >> 3 >= _bits.Length || (_bits[index >> 3] & (1 << (index & 7))) != 0) return;
                _bits[index >> 3] |= (byte)(1 << (index & 7));
                try
                {
                    var temp = _path + ".tmp";
                    File.WriteAllBytes(temp, _bits);
                    File.Move(temp, _path, overwrite: true);
                }
                catch (IOException) { /* only a help: the block is tried once more next time */ }
            }
        }
    }

    private BlockNotes NotesFor(string area, string source, long length, long ticks, int blockSize, string encoding)
    {
        var path = Path.Combine(area, Hash($"{source}|{length}|{ticks}|{blockSize}", 32) + (encoding == Brotli ? ".blocks.br.none" : ".blocks.gz.none"));
        if (_notes.TryGetValue(path, out var known)) return known;
        if (_notes.Count >= MaxNotes) _notes.Clear();                      // bounded; a cleared one is read back from its file
        return _notes.GetOrAdd(path, p => new BlockNotes(p, (int)Math.Min(int.MaxValue / 2, (length + blockSize - 1) / blockSize)));
    }

    public AppCompression(string folder, long maxBytes, IHostApplicationLifetime? lifetime = null, ILogger<AppCompression>? log = null)
    {
        _folder = folder;
        _maxBytes = maxBytes;
        _log = log;
        lifetime?.ApplicationStopping.Register(() => _stop.Cancel());
        // At start: leftovers of an interrupted job go, the size is measured, and a folder over its limit (the limit may have been lowered) is cut down.
        lifetime?.ApplicationStarted.Register(() => _ = Task.Run(Startup));
    }

    public void Dispose() => _stop.Cancel();

    /// <summary>The limit, in bytes.</summary>
    public long Limit => _maxBytes;

    /// <summary>True for the kinds of file worth compressing (by name only; the size and the result decide the rest).</summary>
    public static bool Compressible(string path) => Extensions.Contains(Path.GetExtension(path));

    /// <summary>
    /// The encoding to use for an <c>Accept-Encoding</c> header: <c>br</c> if the browser takes it (Chrome and others offer it over HTTPS only), else
    /// <c>gzip</c>, else null. A coding listed with a quality of 0 is refused. A wildcard counts as taking both.
    /// </summary>
    public static string? Choose(string? acceptEncoding)
    {
        if (string.IsNullOrWhiteSpace(acceptEncoding)) return null;
        var offered = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in acceptEncoding.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var pieces = part.Split(';', StringSplitOptions.TrimEntries);
            var quality = 1.0;
            foreach (var p in pieces.Skip(1))
                if (p.StartsWith("q=", StringComparison.OrdinalIgnoreCase) && double.TryParse(p[2..], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var q)) quality = q;
            offered[pieces[0]] = quality;
        }
        bool Takes(string coding) => offered.TryGetValue(coding, out var q) ? q > 0 : offered.TryGetValue("*", out var any) && any > 0;
        if (Takes(Brotli)) return Brotli;
        if (Takes(Gzip) || offered.ContainsKey("x-gzip") && offered["x-gzip"] > 0) return Gzip;
        return null;
    }

    // ---------------------------------------------------------------- the folder: areas, size, limit

    private static string Hash(string text, int length) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant()[..length];

    private string AreaPath(string appFolder) => Path.Combine(_folder, Hash(Path.GetFullPath(appFolder).ToLowerInvariant(), 16));

    /// <summary>
    /// The folder this app's copies live in. It is marked with the build the copies were made for (<paramref name="fingerprint"/>, or "-" for an app with none); if the
    /// mark says another build, the old copies are cleared first, so a changed app never keeps the old build's copies.
    /// </summary>
    private string Area(string appFolder, string? fingerprint)
    {
        var path = AreaPath(appFolder);
        var build = fingerprint ?? "-";
        if (_areas.TryGetValue(appFolder, out var known) && known == build && Directory.Exists(path)) return path;
        lock (_gate)
        {
            var marker = Path.Combine(path, BuildMarker);
            var current = File.Exists(marker) ? File.ReadAllText(marker) : null;
            if (current is not null && current != build) { DeleteFolder(path); Recount(); }
            Directory.CreateDirectory(path);
            if (current != build) File.WriteAllText(marker, build);
            _areas[appFolder] = build;
        }
        return path;
    }

    /// <summary>Removes every copy made for an app (it was removed from the library).</summary>
    public void Forget(string appFolder)
    {
        lock (_gate)
        {
            DeleteFolder(AreaPath(appFolder));
            _areas.TryRemove(appFolder, out _);
            _targets.Clear();
            _notes.Clear();
            Recount();
        }
    }

    /// <summary>The size of what is kept and how many copies, for the admin page.</summary>
    public (long Bytes, int Files) Usage()
    {
        long bytes = 0;
        var files = 0;
        if (Directory.Exists(_folder))
            foreach (var f in new DirectoryInfo(_folder).EnumerateFiles("*", SearchOption.AllDirectories))
                if (IsCopy(f)) { bytes += f.Length; files++; }
        return (bytes, files);
    }

    /// <summary>The size of the copies kept for one app.</summary>
    public long UsageOf(string appFolder)
    {
        var path = AreaPath(appFolder);
        return Directory.Exists(path) ? new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Where(IsCopy).Sum(f => f.Length) : 0;
    }

    /// <summary>Removes every copy. They are made again as they are asked for.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            if (Directory.Exists(_folder))
                foreach (var d in new DirectoryInfo(_folder).EnumerateDirectories()) DeleteFolder(d.FullName);
            _areas.Clear();
            _targets.Clear();
            _notes.Clear();
            Recount();
        }
    }

    private static bool IsCopy(FileInfo f) => !f.Name.EndsWith(".tmp", StringComparison.Ordinal) && f.Name != BuildMarker && !f.Name.EndsWith(".none", StringComparison.Ordinal);

    private static void DeleteFolder(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* in use: it goes with the next clean-up */ }
    }

    private void Recount() => _total = Directory.Exists(_folder) ? new DirectoryInfo(_folder).EnumerateFiles("*", SearchOption.AllDirectories).Where(IsCopy).Sum(f => f.Length) : 0;

    private void Startup()
    {
        try
        {
            lock (_gate)
            {
                if (Directory.Exists(_folder))
                    foreach (var leftover in Directory.EnumerateFiles(_folder, "*.tmp", SearchOption.AllDirectories)) try { File.Delete(leftover); } catch (IOException) { }
                Recount();
                if (_total > _maxBytes) Prune();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log?.LogWarning("Could not tidy the compressed copies: {Message}", e.Message); }
    }

    /// <summary>A copy was added: count it, and when the folder is over its limit remove the oldest copies until it is under nine tenths of it.</summary>
    private void Added(long bytes)
    {
        lock (_gate)
        {
            if (_total < 0) Recount(); else _total += bytes;
            if (_total > _maxBytes) Prune();
        }
    }

    private void Prune()
    {
        var target = _maxBytes / 10 * 9;
        var files = new DirectoryInfo(_folder).EnumerateFiles("*", SearchOption.AllDirectories).Where(f => f.Name != BuildMarker).OrderBy(f => f.LastWriteTimeUtc).ToList();
        foreach (var file in files)
        {
            if (_total <= target) break;
            var size = IsCopy(file) ? file.Length : 0;
            try { file.Delete(); _total -= size; } catch (IOException) { }
        }
    }

    // ---------------------------------------------------------------- whole files

    /// <summary>
    /// The path of the checked compressed copy of this file, if there is one now. If not, a background job is queued to make it (once) and null is
    /// returned, so the request is answered with the file as it is.
    /// </summary>
    public string? TryGetReady(string appFolder, string? fingerprint, string source, long length, long ticks, string encoding)
    {
        if (length < MinBytes) return null;
        // Where the copy lives takes two hashes and a folder check to work out, so it is worked out once per file and build (W15 step 2). A copy that is there, or was found
        // not worth making, then costs a file check or two; anything else goes the long way, which also makes sure the folder is in order before a job is queued.
        var memo = (appFolder, fingerprint ?? "-", source, length, ticks, encoding);
        if (_targets.TryGetValue(memo, out var remembered))
        {
            if (File.Exists(remembered)) return remembered;
            if (File.Exists(remembered + ".none")) return null;
        }
        var target = Path.Combine(Area(appFolder, fingerprint), Hash($"{source}|{length}|{ticks}", 32) + (encoding == Brotli ? ".br" : ".gz"));
        if (_targets.Count < MaxTargets) _targets[memo] = target;
        if (File.Exists(target)) return target;
        if (File.Exists(target + ".none")) return null;            // tried: no real saving
        if (_queued.TryAdd(target, 0))
        {
            _jobs.Writer.TryWrite(new Job(source, length, ticks, encoding, target));
            if (Interlocked.Exchange(ref _started, 1) == 0) _ = Task.Run(RunAsync);
        }
        return null;
    }

    /// <summary>For tests: waits until nothing is queued or running.</summary>
    public async Task IdleAsync(TimeSpan limit)
    {
        var until = DateTime.UtcNow + limit;
        while (!_queued.IsEmpty && DateTime.UtcNow < until) await Task.Delay(20);
    }

    private async Task RunAsync()
    {
        try
        {
            await foreach (var job in _jobs.Reader.ReadAllAsync(_stop.Token))
            {
                try { Make(job); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
                {
                    _log?.LogWarning("Could not compress {File}: {Message}", Path.GetFileName(job.Source), e.Message);
                }
                finally { _queued.TryRemove(job.Target, out _); }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Compresses one file, checks the copy by decoding it, and only then puts it in place.</summary>
    private void Make(Job job)
    {
        var info = new FileInfo(job.Source);
        if (!info.Exists || info.Length != job.Length || info.LastWriteTimeUtc.Ticks != job.Ticks) return;   // changed since it was asked for; the next request asks again
        if (!Directory.Exists(Path.GetDirectoryName(job.Target)!)) return;                                    // the app was removed or its build changed meanwhile

        var temp = job.Target + ".tmp";
        byte[] sourceHash;
        using (var input = new FileStream(job.Source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan))
        using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using (Stream packer = job.Encoding == Brotli ? new BrotliStream(output, new BrotliCompressionOptions { Quality = 9 }, leaveOpen: true) : new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            {
                var buffer = new byte[1 << 16];
                int n;
                while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    _stop.Token.ThrowIfCancellationRequested();
                    hash.AppendData(buffer, 0, n);
                    packer.Write(buffer, 0, n);
                }
            }
            sourceHash = hash.GetHashAndReset();
        }

        var after = new FileInfo(job.Source);
        if (after.Length != job.Length || after.LastWriteTimeUtc.Ticks != job.Ticks) { File.Delete(temp); return; }   // written to while it was read

        var packed = new FileInfo(temp).Length;
        if (packed > job.Length * MustBeAtMost) { File.Delete(temp); File.WriteAllBytes(job.Target + ".none", []); return; }

        // The copy must decode to exactly the bytes that were read.
        bool same;
        using (var check = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan))
        using (var unpacker = job.Encoding == Brotli ? (Stream)new BrotliStream(check, CompressionMode.Decompress) : new GZipStream(check, CompressionMode.Decompress))
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[1 << 16];
            long total = 0;
            int n;
            while ((n = unpacker.Read(buffer, 0, buffer.Length)) > 0) { hash.AppendData(buffer, 0, n); total += n; }
            same = total == job.Length && CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), sourceHash);
        }
        if (!same) { File.Delete(temp); throw new InvalidDataException("the copy did not decode to the original"); }

        File.Move(temp, job.Target, overwrite: true);
        Added(packed);
    }

    // ---------------------------------------------------------------- blocks of a big file

    /// <summary>
    /// A block of a big file, compressed on its own, for a client that reads the file in fixed-size blocks (<c>helios-cache.js</c>). A block is a whole answer, not a range
    /// of one, so <c>Content-Encoding</c> is safe: the browser unpacks it and the app sees the same bytes as from a range request. Returns the path of the checked
    /// compressed block (made now if it is not stored yet), or null when the block should be sent as it is (it barely shrinks, or the file changed while it was read).
    /// The stored block was decoded again and compared with the bytes read before it was kept.
    /// </summary>
    public async Task<string?> TryGetBlockAsync(string appFolder, string? fingerprint, string source, long length, long ticks, int index, int blockSize, string encoding, CancellationToken ct)
    {
        var area = Area(appFolder, fingerprint);
        var target = Path.Combine(area, Hash($"{source}|{length}|{ticks}|{index}|{blockSize}", 32) + (encoding == Brotli ? ".blk.br" : ".blk.gz"));
        if (File.Exists(target)) return target;
        var notes = NotesFor(area, source, length, ticks, blockSize, encoding);
        if (notes.Has(index)) return null;                                 // tried: no real saving

        await _blockWork.WaitAsync(ct);
        try
        {
            if (File.Exists(target)) return target;                       // another request made it while this one waited
            var offset = (long)index * blockSize;
            var count = (int)Math.Min(blockSize, length - offset);
            var raw = new byte[count];
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            {
                input.Seek(offset, SeekOrigin.Begin);
                input.ReadExactly(raw);
            }
            var after = new FileInfo(source);
            if (after.Length != length || after.LastWriteTimeUtc.Ticks != ticks) return null;   // written to while it was read: send nothing stale

            using var packed = new MemoryStream();
            using (Stream packer = encoding == Brotli ? new BrotliStream(packed, new BrotliCompressionOptions { Quality = 5 }, leaveOpen: true) : new GZipStream(packed, CompressionLevel.Optimal, leaveOpen: true))
                packer.Write(raw);
            if (packed.Length > count * MustBeAtMost) { notes.Add(index); return null; }

            packed.Position = 0;
            using (var check = new MemoryStream())
            {
                using (Stream unpacker = encoding == Brotli ? new BrotliStream(packed, CompressionMode.Decompress, leaveOpen: true) : new GZipStream(packed, CompressionMode.Decompress, leaveOpen: true))
                    unpacker.CopyTo(check);
                if (!check.GetBuffer().AsSpan(0, (int)check.Length).SequenceEqual(raw)) throw new InvalidDataException("the block did not decode to the original");
            }
            var temp = target + ".tmp";
            var bytes = packed.ToArray();
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, target, overwrite: true);
            Added(bytes.Length);
            return target;
        }
        finally { _blockWork.Release(); }
    }
}
