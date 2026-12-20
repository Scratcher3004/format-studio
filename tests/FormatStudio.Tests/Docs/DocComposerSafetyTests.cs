using System.Text.Json.Nodes;
using FormatStudio.Codegen;
using FormatStudio.Codegen.Docs;
using FormatStudio.Layout;
using FormatStudio.Model;

namespace FormatStudio.Tests.Docs;

/// <summary>
/// What an error in the options, the sources or a template does to the documents that are already there (nothing: they stay), what links
/// may point to, in which order problems are told, and the small rules a mutation test found nobody checked.
/// </summary>
public class DocComposerSafetyTests
{
    private const string Aligns = "struct: Aligns2\nfields:\n  - {name: a, type: u8}\n  - {name: b, type: varuint32}\n  - {name: p1, type: {align: 4}}\n  - {name: c, type: u16}\n  - {name: flag, type: bool}\n" +
                                  "  - {name: p2, type: {align: 8}, if: flag}\n  - {name: d, type: u8}\n";

    private const string Computed = "struct: Computed\nfields:\n  - {name: items, type: \"u8[2]\"}\n  - {name: v, type: u8, computed: \"len(items)\", virtual: true}\n";

    private static DocKit Kit(Dictionary<string, string> templates, params string[] definitions) =>
        new(definitions.Length == 0 ? [DocKit.Header, DocKit.Entry, DocKit.Kind, DocKit.Pair, DocKit.Block] : definitions, templates);

    private static Dictionary<string, string> Two() => new()
    {
        ["docs/A.fsdoc.md"] = "# A\n\n<!-- fs:layout Header -->\n",
        ["docs/B.fsdoc.md"] = "# B\n\n<!-- fs:remaining -->\n",
    };

    private static WriteSummary Write(DocKit kit, JsonObject? options = null)
    {
        var project = kit.Load();
        var target = DocKit.Target(options);
        return CodeGeneration.Write(project, target, CodeGeneration.Generate(project, target));
    }

