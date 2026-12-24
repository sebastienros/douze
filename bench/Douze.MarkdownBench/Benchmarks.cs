using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using Perfolizer.Horology;

namespace Douze.MarkdownBench;

internal static class BenchmarkCommand
{
    /// <summary>
    /// Each benchmark in a process of its own, with the GC settings of this project, which are those of douze.
    /// </summary>
    public static void Run(string[] args)
    {
        var job = Job.Default.WithWarmupCount(6).WithIterationCount(12).WithIterationTime(TimeInterval.FromMilliseconds(250));
        BenchmarkSwitcher.FromTypes([typeof(CommonMarkBenchmarks), typeof(ExtensionBenchmarks), typeof(DouzeBenchmarks)]).Run(args, DefaultConfig.Instance.AddJob(job));
    }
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
