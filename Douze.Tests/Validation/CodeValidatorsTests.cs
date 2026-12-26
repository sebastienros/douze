using Douze.Liquid;
using Douze.Validation;
using Meziantou.Framework.Language.Regex;
using Meziantou.Framework.Language.Shell;
using Xunit;

namespace Douze.Tests.Validation;

public class CodeValidatorsTests
{
    [Fact]
    public void YamlAcceptsEveryDocumentOfAStream()
    {
        Assert.Empty(CodeValidators.CheckYaml("a: 1\n---\nb: [1, 2]\n"));
        Assert.Empty(CodeValidators.CheckYaml(""));
    }

    [Fact]
    public void YamlReportsTheSyntaxErrorWithItsPosition()
    {
        var error = Assert.Single(CodeValidators.CheckYaml("steps:\n  a:\n    uses: x\n   needs: y\n"));

        Assert.Equal(4, error.Line);
        Assert.StartsWith("line 4, column ", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Lin:", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void YamlRejectsTabsInIndentation()
    {
        Assert.NotEmpty(CodeValidators.CheckYaml("a:\n\tb: 1\n"));
    }

    [Fact]
    public void YamlReportsDuplicateKeys()
    {
        var errors = CodeValidators.CheckYaml("a: 1\nb:\n  c: 1\n  c: 2\na: 3\n<<: {}\n");

        Assert.Equal(["line 4, column 3: duplicate key 'c'", "line 5, column 1: duplicate key 'a'"], errors.Select(x => x.ToString()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void JsonReportsTheSyntaxErrorWithItsPosition()
    {
        var error = Assert.Single(CodeValidators.CheckJson("{\n  \"a\": 1,\n  \"b\" 2\n}", comments: false));

        Assert.Equal((3, 7), (error.Line, error.Column));
        Assert.DoesNotContain("LineNumber", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void JsoncAllowsCommentsAndTrailingCommas()
    {
        const string code = "{\n  // a comment\n  \"a\": [1, 2,],\n}";

        Assert.Empty(CodeValidators.CheckJson(code, comments: true));
        Assert.NotEmpty(CodeValidators.CheckJson(code, comments: false));
    }

    [Fact]
    public void JsonLinesHaveAValuePerLine()
    {
        Assert.Empty(CodeValidators.CheckJsonLines("{\"type\":\"hello\"}\n\n{\"type\":\"file\"}"));

        var error = Assert.Single(CodeValidators.CheckJsonLines("{\"a\":1}\n{\"b\":}"));
        Assert.Equal((2, 6), (error.Line, error.Column));
    }

    [Fact]
    public void JsonRejectsDuplicateProperties()
    {
        Assert.NotEmpty(CodeValidators.CheckJson("{ \"a\": 1, \"a\": 2 }", comments: false));
    }

    [Fact]
    public void XmlChecksDocumentsAndFragments()
    {
        Assert.Empty(CodeValidators.CheckXml("<?xml version=\"1.0\"?>\n<a><b/></a>", fragment: false));
        Assert.Empty(CodeValidators.CheckXml("<a/>\n<b/>", fragment: true));
        Assert.NotEmpty(CodeValidators.CheckXml("<a/>\n<b/>", fragment: false));

        var error = Assert.Single(CodeValidators.CheckXml("<a>\n  <b>\n</a>", fragment: false));
        Assert.Equal(3, error.Line);
        Assert.DoesNotContain("Line 3, position", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void XmlIgnoresTheDtdAndFetchesNothing()
    {
        Assert.Empty(CodeValidators.CheckXml("<!DOCTYPE svg PUBLIC \"-//W3C//DTD SVG 1.1//EN\" \"http://www.w3.org/Graphics/SVG/1.1/DTD/svg11.dtd\">\n<svg xmlns=\"http://www.w3.org/2000/svg\"/>", fragment: false));
    }

    [Fact]
    public void LiquidUsesTheParserItIsGiven()
    {
        var parser = LiquidOptions.CreateParser();

        Assert.Empty(CodeValidators.CheckLiquid("{% for x in items %}{{ x | upcase }}{% endfor %}", parser));

        var error = Assert.Single(CodeValidators.CheckLiquid("a\n{% if x %}\nb", parser));
        Assert.True(error.Line > 0);
    }

    [Fact]
    public void ShellChecksDialectsPositionsAndMultiErrorRecovery()
    {
        Assert.Empty(CodeValidators.CheckShell("if [ -f a ]; then\n  echo ok\nfi\n", ShellDialect.Sh));
        Assert.Empty(CodeValidators.CheckShell("arr=(a b c)\ncat <<< \"${arr[0]}\"\n", ShellDialect.Bash));
        Assert.Empty(CodeValidators.CheckShell("print -l *(.)\n", ShellDialect.Zsh));
        Assert.Empty(CodeValidators.CheckShell("Write-Host 'hi'\n$x = $a ?? $b\n$y = $ok ? 'yes' : 'no'\necho a && echo b\n", ShellDialect.PowerShellCore));
        Assert.Empty(CodeValidators.CheckShell("@echo off\nif \"%X%\"==\"1\" (\n  echo ok\n)\n", ShellDialect.Cmd));

        // Dialect differences: POSIX sh rejects bash arrays and here-strings.
        Assert.NotEmpty(CodeValidators.CheckShell("arr=(a b c)", ShellDialect.Sh));
        Assert.NotEmpty(CodeValidators.CheckShell("cat <<< hi", ShellDialect.Sh));

        // Invalid PowerShell syntax is caught.
        var psError = Assert.Single(CodeValidators.CheckShell("if ($true) {\n  Write-Host 'hi'\n", ShellDialect.PowerShellCore));
        Assert.False(psError.IsWarning);
        Assert.True(psError.Line > 0);

        // Multi-error recovery with exact 1-based line and column.
        var errors = CodeValidators.CheckShell("if [ -f foo ]; then\n  echo \"unclosed\n", ShellDialect.Sh);
        Assert.Equal(2, errors.Count);
        Assert.All(errors, e => Assert.False(e.IsWarning));
        Assert.Equal((2, 8), (errors[0].Line, errors[0].Column));
        Assert.Equal(3, errors[1].Line);

        // Cmd reports unclosed blocks.
        var cmdError = Assert.Single(CodeValidators.CheckShell("if 1==1 (\n  echo hi", ShellDialect.Cmd));
        Assert.False(cmdError.IsWarning);
        Assert.True(cmdError.Line > 0);

        // Unclosed here-document is a warning, not a hard error.
        var warning = Assert.Single(CodeValidators.CheckShell("cat <<EOF\nhello", ShellDialect.Sh));
        Assert.True(warning.IsWarning);
        Assert.Equal(2, warning.Line);
    }

    [Fact]
    public void TomlChecksSyntaxVersion11DuplicateKeysAndMultiErrors()
    {
        Assert.Empty(CodeValidators.CheckToml("title = \"Douze\"\n[site]\nurl = \"https://example.com\"\n"));
        // TOML 1.1: multiline inline table with trailing comma.
        Assert.Empty(CodeValidators.CheckToml("opts = {\n  a = 1,\n  b = 2,\n}\n"));

        var dup = Assert.Single(CodeValidators.CheckToml("a = 1\na = 2\n"));
        Assert.False(dup.IsWarning);
        Assert.Equal((2, 1), (dup.Line, dup.Column));

        var multi = CodeValidators.CheckToml("a =\nb = [\n");
        Assert.Equal(2, multi.Count);
        Assert.Equal((1, 4), (multi[0].Line, multi[0].Column));
        Assert.Equal((2, 6), (multi[1].Line, multi[1].Column));
    }

    [Fact]
    public void IniAndGitConfigCheckDialectsAndPositions()
    {
        Assert.Empty(CodeValidators.CheckIni("root = true\n\n[*.{cs,fs}]\nindent_style = space\nindent_size = 4\n"));
        Assert.Empty(CodeValidators.CheckIni("[paths]\ndir = C:\\Users\\foo\\bar\n"));

        var multi = CodeValidators.CheckIni("[unclosed\n=novalue\n");
        Assert.Equal(2, multi.Count);
        Assert.Equal((1, 10), (multi[0].Line, multi[0].Column));
        Assert.Equal((2, 1), (multi[1].Line, multi[1].Column));

        // Git config allows bare boolean keys and backslash continuations, and validates git escapes.
        const string gitSample = "[core]\n\tbare\n[branch \"main\"]\n\tremote = origin\n[alias]\n\tlg = log \\\n\t\t--oneline\n";
        Assert.Empty(CodeValidators.CheckIni(gitSample, git: true));
        Assert.NotEmpty(CodeValidators.CheckIni(gitSample, git: false));

        var badEscape = Assert.Single(CodeValidators.CheckIni("[alias]\n\tst = \"\\q\"\n", git: true));
        Assert.False(badEscape.IsWarning);
        Assert.Equal(2, badEscape.Line);
    }

    [Fact]
    public void CssChecksSyntaxNestingSelectorsAndSeparatesWarnings()
    {
        Assert.Empty(CodeValidators.CheckCss(":root { --a: 1; }\n.card { &:hover { color: red; } }\n@layer base { a:has(> img):is(.x, .y) { color: blue; } }\n"));
        Assert.Empty(CodeValidators.CheckCss("input::-webkit-search-cancel-button { display: none; }\n"));

        var unclosed = Assert.Single(CodeValidators.CheckCss("body {\n  color: red;\n"));
        Assert.False(unclosed.IsWarning);
        Assert.Equal((2, 14), (unclosed.Line, unclosed.Column));

        var badSelector = Assert.Single(CodeValidators.CheckCss("body >> div { color: red; }\n"));
        Assert.False(badSelector.IsWarning);
        Assert.Equal((1, 7), (badSelector.Line, badSelector.Column));

        // Extensible CSS diagnostics (unknown at-rules, unknown pseudo-classes) are warnings, not errors.
        var warnings = CodeValidators.CheckCss("@theme { --color: red; }\na:unknown-pseudo { color: blue; }\n");
        Assert.Equal(2, warnings.Count);
        Assert.All(warnings, w => Assert.True(w.IsWarning));
        Assert.Equal(1, warnings[0].Line);
        Assert.Equal(2, warnings[1].Line);
    }

    [Fact]
    public void RegexChecksDialectsAndMultiErrors()
    {
        Assert.Empty(CodeValidators.CheckRegex(@"(?<open>\()[^()]*(?<-open>\))", RegexDialect.Net));
        Assert.Empty(CodeValidators.CheckRegex(@"^[a-z0-9-]+$", RegexDialect.JavaScript));
        Assert.Empty(CodeValidators.CheckRegex(@"[a-z]++", RegexDialect.PcrePerl));

        // Dialect-specific checks.
        Assert.NotEmpty(CodeValidators.CheckRegex(@"(?<open>\()[^()]*(?<-open>\))", RegexDialect.JavaScript));
        Assert.NotEmpty(CodeValidators.CheckRegex(@"[a-z]++", RegexDialect.JavaScript));

        // Multi-error recovery with 1-based positions.
        var multi = CodeValidators.CheckRegex(@"(abc[0-9", RegexDialect.Net);
        Assert.Equal(2, multi.Count);
        Assert.All(multi, e => Assert.False(e.IsWarning));
        Assert.Equal((1, 1), (multi[0].Line, multi[0].Column));
        Assert.Equal((1, 5), (multi[1].Line, multi[1].Column));
    }

    [Fact]
    public void RobotsChecksMalformedLinesCrawlDelayAndUnknownDirectives()
    {
        Assert.Empty(CodeValidators.CheckRobots("# comment\nUser-agent: *\nAllow: /\nDisallow: /private/\nCrawl-delay: 5\nSitemap: https://example.com/sitemap.xml\n"));

        var results = CodeValidators.CheckRobots("User-agent: *\nBadLine\nHost: example.com\nCrawl-delay: abc\n");
        Assert.Equal(3, results.Count);

        Assert.Equal((2, 0, false), (results[0].Line, results[0].Column, results[0].IsWarning));
        Assert.Equal((3, 0, true), (results[1].Line, results[1].Column, results[1].IsWarning));
        Assert.Equal((4, 0, false), (results[2].Line, results[2].Column, results[2].IsWarning));

        // CRLF lines produce clean single-line messages without trailing CR.
        var crlf = Assert.Single(CodeValidators.CheckRobots("User-agent: *\r\nBadLine\r\n"));
        Assert.DoesNotContain('\r', crlf.Message);
    }

    [Fact]
    public async Task WorkflowReportsUnknownKeys()
    {
        var error = Assert.Single(await CheckWorkflowAsync("site:\n  urll: https://example.com\n"));

        Assert.Equal((2, 3), (error.Line, error.Column));
        Assert.StartsWith("unknown key 'urll' in 'site'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkflowReportsUnknownStepsAndOptions()
    {
        const string code = """
            steps:
              pages:
                uses: frontmatter
                with:
                  requires: [title]
              other:
                needs: missing
                uses: nothing
            """;

        var errors = await CheckWorkflowAsync(code);

        Assert.Collection(errors.OrderBy(x => x.Line),
            x => Assert.Contains("requires", x.Message, StringComparison.Ordinal),
            x => Assert.Contains("unknown built-in step 'nothing'", x.Message, StringComparison.Ordinal));

        // 'needs: missing' is not an error: a sample shows part of a workflow.
        Assert.DoesNotContain(errors, x => x.Message.Contains("missing", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WorkflowChecksAnExcerptOfSteps()
    {
        Assert.Empty(await CheckWorkflowAsync("js:\n  needs: permalink\n  run: \"npx esbuild\"\nrender:\n  needs: js\n  uses: liquid\n"));

        // Positions are the excerpt's.
        var error = Assert.Single(await CheckWorkflowAsync("render:\n  needs: js\n  uses: liquid\n  with:\n    strictt: true\n"));
        Assert.Equal(1, error.Line);
        Assert.Contains("strictt", error.Message, StringComparison.Ordinal);

        var field = Assert.Single(await CheckWorkflowAsync("render:\n  needs: js\n  uses: liquid\n  matchh: x\n"));
        Assert.Equal((4, 3), (field.Line, field.Column));
    }

    [Fact]
    public async Task WorkflowOfOtherSectionsOnly()
    {
        Assert.Empty(await CheckWorkflowAsync("markdown:\n  extensions: [pipetables]\n"));
        Assert.Single(await CheckWorkflowAsync("markdown:\n  extensions: [tabels]\n"));
    }

    private static async Task<IReadOnlyList<CodeError>> CheckWorkflowAsync(string code)
    {
        Assert.Empty(CodeValidators.CheckYaml(code, out var stream));
        return await WorkflowSnippet.CheckAsync(code, stream!);
    }
}
