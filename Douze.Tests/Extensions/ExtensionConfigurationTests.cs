using Douze.Cli;
using Douze.Extensions;
using Douze.Workflow;
using Douze.Workflow.Yaml;
using Xunit;

namespace Douze.Tests.Extensions;

/// <summary>
/// The <c>extensions</c> section, manifests, options and positions: what is accepted and every error, with its position.
/// </summary>
public class ExtensionConfigurationTests : ExtensionTestBase
{
    private static string[] SectionErrors(string yaml)
    {
        return [.. Assert.Throws<WorkflowValidationException>(() => WorkflowLoader.Load(yaml, "douze.yml")).Errors.Select(x => x.ToString())];
    }

    [Fact]
    public void ReadsTheSection()
    {
        var file = WorkflowLoader.Load("""
            extensions:
              a: ./extensions/a
              b: { from: "git:https://example.com/x.git#v1.0.0", path: tools/b/, with: { size: 3 }, assets: /static/b/, at: { markdown: md } }
              c: npm:@scope/douze-c@1.2.3-beta.1
              d: ..\shared\d
            """, "douze.yml");

        var (a, b, c, d) = (file.Extensions[0], file.Extensions[1], file.Extensions[2], file.Extensions[3]);
        Assert.Equal(new ExtensionSource(ExtensionSourceKind.Local, "./extensions/a", "./extensions/a", ""), a.Source);
        Assert.Equal(new ExtensionSource(ExtensionSourceKind.Git, "git:https://example.com/x.git#v1.0.0", "https://example.com/x.git", "v1.0.0", "tools/b"), b.Source);
        Assert.Equal(["size"], b.Options.Select(x => x.Key));
        Assert.Equal("static/b", b.Assets);
        Assert.Equal("md", b.At["markdown"]);
        Assert.Equal(new ExtensionSource(ExtensionSourceKind.Npm, "npm:@scope/douze-c@1.2.3-beta.1", "@scope/douze-c", "1.2.3-beta.1"), c.Source);

        // Windows separators.
        Assert.Equal("../shared/d", d.Source.Location);
    }

    [Theory]
    [InlineData("x: { frm: ./x }", "douze.yml(2,8): error: unknown key 'frm' in extension 'x'; expected 'from', 'path', 'with', 'at' or 'assets'; did you mean 'from'?")]
    [InlineData("x: { with: {} }", "douze.yml(2,3): error: extension 'x' needs 'from'")]
    [InlineData("x:", "douze.yml(2,3): error: extension 'x' needs a source: a folder (./extensions/x), git:<url>#<tag or commit> or npm:<package>@<version>")]
    [InlineData("X: ./x", "douze.yml(2,3): error: invalid extension name 'X': use up to 32 lowercase letters, digits and dashes")]
    [InlineData("markdown: ./x", "douze.yml(2,3): error: extension 'markdown' has the name of a built-in step; an extension cannot replace it")]
    [InlineData("x: { from: ./x, path: y }", "douze.yml(2,25): error: 'path' is only valid with a Git repository or a package; write the whole folder in 'from'")]
    [InlineData("x: { from: 'npm:x@1.0.0', path: ../y }", "douze.yml(2,35): error: 'path' must be a folder inside the package")]
    [InlineData("x: { from: 'npm:x@1.0.0', path: 'a\\..\\..\\b' }", "douze.yml(2,35): error: 'path' must be a folder inside the package")]
    [InlineData("x: { from: 'npm:x@1.0.0', path: 'C:\\b' }", "douze.yml(2,35): error: 'path' must be a folder inside the package")]
    [InlineData("x: { from: ./x, assets: ../../y }", "douze.yml(2,27): error: 'assets' must be a folder of the output, such as 'assets/x'")]
    public void SectionErrorsHaveTheirPosition(string entry, string error)
    {
        Assert.Equal([error], SectionErrors("extensions:\n  " + entry));
    }

