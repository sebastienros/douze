using System.Xml.Linq;
using Douze.Nodes;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: parse</c>. Parses the content of a data file (YAML, JSON, XML, TOML, CSV, TSV) into its metadata under <c>with.as</c>
/// (default <c>data</c>), and keeps the content.
/// </summary>
internal sealed class ParseStep : Step, IMapStep
{
    private static readonly GlobSet DataFiles = GlobSet.Parse(["**/*.{json,yml,yaml,xml,toml,csv,tsv}"]);

    private readonly string _as;

    public ParseStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(definition, "as");
        _as = options.GetString("as", "data")!;
    }

    public override StepShape NativeShape => StepShape.Map;

    public override GlobSet DefaultMatch => DataFiles;

    public async ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        var value = await ParseAsync(file, ct);
        var metadata = file.Metadata.With(own => own[_as] = value);

        return FileList.Of(file.With(Name, metadata: metadata));
    }

    internal static async ValueTask<Node?> ParseAsync(VirtualFile file, CancellationToken ct)
    {
        var extension = file.Path.GetExtensionWithDot().ToLowerInvariant();

        if (extension is ".yml" or ".yaml")
        {
            using var bytes = await file.Content.RentBytesAsync(ct);
            return YamlHelper.ParseFile(bytes.Memory);
        }

        if (extension == ".json")
        {
            using var bytes = await file.Content.RentBytesAsync(ct);
            return JsonHelper.Parse(bytes.Memory.Span);
        }

        if (extension == ".xml")
        {
            await using var stream = await file.Content.OpenReadAsync(ct);
            return XmlHelper.Convert(await XDocument.LoadAsync(stream, LoadOptions.None, ct));
        }

        if (extension == ".toml")
        {
            using var bytes = await file.Content.RentBytesAsync(ct);
            return TomlHelper.ParseFile(bytes.Memory);
        }

        if (extension == ".csv")
        {
            using var bytes = await file.Content.RentBytesAsync(ct);
            return CsvHelper.ParseFile(bytes.Memory, separator: ',');
        }

        if (extension == ".tsv")
        {
            using var bytes = await file.Content.RentBytesAsync(ct);
            return CsvHelper.ParseFile(bytes.Memory, separator: '\t');
        }

        throw new DouzeException($"unsupported data file '{file.Path}': use .yml, .yaml, .json, .xml, .toml, .csv or .tsv");
    }
}
