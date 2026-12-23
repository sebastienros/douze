using System.Diagnostics;
using System.Text.Json.Nodes;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Progress;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Workflow.Commands;

public class WorkerCommandStepTests : CommandTestBase
{
    /// <summary>
    /// The fake worker over the files of the source, after the front matter step (whose 'delay' slows a request down).
    /// </summary>
    internal static WorkflowDefinition Worker(string mode = "worker-echo", int concurrency = 1, TimeSpan? timeout = null, StderrPolicy stderr = StderrPolicy.Fail, NodeObject? with = null)
    {
        return Workflow(
            Step("pages", "frontmatter", inputs: ["**"]),
            Command("work", Tool(mode, concurrency.ToString()), CommandMode.Worker, needs: ["pages"], timeout: timeout, stderr: stderr, with: with));
    }

    private static decimal Stat(VirtualFile file, string name) => file.Metadata.Own[name]!.GetValue<decimal>();

    [Fact]
    public async Task Handshake()
    {
        await Source.WriteTextFileAsync("/a.txt", "HELLO");

        var result = await RunSuccessfullyAsync(Worker(concurrency: 3, with: With(("suffix", NodeValue.Create("!")))), parallelism: 4);

        var hello = JsonNode.Parse(await OutputTextAsync(result["work"], "/a.txt"))!;
        Assert.Equal("hello", (string?)hello["type"]);
        Assert.Equal(2, (int?)hello["protocol"]);
        Assert.Equal("work", (string?)hello["step"]);
        Assert.Equal(4, (int?)hello["concurrency"]);
        Assert.Equal("!", (string?)hello["options"]!["suffix"]);

        // min(ready.concurrency, hello.concurrency)
        Assert.Contains(Messages, x => x is { Level: LogLevel.Debug, Step: "work", Message: "worker 'fake' ready, 3 request(s) at once" });
    }

    [Fact]
    public async Task NoProcessStartsWhenEveryUnitReplays()
    {
        await Source.WriteTextFileAsync("/a.txt", "HELLO");

        static bool Started((LogLevel Level, string? Step, string Message) message) => message is { Step: "work" } && message.Message.Contains("ready", StringComparison.Ordinal);

        var first = await RunAsync(Worker(), cache: true);
        Assert.True(first.Succeeded, string.Join(Environment.NewLine, first.Errors));
        Assert.Contains(Messages, Started);

        // Every unit replays: the worker does not start.
        var second = await RunAsync(Worker(), cache: true);
        Assert.True(second.Succeeded, string.Join(Environment.NewLine, second.Errors));
        Assert.Equal(0, second.UnitsExecuted);
        Assert.DoesNotContain(Messages, Started);

        // A unit runs: it starts the worker.
        await Source.WriteTextFileAsync("/a.txt", "HELLO AGAIN");
        var third = await RunAsync(Worker(), cache: true);
        Assert.True(third.Succeeded, string.Join(Environment.NewLine, third.Errors));
        Assert.Contains(Messages, Started);
    }

    private static WorkflowDefinition Grouped(string groupBy, bool content = true) => Workflow(
        Step("pages", "frontmatter", inputs: ["**"]),
        Command("work", Tool("worker-echo"), CommandMode.Worker, needs: ["pages"], groupBy: groupBy) with { SendsContent = content });

    [Fact]
    public async Task AGroupIsSentAndAnsweredAMessagePerFile()
    {
        await Source.WriteTextFileAsync("/a.md", "---\ntitle: A\n---\nKEEP");
        await Source.WriteTextFileAsync("/b.md", "text");
        await Source.WriteTextFileAsync("/c.md", "DROP");

        var run = (await RunSuccessfullyAsync(Grouped("all")))["work"];
        Assert.Equal(["/a.md", "/all.txt", "/b.md"], Outputs(run).Select(x => x.Path.FullName));
        Assert.Equal("/a.md:KEEP /b.md:text /c.md:DROP", await OutputTextAsync(run, "/all.txt"));
        Assert.Equal("KEEP", await OutputTextAsync(run, "/a.md"));
        Assert.Equal("TEXT", await OutputTextAsync(run, "/b.md"));

        // A file of the group stays that file; a new one comes from all of them.
        var a = Outputs(run).Single(x => x.Path == "/a.md");
        Assert.Equal(("A", new FPath("/a.md")), (a.Metadata.Own["title"]!.GetValue<string>(), a.SourcePath));
        var all = Outputs(run).Single(x => x.Path == "/all.txt");
        Assert.Equal((3, "text/plain", 3), ((int)Stat(all, "count"), all.EffectiveContentType, all.Provenance.Inputs.Length));
    }