    [Theory]
    [InlineData("glossary", "is not the source of an extension")]
    [InlineData("/etc/x", "is not the source of an extension")]
    [InlineData("C:\\x", "is not the source of an extension")]
    [InlineData("https://example.com/x.git", "is not the source of an extension")]
    [InlineData("git:https://example.com/x.git", "does not pin a version")]
    [InlineData("git:https://example.com/x.git#", "does not pin a version")]
    [InlineData("git:ext::sh -c touch% /tmp/x#v1", "is not the url of a Git repository")]
    [InlineData("git:--upload-pack=touch /tmp/x#v1", "is not the url of a Git repository")]
    [InlineData("git:git@example.com:a/b#v1", "is not the url of a Git repository")]
    [InlineData("git:http://example.com/x.git#v1", "is not the url of a Git repository")]
    [InlineData("git:https://example.com/x.git#--output=/tmp/x", "is not a tag or a commit")]
    [InlineData("git:https://example.com/x.git#a..b", "is not a tag or a commit")]
    [InlineData("npm:x", "does not pin a version")]
    [InlineData("npm:@scope/x", "does not pin a version")]
    [InlineData("npm:x@^1.0.0", "is not an exact version")]
    [InlineData("npm:x@latest", "is not an exact version")]
    [InlineData("npm:x@1.0.0/../../y", "is not an exact version")]
    [InlineData("npm:../x@1.0.0", "is not the name of an npm package")]
    public void SourcesThatAreNotPinnedOrSafeAreRejected(string from, string error)
    {
        Assert.Contains(error, Assert.Throws<DouzeException>(() => ExtensionSource.Parse(from)).Message);
    }

    [Theory]
    [InlineData("options: { a: { type: string } }", "option 'a' needs a 'description'")]
    [InlineData("options: { a: { description: x } }", "option 'a' needs a 'type'")]
    [InlineData("options: { a: { description: x, type: text } }", "'type' of option 'a' must be 'string', 'boolean', 'integer', 'number', 'list', 'mapping' or 'data'")]
    [InlineData("options: { a: { description: x, type: integer, default: many } }", "the default of option 'a' must be an integer")]
    [InlineData("options: { a: { description: x, type: string, values: [b, c], default: d } }", "the default of option 'a' must be 'b' or 'c', not 'd'; did you mean 'b'?")]
    [InlineData("options: { a: { description: x, type: string, default: b, required: true } }", "option 'a' is required, so its default is never used")]
    [InlineData("options: { a: { description: x, type: integer, values: [b] } }", "'values' is only valid with the types 'string' and 'list' (option 'a')")]
    [InlineData("options: { a: { description: x, type: string, defualt: b } }", "unknown key 'defualt' in option 'a'; expected 'description', 'type', 'default', 'required' or 'values'")]
    [InlineData("options: { A: { description: x, type: string } }", "invalid option name 'A': use lowercase letters, digits, dashes and underscores")]
    [InlineData("steps: { markdown: { after: markdown, uses: replace } }", "step 'markdown' has the name of a built-in step; use another name")]
    [InlineData("steps: { assets: { after: markdown, uses: replace } }", "'assets' is the step that Douze adds for the 'assets' folder; use another name")]
    [InlineData("step: {}", "unknown key 'step'; expected 'name', 'version', 'description', 'options' or 'steps'")]
    public void ManifestErrors(string rest, string error)
    {
        var errors = Assert.Throws<WorkflowValidationException>(() => ExtensionManifest.Load(Manifest("x", rest), "extension.yml")).Errors;
        Assert.Equal(error, Assert.Single(errors).Message);
        Assert.Equal(4, errors[0].Location!.Value.Line);
    }

    [Fact]
    public void AManifestNeedsANameAVersionAndADescription()
    {
        var errors = Assert.Throws<WorkflowValidationException>(() => ExtensionManifest.Load("options: {}", "extension.yml")).Errors;
        Assert.Equal(["the manifest needs 'name'", "the manifest needs 'version'", "the manifest needs 'description'"], errors.Select(x => x.Message));
    }

    private const string TypedOptions = """
        options:
          text: { description: A text., type: string }
          flag: { description: A flag., type: boolean, default: true }
          size: { description: A size., type: integer }
          ratio: { description: A ratio., type: number }
          names: { description: Names., type: list, values: [red, green] }
          map: { description: A map., type: mapping }
          terms: { description: The terms., type: data, required: true }
        """;

    [Fact]
    public async Task OptionsAreTyped()
    {
        Write("ext/x/extension.yml", Manifest("x", TypedOptions));
        Write("site/_data/terms.yml", "a: one\nb: 2\n");
        Write("site/douze.yml", "extensions:\n  x: { from: ../ext/x, with: { text: 12, size: 3, ratio: 0.5, names: red, map: { k: [1] }, terms: _data/terms.yml } }\n");

        var options = Assert.Single((await LoadAsync()).Site.Extensions).Options;
        Assert.Equal("""{"flag":true,"map":{"k":[1]},"names":["red"],"ratio":0.5,"size":3,"terms":{"a":"one","b":2},"text":"12"}""", Json(options));
    }

