using System.Collections.Concurrent;
using System.Collections.Immutable;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Progress;
using Douze.Tests.Workflow.Cache;
using Douze.Workflow;
using Douze.Workflow.Scheduling;
using Douze.Workflow.Steps;
using Xunit;

namespace Douze.Tests.Workflow;

/// <summary>
/// What the steps after a failure do with <see cref="FailurePolicy.KeepGoing"/>: map steps finish the files they
/// received, a barrier does not run on a part of its input, and a step that would miss a contribution does not start.
/// </summary>
public class KeepGoingTests : CacheTestBase
{
    private static readonly TimeSpan DeadlockTimeout = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<BuildResult> WithinTimeout(Task<BuildResult> build) => build.WaitAsync(DeadlockTimeout, Ct);

    private static string States(BuildResult result) => string.Join(" ", result.Steps.Select(x => $"{x.Node.Definition.Name}={x.State}"));

    private static string[] Written(MemoryFileSystem output) => [.. output.EnumerateFiles("/").Order(StringComparer.Ordinal)];

    private static FakeMapStep FailOn(StepDefinition d, params string[] paths) => new(d) { FailWhen = f => paths.Contains(f.Path.FullName) };

    private static FakeMapStep Under(StepDefinition d) => new(d) { Process = (f, _, _) => new(FileList.Of(f.With(d.Name, path: $"/{d.Name}{f.Path.FullName}"))) };

    /// <summary>
    /// Four levels, each held until it read the end of its input, so until the step before it failed or was skipped: a step
    /// that is cancelled when its need fails loses every file it holds.
    /// </summary>
    private static WorkflowGraph Chain(HoldingView view)
    {
        FakeMapStep Held(StepDefinition d) => new(d) { Before = (_, ct) => view.InputEndedAsync(d.Name, ct) };

        return new FakeWorkflow()
            .Add("broken", d => FailOn(d, "/bad.md"), inputs: ["**"])
            .Add("first", Held, needs: ["broken"])
            .Add("second", Held, needs: ["first"])
            .Add("third", Held, needs: ["second"])
            .Write("write", "third")
            .Build();
    }

    [Fact]
    public async Task MapStepsFinishTheFilesTheyReceived()
    {
        var site = await new FakeSite().WithFilesAsync("/a.md", "/b.md", "/bad.md");
        var view = new HoldingView();

        var result = await WithinTimeout(site.BuildAsync(Chain(view), FailurePolicy.KeepGoing, view: view));

        Assert.Equal("error: broken: /bad.md: failed on /bad.md", Assert.Single(result.Errors).ToString());
        Assert.Equal("broken=Failed first=Skipped second=Skipped third=Skipped write=Skipped", States(result));
        Assert.Equal(["/a.md", "/b.md"], Written(site.Output));
        Assert.Equal("/a.md|broken|first|second|third", await site.Output.ReadAllTextAsync("/a.md"));
        Assert.Equal(["/a.md", "/b.md"], result.Outputs.Select(x => x.Path.FullName));
        Assert.Equal(["broken", "first", "second", "third", "write"], view.Completed);
    }

    [Theory]
    [InlineData(FailurePolicy.Default)]
    [InlineData(FailurePolicy.FailFast)]
    public async Task OtherPoliciesStopTheStepsAfterAFailure(object policy)
    {
        var site = await new FakeSite().WithFilesAsync("/a.md", "/b.md", "/bad.md");
        var view = new HoldingView();

        var result = await WithinTimeout(site.BuildAsync(Chain(view), (FailurePolicy)policy, view: view));

        Assert.Equal("error: broken: /bad.md: failed on /bad.md", Assert.Single(result.Errors).ToString());
        Assert.Equal("broken=Failed first=Skipped second=Skipped third=Skipped write=Skipped", States(result));
        Assert.Empty(Written(site.Output));
    }

