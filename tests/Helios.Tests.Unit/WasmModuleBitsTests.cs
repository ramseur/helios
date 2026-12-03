// SPDX-License-Identifier: BUSL-1.1
using System.Text;
using Helios.Apps;

namespace Helios.Tests.Unit;

/// <summary>
/// Telling a 32-bit module from a 64-bit one. A module built for threads (Warzone 2100's is one) does not define its memory: it imports a shared one, so the import section has to be read
/// as well as the memory section, or the module is not found at all and its app loses its build.
/// </summary>
public sealed class WasmModuleBitsTests
{
    private static readonly byte[] Header = [0x00, 0x61, 0x73, 0x6D, 1, 0, 0, 0];

    private static byte[] Module(params byte[][] sections) => [.. Header, .. sections.SelectMany(s => s)];

    private static byte[] Section(byte id, params byte[] payload) => [id, (byte)payload.Length, .. payload];

    private static byte[] Name(string text) => [(byte)text.Length, .. Encoding.ASCII.GetBytes(text)];

    private static byte[] ImportedMemory(byte flags, params byte[] limits) =>
        Section(2, [1, .. Name("env"), .. Name("memory"), 2, flags, .. limits]);

    private static int? Bits(byte[] module) => WasmModule.Bits(new MemoryStream(module));

    [Fact]
    public void A_memory_the_module_defines_is_read_from_the_memory_section()
    {
        Assert.Equal(32, Bits(Module(Section(5, 1, 0x00, 1))));
        Assert.Equal(64, Bits(Module(Section(5, 1, 0x04, 1))));
    }

    [Fact]
    public void A_shared_memory_the_module_imports_is_read_from_the_import_section()
    {
        // flags 0x03: has a maximum and is shared, as a module built for threads has
        Assert.Equal(32, Bits(Module(ImportedMemory(0x03, 1, 2))));
    }

    [Fact]
    public void An_imported_memory_can_be_64_bit_and_its_limits_can_be_long_numbers()
    {
        // flags 0x07: maximum, shared and Memory64; the minimum is 128 pages, which takes two bytes
        Assert.Equal(64, Bits(Module(ImportedMemory(0x07, 0x80, 0x01, 0x80, 0x02))));
        Assert.Equal(64, Bits(Module(ImportedMemory(0x04, 0x80, 0x80, 0x80, 0x80, 0x01))));   // a minimum too big for 32 bits
    }

    [Fact]
    public void Other_imports_before_the_memory_are_stepped_over()
    {
        // a function import (kind 0, type 0), a table (kind 1, funcref, limits 0..), a global (kind 3, i32, const) and then the memory
        var imports = Section(2, [4,
            .. Name("env"), .. Name("f"), 0, 0,
            .. Name("env"), .. Name("t"), 1, 0x70, 0x00, 1,
            .. Name("env"), .. Name("g"), 3, 0x7F, 0x00,
            .. Name("env"), .. Name("memory"), 2, 0x01, 1, 2]);

        Assert.Equal(32, Bits(Module(imports)));
    }

    [Fact]
    public void A_module_with_no_memory_at_all_and_a_file_that_is_not_a_module_have_no_answer()
    {
        Assert.Null(Bits(Module(Section(1, 0))));                                  // a type section only
        Assert.Null(Bits(Module(Section(2, [1, .. Name("env"), .. Name("f"), 0, 0]))));   // imports, none of them a memory
        Assert.Null(Bits("not wasm at all"u8.ToArray()));
        Assert.Null(Bits(Header[..6]));
    }

    [Fact]
    public void A_truncated_import_section_is_refused_not_misread()
    {
        var cut = Module(ImportedMemory(0x03, 1, 2))[..^2];

        Assert.Null(Bits(cut));
    }

    [Fact]
    public void The_scan_of_a_folder_finds_a_module_that_imports_its_memory()
    {
        var root = Directory.CreateTempSubdirectory("helios-scan-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "app"));
            File.WriteAllText(Path.Combine(root, "app", "index.html"), "<html></html>");
            File.WriteAllBytes(Path.Combine(root, "app", "threaded.wasm"), Module(ImportedMemory(0x03, 1, 2)));
            File.WriteAllBytes(Path.Combine(root, "app", "bare.wasm"), Module(Section(1, 0)));        // a module with no memory is still a build (taken as 32-bit)
            File.WriteAllBytes(Path.Combine(root, "app", "broken.wasm"), "not wasm"u8.ToArray());     // and a file that is not a module is not

            var found = FolderScan.Scan(root);

            Assert.Contains(found.Wasm, w => w.Path == "app/threaded.wasm" && w.Bits == 32);
            Assert.Contains(found.Wasm, w => w.Path == "app/bare.wasm" && w.Bits == 32);
            Assert.DoesNotContain(found.Wasm, w => w.Path == "app/broken.wasm");
        }
        finally { try { Directory.Delete(root, recursive: true); } catch (IOException) { } }
    }
}
