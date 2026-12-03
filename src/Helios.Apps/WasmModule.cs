// SPDX-License-Identifier: BUSL-1.1
namespace Helios.Apps;

/// <summary>
/// A structural check that a file is a WebAssembly module: the 8-byte header, then well-formed sections that end exactly at the end of the file.
/// It does not run or compile anything and does not validate the code inside; it stops files that are not WebAssembly at all, and truncated ones.
/// </summary>
public static class WasmModule
{
    private static readonly byte[] Header = [0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00];
    private const int HighestSectionId = 13; // 0 custom, 1 to 12 core, 13 tags

    /// <summary>Returns null when the file looks like a valid module, or a plain-words reason when it does not.</summary>
    public static string? Check(Stream module)
    {
        var header = new byte[8];
        if (module.Read(header, 0, 8) < 8) return "it is too short to be a WebAssembly module";
        if (!header.AsSpan(0, 4).SequenceEqual(Header.AsSpan(0, 4))) return "it does not start with the WebAssembly header";
        if (!header.AsSpan(4).SequenceEqual(Header.AsSpan(4))) return "it is not WebAssembly version 1";

        var length = module.Length;
        while (module.Position < length)
        {
            var id = module.ReadByte();
            if (id < 0 || id > HighestSectionId) return $"it has an unknown section (id {id}) at byte {module.Position - 1}";
            var size = ReadLeb128(module);
            if (size is null) return "a section size is cut off";
            if (module.Position + size.Value > length) return $"a section runs past the end of the file (at byte {module.Position})";
            module.Seek(size.Value, SeekOrigin.Current);
        }

        return null;
    }

    /// <summary>
    /// 32 or 64 for the module's first memory (64 when it is a Memory64 memory), or null when it has none or the file is not a module Helios can read.
    /// A module built for threads <b>imports</b> its memory (so that every worker shares it) instead of defining one, so the import section is read as well as the memory section.
    /// </summary>
    public static int? Bits(Stream module)
    {
        var header = new byte[8];
        if (module.Read(header, 0, 8) < 8 || !header.AsSpan(0, 4).SequenceEqual(Header.AsSpan(0, 4))) return null;
        var length = module.Length;
        while (module.Position < length)
        {
            var id = module.ReadByte();
            var size = ReadLeb128(module);
            if (id < 0 || size is null || module.Position + size.Value > length) return null;
            var end = module.Position + size.Value;

            if (id == 2)   // imports: each is a module name, a field name and a kind; a memory import (kind 2) is memory 0
            {
                var count = ReadLeb128(module);
                for (long n = 0; count is not null && n < count; n++)
                {
                    if (!SkipName(module) || !SkipName(module)) return null;
                    var kind = module.ReadByte();
                    switch (kind)
                    {
                        case 0: if (!SkipLeb(module)) return null; break;                                   // a function: its type
                        case 1: module.ReadByte(); if (!SkipLimits(module, out _)) return null; break;      // a table: element type, limits
                        case 2: return SkipLimits(module, out var memoryFlags) ? ((memoryFlags & 0x04) != 0 ? 64 : 32) : null;
                        case 3: module.ReadByte(); module.ReadByte(); break;                                // a global: type, mutability
                        case 4: module.ReadByte(); if (!SkipLeb(module)) return null; break;                // a tag: attribute, type
                        default: return null;
                    }
                }

                module.Seek(end, SeekOrigin.Begin);
                continue;
            }

            if (id == 5)   // the memory section: a count, then each memory's limits (a flags byte first; bit 2 is Memory64)
            {
                var count = ReadLeb128(module);
                if (count is null or 0) return null;
                return SkipLimits(module, out var flags) ? ((flags & 0x04) != 0 ? 64 : 32) : null;
            }

            module.Seek(end, SeekOrigin.Begin);
        }

        return null;
    }

    /// <summary>Skips a length-prefixed name. False when the file ends first.</summary>
    private static bool SkipName(Stream s)
    {
        var length = ReadLeb128(s);
        if (length is null || s.Position + length.Value > s.Length) return false;
        s.Seek(length.Value, SeekOrigin.Current);
        return true;
    }

    /// <summary>Skips an unsigned LEB128 number of any length (a Memory64 limit can be longer than 32 bits). False when the file ends first.</summary>
    private static bool SkipLeb(Stream s)
    {
        for (var i = 0; i < 10; i++)
        {
            var b = s.ReadByte();
            if (b < 0) return false;
            if ((b & 0x80) == 0) return true;
        }

        return false;
    }

    /// <summary>Reads a limits entry: a flags byte (bit 1 has a maximum, bit 2 shared, bit 3 Memory64), the minimum and, when flagged, the maximum.</summary>
    private static bool SkipLimits(Stream s, out int flags)
    {
        flags = s.ReadByte();
        if (flags < 0 || !SkipLeb(s)) return false;
        return (flags & 0x01) == 0 || SkipLeb(s);
    }

    /// <summary>An unsigned LEB128 number of at most 32 bits, or null when the stream ends or the number is longer than that.</summary>
    private static long? ReadLeb128(Stream s)
    {
        long result = 0;
        for (var shift = 0; shift < 35; shift += 7)
        {
            var b = s.ReadByte();
            if (b < 0) return null;
            result |= (long)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return result;
        }

        return null;
    }
}