    [Fact]
    public async Task AStepReadsItsOtherNeedsToTheEnd()
    {
        // 'ok' gives its files only once 'broken' failed, and 'join' knows it.
        var site = await new FakeSite().WithFilesAsync("/a.md", "/bad.md", "/x.txt", "/y.txt");
        var view = new HoldingView();

        var graph = new FakeWorkflow()
            .Add("broken", d => FailOn(d, "/bad.md"), inputs: ["**/*.md"])
            .Add("witness", d => new FakeMapStep(d), needs: ["broken"])
            .Add("ok", d => new FakeMapStep(d) { Before = (_, ct) => view.CompletedAsync("witness", ct) }, inputs: ["**/*.txt"])
            .Add("join", d => new FakeMapStep(d), needs: ["broken", "ok"])
            .Write("write", "join")
            .Build();

        var result = await WithinTimeout(site.BuildAsync(graph, FailurePolicy.KeepGoing, view: view));

        Assert.Single(result.Errors);
        Assert.Equal(StepState.Succeeded, result["ok"].State);
        Assert.Equal(StepState.Skipped, result["join"].State);
        Assert.Equal(["/a.md", "/x.txt", "/y.txt"], Written(site.Output));
    }

    [Fact]
    public async Task AStepThatWouldMissAContributionDoesNotStart()
    {
        // 'layout' reads the collections, which cannot be built without the page that failed. 'write' reads no scopes: it
        // writes what 'render' gives it.
        var site = await new FakeSite().WithFilesAsync("/a.md", "/b.md", "/bad.md");
        FakeMapStep? layout = null;
        FakeReduceStep? collect = null;

        var graph = new FakeWorkflow()
            .Add("pages", d => FailOn(d, "/bad.md"), inputs: ["**"])
            .Add("collect", d => collect = new FakeReduceStep(d) { Reduce = (files, _) => new StepOutput(FileList.None, new SiteScope("collect", new NodeObject { ["count"] = NodeValue.Create(files.Count) })) }, needs: ["pages"])
            .Add("render", Under, needs: ["pages"])
            .Add("layout", d => layout = new FakeMapStep(d)
            {
                Process = (f, context, ct) => context.Scopes.TryResolve(f.Metadata, "count", null, context.Dependencies, out _, out _)
                    ? new(FileList.Of(f.With(d.Name, path: "/layout" + f.Path.FullName)))
                    : throw new DouzeException("no collections"),
            }, needs: ["render", "collect"])
            .Add("after", Under, needs: ["layout", "render"])
            .Add("write", d => new FakeMapStep(d) { Scopes = false }, needs: ["layout", "render"])
            .Build();

        for (var i = 0; i < 20; i++)
        {
            var result = await WithinTimeout(site.BuildAsync(graph, FailurePolicy.KeepGoing));

            Assert.Equal("error: pages: /bad.md: failed on /bad.md", Assert.Single(result.Errors).ToString());
            Assert.All(result.Steps.Skip(1), x => Assert.Equal(StepState.Skipped, x.State));
            Assert.Empty(collect!.Received);
            Assert.Empty(layout!.Started);
            Assert.Empty(result["after"].Results);
            Assert.Equal(["/render/a.md", "/render/b.md"], result["write"].Results.Select(x => x.Key.Unit));
        }
    }

    [Fact]
    public async Task AFailedReduceStepStopsTheStepsThatReadItsContribution()
    {
        var site = await new FakeSite().WithFilesAsync("/a.md");

        var graph = new FakeWorkflow()
            .Add("pages", d => new FakeMapStep(d), inputs: ["**"])
            .Add("search", d => new FakeReduceStep(d) { Fail = true }, needs: ["pages"])
            .Add("layout", d => new FakeMapStep(d), needs: ["pages", "search"])
            .Add("write", d => new FakeMapStep(d) { Scopes = false }, needs: ["pages", "search"])
            .Build();

        var result = await WithinTimeout(site.BuildAsync(graph, FailurePolicy.KeepGoing));

        Assert.Equal("error: search: reduce failed", Assert.Single(result.Errors).ToString());
        Assert.Equal(StepState.Skipped, result["layout"].State);
        Assert.Empty(result["layout"].Results);
        Assert.Equal(StepState.Skipped, result["write"].State);
        Assert.Equal("/a.md", Assert.Single(result["write"].Results).Key.Unit);
    }

