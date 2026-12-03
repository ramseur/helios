// SPDX-License-Identifier: BUSL-1.1
using Helios.Apps;

namespace Helios.Tests.Unit;

public sealed class BuildRecipeTests : IDisposable
{
    private readonly string _project = Directory.CreateTempSubdirectory("helios-recipe-").FullName;

    public void Dispose() { try { Directory.Delete(_project, recursive: true); } catch (IOException) { } }

    private const string Good = """
    {
      "schemaVersion": 1, "recipe": "emcc", "name": "Snake", "version": "1.0", "license": "MIT",
      "termsUrl": "https://example.org/LICENSE", "sourceUrl": "https://example.org/src",
      "emcc": { "sources": ["src/main.c"], "includes": ["include"], "defines": ["NDEBUG", "LEVEL=3"], "optimize": "O2", "maximumMemoryMb": 512 }
    }
    """;

    private void Lay(params string[] files)
    {
        foreach (var f in files)
        {
            var path = Path.Combine(_project, f);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!f.EndsWith('/')) File.WriteAllText(path, "int main(void){return 0;}");
        }
        Directory.CreateDirectory(Path.Combine(_project, "include"));
    }

    [Fact]
    public void A_good_recipe_parses_and_its_paths_check_out()
    {
        Lay("src/main.c");
        var parsed = BuildRecipe.Parse(Good);

        Assert.Empty(parsed.Problems);
        var recipe = parsed.Recipe!;
        Assert.Equal("Snake", recipe.Name);
        Assert.Equal(512, recipe.Emcc.MaximumMemoryMb);
        Assert.Empty(recipe.Check(_project));
    }

    [Fact]
    public void The_compiler_arguments_are_assembled_from_the_fields_and_every_path_gets_a_dot_prefix()
    {
        var recipe = BuildRecipe.Parse(Good).Recipe!;

        Assert.Equal(
            ["./src/main.c", "-O2", "-I./include", "-DNDEBUG", "-DLEVEL=3", "-sALLOW_MEMORY_GROWTH=1", "-sMAXIMUM_MEMORY=512mb", "-o", @"C:\out\app\index.html"],
            recipe.EmccArguments(@"C:\out\app\index.html"));

        var flagLike = BuildRecipe.Parse(Good.Replace("src/main.c", "-evil.c")).Recipe!;
        Assert.Equal("./-evil.c", flagLike.EmccArguments("o")[0]); // a name that starts with "-" is never read as a flag
    }

    [Theory]
    [InlineData("\"recipe\": \"emcc\"", "\"recipe\": \"make\"", "isn't supported")]
    [InlineData("\"optimize\": \"O2\"", "\"optimize\": \"-fplugin=x\"", "optimize")]
    [InlineData("\"NDEBUG\"", "\"X; rm -rf /\"", "isn't allowed")]
    [InlineData("\"NDEBUG\"", "\"-Wl,--foo\"", "isn't allowed")]
    [InlineData("\"maximumMemoryMb\": 512", "\"maximumMemoryMb\": 999999", "between 16 and 16384")]
    [InlineData("\"sources\": [\"src/main.c\"]", "\"sources\": []", "at least one source")]
    [InlineData("\"schemaVersion\": 1", "\"schemaVersion\": 7", "schema 7")]
    public void A_recipe_with_a_free_form_flag_or_a_bad_value_is_refused(string find, string replace, string expected)
    {
        var parsed = BuildRecipe.Parse(Good.Replace(find, replace));

        Assert.Null(parsed.Recipe);
        Assert.Contains(parsed.Problems, p => p.Message.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void Memory64_adds_the_64_bit_flag_and_allows_more_than_4_GB()
    {
        var wide = BuildRecipe.Parse(Good.Replace("\"maximumMemoryMb\": 512", "\"maximumMemoryMb\": 16384, \"memory64\": true"));

        Assert.Empty(wide.Problems);
        Assert.True(wide.Recipe!.Emcc.Memory64);
        var args = wide.Recipe.EmccArguments("o");
        Assert.Contains("-sMEMORY64=1", args);
        Assert.Contains("-sMAXIMUM_MEMORY=16384mb", args);
        Assert.False(BuildRecipe.Parse(Good).Recipe!.Emcc.Memory64);
        Assert.DoesNotContain("-sMEMORY64=1", BuildRecipe.Parse(Good).Recipe!.EmccArguments("o"));
    }

    [Theory]
    [InlineData("\"maximumMemoryMb\": 512", "\"maximumMemoryMb\": 8192", "needs \"memory64\"")]
    [InlineData("\"maximumMemoryMb\": 512", "\"maximumMemoryMb\": 512, \"memory64\": \"yes\"", "true or false")]
    public void A_32_bit_build_cannot_ask_for_more_than_4_GB_and_memory64_must_be_a_boolean(string find, string replace, string expected)
    {
        var parsed = BuildRecipe.Parse(Good.Replace(find, replace));

        Assert.Null(parsed.Recipe);
        Assert.Contains(parsed.Problems, p => p.Message.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void Broken_or_oversized_input_is_reported_not_thrown()
    {
        Assert.Null(BuildRecipe.Parse("{ nope").Recipe);
        Assert.Null(BuildRecipe.Parse("[]").Recipe);
        Assert.Null(BuildRecipe.Parse(new string(' ', BuildRecipe.MaxBytes + 1)).Recipe);
        Assert.Null(BuildRecipe.Parse(Good.Replace("\"emcc\": {", "\"nothing\": {")).Recipe);
    }

    [Theory]
    [InlineData("../outside.c")]
    [InlineData("..\\outside.c")]
    [InlineData("C:\\Windows\\x.c")]
    [InlineData("/etc/x.c")]
    [InlineData("src/missing.c")]
    [InlineData("src/readme.txt")]
    public void A_path_outside_the_project_or_missing_or_the_wrong_type_is_refused_before_anything_runs(string source)
    {
        Lay("src/main.c", "src/readme.txt");
        var recipe = BuildRecipe.Parse(Good.Replace("src/main.c", source.Replace("\\", "\\\\"))).Recipe!;

        Assert.NotEmpty(recipe.Check(_project));
    }

    [Fact]
    public void A_shell_page_preload_path_and_notices_file_must_also_be_inside_the_project()
    {
        Lay("src/main.c", "web/shell.html", "assets/a.bin", "NOTICE.txt");
        var ok = BuildRecipe.Parse(Good.Replace("\"optimize\": \"O2\"", "\"optimize\": \"O2\", \"shell\": \"web/shell.html\", \"preload\": [\"assets\"]")).Recipe!;
        Assert.Empty(ok.Check(_project));
        Assert.Contains("--shell-file", ok.EmccArguments("o"));
        Assert.Contains("--preload-file", ok.EmccArguments("o"));

        var escaping = BuildRecipe.Parse(Good.Replace("\"optimize\": \"O2\"", "\"optimize\": \"O2\", \"shell\": \"../shell.html\", \"preload\": [\"../x\"]")).Recipe!;
        Assert.Equal(2, escaping.Check(_project).Count);
    }

    [Fact]
    public void The_Helios_Check_sample_in_this_repository_has_a_valid_recipe_and_every_path_in_it_exists()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Helios.slnx"))) dir = dir.Parent;
        var folder = Path.Combine(dir!.FullName, "samples", "helios-check");

        var parsed = BuildRecipe.Parse(File.ReadAllText(Path.Combine(folder, BuildRecipe.FileName)));

        Assert.Empty(parsed.Problems);
        Assert.Equal("Helios Check", parsed.Recipe!.Name);
        Assert.Equal("CC0-1.0", parsed.Recipe.License);
        Assert.Empty(parsed.Recipe.Network); // it contacts no website
        Assert.Empty(parsed.Recipe.Check(folder));
    }
}
