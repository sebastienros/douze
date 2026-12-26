using System.Text;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Tests.Workflow.Steps;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests;

public class CsvHelperTests : StepTestBase
{
    [Fact]
    public void ParsesCsvWithQuotesEscapesNewlinesCrlfEmptyLinesAndUtf8()
    {
        var csv = "\uFEFFname,role,bio\r\n"
            + "Ada,\"Engineer, Lead\",\"Writes \"\"clean\"\" code\nwith newlines\"\r\n"
            + "\r\n"
            + "José,Designer,Café ☕\r\n"
            + "ShortRow,OnlyTwo\r\n";

        var rows = CsvHelper.ParseFile(Encoding.UTF8.GetBytes(csv));

        Assert.Equal(3, rows.Count);

        var row0 = Assert.IsType<NodeObject>(rows[0]);
        Assert.Equal("Ada", row0["name"]!.GetValue<string>());
        Assert.Equal("Engineer, Lead", row0["role"]!.GetValue<string>());
        Assert.Equal("Writes \"clean\" code\nwith newlines", row0["bio"]!.GetValue<string>());

        var row1 = Assert.IsType<NodeObject>(rows[1]);
        Assert.Equal("José", row1["name"]!.GetValue<string>());
        Assert.Equal("Designer", row1["role"]!.GetValue<string>());
        Assert.Equal("Café ☕", row1["bio"]!.GetValue<string>());

        var row2 = Assert.IsType<NodeObject>(rows[2]);
        Assert.Equal("ShortRow", row2["name"]!.GetValue<string>());
        Assert.Equal("OnlyTwo", row2["role"]!.GetValue<string>());
        Assert.Equal("", row2["bio"]!.GetValue<string>());
    }

    [Fact]
    public void ParsesTsvWithTabSeparator()
    {
        const string Tsv = "id\tname\tnotes\n001\tAlpha\t\"a\tb\"\n002\tBeta\tplain,with,commas\n";

        var rows = CsvHelper.Parse(Tsv, separator: '\t');

        Assert.Equal(2, rows.Count);
        Assert.Equal("001", rows[0]!["id"]!.GetValue<string>());
        Assert.Equal("Alpha", rows[0]!["name"]!.GetValue<string>());
        Assert.Equal("a\tb", rows[0]!["notes"]!.GetValue<string>());
        Assert.Equal("002", rows[1]!["id"]!.GetValue<string>());
        Assert.Equal("plain,with,commas", rows[1]!["notes"]!.GetValue<string>());
    }

    [Fact]
    public void EmptyAndHeaderOnlyFilesReturnEmptyArray()
    {
        Assert.Empty(CsvHelper.Parse(""));
        Assert.Empty(CsvHelper.Parse("\r\n\n"));
        Assert.Empty(CsvHelper.Parse("a,b,c\n"));
        Assert.Empty(CsvHelper.ParseFile(ReadOnlyMemory<byte>.Empty));
    }

    [Fact]
    public void MalformedCsvThrowsCsvSyntaxExceptionWithLine()
    {
        var ex = Assert.Throws<CsvSyntaxException>(() => CsvHelper.Parse("a,b\n1,\"unclosed\n"));
        Assert.Equal(2, ex.Line);
        Assert.StartsWith("line 2:", ex.Message);
    }

    [Fact]
    public async Task CsvAndTsvWorkInSiteDataAndParseStep()
    {
        await Source.WriteTextFileAsync("/_data/team.csv", "name,city\nAda,London\nGrace,New York\n");
        await Source.WriteTextFileAsync("/_data/metrics.tsv", "key\tvalue\nstars\t42\n");

        var siteResult = await BuildSuccessfullyAsync(Workflow(
            Step("data", "data", inputs: ["_data/**"], with: With(("scope", NodeValue.Create("site"))))));

        var team = Assert.IsType<NodeArray>(siteResult.Resolve(Metadata.Empty, "team"));
        Assert.Equal(2, team.Count);
        Assert.Equal("Ada", team[0]!["name"]!.GetValue<string>());
        Assert.Equal("New York", team[1]!["city"]!.GetValue<string>());

        var metrics = Assert.IsType<NodeArray>(siteResult.Resolve(Metadata.Empty, "metrics"));
        Assert.Single(metrics);
        Assert.Equal("42", metrics[0]!["value"]!.GetValue<string>());

        var parseResult = await BuildSuccessfullyAsync(Workflow(
            Step("parse", "parse", inputs: ["_data/**"], with: With(("as", NodeValue.Create("rows"))))));
        var outputs = Outputs(parseResult["parse"]);
        Assert.Equal(2, outputs.Length);
        Assert.Single(Assert.IsType<NodeArray>(outputs[0].Metadata.Own["rows"]));
        Assert.Equal(2, Assert.IsType<NodeArray>(outputs[1].Metadata.Own["rows"]).Count);
    }

    [Fact]
    public async Task CsvInFolderDataRequiresMapping()
    {
        await Source.WriteTextFileAsync("/blog/items.csv", "a,b\n1,2\n");

        var result = await BuildAsync(Workflow(
            Step("data", "data", inputs: ["**"], with: With(("scope", NodeValue.Create("folder"))))));

        var error = Assert.Single(result.Errors);
        Assert.Contains("must contain a mapping", error.Message);
    }

    [Fact]
    public async Task CsvSiteDataRendersInDefaultWorkflowTemplatesAndContentCsvPassesThrough()
    {
        await Source.WriteTextFileAsync("/_data/products.csv", "sku,title\nA1,Widget\nB2,Gadget\n");
        await Source.WriteTextFileAsync("/downloads/export.csv", "col1,col2\nx,y\n");
        await Source.WriteTextFileAsync("/index.html", "{% for p in products %}{{ p.sku }}={{ p.title }};{% endfor %}");

        await BuildSuccessfullyAsync();

        Assert.Equal("A1=Widget;B2=Gadget;", await Output.ReadAllTextAsync("/index.html"));
        Assert.Equal("col1,col2\nx,y\n", await Output.ReadAllTextAsync("/downloads/export.csv"));
    }
}
