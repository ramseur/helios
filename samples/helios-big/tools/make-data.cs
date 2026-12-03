// SPDX-License-Identifier: CC0-1.0
// Writes the example's data file: <gigabytes> GiB where the byte at offset o is pattern(o) (the same function as in src/main.c), so the app can check what it reads.
//   dotnet run samples/helios-big/tools/make-data.cs -- <path> <gigabytes>
using Microsoft.Win32.SafeHandles;

if (args.Length != 2 || !double.TryParse(args[1], System.Globalization.CultureInfo.InvariantCulture, out var gigabytes) || gigabytes <= 0)
{
    Console.Error.WriteLine("Usage: make-data <path> <gigabytes>");
    return 2;
}

var size = (long)(gigabytes * 1024 * 1024 * 1024);
size -= size % 4096;
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(args[0]))!);
using var handle = File.OpenHandle(args[0], FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.None, size);
RandomAccess.SetLength(handle, size);

const int Piece = 16 * 1024 * 1024;
var pieces = (int)((size + Piece - 1) / Piece);
Parallel.For(0, pieces, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8) }, () => new byte[Piece], (i, _, buffer) =>
{
    var start = (long)i * Piece;
    var length = (int)Math.Min(Piece, size - start);
    for (var k = 0; k < length; k++) buffer[k] = Pattern((ulong)(start + k));
    RandomAccess.Write(handle, buffer.AsSpan(0, length), start);
    return buffer;
}, _ => { });

Console.WriteLine($"Wrote {size / 1048576.0:N0} MB to {args[0]}");
return 0;

static byte Pattern(ulong o)
{
    var x = (o + 1) * 0x9E3779B97F4A7C15UL;
    x ^= x >> 29;
    x *= 0xBF58476D1CE4E5B9UL;
    return (byte)(x >> 56);
}