    [Fact]
    public async Task GroupsAreUnitsOfTheirOwn()
    {
        await Source.WriteTextFileAsync("/x/a.md", "a");
        await Source.WriteTextFileAsync("/x/b.md", "b");
        await Source.WriteTextFileAsync("/y/c.md", "c");

        var first = await RunAsync(Grouped("dir"), cache: true);
        Assert.Equal("/x/a.md:a /x/b.md:b", await OutputTextAsync(first["work"], "/x.txt"));
        Assert.Equal("/y/c.md:c", await OutputTextAsync(first["work"], "/y.txt"));

        await Source.WriteTextFileAsync("/y/c.md", "d");
        var second = await RunAsync(Grouped("dir"), cache: true);
        Assert.Equal(["/y/"], second["work"].Results.Where(x => !x.Replayed).Select(x => x.Key.Unit));
    }

    [Fact]
    public async Task WithoutContentAnEditRunsNothing()
    {
        // The worker returns the files of the group too, which it cannot keep without their contents.
        await Source.WriteTextFileAsync("/a.md", "a");
        var error = Assert.Single((await RunAsync(Grouped("all", content: false))).Errors);
        Assert.Equal("worker returned '/a.md' without content, which a step with 'content: false' cannot keep; return only new files, on a branch or with 'into'", error.Message);
    }

    [Fact]
    public async Task DiagnosticsHaveTheirPositionAndWarningsAreReplayed()
    {
        await Source.WriteTextFileAsync("/a.md", "ERRORS");
        await Source.WriteTextFileAsync("/b.md", "ELSEWHERE");
        await Source.WriteTextFileAsync("/c.md", "WARN");
        await Source.WriteTextFileAsync("/d.md", "ESCAPE");

        var result = await RunAsync(Worker(), failure: FailurePolicy.KeepGoing, cache: true);
        Assert.Equal(
        [
            $"error: work: /_data/x.yml(7,1): bad data (processing '/b.md')",
            $"error: work: /a.md: /a.md(1,1): first{Environment.NewLine}/other.md(4,2): second",
            $"error: work: /d.md: worker returned '/../../escape.txt', which is not a file path, for '/d.md'",
        ], result.Errors.Select(x => x.ToString()).Order(StringComparer.Ordinal));
        Assert.Contains(Messages, x => x is { Level: LogLevel.Warning, Message: "/c.md(3,5): careful" });

        foreach (var path in (string[])["/a.md", "/b.md", "/d.md"])
        {
            await Source.DeleteFileAsync(path);
        }

        result = await RunAsync(Worker(), cache: true);
        Assert.Equal(0, result["work"].UnitsExecuted);
        Assert.Contains(Messages, x => x is { Level: LogLevel.Warning, Message: "/c.md(3,5): careful" });
    }

    [Theory]
    [InlineData(3, 4, 3)]
    [InlineData(3, 2, 2)]
    public async Task SeveralProcessesShareTheFiles(int processes, int parallelism, int expected)
    {
        for (var i = 0; i < 12; i++)
        {
            await Source.WriteTextFileAsync($"/{i}.txt", $"file {i}");
        }

        var definition = Worker();
        definition = definition with { Steps = [definition.Steps[0], definition.Steps[1] with { Processes = processes }] };
        var run = (await RunSuccessfullyAsync(definition, parallelism))["work"];
        Assert.Equal(12, Outputs(run).Length);
        Assert.Equal(expected, Messages.Count(x => x.Message.StartsWith("worker 'fake' ready", StringComparison.Ordinal)));

        foreach (var file in Outputs(run))
        {
            Assert.Equal($"FILE {Path.GetFileNameWithoutExtension(file.Path.FullName)}", await TextAsync(file));
        }
    }

