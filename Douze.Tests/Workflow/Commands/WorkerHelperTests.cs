using Douze.Cli;
using Douze.FileSystems;
using Douze.Nodes;
using Douze.Progress;
using Douze.Workflow;
using Douze.Workflow.Commands;
using Xunit;

namespace Douze.Tests.Workflow.Commands;

/// <summary>
/// The same workers written with the helper of each language, against the same expectations: the helpers behave alike.
/// A language whose program is not on the PATH is skipped.
/// </summary>
public class WorkerHelperTests : CommandTestBase
{
    // One worker by kind of request. By the content of the file: FAIL throws with a position, LINT reports two errors,
    // WARN warns, SAME returns the file as it is, MORE adds a file, DROP drops it; bytes are reversed.
    private readonly Dictionary<string, (string Helper, string File, string Run, string Program, string Files, string Groups)> Languages = new()
    {
        ["node"] = ("douze-worker.mjs", "worker.mjs", "node", "node", """
            import { serve } from './douze-worker.mjs';

            serve(async (file, ctx) => {
              if (Buffer.isBuffer(file.content)) return Buffer.from(file.content).reverse();
              switch (file.content) {
                case 'FAIL': throw Object.assign(new Error('failed'), { line: 2, column: 5 });
                case 'LINT':
                  ctx.error('one', { line: 1 });
                  ctx.error('two', { file: '/x.yml', line: 2, column: 3 });
                  return file;
                case 'WARN': ctx.warn('careful', { line: 4 }); return file;
                case 'SAME': return file;
                case 'MORE': return [file, { path: '/more.txt', content: 'more', metadata: { from: file.path } }];
                case 'DROP': return null;
              }
              console.log(`printed ${ctx.step}`);
              return { ...file, content: file.content.toUpperCase() + ctx.options.suffix, metadata: { ...file.metadata, done: true } };
            }, { concurrency: 2, name: 'helper' });
            """, """
            import { serveGroups } from './douze-worker.mjs';

            serveGroups((group, ctx) => [...group.files, { path: '/list.txt', content: `${group.key}: ${group.files.map((x) => `${x.path} ${x.content}`).join(', ')}` }]);
            """),
        ["python"] = ("douze_worker.py", "worker.py", "python3", "python3", """
            from douze_worker import serve


            class Failure(Exception):
                line = 2
                column = 5


            def handle(file, ctx):
                if isinstance(file.content, bytes):
                    return file.content[::-1]
                if file.content == "FAIL":
                    raise Failure("failed")
                if file.content == "LINT":
                    ctx.error("one", line=1)
                    ctx.error("two", file="/x.yml", line=2, column=3)
                    return file
                if file.content == "WARN":
                    ctx.warn("careful", line=4)
                    return file
                if file.content == "SAME":
                    return file
                if file.content == "MORE":
                    return [file, {"path": "/more.txt", "content": "more", "metadata": {"from": file.path}}]
                if file.content == "DROP":
                    return None
                print(f"printed {ctx.step}")
                return {"content": file.content.upper() + ctx.options["suffix"], "metadata": {**file.metadata, "done": True}}


            serve(handle, concurrency=2, name="helper")
            """, """
            from douze_worker import serve_groups

            serve_groups(lambda group, ctx: [*group.files, {"path": "/list.txt", "content": f"{group.key}: " + ", ".join(f"{x.path} {x.content}" for x in group.files)}])
            """),
        ["csharp"] = ("DouzeWorker.cs", "worker.cs", "dotnet run", "dotnet", """
            #!/usr/bin/env dotnet
            #:include DouzeWorker.cs
            using System.Text.Json.Nodes;

            await DouzeWorker.ServeAsync(async (file, ctx) =>
            {
                switch (file.Text)
                {
                    case null: return [file with { Bytes = [.. file.Bytes!.Reverse()] }];
                    case "FAIL": throw new DouzeWorkerException("failed", 2, 5);
                    case "LINT":
                        ctx.Error("one", line: 1);
                        ctx.Error("two", "/x.yml", 2, 3);
                        return [file];
                    case "WARN": ctx.Warn("careful", line: 4); return [file];
                    case "SAME": return [file];
                    case "MORE": return [file, new DouzeFile { Path = "/more.txt", Text = "more", Metadata = new JsonObject { ["from"] = file.Path } }];
                    case "DROP": return [];
                }

                Console.WriteLine($"printed {ctx.Step}");
                file.Metadata!["done"] = true;
                return [file with { Text = file.Text.ToUpperInvariant() + ctx.Options["suffix"] }];
            }, concurrency: 2, name: "helper");
            """, """
            #!/usr/bin/env dotnet
            #:include DouzeWorker.cs

            await DouzeWorker.ServeGroupsAsync(async (group, ctx) =>
                [.. group.Files, new DouzeFile { Path = "/list.txt", Text = $"{group.Key}: {string.Join(", ", group.Files.Select(x => $"{x.Path} {x.Text}"))}" }]);
            """),
    };

