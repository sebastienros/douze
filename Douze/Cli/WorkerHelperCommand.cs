namespace Douze.Cli;

/// <summary>
/// <c>douze worker-helper [node|python|csharp]</c>: prints the helper of worker command steps for a language:
/// <c>douze-worker.mjs</c>, <c>douze_worker.py</c> or <c>DouzeWorker.cs</c>.
/// </summary>
internal static class WorkerHelperCommand
{
    public const string DefaultLanguage = "node";

    public static readonly IReadOnlyList<string> Languages = ["node", "python", "csharp"];

    public static int Run(string language)
    {
        using var stdout = Console.OpenStandardOutput();
        Write(stdout, language);
        return ExitCodes.Success;
    }

    /// <summary>
    /// Writes the embedded helper of a language.
    /// </summary>
    public static void Write(Stream destination, string language = DefaultLanguage)
    {
        var name = language switch
        {
            "python" => "douze_worker.py",
            "csharp" => "DouzeWorker.cs",
            _ => "douze-worker.mjs",
        };

        using var resource = typeof(WorkerHelperCommand).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The resource '{name}' is missing.");

        resource.CopyTo(destination);
    }
}