    private static string[] Existing(DocKit kit) => Directory.GetFiles(Path.Combine(kit.Directory, "out"), "*", SearchOption.AllDirectories)
        .Select(p => Path.GetRelativePath(Path.Combine(kit.Directory, "out"), p).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();

    // ------------------------------------------------------------------ errors do not delete documents

    [Theory]
    [InlineData("columns", "ofset")]
    [InlineData("names", "nickname")]
    [InlineData("base", "binary")]
    public void ABadTargetOptionLeavesTheDocumentsAsTheyAre(string key, string value)
    {
        var kit = Kit(Two());
        Write(kit);
        var before = new[] { kit.Text("out", "A.md"), kit.Text("out", "B.md") };
        var options = new JsonObject { [key] = value };

        var project = kit.Load();
        var output = CodeGeneration.Generate(project, DocKit.Target(options));
        Assert.True(output.Incomplete);
        Assert.NotEmpty(DocKit.Errors(output));
        Assert.Empty(CodeGeneration.Differences(project, DocKit.Target(options), output));

        var summary = Write(kit, options);
        Assert.Empty(summary.Deleted);
        Assert.Empty(summary.Written);
        Assert.Equal(["A.md", "B.md"], Existing(kit));
        Assert.Equal(before, new[] { kit.Text("out", "A.md"), kit.Text("out", "B.md") });
    }

    [Theory]
    [InlineData("../docs/**/*.fsdoc.md", "is not inside the project folder")]
    [InlineData("/docs/**/*.fsdoc.md", "is not inside the project folder")]
    [InlineData("docs/**/*.fsdoc.mdx", "matches no file")]
    [InlineData("doc/*.fsdoc.md", "matches no file")]
    public void BadSourcesLeaveTheDocumentsAsTheyAreAndMakeNoBuiltInOne(string pattern, string message)
    {
        var kit = Kit(Two());
        Write(kit);
        var before = new[] { kit.Text("out", "A.md"), kit.Text("out", "B.md") };
        var options = new JsonObject { ["sources"] = new JsonArray(pattern) };

        var project = kit.Load();
        var output = CodeGeneration.Generate(project, DocKit.Target(options));
        Assert.Contains(message, Assert.Single(DocKit.Errors(output)));
        Assert.True(output.Incomplete);
        Assert.DoesNotContain(output.Files, f => f.Path == DocComposer.BuiltInOutput);
        Assert.Empty(CodeGeneration.Differences(project, DocKit.Target(options), output));

        var summary = Write(kit, options);
        Assert.Empty(summary.Deleted);
        Assert.Equal(["A.md", "B.md"], Existing(kit));
        Assert.Equal(before, new[] { kit.Text("out", "A.md"), kit.Text("out", "B.md") });
    }

    [Fact]
    public void ABadSourceDoesNotSpoilTheGoodOnes()
    {
        // The patterns that were found are not enough to place anything: the document of the good pattern keeps what it has.
        var kit = Kit(Two());
        Write(kit);
        File.WriteAllText(Path.Combine(kit.Directory, "docs", "A.fsdoc.md"), "# A changed\n");
        var options = new JsonObject { ["sources"] = new JsonArray("docs/*.fsdoc.md", "nothing/*.md") };
        var output = CodeGeneration.Generate(kit.Load(), DocKit.Target(options));
        Assert.Empty(output.Files);
        Assert.Equal(["A.md", "B.md"], output.Retained.Order(StringComparer.Ordinal));
        Assert.Single(DocKit.Errors(output));
    }

    [Fact]
    public void ASourceThatOnlyTheExcludesEmptyIsNotAnError()
    {
        var kit = Kit(new() { ["x/y/Z.md"] = "c" });
        var output = kit.Generate(new JsonObject { ["sources"] = new JsonArray("x/**/*.md", "!x/**/Z.md") });
        Assert.Empty(DocKit.Errors(output));
    }

    [Fact]
    public void WithoutSourcesAndTemplatesTheBuiltInDocumentIsStillMade()
    {
        var output = Kit([]).Generate();
        Assert.Empty(DocKit.Errors(output));
        Assert.Equal([DocComposer.BuiltInOutput], output.Files.Select(f => f.Path));
        Assert.False(output.Incomplete);
    }

    [Fact]
    public void AnIncompleteOutputStillWritesItsFilesButDeletesNothing()
    {
        var kit = Kit(new() { ["docs/Old.fsdoc.md"] = "old" });
        Write(kit);
        var project = kit.Load();
        var target = DocKit.Target();
        var output = new GeneratedOutput { Incomplete = true };
        output.Files.Add(new GeneratedFile("New.md", DocComposer.Marker + " new -->\n"));
        Assert.StartsWith("missing: ", Assert.Single(CodeGeneration.Differences(project, target, output)));
        var summary = CodeGeneration.Write(project, target, output);
        Assert.Single(summary.Written);
        Assert.Empty(summary.Deleted);
        Assert.Equal(["New.md", "Old.md"], Existing(kit));
    }

    // ------------------------------------------------------------------ links into documents with errors

    [Fact]
    public void NoLinkGoesToADocumentThatIsNotWritten()
    {
        var templates = new Dictionary<string, string>
        {
            ["docs/Main.fsdoc.md"] = "<!-- fs:layout Pair -->\n\n<!-- fs:index -->\n",
            ["docs/sub/Deep.fsdoc.md"] = "<!-- fs:layout Header -->\n<!-- fs:layout minecraft.BlockPos -->\n",
        };
        var kit = Kit(templates);
        var output = kit.Generate();
        Assert.Contains(DocKit.Errors(output), e => e.StartsWith("docs/sub/Deep.fsdoc.md:2:1: error:"));
        Assert.Equal(["sub/Deep.md"], output.Retained);
        var main = DocKit.Content(output, "Main.md");
        Assert.DoesNotContain("sub/Deep.md", main);
        Assert.DoesNotContain("fs-Header", main);
        Assert.Contains("`Header`", main);
        Assert.DoesNotContain("[`Header`]", main);

        // The same documents without the error link to the first placement.
        kit.Write("docs/sub/Deep.fsdoc.md", "<!-- fs:layout Header -->\n");
        main = DocKit.Content(kit.Generate(), "Main.md");
        Assert.Contains("[`Header`](sub/Deep.md#fs-Header)", main);
    }

    [Fact]
    public void ADefinitionInADocumentWithErrorsIsNotInTheIndexOfTheOthers()
    {
        var kit = Kit(new()
        {
            ["docs/A.fsdoc.md"] = "<!-- fs:layout Kind -->\n\n<!-- fs:index -->\n",
            ["docs/B.fsdoc.md"] = "<!-- fs:layout Header -->\n<!-- fs:layout Nope -->\n",
        });
        var a = DocKit.Content(kit.Generate(), "A.md");
        Assert.Contains("- [`Kind`](#fs-Kind)", a);
        Assert.DoesNotContain("Header", a);
    }

    // ------------------------------------------------------------------ the order of problems

    [Fact]
    public void ErrorsOfADocumentAreToldInTheOrderOfTheLines()
    {
        var kit = Kit(new()
        {
            ["docs/Main.fsdoc.md"] = "<!-- fs:layout Nope -->\n<!-- fs:Bad -->\nsize [[size:Nope]]\n<!-- fs:layout Header hide=zzz -->\n<!-- fs:layout Pair as=row -->\n<!-- fs:nonsense -->\n",
        });
        var lines = DocKit.Errors(kit.Generate()).Select(e => int.Parse(e.Split(':')[1])).ToList();
        Assert.Equal([1, 2, 3, 4, 5, 6], lines);
    }

    [Fact]
    public void ErrorsOfTheTemplateComeBeforeThoseOfItsIncludes()
    {
        var kit = Kit(new()
        {
            ["docs/Main.fsdoc.md"] = "<!-- fs:include _a.md -->\n<!-- fs:layout Nope -->\n",
            ["docs/_a.md"] = "<!-- fs:layout Nada -->\n",
        });
        var errors = DocKit.Errors(kit.Generate()).ToList();
        Assert.StartsWith("docs/Main.fsdoc.md:2:1", errors[0]);
        Assert.StartsWith("docs/_a.md:1:1", errors[1]);
    }

    // ------------------------------------------------------------------ the built-in document is literal

    [Fact]
    public void ADescriptionThatLooksLikeADirectiveIsText()
    {
        var kit = Kit([]);
        kit.Write("kit.fstudio.yaml", "name: kit\ndescription: |\n  Text.\n  <!-- fs:layout Nope -->\n  The size is [[size:Y]] and [[offset:Z.f]].\ndefaults:\n  endian: big\nsources: [types/**/*.yaml]\n");
        kit.Write("types/Header.yaml", DocKit.Header);
        var output = kit.Generate();
        Assert.Empty(DocKit.Errors(output));
        var content = DocKit.Content(output, "Reference.md");
        Assert.Contains("\n<!-- fs:layout Nope -->\nThe size is [[size:Y]] and [[offset:Z.f]].\n", content);
        Assert.Contains("- [`Header`](#fs-Header)", content);
    }

    // ------------------------------------------------------------------ hide

    [Fact]
    public void HidingAFieldThatDoesNotExistIsAnError()
    {
        var kit = Kit(new() { ["docs/Main.fsdoc.md"] = "a\n<!-- fs:layout Header hide=count,nothere,flags,also -->\n" });
        var errors = DocKit.Errors(kit.Generate()).ToList();
        Assert.Equal(2, errors.Count);
        Assert.Contains("docs/Main.fsdoc.md:2:1: error: The option 'hide' names 'nothere', which is no field of Header", errors[0]);
        Assert.Contains("'also'", errors[1]);
    }

    [Fact]
    public void HidingARealFieldStillWorksAndIsCheckedAgainstAnyOfSeveralDefinitions()
    {
        var kit = Kit(new() { ["docs/Main.fsdoc.md"] = "<!-- fs:layout Header Entry hide=count,data -->\n" });
        var output = kit.Generate();
        Assert.Empty(DocKit.Errors(output));
        var content = DocKit.Content(output, "Main.md");
        Assert.DoesNotContain("`count`", content);
        Assert.DoesNotContain("`data`", content);
        Assert.Contains("`flags`", content);
    }

    [Fact]
    public void HidingAFieldOfADefinitionWithoutFieldsIsAnError()
    {
        var kit = Kit(new() { ["docs/Main.fsdoc.md"] = "<!-- fs:layout Kind hide=a -->\n" });
        Assert.Contains("which is no field of Kind", Assert.Single(DocKit.Errors(kit.Generate())));
    }

    // ------------------------------------------------------------------ offsets that are not fixed

    [Fact]
    public void TheOffsetAfterAConditionalRowSaysWhy()
    {
        var kit = Kit(new() { ["docs/Main.fsdoc.md"] = "[[offset:Aligns2.d]]\n" }, Aligns);
        var error = Assert.Single(DocKit.Errors(kit.Generate()));
        Assert.StartsWith("docs/Main.fsdoc.md:1:1: error:", error);
        Assert.Contains("The offset of Aligns2.d is not fixed", error);
        Assert.DoesNotContain("follows ''", error);
        Assert.DoesNotContain("''", error);
    }

    [Fact]
    public void TheOffsetOfAVirtualFieldSaysItIsNotStored()
    {
        var kit = Kit(new() { ["docs/Main.fsdoc.md"] = "[[offset:Computed.v]]\n" }, Computed);
        var error = Assert.Single(DocKit.Errors(kit.Generate()));
        Assert.Contains("Computed.v is a virtual field: it is not stored, so it has no offset", error);
        Assert.DoesNotContain("follows", error);
    }

    // ------------------------------------------------------------------ numbers above long.MaxValue keep their base

    [Fact]
    public void AU64ConstAboveLongMaxKeepsItsBase()
    {
        var kit = Kit(new() { ["docs/Main.fsdoc.md"] = "<!-- fs:layout Big -->\n[[value:Big.hex]] [[value:Big.dec]] [[value:Big.small]]\n" },
            "struct: Big\nfields:\n  - {name: hex, type: u64, const: 0xffffffffffffffff}\n  - {name: dec, type: u64, const: 18446744073709551615}\n  - {name: small, type: u64, const: 0xff}\n");
        var output = kit.Generate();
        Assert.Empty(DocKit.Errors(output));
        var content = DocKit.Content(output, "Main.md");
        Assert.Contains("Always `0xffffffffffffffff`.", content);
        Assert.Contains("Always `18446744073709551615`.", content);
        Assert.Contains("0xffffffffffffffff 18446744073709551615 0xff", content);
    }

    [Theory]
    [InlineData(18446744073709551615UL, NumberBase.Hex, "0xffffffffffffffff")]
    [InlineData(18446744073709551615UL, NumberBase.Decimal, "18446744073709551615")]
    [InlineData(9223372036854775808UL, NumberBase.Hex, "0x8000000000000000")]
    [InlineData(9223372036854775808UL, NumberBase.Binary, "0b1000000000000000000000000000000000000000000000000000000000000000")]
    [InlineData(5UL, NumberBase.Hex, "0x5")]
    public void NumbersAboveLongMaxAreWrittenInTheirBase(ulong value, NumberBase numberBase, string expected)
    {
        Assert.Equal(expected, LayoutNumbers.Format(value, numberBase));
        Assert.Equal(expected, LayoutNumbers.Format((decimal)value, numberBase));
    }

    [Fact]
    public void ADecimalThatIsNotAWholeNumberAboveTheRangeStaysADecimal() =>
        Assert.Equal("18446744073709551616", LayoutNumbers.Format(18446744073709551616m, NumberBase.Hex));

    // ------------------------------------------------------------------ rules that no test had pinned down

    [Fact]
    public void TemplatesAreTakenInTheOrderOfTheirPathsNotOfTheFileSystem()
    {
        // Ordinal on "docs/a/x.fsdoc.md" and "docs/a0.fsdoc.md": '/' comes before '0'. A file system that sorts by "a\x" would say otherwise.
        var kit = Kit(new() { ["docs/a0.fsdoc.md"] = "<!-- fs:remaining -->\n", ["docs/a/x.fsdoc.md"] = "<!-- fs:remaining -->\n" });
        var output = kit.Generate();
        Assert.Equal(["a/x.md", "a0.md"], output.Files.Select(f => f.Path));
        Assert.Contains("fs-Header", DocKit.Content(output, "a/x.md"));
        Assert.DoesNotContain("fs-Header", DocKit.Content(output, "a0.md"));
        Assert.Contains("info: fs:remaining matches no definition", string.Join("\n", output.Diagnostics.Select(d => d.ToString())));
    }

    [Fact]
    public void AGlobWithDoubleStarAndSlashAlsoMatchesAtTheRoot()
    {
        var kit = Kit(new() { ["docs/Main.fsdoc.md"] = "<!-- fs:skip **/Header -->\n<!-- fs:remaining kind=struct -->\n" });
        var content = DocKit.Content(kit.Generate(), "Main.md");
        Assert.DoesNotContain("fs-Header", content);
        Assert.Contains("fs-Entry", content);
    }

    [Fact]
    public void AGlobWithDoubleStarAndSlashMatchesInFoldersToo()
    {
        var kit = Kit(new() { ["docs/Main.fsdoc.md"] = "<!-- fs:skip **/types/Header.yaml -->\n<!-- fs:remaining kind=struct -->\n" });
        var content = DocKit.Content(kit.Generate(), "Main.md");
        Assert.DoesNotContain("fs-Header", content);
        Assert.Contains("fs-Entry", content);
    }

    [Fact]
    public void ADefinitionInTwoDocumentsIsOnceInTheIndexOfAll()
    {
        var kit = Kit(new()
        {
            ["docs/A.fsdoc.md"] = "<!-- fs:layout Header -->\n\n<!-- fs:index -->\n",
            ["docs/B.fsdoc.md"] = "<!-- fs:layout Header Kind -->\n",
        });
        var a = DocKit.Content(kit.Generate(), "A.md");
        Assert.Equal(1, a.Split("- [`Header`]").Length - 1);
        Assert.Contains("- [`Kind`](B.md#fs-Kind)", a);
    }

    [Fact]
    public void APartialWithTheDocumentExtensionIsNoDocument()
    {
        var kit = Kit(new() { ["docs/Main.fsdoc.md"] = "<!-- fs:include _part.fsdoc.md -->\n", ["docs/_part.fsdoc.md"] = "part\n", ["docs/sub/_other.fsdoc.md"] = "other\n" });
        var output = kit.Generate();
        Assert.Empty(DocKit.Errors(output));
        Assert.Equal(["Main.md"], output.Files.Select(f => f.Path));
        Assert.Contains("\npart\n", output.Files[0].Content);
    }
}