    private async Task<BuildResult> RunAsync(string language, bool groups)
    {
        var (helper, file, run, program, filesWorker, groupsWorker) = Languages[language];

        if (CommandRequirements.FindOnPath(program, TempFolder) == null)
        {
            Assert.Skip($"{program} is not on the PATH");
        }

        await using (var stream = File.Create(Path.Combine(TempFolder, helper)))
        {
            WorkerHelperCommand.Write(stream, language);
        }

        var script = Path.Combine(TempFolder, file);
        await File.WriteAllTextAsync(script, (groups ? groupsWorker : filesWorker).ReplaceLineEndings("\n") + "\n", TestContext.Current.CancellationToken);

        return await RunAsync(Workflow(
            Step("pages", "frontmatter", inputs: ["**"]),
            Command("work", $"{run} \"{script}\"", CommandMode.Worker, needs: ["pages"], groupBy: groups ? "all" : null, with: With(("suffix", NodeValue.Create("!"))))),
            failure: FailurePolicy.KeepGoing);
    }

    [Theory]
    [InlineData("node")]
    [InlineData("python")]
    [InlineData("csharp")]
    public async Task FilesThroughTheHelper(string language)
    {
        await Source.WriteTextFileAsync("/a.md", "---\ntitle: Été\ndate: 2026-01-02\n---\nhé \"<b>\"");
        await Source.WriteBinaryFileAsync("/b.png", [0, 1, 255]);
        await Source.WriteTextFileAsync("/drop.md", "DROP");
        await Source.WriteTextFileAsync("/fail.md", "FAIL");
        await Source.WriteTextFileAsync("/lint.md", "LINT");
        await Source.WriteTextFileAsync("/m.md", "MORE");
        await Source.WriteTextFileAsync("/same.md", "---\ndate: 2026-01-02\n---\nSAME");
        await Source.WriteTextFileAsync("/warn.md", "WARN");

        var result = await RunAsync(language, groups: false);
        Assert.Equal(
        [
            "error: work: /fail.md(2,5): failed",
            $"error: work: /lint.md: /lint.md(1,1): one{Environment.NewLine}/x.yml(2,3): two",
        ], result.Errors.Select(x => x.ToString()).Order(StringComparer.Ordinal));

        var run = result["work"];
        Assert.Equal(["/a.md", "/b.png", "/m.md", "/more.txt", "/same.md", "/warn.md"], Outputs(run).Select(x => x.Path.FullName).Order(StringComparer.Ordinal));
        Assert.Equal("HÉ \"<B>\"!", await OutputTextAsync(run, "/a.md"));
        Assert.Equal([255, 1, 0], (await Outputs(run).Single(x => x.Path == "/b.png").Content.ReadBytesAsync(TestContext.Current.CancellationToken)).ToArray());
        Assert.Equal("more", await OutputTextAsync(run, "/more.txt"));
        Assert.Equal("/m.md", Outputs(run).Single(x => x.Path == "/more.txt").Metadata.Own["from"]!.GetValue<string>());

        // What the worker returned unchanged is unchanged: JSON has no dates.
        var a = Outputs(run).Single(x => x.Path == "/a.md").Metadata.Own;
        Assert.True(a["done"]!.GetValue<bool>());
        Assert.Equal("Été", a["title"]!.GetValue<string>());
        Assert.Equal(Outputs(result["pages"]).Single(x => x.Path == "/a.md").Metadata.Own["date"]!.GetType(), a["date"]!.GetType());
        Assert.Equal(Outputs(result["pages"]).Single(x => x.Path == "/same.md").Ref, Outputs(run).Single(x => x.Path == "/same.md").Ref);

        Assert.Contains(Messages, x => x is { Level: LogLevel.Info, Message: "printed work" });
        Assert.Contains(Messages, x => x is { Level: LogLevel.Warning, Message: "/warn.md(4,1): careful" });
        Assert.Contains(Messages, x => x is { Level: LogLevel.Debug, Message: "worker 'helper' ready, 2 request(s) at once" });
    }

    [Theory]
    [InlineData("node")]
    [InlineData("python")]
    [InlineData("csharp")]
    public async Task GroupsThroughTheHelper(string language)
    {
        await Source.WriteTextFileAsync("/a.md", "one");
        await Source.WriteTextFileAsync("/b.md", "two");

        var result = await RunAsync(language, groups: true);
        Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Errors));
        Assert.Equal(["/a.md", "/b.md", "/list.txt"], Outputs(result["work"]).Select(x => x.Path.FullName));
        Assert.Equal("all: /a.md one, /b.md two", await OutputTextAsync(result["work"], "/list.txt"));
        Assert.Equal("one", await OutputTextAsync(result["work"], "/a.md"));
    }

    [Fact]
    public async Task AHelperSaysWhichFunctionTheStepNeeds()
    {
        await Source.WriteTextFileAsync("/a.md", "one");
        Languages["wrong"] = Languages["node"] with { Files = Languages["node"].Groups };

        var error = Assert.Single((await RunAsync("wrong", groups: false)).Errors);
        Assert.Equal("the step has no 'group-by': use serve", error.Message);
    }
}