    [Fact]
    public async Task AWorkerOfProtocol1WorksWithoutGroups()
    {
        await Source.WriteTextFileAsync("/a.txt", "a");
        Assert.Equal("A", await OutputTextAsync((await RunSuccessfullyAsync(Worker("worker-v1")))["work"], "/a.txt"));

        var workflow = Workflow(Command("work", Tool("worker-v1"), CommandMode.Worker, inputs: ["**"], groupBy: "all"));
        Assert.Equal("worker speaks protocol 1, and 'group-by' needs protocol 2: write its helper again with 'douze worker-helper'", Assert.Single((await RunAsync(workflow)).Errors).Message);
    }

    [Fact]
    public async Task InvalidUtf8FailsTheStep()
    {
        await Source.WriteTextFileAsync("/a.txt", "BADUTF8");
        var error = Assert.Single((await RunAsync(Worker(timeout: TimeSpan.FromSeconds(20)))).Errors);
        Assert.StartsWith("worker wrote a line that is not valid UTF-8: ", error.Message);
    }

    [Fact]
    public async Task AWorkerThatChangesThePageKeepsItsDate()
    {
        await Source.WriteTextFileAsync("/a.md", "PAGE");
        var file = Assert.Single(Outputs((await RunSuccessfullyAsync(Worker()))["work"]));
        var page = (NodeObject)file.Metadata.Own["page"]!;
        Assert.IsType<FileDateNode>(page["date"]);
        Assert.NotNull(page["extra"]);
    }

    [Fact]
    public async Task WhatStartsAWorkerMayWriteBeforeIt()
    {
        await Source.WriteTextFileAsync("/a.txt", "a");

        var result = await RunSuccessfullyAsync(Worker("worker-noisy"));
        Assert.Equal("A", await OutputTextAsync(result["work"], "/a.txt"));
        Assert.Contains(Messages, x => x is { Level: LogLevel.Debug, Message: "compiling..." });
    }

