using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Running;

namespace Douze.MarkdownBench;

internal static class BenchmarkCommand
{
    public static void Run(string[] args) => BenchmarkSwitcher.FromTypes([typeof(CommonMarkBenchmarks), typeof(ExtensionBenchmarks), typeof(DouzeBenchmarks)]).Run(args);
}

/// <summary>
/// One input, with one configuration: parse alone, and parse and render.
/// </summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory, BenchmarkLogicalGroupRule.ByParams)]
[CategoriesColumn]
public abstract class LibraryBenchmarks
{
    private protected abstract Configuration Configuration { get; }

    private string _text = "";

    [Params("spec", "small", "tables", "code", "large")]
    public string Input { get; set; } = "";

    [GlobalSetup]
    public void Setup() => _text = Inputs.Get(Input);

    [Benchmark(Baseline = true), BenchmarkCategory("Parse")]
    public object MarkdigParse() => Engines.ParseMarkdig(_text, Configuration);

    [Benchmark, BenchmarkCategory("Parse")]
    public object MarkdigParseExactPositions() => Engines.ParseMarkdigPrecise(_text, Configuration);

    [Benchmark, BenchmarkCategory("Parse")]
    public object MeziantouParse() => Engines.ParseMeziantou(_text, Configuration);

    [Benchmark(Baseline = true), BenchmarkCategory("Html")]
    public string MarkdigHtml() => Engines.MarkdigHtml(_text, Configuration);

    [Benchmark, BenchmarkCategory("Html")]
    public string MeziantouHtml() => Engines.MeziantouHtml(_text, Configuration);
}

/// <summary>Plain CommonMark.</summary>
public class CommonMarkBenchmarks : LibraryBenchmarks
{
    private protected override Configuration Configuration => Configuration.CommonMark;
}

/// <summary>The default extensions of Douze, which both libraries have.</summary>
public class ExtensionBenchmarks : LibraryBenchmarks
{
    private protected override Configuration Configuration => Configuration.Extensions;
}

/// <summary>Douze's own pipeline and markup, as a reference.</summary>
[MemoryDiagnoser]
public class DouzeBenchmarks
{
    private string _text = "";

    [Params("spec", "small", "tables", "code", "large")]
    public string Input { get; set; } = "";

    [GlobalSetup]
    public void Setup() => _text = Inputs.Get(Input);

    [Benchmark]
    public string DouzeHtml() => Engines.DouzeHtml(_text);
}