    [Fact]
    public async Task ABarrierAfterAFailurePassesFilesThroughButDoesNotRun()
    {
        // The stylesheets, which the barriers do not match, arrive after 'broken' failed.
        var site = await new FakeSite().WithFilesAsync("/a.md", "/bad.md", "/x.css", "/y.css");
        var view = new HoldingView();
        FakeGroupStep? group = null;

        var graph = new FakeWorkflow()
            .Add("broken", d => FailOn(d, "/bad.md"), inputs: ["**/*.md"])
            .Add("witness", d => new FakeMapStep(d), needs: ["broken"])
            .Add("css", d => new FakeMapStep(d) { Before = (_, ct) => view.CompletedAsync("witness", ct) }, inputs: ["**/*.css"])
            .Add("group", d => group = new FakeGroupStep(d), needs: ["broken", "css"], match: ["**/*.md"], groupBy: "dir")
            .Add("reduce", d => new FakeReduceStep(d), needs: ["broken", "css"], match: ["**/*.md"])
            .Write("write-group", "group")
            .Add("write-reduce", d => new FakeMapStep(d) { Scopes = false }, needs: ["reduce"])
            .Build();

        var result = await WithinTimeout(site.BuildAsync(graph, FailurePolicy.KeepGoing, view: view));

        Assert.Single(result.Errors);
        Assert.Empty(group!.Groups);
        Assert.Empty(result["reduce"].Results);
        Assert.Equal(StepState.Skipped, result["group"].State);
        Assert.Equal(StepState.Skipped, result["reduce"].State);
        Assert.Equal(["/x.css", "/y.css"], Written(site.Output));
        Assert.Equal(["/x.css", "/y.css"], result["write-reduce"].Results.Select(x => x.Key.Unit));
    }

    [Fact]
    public async Task ABarrierWithAnErrorOnAFileDoesNotRun()
    {
        // The two files of /a.md differ: which one arrives first depends on timing.
        var site = await new FakeSite().WithFilesAsync("/a.md", "/b.md");

        var graph = new FakeWorkflow()
            .Add("one", d => new FakeMapStep(d), inputs: ["**"])
            .Add("two", d => new FakeMapStep(d), inputs: ["a.md"])
            .Add("all", d => new FakeReduceStep(d), needs: ["one", "two"])
            .Add("grouped", d => new FakeGroupStep(d), needs: ["one"], groupBy: "{% if file.name == 'b.md' %}{% error 'no group' %}{% endif %}all")
            .Build();

        var result = await WithinTimeout(site.BuildAsync(graph, FailurePolicy.KeepGoing));

        Assert.Equal("error: all: /a.md: step 'all' received '/a.md' from both 'one' and 'two'", Assert.Single(result["all"].Errors).ToString());
        Assert.Equal(StepState.Failed, result["all"].State);
        Assert.Empty(result["all"].Results);
        Assert.Equal(StepState.Failed, result["grouped"].State);
        Assert.Empty(result["grouped"].Results);
    }

    [Fact]
    public async Task AFileThatCannotBeReadFailsAlone()
    {
        // 'gate' deletes two files that are already listed, before the others read them.
        var site = await new FakeSite().WithFilesAsync("/a.md", "/b.md", "/c.md", "/d.md", "/x.txt");

        var graph = new FakeWorkflow()
            .Add("gate", d => new FakeReduceStep(d)
            {
                Before = async _ =>
                {
                    await site.Source.DeleteFileAsync("/b.md");
                    await site.Source.DeleteFileAsync("/c.md");
                },
            }, inputs: ["x.txt"])
            .Add("pages", d => new FakeMapStep(d), inputs: ["**/*.md"], needs: ["gate"])
            .Add("all", d => new FakeReduceStep(d), inputs: ["**/*.md"], needs: ["gate"])
            .Write("write", "pages")
            .Build();

        var result = await WithinTimeout(site.BuildAsync(graph, FailurePolicy.KeepGoing));

        Assert.Equal(["/b.md", "/c.md"], result["pages"].Errors.Select(x => x.File?.FullName));
        Assert.Equal(["/a.md", "/d.md"], Written(site.Output));
        Assert.Equal(StepState.Failed, result["all"].State);
        Assert.Empty(result["all"].Results);
    }

