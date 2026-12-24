using System.Collections.Immutable;
using Douze.FileSystems;
using Douze.Liquid;
using Douze.Markdown;
using Xunit;

namespace Douze.Tests.Markdown;

public class FormulaTests
{
    private static readonly MarkdownOptions Options = new() { Math = MathOptions.Default };

    private static Task<string> RenderAsync(string markdown, MarkdownOptions? options = null) =>
        new MarkdownRenderer(options ?? Options, new MemoryFileSystem(), new FPath("/_content/")).RenderAsync(markdown, null, null).AsTask();

    [Theory]
    [InlineData(@"E=mc^2", "<msup><mi>c</mi><mn>2</mn></msup>")]
    [InlineData(@"\frac{1}{2}", "<mfrac><mn>1</mn><mn>2</mn></mfrac>")]
    [InlineData(@"\sqrt[3]{x}", "<mroot>")]
    [InlineData(@"\int_0^\infty e^{-x^2}\,dx", "<mo>∫</mo>")]
    [InlineData(@"\sum_{n=1}^\infty \frac{1}{n^2}", "<munderover>")]
    [InlineData(@"\begin{pmatrix}a&b\\c&d\end{pmatrix}", "<mtable")]
    [InlineData(@"f(x)=\begin{cases}0&x<0\\1&x\ge0\end{cases}", "≥")]
    [InlineData(@"\vec{v}\cdot\hat{n}", "<mover")]
    [InlineData(@"\text{if } x \in \mathbb{R}", "<mtext>")]
    [InlineData(@"\alpha\beta\Gamma", "<mi>α</mi>")]
    [InlineData(@"\text{costs \$5}", "costs\u00a0$5")]
    public async Task RendersFormulasAsMathML(string tex, string expected)
    {
        var html = await RenderAsync($"$$\n{tex}\n$$");

        Assert.Contains(expected, html);
        Assert.StartsWith($"<div class=\"math\">{FormulaRenderer.Link(MathOptions.Default)}<math display=\"block\">", html);
        Assert.EndsWith("</math></div>\n", html);
        System.Xml.Linq.XElement.Parse(html[html.IndexOf("<math", StringComparison.Ordinal)..html.IndexOf("</div>", StringComparison.Ordinal)]);
        Assert.StartsWith($"<p>{FormulaRenderer.Link(MathOptions.Default)}<math>", await RenderAsync($"${tex}$"));
    }

    [Theory]
    [InlineData("It costs $5 and $10.")]
    [InlineData("From $5-$10, $5/$10, ($5) or US$5 and US$10.")]
    [InlineData("$20,000 and $30,000")]
    [InlineData(@"\$x\$")]
    [InlineData("`$x$`")]
    [InlineData("It costs 5 $ or 10 $ today")]
    [InlineData("$ x $")]
    [InlineData("    $$\n    x\n    $$")]
    [InlineData("```\n$$\nx\n$$\n```")]
    public async Task PricesAndCodeAreText(string markdown)
    {
        var html = await RenderAsync(markdown);

        Assert.Equal(await RenderAsync(markdown, new MarkdownOptions()), html);
        Assert.DoesNotContain("<math", html);
    }

    [Theory]
    [InlineData("$$\nx\n$$")]
    [InlineData("$$x$$")]
    [InlineData("$$ x $$")]
    [InlineData("$$x\n$$")]
    [InlineData("$$\nx$$\n")]
    [InlineData("```math\nx\n```")]
    [InlineData("~~~math\nx\n~~~")]
    public async Task DisplayFormulasHaveSeveralNotations(string markdown)
    {
        Assert.Equal(await RenderAsync("$$\nx\n$$\n\nAfter"), await RenderAsync(markdown + "\n\nAfter"));
        Assert.Contains("<div class=\"math\"><link", await RenderAsync(markdown));
        Assert.Contains("display=\"block\"", await RenderAsync(markdown));
    }

    [Fact]
    public async Task ABlockCanHaveBlankLinesAndBeInAListOrAQuote()
    {
        Assert.Contains("<li>a\n<div class=\"math\">", await RenderAsync("- a\n  $$\n  x\n\n  y\n  $$\n- b"));
        Assert.Contains("<blockquote>\n<div class=\"math\">", await RenderAsync("> $$\n> x\n> $$"));
        Assert.Contains("<p>Text</p>\n<div class=\"math\">", await RenderAsync("Text\n$$\nx\n$$"));
    }