    [Fact]
    public async Task OptionErrorsHaveTheirPositionAndASuggestion()
    {
        Write("ext/x/extension.yml", Manifest("x", TypedOptions));
        Write("site/douze.yml", """
            extensions:
              x:
                from: ../ext/x
                with:
                  sise: 3
                  flag: "true"
                  size: 1.5
                  names: [red, gren]
                  map: []
            """);

        Assert.Equal(
        [
            "site/douze.yml(5,7): error: unknown option 'sise' for extension 'x'; did you mean 'size'?",
            "site/douze.yml(6,13): error: option 'flag' of extension 'x' must be true or false",
            "site/douze.yml(7,13): error: option 'size' of extension 'x' must be an integer",
            "site/douze.yml(8,14): error: option 'names' of extension 'x' must be 'red' or 'green', not 'gren'; did you mean 'green'?",
            "site/douze.yml(9,12): error: option 'map' of extension 'x' must be a mapping",
            "site/douze.yml(2,3): error: extension 'x' needs the option 'terms': The terms.",
        ], await ErrorsAsync());
    }

    [Theory]
    [InlineData("../secret.yml", "must be the path of a data file inside the source folder, not '../secret.yml'")]
    [InlineData("a\\..\\..\\secret.yml", "must be the path of a data file inside the source folder, not 'a\\..\\..\\secret.yml'")]
    [InlineData("missing.yml", "names a data file that does not exist: 'missing.yml'")]
    [InlineData("bad.yml", "names an invalid data file ('bad.yml'): ")]
    [InlineData("terms.txt", "names an invalid data file ('terms.txt'): unsupported data file")]
    [InlineData("empty.yml", "names an empty data file ('empty.yml')")]
    public async Task DataFilesOfOptionsAreInTheSite(string path, string error)
    {
        Write("secret.yml", "a: 1");
        Write("site/bad.yml", "a: [");
        Write("site/terms.txt", "a");
        Write("site/empty.yml", "");
        Write("ext/x/extension.yml", Manifest("x", TypedOptions));
        Write("site/douze.yml", $"extensions:\n  x: {{ from: ../ext/x, with: {{ terms: '{path}' }} }}\n");

        // The separators of the message are not those of the disk.
        var message = Assert.Single((await Assert.ThrowsAsync<WorkflowValidationException>(LoadAsync)).Errors).Message;
        Assert.StartsWith("option 'terms' of extension 'x' " + error, message);
    }

    [Theory]
    [InlineData("missing", "extension 'x': the folder '")]
    [InlineData("empty", "' has no extension.yml")]
    [InlineData("other", "the extension of '../ext/other' is 'y', not 'x'; use its name as the key")]
    [InlineData("..", "' contains the source folder of the site")]
    public async Task LocalFolderErrors(string folder, string error)
    {
        Write("ext/empty/readme.txt", "");
        Write("ext/other/extension.yml", Manifest("y"));
        Write("site/douze.yml", $"extensions:\n  x: ../ext/{folder}\n");

        Assert.Contains(error, Assert.Single(await ErrorsAsync()));
    }

    private async Task<string> PrintAsync()
    {
        var (workflow, site) = await LoadAsync();
        return BuildCommand.ToYaml(WorkflowGraph.Build(workflow), site);
    }

