using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Douze.MarkdownBench;

/// <summary>
/// Measures without BenchmarkDotNet, in the process: the same code under the JIT and native AOT. Every round measures each
/// variant once, in another order, so that a slower moment of the machine is shared.
/// </summary>
internal static class Timing
{
    private static object? _sink;

    /// <summary>
    /// The time and the allocations of one text on one thread.
    /// </summary>
    public static void Run(int rounds)
    {
        Console.WriteLine($"{Mode()}, {rounds} rounds of about 100 ms\n");
        Console.WriteLine("| Work | Input | Variant | Median (µs) | Min | Max | Allocated (KB) | Ratio to Markdig |\n|---|---|---|---:|---:|---:|---:|---:|");

        foreach (var configuration in new[] { Configuration.CommonMark, Configuration.Extensions })
        {
            foreach (var input in Inputs.Names)
            {
                var text = Inputs.Get(input);

                Measure($"{configuration}, parse", input, rounds,
                [
                    ("Markdig", () => Engines.ParseMarkdig(text, configuration)),
                    ("Markdig, exact positions", () => Engines.ParseMarkdigPrecise(text, configuration)),
                    ("Meziantou", () => Engines.ParseMeziantou(text, configuration)),
                ]);

                List<(string, Func<object>)> variants =
                [
                    ("Markdig", () => Engines.MarkdigHtml(text, configuration)),
                    ("Meziantou", () => Engines.MeziantouHtml(text, configuration)),
                ];

                if (configuration == Configuration.Extensions)
                {
                    variants.Add(("Douze's pipeline (reference)", () => Engines.DouzeHtml(text)));
                }

                Measure($"{configuration}, HTML", input, rounds, variants);
            }
        }
    }

    private static void Measure(string work, string input, int rounds, List<(string Name, Func<object> Action)> variants)
    {
        var counts = new int[variants.Count];
        var times = variants.Select(_ => new double[rounds]).ToArray();
        var allocated = new long[variants.Count];

        for (var v = 0; v < variants.Count; v++)
        {
            // Warm-up: tiered compilation, dynamic PGO, the pools.
            var watch = Stopwatch.StartNew();
            var runs = 0;

            while (watch.ElapsedMilliseconds < 1000 || runs < 60)
            {
                _sink = variants[v].Action();
                runs++;
            }

            counts[v] = Math.Max(1, (int)(runs * 100.0 / watch.ElapsedMilliseconds));
        }

        for (var round = 0; round < rounds; round++)
        {
            for (var i = 0; i < variants.Count; i++)
            {
                var v = (i + round) % variants.Count;
                var action = variants[v].Action;
                GC.Collect();
                var before = GC.GetAllocatedBytesForCurrentThread();
                var start = Stopwatch.GetTimestamp();

                for (var n = 0; n < counts[v]; n++)
                {
                    _sink = action();
                }

                times[v][round] = Stopwatch.GetElapsedTime(start).TotalMicroseconds / counts[v];
                allocated[v] = (GC.GetAllocatedBytesForCurrentThread() - before) / counts[v];
            }
        }

        var baseline = Median(times[0]);

        for (var v = 0; v < variants.Count; v++)
        {
            var median = Median(times[v]);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"| {work} | {input} | {variants[v].Name} | {median:F1} | {times[v].Min():F1} | {times[v].Max():F1} | {allocated[v] / 1024.0:F1} | {median / baseline:F2} |"));
        }
    }

    /// <summary>
    /// The pages of the synthetic site and of the documentation, on several threads at once like a build.
    /// </summary>
    public static void RunThroughput(int rounds, int threads)
    {
        Console.WriteLine($"{Mode()}, {threads} threads, {rounds} rounds of 1 s\n");
        Console.WriteLine("| Pages | Variant | Median (MB/s) | Min | Max | Allocated per input byte | Ratio to Markdig |\n|---|---|---:|---:|---:|---:|---:|");

        List<(string Name, string[] Pages)> sets =
        [
            ("synthetic", [.. Enumerable.Range(0, 500).Select(Inputs.Page)]),
            ("documentation", [.. Inputs.DocumentationPages().Select(x => x.Text)]),
        ];

        List<(string Name, Func<string, string> Render)> variants =
        [
            ("Markdig", x => Engines.MarkdigHtml(x, Configuration.Extensions)),
            ("Meziantou", x => Engines.MeziantouHtml(x, Configuration.Extensions)),
            ("Douze's pipeline (reference)", Engines.DouzeHtml),
        ];

        foreach (var (name, pages) in sets)
        {
            var results = variants.Select(_ => new double[rounds]).ToArray();
            var allocated = new double[variants.Count];

            foreach (var (_, render) in variants)
            {
                Throughput(pages, render, threads, TimeSpan.FromSeconds(2), out _);
            }

            for (var round = 0; round < rounds; round++)
            {
                for (var i = 0; i < variants.Count; i++)
                {
                    var v = (i + round) % variants.Count;
                    results[v][round] = Throughput(pages, variants[v].Render, threads, TimeSpan.FromSeconds(1), out allocated[v]);
                }
            }

            for (var v = 0; v < variants.Count; v++)
            {
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"| {name} | {variants[v].Name} | {Median(results[v]):F1} | {results[v].Min():F1} | {results[v].Max():F1} | {allocated[v]:F1} | {Median(results[v]) / Median(results[0]):F2} |"));
            }
        }
    }

    private static double Throughput(string[] pages, Func<string, string> render, int threads, TimeSpan duration, out double allocatedPerByte)
    {
        GC.Collect();
        var next = -1;
        long characters = 0;
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var start = Stopwatch.GetTimestamp();

        var workers = Enumerable.Range(0, threads).Select(_ => new Thread(() =>
        {
            long done = 0;

            while (Stopwatch.GetElapsedTime(start) < duration)
            {
                var page = pages[(uint)Interlocked.Increment(ref next) % (uint)pages.Length];
                GC.KeepAlive(render(page));
                done += page.Length;
            }

            Interlocked.Add(ref characters, done);
        })).ToList();

        workers.ForEach(x => x.Start());
        workers.ForEach(x => x.Join());
        var elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
        allocatedPerByte = (GC.GetTotalAllocatedBytes(precise: true) - before) / (double)characters;
        return characters / 1e6 / elapsed;
    }

    private static double Median(double[] values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }

    private static string Mode() => $"{(RuntimeFeature.IsDynamicCodeCompiled ? "JIT" : "native AOT")}, {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}, {Environment.ProcessorCount} cores";
}
