using Douze.FileSystems;
using Douze.Progress;
using Douze.Tools;
using Douze.Workflow;
using Xunit;

namespace Douze.Tests.Workflow.Commands;

/// <summary>
/// Bundles with the esbuild that Douze downloads, whose package has another layout on Windows. Skipped offline locally;
/// CI requires it.
/// </summary>
public class EsbuildTests : CommandTestBase
{
    [Fact]
    public async Task BundlesTypeScript()
    {
        await InstallAsync();
        await Source.WriteTextFileAsync("/js/main.ts", "import { greet } from './greet';\nconst name: string = 'Douze';\ndocument.title = greet(name);\n");
        await Source.WriteTextFileAsync("/js/greet.ts", "export const greet = (name: string): string => `Hello ${name}`;\nexport const unused = 'not in the bundle';\n");

        var workflow = Workflow(
            Command("js", "{{ tool }} {{ inputs }}/js/main.ts --bundle --minify --log-level=warning --outfile={{ outputs }}/js/main.js", CommandMode.Batch, inputs: ["js/**"]) with { Tool = "esbuild" });

        var run = (await RunSuccessfullyAsync(workflow))["js"];
        var bundle = Assert.Single(Outputs(run));
        var script = await TextAsync(bundle);

        Assert.Equal("/js/main.js", bundle.Path.FullName);
        Assert.Contains("Hello ", script);
        Assert.DoesNotContain("string", script);
        Assert.DoesNotContain("not in the bundle", script);

        await Source.WriteTextFileAsync("/js/main.ts", "const a = 1;\na(;\n");

        var error = Assert.Single((await RunAsync(workflow))["js"].Errors).Message;

        Assert.StartsWith("command exited with code 1: ", error);
        Assert.Contains("Unexpected \";\"", error);
        Assert.Contains("/js/main.ts:2:2:", error);
    }

    /// <summary>
    /// Installs esbuild in the cache folder of the build.
    /// </summary>
    private async Task InstallAsync()
    {
        try
        {
            var installer = new ToolInstaller(Path.Combine(TempFolder, "cache", "tools"), null, (_, _) => { });
            await installer.InstallAsync(NpmTool.Esbuild, NpmTool.Esbuild.DefaultVersion, TestContext.Current.CancellationToken);
        }
        catch (DouzeException e) when (Environment.GetEnvironmentVariable("CI") != "true")
        {
            Assert.Skip($"cannot install esbuild: {e.Message}");
        }
    }
}