    [Fact]
    public async Task PrintWorkflowShowsWhatExtensionsExpandTo()
    {
        Write("ext/one/extension.yml", Manifest("one", """
            options:
              token: { description: A token., type: string, default: "@@" }
              skip: { description: Files., type: list, default: ["a/**", "b/**"] }
              check: { description: Whether to check., type: boolean, default: false }
            steps:
              first: { after: markdown, uses: replace, with: { tokens: { "${{ options.token }}": x, y: "is ${{ options.token }} ${{ options.check }}" }, skip: ["c/**", "${{ options.skip }}"] } }
              second: { after: first, uses: headings }
              check: { needs: second, uses: check-links, enabled: "${{ options.check }}" }
              extra: { inputs: "${{ extension.path }}/pages/**", uses: frontmatter, into: permalink }
            """));
        Write("ext/one/assets/one.css", "");
        Write("ext/two/extension.yml", Manifest("two", "steps:\n  last: { after: markdown, run: tr a b, mode: filter, sources: _data/x.yml }\n  early: { before: frontmatter, uses: replace, with: { tokens: { a: b } } }\n"));
        Write("site/douze.yml", """
            extensions:
              one: { from: ../ext/one, assets: static/one }
              two: ../ext/two
            steps:
              pages: { inputs: "_content/**", uses: frontmatter }
              move: { needs: pages, uses: permalink }
              html: { needs: move, uses: markdown }
              write: { needs: html, uses: write }
            """);

        Assert.Equal("""
            # extension one 1.0.0 (../ext/one): one-extra, one-first, one-second, one-assets
            # extension two 1.0.0 (../ext/two): two-early, two-last
            steps:
              two-early:  { inputs: "_content/**", uses: replace, with: { tokens: { a: b } } }
              pages:      { needs: two-early, uses: frontmatter }
              one-extra:  { inputs: "/extension:one/pages/**", uses: frontmatter }
              move:       { needs: [pages, one-extra], uses: permalink }
              html:       { needs: move, uses: markdown }
              one-first:  { needs: html, uses: replace, with: { tokens: { "${{ options.token }}": x, y: "is @@ false" }, skip: ["c/**", "a/**", "b/**"] } }
              one-second: { needs: one-first, uses: headings }
              two-last:   { needs: one-second, run: tr a b, mode: filter, sources: ["/extension:two/**", "!/extension:two/extension.yml", "!**/{node_modules,__pycache__,.git}/**", _data/x.yml], version: 1.0.0, cwd: ../ext/two, timeout: 5m }
              one-assets: { inputs: "/extension:one/assets/**", uses: permalink, with: { root: "/extension:one/assets", move-to: /static/one } }
              write:      { needs: [two-last, one-assets], uses: write }

            """.ReplaceLineEndings("\n"), await PrintAsync());
    }

