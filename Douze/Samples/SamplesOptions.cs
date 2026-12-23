using System.Collections.Frozen;
using System.Collections.Immutable;
using Douze.Workflow;

namespace Douze.Samples;

/// <summary>
/// What <c>douze test</c> does with a sample: run it, only check that it compiles, or nothing.
/// </summary>
internal enum SampleAction { Run, Check, Skip }

/// <summary>
/// The <c>samples</c> section of <c>douze.yml</c>: how <c>douze test</c> runs the code samples of the pages. A build
/// never runs them; it only leaves out the hidden lines (<see cref="SampleLanguage.Hide"/>).
/// </summary>
/// <param name="Pages">The Markdown files whose samples run, or null for those of the content folder.</param>
/// <param name="Timeout">How long a sample may run.</param>
/// <param name="Sources">Globs of the files the samples use, relative to the source folder (<c>..</c> allowed): a sample
/// runs again when one of them changes.</param>
/// <param name="Languages">The languages that run, by fence language. No other sample ever runs.</param>
internal sealed record SamplesOptions(GlobSet? Pages, TimeSpan Timeout, ImmutableArray<string> Sources, ImmutableSortedDictionary<string, SampleLanguage> Languages)
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(1);

    public static readonly SamplesOptions Default = new(null, DefaultTimeout, [], ImmutableSortedDictionary.Create<string, SampleLanguage>(StringComparer.Ordinal));

    private static readonly FrozenDictionary<string, string> Extensions = new Dictionary<string, string>
    {
        ["csharp"] = "cs",
        ["c#"] = "cs",
        ["fsharp"] = "fs",
        ["python"] = "py",
        ["javascript"] = "js",
        ["typescript"] = "ts",
        ["bash"] = "sh",
        ["shell"] = "sh",
        ["zsh"] = "sh",
        ["powershell"] = "ps1",
        ["pwsh"] = "ps1",
        ["ruby"] = "rb",
        ["rust"] = "rs",
        ["perl"] = "pl",
        ["kotlin"] = "kt",
        ["elixir"] = "exs",
        ["markdown"] = "md",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>
    /// The name of the file a sample is written to when <c>file</c> is not set: <c>sample.py</c> for <c>python</c>.
    /// </summary>
    public static string DefaultFile(string language) => "sample." + Extensions.GetValueOrDefault(language, language);
}

/// <summary>
/// How the samples of a fence language run.
/// </summary>
/// <param name="Run">The command that runs a sample, or null.</param>
/// <param name="Check">The command that compiles or checks a sample without running it, or null.</param>
/// <param name="Default">What happens to a fence that does not say.</param>
/// <param name="File">The name of the file a sample is written to.</param>
/// <param name="Hide">What the lines that run but are not on the page start with, or null.</param>
/// <param name="Timeout">How long a sample may run, or null for <see cref="SamplesOptions.Timeout"/>.</param>
internal sealed record SampleLanguage(string? Run, string? Check, SampleAction Default, string File, string? Hide, TimeSpan? Timeout)
{
    /// <summary>
    /// The command line of an action. In it, <c>{file}</c> is the sample's file, <c>{files}</c> the files of several
    /// samples (<see cref="IsBatch"/>) and <c>{source}</c> the source folder.
    /// </summary>
    public string? Command(SampleAction action) => action == SampleAction.Run ? Run : Check;

    public static bool IsBatch(string command) => command.Contains("{files}", StringComparison.Ordinal);
}

/// <summary>
/// The hidden lines of samples: a line that starts with the language's prefix, after its indentation, runs without the
/// prefix (and one space after it) and is not on the page.
/// </summary>
internal static class HiddenLines
{
    public static bool IsHidden(ReadOnlySpan<char> line, string prefix) => line.TrimStart(" \t").StartsWith(prefix, StringComparison.Ordinal);

    /// <summary>
    /// The line as it runs.
    /// </summary>
    public static string Reveal(string line, string prefix)
    {
        if (!IsHidden(line, prefix))
        {
            return line;
        }

        var indentation = line.Length - line.AsSpan().TrimStart(" \t").Length;
        var rest = line.AsSpan(indentation + prefix.Length);
        return string.Concat(line.AsSpan(0, indentation), rest.StartsWith(' ') ? rest[1..] : rest);
    }
}