    [Theory]
    [InlineData("one")]
    [InlineData("two")]
    public async Task TwoFilesOfOnePathFromTwoNeedsDoNotDependOnWhichArrivesFirst(string first)
    {
        // The other file is held until the first one went through every step.
        var site = await new FakeSite().WithFilesAsync("/a.md");
        var firstDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeMapStep? join = null;

        FakeMapStep Producer(StepDefinition d) => new(d) { Before = (_, ct) => d.Name == first ? Task.CompletedTask : firstDone.Task.WaitAsync(ct) };

        var graph = new FakeWorkflow()
            .Add("one", Producer, inputs: ["**"])
            .Add("two", Producer, inputs: ["**"])
            .Add("join", d => join = new FakeMapStep(d), needs: ["one", "two"])
            .Add("write", d => new WriteStep(d), needs: ["join"], uses: "write")
            .Add("after", d => Signals(d, firstDone), needs: ["write"])
            .Build();

        var result = await WithinTimeout(site.BuildAsync(graph, FailurePolicy.KeepGoing));

        Assert.Equal(2, join!.Done.Count);
        Assert.Equal(
            [
                "error: join: /a.md: step 'join' received '/a.md' from both 'one' and 'two'",
                "error: write: /a.md: output '/a.md' is produced by both '/a.md' and '/a.md'",
            ],
            result.Errors.Select(x => x.ToString()));

        // The two files come from one source: their hashes tell which one is written, the same in both orders.
        Assert.Equal("/a.md|two|join", await site.Output.ReadAllTextAsync("/a.md"));

        // The steps after 'write' get both, each with its own content.
        Assert.Equal(["/a.md|one|join|after", "/a.md|two|join|after"], await TextsAsync(result["after"]));
    }

