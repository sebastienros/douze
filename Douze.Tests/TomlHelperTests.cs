using System.Text;
using System.Text.Json;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Tests.Workflow.Steps;
using Douze.Workflow;
using Douze.Workflow.Cache;
using Xunit;

namespace Douze.Tests;

public class TomlHelperTests : StepTestBase
{
    [Fact]
    public void ParsesTypedScalarsTablesArraysAndDates()
    {
        const string Toml = """
            title = "Douze"
            literal = 'C:\path\to\file'
            multiline = '''
            line 1
            line 2'''
            port = 8080
            big = 9000000000000
            price = 19.95
            huge = 1e100
            pos_inf = inf
            neg_inf = -inf
            not_a_num = nan
            enabled = true
            disabled = false
            published = 2026-05-01T14:30:00+02:00
            local_dt = 2026-05-01T14:30:00
            local_date = 2026-05-01
            local_time = 07:32:00.5
            tags = ["ssg", "dotnet", "toml"]
            inline = { x = 1, y = "two" }

            [site]
            name = "Docs"

            [site.nav]
            depth = 3

            [[items]]
            name = "first"

            [[items]]
            name = "second"
            """;

        var root = TomlHelper.Parse(Toml);

        Assert.Equal("Douze", root["title"]!.GetValue<string>());
        Assert.Equal(@"C:\path\to\file", root["literal"]!.GetValue<string>());
        Assert.Equal("line 1\nline 2", root["multiline"]!.GetValue<string>());
        Assert.Equal(8080, Assert.IsType<NodeValue<int>>(root["port"]).Value);
        Assert.Equal(9000000000000L, Assert.IsType<NodeValue<long>>(root["big"]).Value);
        Assert.Equal(19.95m, Assert.IsType<NodeValue<decimal>>(root["price"]).Value);
        Assert.Equal(1e100, Assert.IsType<NodeValue<double>>(root["huge"]).Value);
        Assert.True(double.IsPositiveInfinity(Assert.IsType<NodeValue<double>>(root["pos_inf"]).Value));
        Assert.True(double.IsNegativeInfinity(Assert.IsType<NodeValue<double>>(root["neg_inf"]).Value));
        Assert.True(double.IsNaN(Assert.IsType<NodeValue<double>>(root["not_a_num"]).Value));
        Assert.True(Assert.IsType<NodeValue<bool>>(root["enabled"]).Value);
        Assert.False(Assert.IsType<NodeValue<bool>>(root["disabled"]).Value);

        Assert.Equal(
            new DateTimeOffset(2026, 5, 1, 14, 30, 0, TimeSpan.FromHours(2)),
            Assert.IsType<NodeValue<DateTimeOffset>>(root["published"]).Value);
        var localDt = Assert.IsType<NodeValue<DateTime>>(root["local_dt"]).Value;
        Assert.Equal(new DateTime(2026, 5, 1, 14, 30, 0, DateTimeKind.Unspecified), localDt);
        Assert.Equal(DateTimeKind.Unspecified, localDt.Kind);
        Assert.Equal(new DateOnly(2026, 5, 1), Assert.IsType<NodeValue<DateOnly>>(root["local_date"]).Value);
        Assert.Equal(new TimeOnly(7, 32, 0, 500), Assert.IsType<NodeValue<TimeOnly>>(root["local_time"]).Value);

        Assert.Equal(["ssg", "dotnet", "toml"], root["tags"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal(1, root["inline"]!["x"]!.GetValue<int>());
        Assert.Equal("two", root["inline"]!["y"]!.GetValue<string>());
        Assert.Equal("Docs", root["site"]!["name"]!.GetValue<string>());
        Assert.Equal(3, root["site"]!["nav"]!["depth"]!.GetValue<int>());
        Assert.Equal(["first", "second"], root["items"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()));
    }

    [Fact]
    public void EmptyAndCommentOnlyDocumentsAreEmptyObjects()
    {
        Assert.Empty(TomlHelper.Parse(""));
        Assert.Empty(TomlHelper.Parse("# just a comment\n"));
        Assert.Empty(TomlHelper.ParseFile(ReadOnlyMemory<byte>.Empty));
    }

    [Fact]
    public void FilesDecodeUtf8BomUtf16AndInvalidUtf8()
    {
        const string Toml = "\"clé\" = \"über\"\n";

        Assert.Equal("über", TomlHelper.ParseFile(Encoding.UTF8.GetBytes(Toml))["clé"]!.GetValue<string>());
        Assert.Equal("über", TomlHelper.ParseFile((byte[])[.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(Toml)])["clé"]!.GetValue<string>());
        Assert.Equal("über", TomlHelper.ParseFile((byte[])[.. Encoding.Unicode.Preamble, .. Encoding.Unicode.GetBytes(Toml)])["clé"]!.GetValue<string>());
        Assert.Equal("\uFFFD", TomlHelper.ParseFile(Encoding.Latin1.GetBytes("a = \"ü\"\n"))["a"]!.GetValue<string>());
    }

    [Fact]
    public void SyntaxErrorsHaveOneBasedLineAndColumn()
    {
        var ex = Assert.Throws<TomlSyntaxException>(() => TomlHelper.Parse("a = 1\nb = [1, 2\n"));
        Assert.Equal(3, ex.Line);
        Assert.True(ex.Column >= 1);
        Assert.StartsWith("line 3, column ", ex.Message);

        var dup = Assert.Throws<TomlSyntaxException>(() => TomlHelper.Parse("a = 1\na = 2\n"));
        Assert.Equal(2, dup.Line);
        Assert.Equal(1, dup.Column);
    }

    [Fact]
    public void TomlFrontMatterBlockParsesValuesAndStripsBlock()
    {
        const string Text = """
            +++
            title = "Hello TOML"
            date = 2026-05-01
            tags = ["a", "b"]
            [author]
            name = "Ada"
            +++
            # Body
            """;

        var (values, body) = FrontMatter.Parse(Text);

        Assert.Equal("# Body", body);
        Assert.Equal("Hello TOML", values["title"]!.GetValue<string>());
        Assert.Equal(new DateOnly(2026, 5, 1), Assert.IsType<NodeValue<DateOnly>>(values["date"]).Value);
        Assert.Equal(["a", "b"], values["tags"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal("Ada", values["author"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public void TomlFrontMatterHandlesBlankLinesCrlfMidLineDelimitersAndYamlSeparators()
    {
        var crlf = "\r\n+++\r\ntitle = \"a +++ b\"\r\nsep = \"---\"\r\n+++\r\nBody";
        var (values, body) = FrontMatter.Parse(crlf);
        Assert.Equal("a +++ b", values["title"]!.GetValue<string>());
        Assert.Equal("---", values["sep"]!.GetValue<string>());
        Assert.Equal("Body", body);

        var (emptyValues, emptyBody) = FrontMatter.Parse("+++\n+++\nAfter");
        Assert.Empty(emptyValues);
        Assert.Equal("After", emptyBody);

        const string NotFrontMatter = "# Heading\n\n+++\ntitle = \"nope\"\n+++\n";
        var (none, untouched) = FrontMatter.Parse(NotFrontMatter);
        Assert.Empty(none);
        Assert.Equal(NotFrontMatter, untouched);
    }

    [Fact]
    public void TomlFrontMatterErrorsHaveFileAdjustedLineAndColumn()
    {
        // Line 1: blank, Line 2: +++, Line 3: title = "ok", Line 4: bad = = 1
        var ex = Assert.Throws<TomlSyntaxException>(() => FrontMatter.Parse("\n+++\ntitle = \"ok\"\nbad = = 1\n+++\nbody"));

        Assert.Equal(4, ex.Line);
        Assert.Equal(7, ex.Column);
        Assert.StartsWith("line 4, column 7: ", ex.Message);
    }

    [Fact]
    public async Task TomlFrontMatterAndDataStepWorkInWorkflow()
    {
        await Source.WriteTextFileAsync("/_data/site.toml", "name = \"Douze\"\n[meta]\nversion = 2\n");
        await Source.WriteTextFileAsync("/blog/blog.toml", "section = \"Blog\"\n");
        await Source.WriteTextFileAsync("/blog/post.md", "+++\ntitle = \"Post\"\ndate = 2026-04-15\n+++\n{{ site.name }} {{ section }} {{ title }} {{ date | date: '%Y-%m-%d' }}");

        await BuildSuccessfullyAsync();

        Assert.Equal("<p>Douze Blog Post 2026-04-15</p>\n", await Output.ReadAllTextAsync("/blog/post/index.html"));
    }

    [Fact]
    public async Task TomlDateOnlyTimeOnlyAndNonFiniteFloatsRenderInLiquidAndJsonFilter()
    {
        await Source.WriteTextFileAsync("/_data/info.toml", "d = 2026-04-15\nt = 09:15:30\ninf_val = inf\nnan_val = nan\nhuge = 1e100\n");
        await Source.WriteTextFileAsync("/out.json.liquid", "{{ info | json }}");
        await Source.WriteTextFileAsync("/vals.txt", "{{ info.t }}|{{ info.inf_val }}|{{ info.nan_val }}|{{ info.huge }}");

        await BuildSuccessfullyAsync();

        using var doc = JsonDocument.Parse(await Output.ReadAllTextAsync("/out.json"));
        Assert.Equal("2026-04-15", doc.RootElement.GetProperty("d").GetString());
        Assert.Equal("09:15:30", doc.RootElement.GetProperty("t").GetString());
        Assert.Equal("Infinity", doc.RootElement.GetProperty("inf_val").GetString());
        Assert.Equal("NaN", doc.RootElement.GetProperty("nan_val").GetString());
        Assert.Equal(1e100, doc.RootElement.GetProperty("huge").GetDouble());

        Assert.Equal("09:15:30|Infinity|NaN|1E+100", await Output.ReadAllTextAsync("/vals.txt"));
    }

    [Fact]
    public async Task TomlWorksInParseStep()
    {
        await Source.WriteTextFileAsync("/config.toml", "port = 8080\n[db]\nhost = \"localhost\"\n");

        var result = await BuildSuccessfullyAsync(Workflow(Step("parse", "parse", inputs: ["**"])));
        var file = Assert.Single(Outputs(result["parse"]));
        var data = Assert.IsType<NodeObject>(file.Metadata.Own["data"]);

        Assert.Equal(8080, data["port"]!.GetValue<int>());
        Assert.Equal("localhost", data["db"]!["host"]!.GetValue<string>());
    }

    [Fact]
    public void DateOnlyAndTimeOnlyRoundTripThroughNodeSerializerAndNodeHash()
    {
        var original = new NodeObject
        {
            ["d"] = NodeValue.Create(new DateOnly(2026, 12, 26)),
            ["t"] = NodeValue.Create(new TimeOnly(9, 15, 30, 250)),
        };

        using var ms = new MemoryStream();
        using (var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            NodeSerializer.Write(writer, original, NullStore.Instance);
        }

        ms.Position = 0;
        using var reader = new BinaryReader(ms, Encoding.UTF8);
        var restored = Assert.IsType<NodeObject>(NodeSerializer.Read(reader, NullStore.Instance));

        Assert.Equal(new DateOnly(2026, 12, 26), Assert.IsType<NodeValue<DateOnly>>(restored["d"]).Value);
        Assert.Equal(new TimeOnly(9, 15, 30, 250), Assert.IsType<NodeValue<TimeOnly>>(restored["t"]).Value);
        Assert.Equal(NodeHash.Of(original), NodeHash.Of(restored));
    }

    private sealed class NullStore : INodeStore, INodeSource
    {
        public static readonly NullStore Instance = new();
        public void PutNode(Node node, Hash128 hash) => throw new NotSupportedException();
        public void PutMetadata(Metadata metadata) => throw new NotSupportedException();
        public Node GetNode(Hash128 hash) => throw new NotSupportedException();
        public Metadata GetMetadata(Hash128 hash) => throw new NotSupportedException();
    }
}