    [Fact]
    public async Task AWorkerThatDoesNotReadItsInputTimesOut()
    {
        // More than a pipe holds: the request is never sent to its end.
        await Source.WriteTextFileAsync("/a.txt", new string('a', 4 << 20));

        var stopwatch = Stopwatch.StartNew();
        var error = Assert.Single((await RunAsync(Worker("worker-deaf", timeout: TimeSpan.FromSeconds(1)))).Errors);
        Assert.Equal("worker timed out after 1 s for '/a.txt'", error.Message);
        Assert.InRange(stopwatch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task TheDateOfTheSourceFileIsNotSent()
    {
        await Source.WriteTextFileAsync("/a.txt", "HELLO");
        await RunAsync(Worker(), cache: true);

        // A checkout writes the same content with another date.
        Source.SetLastWriteTimeUtc("/a.txt", new DateTime(2031, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(0, (await RunAsync(Worker(), cache: true))["work"].UnitsExecuted);
    }

    [Theory]
    [InlineData(2, 4, 2)]
    [InlineData(16, 2, 2)]
    public async Task ConcurrencyHonored(int announced, int parallelism, int expected)
    {
        for (var i = 0; i < 6; i++)
        {
            await Source.WriteTextFileAsync($"/{i}.md", "---\ndelay: 200\n---\nx");
        }

        var result = await RunSuccessfullyAsync(Worker(concurrency: announced), parallelism: parallelism);

        var outputs = Outputs(result["work"]);
        Assert.Equal(6, outputs.Length);
        Assert.InRange(outputs.Max(x => Stat(x, "maxInflight")), 1, expected);
    }

    [Fact]
    public async Task OutOfOrderResponses()
    {
        await Source.WriteTextFileAsync("/a.md", "---\ndelay: 1000\n---\na");
        await Source.WriteTextFileAsync("/b.md", "b");

        var result = await RunSuccessfullyAsync(Worker(concurrency: 2));

        var run = result["work"];
        var a = Outputs(run).Single(x => x.Path == "/a.md");
        var b = Outputs(run).Single(x => x.Path == "/b.md");

        // b was answered first, and each answer reached its own request.
        Assert.Equal("A", await TextAsync(a));
        Assert.Equal("B", await TextAsync(b));
        Assert.True(Stat(b, "sequence") < Stat(a, "sequence"));
    }

    [Fact]
    public async Task ErrorFailsItsUnitOnly()
    {
        await Source.WriteTextFileAsync("/a.txt", "ERROR");
        await Source.WriteTextFileAsync("/b.txt", "b");

        var result = await RunAsync(Worker(), failure: FailurePolicy.KeepGoing);

        var error = Assert.Single(result.Errors);
        Assert.Equal("/a.txt", error.File?.FullName);
        Assert.Equal("TS2304: Cannot find name 'foo'", error.Message);
        Assert.Equal("error: work: /a.txt(12,3): TS2304: Cannot find name 'foo'", error.ToString());
        Assert.Equal("B", await OutputTextAsync(result["work"], "/b.txt"));
    }

    [Fact]
    public async Task LogMessagesForwarded()
    {
        await Source.WriteTextFileAsync("/a.txt", "LOG");

        var result = await RunSuccessfullyAsync(Worker());

        Assert.Equal("LOGGED", await OutputTextAsync(result["work"], "/a.txt"));
        Assert.Contains(Messages, x => x is { Level: LogLevel.Info, Step: "work", Message: "log from /a.txt" });
    }

    [Fact]
    public async Task EarlyExitFailsInFlightUnits()
    {
        await Source.WriteTextFileAsync("/a.md", "---\ndelay: 2000\n---\na");
        await Source.WriteTextFileAsync("/b.md", "EXIT");

        var result = await RunAsync(Worker(concurrency: 2), failure: FailurePolicy.KeepGoing);

        // a was in flight (or sent after the exit): both fail with the exit code and stderr.
        Assert.Equal(["/a.md", "/b.md"], result.Errors.Select(x => x.File?.FullName).Order());
        Assert.All(result.Errors, x => Assert.Equal("worker exited with code 3: crashing", x.Message));
    }

    [Fact]
    public async Task StdinClosedAfterShutdown()
    {
        // The fake worker exits only when stdin ends: the build completes without waiting for the grace delay.
        await Source.WriteTextFileAsync("/a.txt", "a");

        var stopwatch = Stopwatch.StartNew();
        await RunSuccessfullyAsync(Worker());

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(8), stopwatch.Elapsed.ToString());
        Assert.DoesNotContain(Messages, x => x.Level == LogLevel.Warning && x.Step == "work");
    }

    [Fact]
    public async Task NotJsonFailsTheWorker()
    {
        await Source.WriteTextFileAsync("/a.txt", "GARBAGE");

        var result = await RunAsync(Worker());

        Assert.Equal("worker wrote a line that is not JSON: this is not json", Assert.Single(result.Errors).Message);
    }

    [Fact]
    public async Task StderrPolicies()
    {
        await Source.WriteTextFileAsync("/a.txt", "STDERR");

        var failed = await RunAsync(Worker());
        Assert.Equal("worker wrote to stderr: worker warning", Assert.Single(failed.Errors).Message);

        var warned = await RunSuccessfullyAsync(Worker(stderr: StderrPolicy.Warn));
        Assert.Equal("STDERR", await OutputTextAsync(warned["work"], "/a.txt"));
        Assert.Contains(Messages, x => x is { Level: LogLevel.Warning, Step: "work", Message: "worker wrote to stderr: worker warning" });

        await RunSuccessfullyAsync(Worker(stderr: StderrPolicy.Ignore));
        Assert.DoesNotContain(Messages, x => x.Level == LogLevel.Warning && x.Step == "work");
    }

    [Fact]
    public async Task ResultShapes()
    {
        await Source.WriteTextFileAsync("/many.txt", "MANY");
        await Source.WriteTextFileAsync("/drop.txt", "DROP");
        await Source.WriteTextFileAsync("/rename.md", "RENAME");
        await Source.WriteTextFileAsync("/meta.md", "---\ntitle: original\nkept: yes\n---\nMETA");
        await Source.WriteBinaryFileAsync("/image.png", [0, 1, 254]);

        var result = await RunSuccessfullyAsync(Worker());
        var outputs = Outputs(result["work"]);

        Assert.Equal(["/image.png", "/many.txt", "/many.txt.copy", "/meta.md", "/rename.html"], outputs.Select(x => x.Path.FullName));
        Assert.Equal("one", await OutputTextAsync(result["work"], "/many.txt"));
        Assert.Equal("two", await OutputTextAsync(result["work"], "/many.txt.copy"));

        // A new path gets the content type of its extension.
        var renamed = outputs.Single(x => x.Path == "/rename.html");
        Assert.Equal("text/html", renamed.EffectiveContentType);
        Assert.Equal("<p>renamed</p>", await TextAsync(renamed));

        // Metadata merged over the input's, content kept.
        var meta = outputs.Single(x => x.Path == "/meta.md");
        Assert.Equal("META", await TextAsync(meta));
        Assert.Equal("replaced", meta.Metadata.Own["title"]!.GetValue<string>());
        Assert.Equal("yes", meta.Metadata.Own["kept"]!.GetValue<string>());
        Assert.Equal(1m, meta.Metadata.Own["extra"]!.GetValue<decimal>());

        // Binary content goes both ways in base64.
        var image = outputs.Single(x => x.Path == "/image.png");
        Assert.False(image.Content.IsText);
        Assert.Equal(new byte[] { 255, 254, 1 }, (await image.Content.ReadBytesAsync(TestContext.Current.CancellationToken)).ToArray());
    }

    [Fact]
    public async Task TimeoutKillsTheWorker()
    {
        await Source.WriteTextFileAsync("/a.txt", "HANG");

        var stopwatch = Stopwatch.StartNew();
        var result = await RunAsync(Worker(timeout: TimeSpan.FromSeconds(1)));

        Assert.Equal("worker timed out after 1 s for '/a.txt'", Assert.Single(result.Errors).Message);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(8), stopwatch.Elapsed.ToString());
    }

    [Fact]
    public async Task WorkerThatDoesNotStart()
    {
        await Source.WriteTextFileAsync("/a.txt", "a");

        var result = await RunAsync(Workflow(Command("work", Tool("fail", "1"), CommandMode.Worker, inputs: ["**"])));

        Assert.Equal($"worker exited with code 1: first line{Environment.NewLine}it failed", Assert.Single(result.Errors).Message);

        // Without files, the failure is reported all the same.
        Source = new();
        Site = null;
        result = await RunAsync(Workflow(Command("work", Tool("fail", "1"), CommandMode.Worker, inputs: ["**"])));

        var error = Assert.Single(result.Errors);
        Assert.Null(error.File);
        Assert.Equal($"worker exited with code 1: first line{Environment.NewLine}it failed", error.Message);
    }
}

/// <summary>
/// Tests that change the worker delays, which are static: they run alone.
/// </summary>
[CollectionDefinition(DisableParallelization = true)]
public class WorkerDelaysCollection;

[Collection(typeof(WorkerDelaysCollection))]
public class WorkerDelayTests : CommandTestBase
{
    [Fact]
    public async Task ShutdownWithinGrace()
    {
        await Source.WriteTextFileAsync("/a.txt", "a");

        var grace = Douze.Workflow.Commands.WorkerProcess.ShutdownGrace;
        Douze.Workflow.Commands.WorkerProcess.ShutdownGrace = TimeSpan.FromSeconds(1);

        try
        {
            var stopwatch = Stopwatch.StartNew();
            var result = await RunSuccessfullyAsync(WorkerCommandStepTests.Worker("worker-slow"));

            Assert.Equal("A", await OutputTextAsync(result["work"], "/a.txt"));
            Assert.Contains(Messages, x => x is { Level: LogLevel.Warning, Step: "work", Message: "worker did not exit within 1 s after 'shutdown' and was killed" });
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(8), stopwatch.Elapsed.ToString());
        }
        finally
        {
            Douze.Workflow.Commands.WorkerProcess.ShutdownGrace = grace;
        }
    }

    [Fact]
    public async Task HandshakeTimeout()
    {
        await Source.WriteTextFileAsync("/a.txt", "a");

        var timeout = Douze.Workflow.Commands.WorkerProcess.HandshakeTimeout;
        Douze.Workflow.Commands.WorkerProcess.HandshakeTimeout = TimeSpan.FromSeconds(1);

        try
        {
            var result = await RunAsync(Workflow(Command("work", Tool("sleep"), CommandMode.Worker, inputs: ["**"])));

            Assert.Equal("worker did not answer 'hello' within 1 s", Assert.Single(result.Errors).Message);
        }
        finally
        {
            Douze.Workflow.Commands.WorkerProcess.HandshakeTimeout = timeout;
        }
    }
}