    [Theory]
    [InlineData("/1.md", "/2.md")]
    [InlineData("/3.md", "/2.md")]
    [InlineData("/2.md", "/3.md")]
    public async Task ThePageWrittenToASharedPathDoesNotDependOnWhichArrivesFirst(string first, string second)
    {
        var site = await new FakeSite().WithFilesAsync("/1.md", "/2.md", "/3.md");
        var done = new ConcurrentDictionary<string, TaskCompletionSource>();
        TaskCompletionSource Of(string text) => done.GetOrAdd(text, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        FakeReduceStep? all = null;

        var graph = new FakeWorkflow()
            .Add("pages", d => new FakeMapStep(d)
            {
                Before = (f, ct) => f.Path == first ? Task.CompletedTask : Of(f.Path == second ? first : second).Task.WaitAsync(ct),
                Process = (f, _, _) => new(FileList.Of(f.With(d.Name, path: "/index.html"))),
            }, inputs: ["**"])
            .Add("all", d => all = new FakeReduceStep(d), needs: ["pages"])
            .Add("write", d => new WriteStep(d), needs: ["pages"], uses: "write")
            .Add("after", d => new FakeMapStep(d)
            {
                Process = async (f, _, ct) =>
                {
                    Of(await f.Content.ReadTextAsync(ct)).TrySetResult();
                    return FileList.Of(f);
                },
            }, needs: ["write"])
            .Build();

        var result = await WithinTimeout(site.BuildAsync(graph, FailurePolicy.KeepGoing));

        Assert.Equal(
            [
                "error: write: /index.html: output '/index.html' is produced by both '/1.md' and '/2.md'",
                "error: write: /index.html: output '/index.html' is produced by both '/1.md' and '/3.md'",
            ],
            result.Errors.Select(x => x.ToString()));
        Assert.Equal("/1.md", await site.Output.ReadAllTextAsync("/index.html"));
        Assert.Equal(StepState.Skipped, result["after"].State);
        Assert.Equal(["/1.md", "/2.md", "/3.md"], await TextsAsync(result["after"]));

        // A barrier before the error is found gets the files in one order too.
        Assert.Equal(["/1.md", "/2.md", "/3.md"], all!.Received.Select(x => x.SourcePath!.Value.FullName));
    }

    [Fact]
    public async Task ASharedPathIsWrittenAgainOnceOnePageIsLeft()
    {
        // The two pages have the same length: only their times tell them apart in the output folder.
        await Source.WriteTextFileAsync("/_content/a.html", "aaaa");
        await BuildCachedAsync();

        for (var i = 0; i < 10; i++)
        {
            await Source.WriteTextFileAsync("/_content/a.html", "aaaa");
            await Source.WriteTextFileAsync("/_content/a/index.html", "bbbb");

            var both = await WithinTimeout(BuildAsync(null, Options(failure: FailurePolicy.KeepGoing)));
            Assert.StartsWith("output '/a/index.html' is produced by both '/_content/a.html' and '/_content/a/index.html'", Assert.Single(both.Errors).Message);
            Assert.Equal("aaaa", await Output.ReadAllTextAsync("/a/index.html"));

            await Source.DeleteFileAsync("/_content/a.html");
            await BuildCachedAsync();
            Assert.Equal("bbbb", await Output.ReadAllTextAsync("/a/index.html"));

            await Source.WriteTextFileAsync("/_content/a.html", "aaaa");
            both = await WithinTimeout(BuildAsync(null, Options(failure: FailurePolicy.KeepGoing)));
            Assert.Single(both.Errors);
            Assert.Equal("aaaa", await Output.ReadAllTextAsync("/a/index.html"));

            await Source.DeleteFileAsync("/_content/a/index.html");
            await BuildCachedAsync();
            Assert.Equal("aaaa", await Output.ReadAllTextAsync("/a/index.html"));
        }

        await Source.DeleteFileAsync("/_content/a.html");
        await Source.WriteTextFileAsync("/_content/b.html", "b");
        await BuildCachedAsync();
        Assert.Equal(["/b/index.html"], Written(Output));
    }

    [Theory]
    [InlineData(FailurePolicy.Default)]
    [InlineData(FailurePolicy.FailFast)]
    [InlineData(FailurePolicy.KeepGoing)]
    public async Task NoPolicyRunsAStepWithoutTheContributionOfAFailedStep(object policy)
    {
        var site = await new FakeSite().WithFilesAsync("/a.md", "/b.md", "/c.md");
        FakeMapStep? layout = null;

        var graph = new FakeWorkflow()
            .Add("pages", d => new FakeMapStep(d), inputs: ["**"])
            .Add("collect", d => new FakeReduceStep(d) { Fail = true }, needs: ["pages"])
            .Add("layout", d => layout = new FakeMapStep(d) { FailWhen = _ => true }, needs: ["pages", "collect"])
            .Build();

        for (var i = 0; i < 20; i++)
        {
            var result = await WithinTimeout(site.BuildAsync(graph, (FailurePolicy)policy));

            Assert.Equal("error: collect: reduce failed", Assert.Single(result.Errors).ToString());
            Assert.Equal(StepState.Skipped, result["layout"].State);
            Assert.Empty(layout!.Started);
        }
    }

    private static FakeMapStep Signals(StepDefinition d, TaskCompletionSource done) => new(d)
    {
        Before = (_, _) =>
        {
            done.TrySetResult();
            return Task.CompletedTask;
        },
    };

    private static async Task<string[]> TextsAsync(StepRun run)
    {
        var texts = new List<string>();

        foreach (var file in run.Results.SelectMany(x => x.Files))
        {
            texts.Add(await file.Content.ReadTextAsync(Ct));
        }

        return [.. texts.Order(StringComparer.Ordinal)];
    }

    [Fact]
    public async Task VariantsAreSharedAfterAFailure()
    {
        var site = await new FakeSite().WithFilesAsync("/a.txt", "/bad.txt");
        var keys = ImmutableArray.Create("lang");
        var view = new HoldingView();

        var graph = new FakeWorkflow()
            .Add("variants", d => new FakeMapStep(d)
            {
                FailWhen = f => f.Path == "/bad.txt",
                Process = (file, _, _) =>
                {
                    var page = file.With(d.Name, metadata: file.Metadata.With(own => own["lang"] = NodeValue.Create("en")));
                    var copy = page.With(d.Name, path: new FPath("/x/a.txt"), metadata: page.Metadata.With(own => own["lang"] = NodeValue.Create("x")));
                    return new(FileList.Of([page.WithVariant(new FileVariant("", keys, 2)), copy.WithVariant(new FileVariant("/x", keys, 2))]));
                },
            }, inputs: ["**"])
            .Add("shares", d => new FakeMapStep(d) { OwnReads = true, Before = (_, ct) => view.InputEndedAsync(d.Name, ct) }, needs: ["variants"])
            .Add("fails", d => new FakeMapStep(d) { OwnReads = true, FailWhen = _ => true, Before = (_, ct) => view.InputEndedAsync(d.Name, ct) }, needs: ["variants"])
            .Write("write", "shares")
            .Build();

        var result = await WithinTimeout(site.BuildAsync(graph, FailurePolicy.KeepGoing, view: view));

        Assert.Equal(1, result["shares"].UnitsShared);
        Assert.Equal(["/a.txt", "/x/a.txt"], Written(site.Output));

        // The unit of the first variant failed: the other runs its own, and fails too, whichever came first.
        Assert.Equal(["/a.txt", "/x/a.txt"], result["fails"].Errors.Select(x => x.File?.FullName));
    }

    [Fact]
    public async Task CancellationStopsTheStepsAfterAFailure()
    {
        var site = await new FakeSite().WithFilesAsync("/a.md", "/bad.md");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var view = new HoldingView();

        var graph = new FakeWorkflow()
            .Add("broken", d => FailOn(d, "/bad.md"), inputs: ["**"])
            .Add("after", d => new FakeMapStep(d)
            {
                Before = async (_, ct) =>
                {
                    await view.InputEndedAsync(d.Name, ct);
                    await cts.CancelAsync();
                    await Task.Delay(Timeout.Infinite, ct);
                },
            }, needs: ["broken"])
            .Write("write", "after")
            .Build();

        var result = await WithinTimeout(site.BuildAsync(graph, FailurePolicy.KeepGoing, cancellation: cts.Token, view: view));

        Assert.True(result.Cancelled);
        Assert.Single(result.Errors);
        Assert.Empty(Written(site.Output));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task ManyFilesAfterAFailureDoNotDeadlock(int parallelism)
    {
        // Far more files than the channels hold, through a barrier that does not run and a step that does not start.
        var site = await new FakeSite().WithFilesAsync([.. Enumerable.Range(0, 200).Select(i => $"/{i:000}.md")]);

        var graph = new FakeWorkflow()
            .Add("pages", d => FailOn(d, "/100.md"), inputs: ["**"])
            .Add("collect", d => new FakeReduceStep(d), needs: ["pages"])
            .Add("render", Under, needs: ["pages"])
            .Add("layout", Under, needs: ["render", "collect"])
            .Write("write", "layout", "render")
            .Build();

        var result = await WithinTimeout(site.BuildAsync(graph, FailurePolicy.KeepGoing, parallelism));

        Assert.Single(result.Errors);
        Assert.Empty(result["layout"].Results);

        // FakeWriteStep reads the scopes: it does not start either.
        Assert.Empty(Written(site.Output));
        Assert.Equal(199, result["render"].Results.Count);
    }

    [Fact]
    public async Task ASiteWithCollectionsWritesItsOtherPages()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_content/bad.md", "---\ntitle: Bad\n---\n{% include 'nope.html' %}");

        for (var i = 0; i < 5; i++)
        {
            Output = new MemoryFileSystem();
            Site = null;
            var result = await WithinTimeout(BuildAsync(null, Options(cache: false, failure: FailurePolicy.KeepGoing)));

            Assert.Equal(["render"], result.Errors.Select(x => x.Step));
            Assert.Equal(["/a/index.html", "/b/index.html"], Written(Output));

            // The page that failed is in the lists: the collections were complete.
            Assert.Equal("<nav>A B Bad </nav><p>a</p>", (await Output.ReadAllTextAsync("/a/index.html")).ReplaceLineEndings("").Trim());
        }
    }

    [Fact]
    public async Task ASiteWhoseCollectionsCannotBeBuiltWritesNothing()
    {
        await WriteSiteAsync();
        await Source.WriteTextFileAsync("/_content/bad.md", "---\ntitle: [\n---\nbad");

        for (var i = 0; i < 5; i++)
        {
            Output = new MemoryFileSystem();
            Site = null;
            var result = await WithinTimeout(BuildAsync(null, Options(cache: false, failure: FailurePolicy.KeepGoing)));

            Assert.Equal(["pages"], result.Errors.Select(x => x.Step));
            Assert.Empty(Written(Output));
        }
    }

    [Fact]
    public async Task AFailedBuildDeletesNothingAndTheNextOneReusesWhatItDid()
    {
        await WriteSiteAsync();
        await BuildCachedAsync();

        // b.md is gone, and a page fails: the page of b.md stays until a build succeeds.
        await Source.DeleteFileAsync("/_content/b.md");
        await Source.WriteTextFileAsync("/_content/c.md", "---\ntitle: C\n---\nc");
        await Source.WriteTextFileAsync("/_content/bad.md", "---\ntitle: Bad\n---\n{% include 'nope.html' %}");

        var failed = await WithinTimeout(BuildAsync(null, Options(failure: FailurePolicy.KeepGoing)));

        Assert.Single(failed.Errors);
        Assert.Empty(failed.Deleted);
        Assert.Equal(["/a/index.html", "/b/index.html", "/c/index.html"], Written(Output));

        // The pages did not change: their units after the failed step are replayed from the failed build.
        var again = await WithinTimeout(BuildAsync(null, Options(failure: FailurePolicy.KeepGoing)));
        Assert.Single(again.Errors);
        Assert.Empty(Executed(again, "write"));
        Assert.Equal(2, again["write"].UnitsReplayed);

        await Source.WriteTextFileAsync("/_content/bad.md", "---\ntitle: Bad\n---\ngood");
        var succeeded = await BuildCachedAsync();

        Assert.Equal(["/b/index.html"], succeeded.Deleted.Select(x => x.FullName));
        Assert.Equal(["/a/index.html", "/bad/index.html", "/c/index.html"], Written(Output));
    }

    private async Task WriteSiteAsync()
    {
        await Source.WriteTextFileAsync("/_includes/layout.html", "<nav>{% assign pages = collections.all | sort: 'url' %}{% for p in pages %}{{ p.data.title }} {% endfor %}</nav>{{ content }}");
        await Source.WriteTextFileAsync("/_data/layout.json", "\"layout.html\"");
        await Source.WriteTextFileAsync("/_content/a.md", "---\ntitle: A\n---\na");
        await Source.WriteTextFileAsync("/_content/b.md", "---\ntitle: B\n---\nb");
    }

    /// <summary>
    /// Holds units on the progress of the build instead of a delay.
    /// </summary>
    private sealed class HoldingView : IProgressView
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<StepRun>> _started = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _completed = new();
        private readonly ConcurrentQueue<string> _order = new();

        public IEnumerable<string> Completed => _order;

        public Task CompletedAsync(string step, CancellationToken ct) => Completion(step).Task.WaitAsync(ct);

        /// <summary>
        /// Completes once the step read its input to the end, and so knows whether its needs succeeded. A step that is
        /// cancelled then is cancelled before this completes.
        /// </summary>
        public async Task InputEndedAsync(string step, CancellationToken ct)
        {
            var run = await Start(step).Task.WaitAsync(ct);

            while (!run.UnitsFinal)
            {
                await Task.Delay(1, ct);
            }

            ct.ThrowIfCancellationRequested();
        }

        private TaskCompletionSource<StepRun> Start(string step) => _started.GetOrAdd(step, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        private TaskCompletionSource Completion(string step) => _completed.GetOrAdd(step, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        public void StepStarted(StepRun run) => Start(run.Node.Definition.Name).TrySetResult(run);

        public void StepCompleted(StepRun run)
        {
            _order.Enqueue(run.Node.Definition.Name);
            Completion(run.Node.Definition.Name).TrySetResult();
        }

        public void BuildStarted(WorkflowGraph graph) { }
        public void StepProgress(StepRun run) { }
        public void Message(LogLevel level, string? step, string message) { }
        public void BuildCompleted(BuildResult result) { }
        public void Dispose() { }
    }
}