    [Fact]
    public async Task ADisplayFormulaCanBeInALineOfText()
    {
        var html = await RenderAsync("$$x$$ is here");

        Assert.StartsWith("<p><link", html);
        Assert.Contains("<math display=\"block\">", html);
        Assert.EndsWith(" is here</p>\n", html);
    }

    [Fact]
    public async Task TheStylesheetIsLinkedOnceBeforeTheFirstFormula()
    {
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Count(await RenderAsync("$x$ and $y$\n\n$$z$$"), "<link"));
        Assert.DoesNotContain("<link", await RenderAsync("# No formula"));
    }

    [Fact]
    public async Task MarkdownDoesNotReadAFormula()
    {
        var html = await RenderAsync(@"$a_1*b*c_2$ and $\\$ | $a|b$");

        Assert.DoesNotContain("<em>", html);
        Assert.Contains("<mi>a</mi><mn>1</mn>", html);
    }

    [Fact]
    public async Task MacrosAreSharedAndADefinitionStaysInItsFormula()
    {
        var options = new MarkdownOptions { Math = MathOptions.Default with { Macros = ImmutableSortedDictionary<string, string>.Empty.Add(@"\RR", @"\mathbb{R}") } };

        Assert.Contains("<mi>ℝ</mi>", await RenderAsync(@"$\RR$", options));
        Assert.Contains("<mi>x</mi>", await RenderAsync(@"$\def\a{x}\a$", options));

        var error = await Assert.ThrowsAsync<DouzeException>(() => RenderAsync(@"$\def\a{x}\a$ $\a$", options));
        Assert.Contains(@"Unsupported command: '\a'", error.Message);
    }

    [Fact]
    public async Task ADeeplyNestedFormulaIsAnErrorNotACrash()
    {
        var error = await Assert.ThrowsAnyAsync<DouzeException>(() => RenderAsync($"${new string('{', 50_000)}x{new string('}', 50_000)}$"));

        Assert.Contains("formula: ", error.Message);
        Assert.InRange(error.Message.Length, 1, 400);
    }

    [Fact]
    public async Task AnUnclosedBlockIsAnError()
    {
        var error = await Assert.ThrowsAnyAsync<DouzeException>(() => RenderAsync("Text\n\n$$\nx\n\nmore"));

        Assert.Contains("not closed", error.Message);
        Assert.Contains("line 3", error.Message);
    }

    [Theory]
    [InlineData(@"a $\frac{{a}}{b}$ b", @"$\frac{{a}}{b}$")]
    [InlineData(@"$x^{{2}}$, ${{ price }}", "$x^{{2}}$")]
    [InlineData("$$x^{{2}}$$", "$$x^{{2}}$$")]
    [InlineData("a ${}{{a}}$", "${}{{a}}$")]
    [InlineData("$$\n{{a}}\n$$", "$$\n{{a}}\n$$")]
    public void LiquidLeavesTheBracesOfFormulas(string text, string formula)
    {
        var protectedText = FenceTable.Protect(text, out var table, math: true);

        Assert.DoesNotContain(formula, protectedText);
        Assert.Equal(text, table!.Restore(protectedText));
        Assert.Equal(text.Count(x => x == '\n'), protectedText.Count(x => x == '\n'));
        Assert.Equal(text, FenceTable.Protect(text, out _));
    }

    [Theory]
    [InlineData("${{ a }}/${{ b }}")]
    [InlineData("${{ a }} and ${{ b }}")]
    [InlineData("$5 off {{ a }}, was ${{ b }}")]
    [InlineData("$5-{{ a }}/${{ b }}")]
    [InlineData("US$5{{ a }} and US$6")]
    [InlineData("{{ a | prepend: \"$\" }} and {{ b | prepend: \"$\" }}")]
    [InlineData("{% if a == \"$\" %}{{ b }}{% endif %}$")]
    public void LiquidRendersPrices(string text)
    {
        Assert.Equal(text, FenceTable.Protect(text, out _, math: true));
    }

    [Fact]
    public async Task AHeadingHasTheTextOfItsFormulaOnce()
    {
        Assert.Equal("Energy E=mc2", Assert.Single(HeadingScanner.Scan(await RenderAsync("## Energy $E=mc^2$"))).Text);
    }

    [Theory]
    [InlineData(@"## The space $\mathbb{R}$ and its norm", "The space ℝ and its norm", null)]
    [InlineData(@"## Sum of $x_{i}$", "Sum of xi", null)]
    [InlineData(@"## Sum of $x_{i}$ {#sum}", "Sum of xi", "sum")]
    [InlineData("## Plain {#id}", "Plain", "id")]
    public async Task AHeadingKeepsTheBracesOfItsFormula(string markdown, string text, string? id)
    {
        var heading = Assert.Single(HeadingScanner.Scan(await RenderAsync(markdown)));

        Assert.Equal(text, heading.Text);
        Assert.Equal(id, heading.Id);
    }

    [Fact]
    public async Task TheAltTextOfAnImageHasTheSource()
    {
        var html = await RenderAsync("![Graph of $x<2$](g.png) and $y$");

        Assert.StartsWith("<p><img src=\"g.png\" alt=\"Graph of x&lt;2\" /> and <link", html);
    }

    [Theory]
    [InlineData("- $$\n  x^{{2}}\n  $$\n\n{{ a }}\n")]
    [InlineData("1. $$\n   x^{{2}}\n   $$\n\n{{ a }}\n")]
    [InlineData("- 1) > ```md\n  {{ b }}\n  ```\n\n{{ a }}\n")]
    public void ABlockCanStartOnTheMarkerOfAList(string text)
    {
        var protectedText = FenceTable.Protect(text, out var table, math: true);

        Assert.Equal(1, table!.Count);
        Assert.EndsWith("\n\n{{ a }}\n", protectedText);
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Count(protectedText, @"\{\{"));
        Assert.Equal(text, table.Restore(protectedText));
    }

    [Theory]
    [InlineData("/", "/math.")]
    [InlineData("a/b", "/a/b/math.")]
    public void TheOutputCanBeTheRoot(string output, string url)
    {
        var math = Douze.Workflow.Yaml.WorkflowLoader.Load($"markdown: {{ math: {{ output: {output} }} }}", "douze.yml").Markdown!.Math!;

        Assert.StartsWith($"<link rel=\"stylesheet\" href=\"{url}", FormulaRenderer.Link(math));
        Assert.All(FormulaRenderer.Files(math), x => Assert.Contains($"href=\"{x.Path.GetDirectory().FullName}", FormulaRenderer.Link(math)));
    }

    [Fact]
    public async Task MacrosTakeArgumentsAndDoNotMoveErrors()
    {
        var options = new MarkdownOptions { Math = MathOptions.Default with { Macros = ImmutableSortedDictionary<string, string>.Empty.Add(@"\norm", @"\left\lVert #1 \right\rVert").Add(@"\pair", "(#1, #2)") } };

        Assert.Contains("<mi>v</mi>", await RenderAsync(@"$\norm{v} \pair{a}{b}$", options));
        Assert.Equal(4, FormulaRenderer.Render(@"x + \nope", false, options.Math).Offset);
    }

    [Theory]
    [InlineData(@"\href{javascript:alert(1)}{x}")]
    [InlineData(@"\def\a{\a\a}\a")]
    [InlineData("a\n$$\n\n<script>alert(1)</script>\n\n$$\nb")]
    public async Task AFormulaCannotRunAScriptOrNeverEnd(string tex)
    {
        await Assert.ThrowsAnyAsync<DouzeException>(() => RenderAsync($"```math\n{tex}\n```"));
        Assert.DoesNotContain("<script", await RenderAsync(@"$\text{<script>alert(1)</script>}$"));
    }

    [Fact]
    public async Task TheFontIsServedWithItsLicense()
    {
        var files = FormulaRenderer.Files(MathOptions.Default).ToDictionary(x => x.Path.FullName, x => x.Content);
        var css = await files.Single(x => x.Key.EndsWith(".css", StringComparison.Ordinal)).Value.ReadTextAsync(TestContext.Current.CancellationToken);
        var font = System.Text.RegularExpressions.Regex.Match(css, @"url\(""([^""]+)""\)").Groups[1].Value;

        Assert.Equal(3, files.Count);
        Assert.True(files.ContainsKey($"/assets/math/{font}"));
        Assert.True(files.ContainsKey("/assets/math/stix-two-math.LICENSE.txt"));
        Assert.DoesNotContain("http", css);
    }
}