    [Theory]
    [InlineData("s: { uses: headings }", "ext/x/extension.yml(5,3): error: step 's' needs a position: 'after', 'before', 'into' or 'needs'")]
    [InlineData("s: { after: markdwon, uses: headings }", "ext/x/extension.yml(5,3): error: 'markdwon' is neither a built-in step nor a step of extension 'x'; did you mean 'markdown'?")]
    [InlineData("s: { after: markdown, before: layout, uses: headings }", "ext/x/extension.yml(5,25): error: step 's' has both 'after' and 'before'; use one")]
    [InlineData("s: { into: write, uses: headings }", "ext/x/extension.yml(5,3): error: step 's' has 'into' and nothing to read; add 'inputs' or 'needs'")]
    [InlineData("s: { after: markdown, uses: headngs }", "ext/x/extension.yml(5,3): error: unknown built-in step 'headngs'; did you mean 'headings'?")]
    [InlineData("s: { after: markdown, uses: headings, wiht: {} }", "ext/x/extension.yml(5,41): error: unknown field 'wiht' on step 'x-s'; did you mean 'with'?")]
    [InlineData("s: { after: markdown, uses: headings, with: { level: 1 } }", "ext/x/extension.yml(5,3): error: unknown option 'level' for step 'x-s'; did you mean 'levels'?")]
    [InlineData("s: { after: markdown, uses: headings, with: { levels: '${{ options.lvl }}' } }", "ext/x/extension.yml(5,57): error: extension 'x' has no option 'lvl'")]
    [InlineData("s: { after: markdown, uses: headings, match: '${{ option.a }}' }", "ext/x/extension.yml(5,48): error: unknown reference 'option.a'; expected 'options.<name>', 'extension.path' or 'extension.assets'")]
    [InlineData("s: { after: markdown, uses: headings, match: '${{ a b }}' }", "ext/x/extension.yml(5,48): error: invalid reference in '${{ a b }}'; use ${{ options.<name> }}, ${{ extension.path }} or ${{ extension.assets }}")]
    [InlineData("s: { after: markdown, run: 'x ${{ options.a }}' }", "ext/x/extension.yml(5,30): error: 'run' cannot reference options, which the shell would interpret; pass them with 'env', or with 'with' to a worker")]
    [InlineData("s: { after: markdown, run: x, cwd: ../.. }", "ext/x/extension.yml(5,33): error: 'cwd' is not valid in an extension: its commands run in its folder")]
    [InlineData("s: { after: markdown, run: x, mode: filter, content: false }", "ext/x/extension.yml(5,3): error: 'content' is only valid with 'mode: worker' (step 'x-s')")]
    [InlineData("s: { inputs: '../../etc/**', into: write, uses: replace, with: { tokens: { a: b } } }", "ext/x/extension.yml(5,3): error: '../../etc/**' leaves the source folder of the site")]
    [InlineData("s: { after: markdown, run: x, sources: ['a\\..\\..\\b'] }", "b' leaves the source folder of the site")]
    [InlineData("s: { after: t, uses: headings }\n  t: { after: markdown, uses: headings }", "ext/x/extension.yml(5,3): error: step 't' is defined after the step that refers to it; move it before")]
    [InlineData("s: { after: highlight, uses: headings }", "site/douze.yml(2,3): error: extension 'x' has a step that goes with the step that uses 'highlight', and the workflow has none; name the step to use: at: { highlight: <step> }")]
    public async Task StepErrors(string step, string error)
    {
        Write("ext/x/extension.yml", Manifest("x", "steps:\n  " + step + "\n"));
        Write("site/douze.yml", "extensions:\n  x: ../ext/x\n");

        Assert.Contains(await ErrorsAsync(), x => x.EndsWith(error, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnExtensionCannotUseAStepThatRunsPrograms()
    {
        // A new built-in step is in one of the two lists.
        string[] refused = ["hover-csharp", "hover-go", "hover-typescript"];
        Assert.Equal(BuiltInSteps.Registry.Keys.Order(StringComparer.Ordinal), ExtensionExpander.AllowedSteps.Concat(refused).Order(StringComparer.Ordinal));

        foreach (var step in refused)
        {
            Write("ext/x/extension.yml", Manifest("x", $"steps:\n  s: {{ inputs: \"p.html\", uses: {step}, with: {{ path: /bin/sh }} }}\n"));
            Write("site/douze.yml", "extensions:\n  x: ../ext/x\n");
            Assert.Equal([$"ext/x/extension.yml(5,3): error: an extension cannot use the step '{step}', which downloads and runs programs; the site adds it to its own steps"], await ErrorsAsync());
        }
    }

    [Fact]
    public async Task AtChoosesBetweenSeveralSteps()
    {
        const string workflow = """
            steps:
              pages: { inputs: "**", uses: frontmatter }
              a: { needs: pages, uses: markdown, match: "a/**" }
              b: { needs: a, uses: markdown, match: "b/**" }
              write: { needs: b, uses: write }
            """;
        Write("ext/x/extension.yml", Manifest("x", "steps:\n  s: { after: markdown, uses: headings }\n"));

        Write("site/douze.yml", "extensions:\n  x: ../ext/x\n" + workflow);
        Assert.Equal(["site/douze.yml(2,3): error: extension 'x' has a step that goes with the step that uses 'markdown', and the workflow has several (a, b); name the step to use: at: { markdown: a }"], await ErrorsAsync());

        Write("site/douze.yml", "extensions:\n  x: { from: ../ext/x, at: { markdown: a } }\n" + workflow);
        var steps = (await LoadAsync()).Workflow.Steps;
        Assert.Equal(["a"], steps.Single(x => x.Name == "x-s").Needs);
        Assert.Equal(["x-s"], steps.Single(x => x.Name == "b").Needs);

        Write("site/douze.yml", "extensions:\n  x: { from: ../ext/x, at: { markdown: c } }\n" + workflow);
        Assert.Equal(["site/douze.yml(2,3): error: 'at' of extension 'x' names unknown step 'c'; did you mean 'a'?"], await ErrorsAsync());

        Write("site/douze.yml", "extensions:\n  x: { from: ../ext/x, at: { markdown: a, layout: b } }\n" + workflow);
        Assert.Equal(["site/douze.yml(2,3): error: 'at' of extension 'x' has 'layout', which is not a position of the extension; expected 'markdown'"], await ErrorsAsync());
    }

    private const string Steps = """
        steps:
          pages: { inputs: "**", uses: frontmatter }
          md: { needs: pages, uses: markdown }
          page: { needs: md, uses: layout }
          write: { needs: page, uses: write }

        """;

    private async Task<Dictionary<string, string>> NeedsAsync(string manifestX, string? manifestY = null, string with = "")
    {
        Write("ext/x/extension.yml", Manifest("x", manifestX));
        Write("ext/y/extension.yml", Manifest("y", manifestY ?? ""));
        Write("site/douze.yml", $"extensions:\n  x: {{ from: ../ext/x, with: {{ {with} }} }}\n  y: ../ext/y\n" + Steps);
        return WorkflowGraph.Build((await LoadAsync()).Workflow).Nodes.ToDictionary(x => x.Definition.Name, x => string.Join(' ', x.Definition.Needs));
    }

    [Fact]
    public async Task BeforeIsBeforeTheStepWhateverComesAfterIt()
    {
        var needs = await NeedsAsync("steps:\n  a: { after: layout, uses: links }\n", "steps:\n  b: { before: layout, uses: headings }\n  c: { inputs: \"x/**\", uses: frontmatter, into: layout }\n");
        Assert.Equal(("md", "y-b y-c", "page", "x-a"), (needs["y-b"], needs["page"], needs["x-a"], needs["write"]));
    }

    [Fact]
    public async Task AStepThatNeedsAReaderOfItsTargetIsNoCycle()
    {
        var needs = await NeedsAsync("steps:\n  index: { needs: markdown, uses: links }\n  link: { after: markdown, needs: index, uses: headings }\n");
        Assert.Equal(("md", "md x-index", "x-link"), (needs["x-index"], needs["x-link"], needs["page"]));
    }

    [Fact]
    public async Task AStepAfterADisabledFirstStepIsFirst()
    {
        const string manifest = "options: { clean: { description: x, type: boolean } }\nsteps:\n  clean: { before: frontmatter, uses: replace, enabled: \"${{ options.clean }}\", with: { tokens: { a: b } } }\n  stamp: { after: clean, uses: replace, with: { tokens: { c: d } } }\n";

        // Without a value and without a default, the option enables nothing.
        var needs = await NeedsAsync(manifest);
        Assert.False(needs.ContainsKey("x-clean"));
        Assert.Equal("x-stamp", needs["pages"]);

        needs = await NeedsAsync(manifest, with: "clean: true");
        Assert.Equal(("x-clean", "x-stamp"), (needs["x-stamp"], needs["pages"]));
    }

    [Fact]
    public async Task EnvironmentVariablesHaveTheTextOfOptions()
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;

        try
        {
            // The text of a number does not depend on the machine.
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
            await NeedsAsync("options: { a: { description: x, type: string }, b: { description: x, type: string }, r: { description: x, type: number }, n: { description: x, type: boolean } }\nsteps:\n  s: { after: markdown, run: x, match: [\"**/*.html\", \"${{ options.a }}\"], env: { A: \"${{ options.a }}\", B: \"<${{ options.b }}>\", R: \"${{ options.r }}\", N: \"${{ options.n }}\" } }\n", with: "b: '{{ title }} {% x', r: 0.5, n: true");
            var step = (await LoadAsync()).Workflow.Steps.Single(x => x.Name == "x-s");
            Assert.Equal(["**/*.html"], step.Match);

            var env = await Douze.Workflow.Commands.CommandTemplate.Parse(step).RenderEnvAsync(new("s", "/", null), new Fluid.TemplateOptionsBuilder().Build(), Ct);
            Assert.Equal(["A=", "B=<{{ title }} {% x>", "N=true", "R=0.5"], env.Select(x => $"{x.Key}={x.Value}"));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public async Task AStepCannotHaveTheNameOfAStepOfTheSite()
    {
        Write("ext/x/extension.yml", Manifest("x", "steps:\n  s: { after: markdown, uses: headings }\n"));
        Write("site/douze.yml", """
            extensions:
              x: ../ext/x
            steps:
              pages: { inputs: "**", uses: frontmatter }
              md: { needs: pages, uses: markdown }
              x-s: { needs: md, uses: headings }
              write: { needs: x-s, uses: write }
            """);

        Assert.Contains("step 'x-s' is defined twice", Assert.Single(await ErrorsAsync()));
    }

    [Theory]
    [InlineData("include", "shortcode 'include' hides a built-in tag; rename the file")]
    [InlineData("image", "shortcode 'image' hides a built-in tag; rename the file")]
    [InlineData("badge", "shortcode 'badge' is defined twice: '/_includes/shortcodes/badge.liquid' has it too")]
    public async Task AShortcodeCannotReplaceATag(string name, string error)
    {
        Write($"ext/x/shortcodes/{name}.liquid", "x");
        Write("ext/x/extension.yml", Manifest("x"));
        Write("site/_includes/shortcodes/badge.liquid", "site");
        Write("site/douze.yml", "extensions:\n  x: ../ext/x\n");

        var exception = await Assert.ThrowsAsync<WorkflowValidationException>(() => BuildAsync());
        Assert.Equal($"/extension:x/shortcodes/{name}.liquid(1,1): error: {error}", Assert.Single(exception.Errors).ToString());
    }

    private static string Json(Douze.Nodes.NodeObject node)
    {
        using var stream = new MemoryStream();

        using (var writer = new System.Text.Json.Utf8JsonWriter(stream))
        {
            CanonicalJson.Write(writer, node);
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }
}
