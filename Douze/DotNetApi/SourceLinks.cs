using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;

namespace Douze.DotNetApi;

/// <summary>
/// The urls of the source of the types and members of an assembly, from the Source Link data of its portable PDB,
/// embedded in the assembly or in a file. Without symbols, or symbols without Source Link data, nothing has a url.
/// </summary>
internal sealed class SourceLinks : IDisposable
{
    private static readonly Guid SourceLinkKind = new("CC110556-A091-4D38-9FEC-25AB9A351A6A");
    private static readonly Guid TypeDocumentsKind = new("932E74BC-DBA9-4478-8D46-0F32A7BAB3D3");

    private readonly MetadataReaderProvider? _provider;
    private readonly MetadataReader? _reader;

    // The patterns of the Source Link data (a path, or a prefix that ended with '*'), longest first.
    private readonly List<(string Path, bool Prefix, string Url)> _documents = [];

    // The method that has the code of an async or iterator method, by that method's row.
    private readonly Dictionary<int, MethodDefinitionHandle> _stateMachines = [];

    private readonly PEReader _pe;

    private SourceLinks(PEReader pe, MetadataReaderProvider? provider, string? warning)
    {
        _pe = pe;
        _provider = provider;
        Warning = warning;

        if (provider == null)
        {
            return;
        }

        var reader = provider.GetMetadataReader();
        ReadDocuments(reader);

        if (_documents.Count == 0)
        {
            return;
        }

        _reader = reader;

        foreach (var handle in reader.MethodDebugInformation)
        {
            var kickoff = reader.GetMethodDebugInformation(handle).GetStateMachineKickoffMethod();

            if (!kickoff.IsNil)
            {
                _stateMachines[MetadataTokens.GetRowNumber(kickoff)] = handle.ToDefinitionHandle();
            }
        }
    }

    /// <summary>
    /// Why the symbols are not used, or null.
    /// </summary>
    public string? Warning { get; }

    public static SourceLinks Open(PEReader pe, byte[]? symbols)
    {
        var entries = pe.ReadDebugDirectory();
        MetadataReaderProvider? provider = null;

        try
        {
            if (symbols != null)
            {
                provider = MetadataReaderProvider.FromPortablePdbStream(new MemoryStream(symbols, writable: false));

                // The identifier of the symbols is in the assembly they were compiled with.
                var id = new BlobContentId(provider.GetMetadataReader().DebugMetadataHeader!.Id);

                if (!entries.Any(x => x.Type == DebugDirectoryEntryType.CodeView && pe.ReadCodeViewDebugDirectoryData(x).Guid == id.Guid && x.Stamp == id.Stamp))
                {
                    provider.Dispose();
                    return new SourceLinks(pe, null, "is not of the same build as the assembly");
                }
            }
            else if (entries.FirstOrDefault(x => x.Type == DebugDirectoryEntryType.EmbeddedPortablePdb) is { DataSize: > 0 } embedded)
            {
                provider = pe.ReadEmbeddedPortablePdbDebugDirectoryData(embedded);
            }

            return new SourceLinks(pe, provider, null);
        }
        catch (Exception e) when (e is BadImageFormatException or JsonException or InvalidOperationException)
        {
            provider?.Dispose();
            return new SourceLinks(pe, null, "is not a portable PDB with valid Source Link data");
        }
    }

    /// <summary>
    /// The file a type is declared in: that of its methods, preferably the one named like the type (a partial class),
    /// or the one the compiler recorded for a type without code. No line: the symbols do not have the declaration's.
    /// </summary>
    public string? TypeUrl(TypeDefinitionHandle type, MethodDefinitionHandleCollection methods, string name)
    {
        if (_reader == null)
        {
            return null;
        }

        string? first = null;

        foreach (var method in methods)
        {
            if (Find(method) is { } found && Path(found.Document) is var path && Url(path) is { } url)
            {
                if (System.IO.Path.GetFileNameWithoutExtension(path.Replace('\\', '/')) == name)
                {
                    return Page(url, null);
                }

                first ??= Page(url, null);
            }
        }

        if (first != null)
        {
            return first;
        }

        foreach (var handle in _reader.GetCustomDebugInformation(type))
        {
            var information = _reader.GetCustomDebugInformation(handle);

            if (_reader.GetGuid(information.Kind) != TypeDocumentsKind)
            {
                continue;
            }

            var blob = _reader.GetBlobReader(information.Value);

            if (blob.RemainingBytes > 0 && Url(Path(MetadataTokens.DocumentHandle(blob.ReadCompressedInteger()))) is { } url)
            {
                return Page(url, null);
            }
        }

        return null;
    }

    /// <summary>
    /// The line of the first statement of a method; null for a method without code.
    /// </summary>
    public string? MethodUrl(MethodDefinitionHandle method)
    {
        return _reader != null && !method.IsNil && Find(method) is { } found && Url(Path(found.Document)) is { } url ? Page(url, found.Line) : null;
    }

    private (DocumentHandle Document, int Line)? Find(MethodDefinitionHandle method)
    {
        if (_stateMachines.TryGetValue(MetadataTokens.GetRowNumber(method), out var body))
        {
            method = body;
        }

        // The code of a constructor starts with the initializers of the fields and properties, at their own lines: the
        // constructor's is the last one before it calls the constructor of its base type.
        var call = ConstructorCall(method);
        (DocumentHandle Document, int Line)? found = null;

        foreach (var point in _reader!.GetMethodDebugInformation(method).GetSequencePoints())
        {
            if (point.Offset > call && found != null)
            {
                break;
            }

            if (!point.IsHidden)
            {
                found = (point.Document, point.StartLine);
            }
        }

        return found;
    }

    /// <summary>
    /// The offset at which a constructor of a class calls another one, of its base type or of its own; 0 for other
    /// methods, whose code starts at their first statement.
    /// </summary>
    private int ConstructorCall(MethodDefinitionHandle handle)
    {
        var metadata = _pe.GetMetadataReader();
        var method = metadata.GetMethodDefinition(handle);

        if (!metadata.StringComparer.Equals(method.Name, ".ctor") || method.RelativeVirtualAddress == 0)
        {
            return 0;
        }

        var type = metadata.GetTypeDefinition(method.GetDeclaringType());
        var il = _pe.GetMethodBody(method.RelativeVirtualAddress).GetILReader();

        while (il.RemainingBytes > 0)
        {
            var offset = il.Offset;
            int code = il.ReadByte();

            if (code == 0xFE)
            {
                code = 0xFE00 | il.ReadByte();
            }

            // call <constructor>
            if (code == 0x28)
            {
                var target = MetadataTokens.EntityHandle(il.ReadInt32());

                var (name, owner) = target.Kind switch
                {
                    HandleKind.MethodDefinition when metadata.GetMethodDefinition((MethodDefinitionHandle)target) is var definition => (definition.Name, (EntityHandle)definition.GetDeclaringType()),
                    HandleKind.MemberReference when metadata.GetMemberReference((MemberReferenceHandle)target) is var reference => (reference.Name, reference.Parent),
                    _ => default,
                };

                if (!name.IsNil && metadata.StringComparer.Equals(name, ".ctor") && (owner == type.BaseType || owner == method.GetDeclaringType()))
                {
                    return offset;
                }

                continue;
            }

            var size = code == 0x45 ? il.ReadInt32() * 4 : OperandSize(code);

            if (size > il.RemainingBytes)
            {
                break;
            }

            il.Offset += size;
        }

        return 0;
    }

    /// <summary>
    /// The size of the operand of an instruction (ECMA-335, III).
    /// </summary>
    private static int OperandSize(int code) => code switch
    {
        >= 0x0E and <= 0x13 or 0x1F or >= 0x2B and <= 0x37 or 0xDE or 0xFE12 or 0xFE19 => 1,
        >= 0xFE09 and <= 0xFE0E => 2,
        0x20 or 0x22 or >= 0x27 and <= 0x29 or >= 0x38 and <= 0x44 or >= 0x6F and <= 0x75 or 0x79 or >= 0x7B and <= 0x81
            or 0x8C or 0x8D or 0x8F or >= 0xA3 and <= 0xA5 or 0xC2 or 0xC6 or 0xD0 or 0xDD
            or 0xFE06 or 0xFE07 or 0xFE15 or 0xFE16 or 0xFE1C => 4,
        0x21 or 0x23 => 8,
        _ => 0,
    };

    private string Path(DocumentHandle document) => _reader!.GetString(_reader.GetDocument(document).Name);

    private void ReadDocuments(MetadataReader reader)
    {
        foreach (var handle in reader.GetCustomDebugInformation(EntityHandle.ModuleDefinition))
        {
            var information = reader.GetCustomDebugInformation(handle);

            if (reader.GetGuid(information.Kind) != SourceLinkKind)
            {
                continue;
            }

            using var json = JsonDocument.Parse(reader.GetBlobBytes(information.Value));

            if (!json.RootElement.TryGetProperty("documents", out var documents))
            {
                continue;
            }

            foreach (var property in documents.EnumerateObject())
            {
                if (property.Value.GetString() is { } url)
                {
                    var prefix = property.Name.EndsWith('*');
                    _documents.Add((prefix ? property.Name[..^1] : property.Name, prefix, url));
                }
            }
        }

        _documents.Sort(static (x, y) => y.Path.Length != x.Path.Length ? y.Path.Length.CompareTo(x.Path.Length) : string.CompareOrdinal(x.Path, y.Path));
    }

    private string? Url(string path)
    {
        foreach (var document in _documents)
        {
            if (!document.Prefix)
            {
                if (string.Equals(document.Path, path, StringComparison.OrdinalIgnoreCase))
                {
                    return document.Url;
                }
            }
            else if (path.StartsWith(document.Path, StringComparison.OrdinalIgnoreCase))
            {
                var rest = string.Join('/', path[document.Path.Length..].Split('/', '\\').Select(Uri.EscapeDataString));
                return document.Url.Replace("*", rest, StringComparison.Ordinal);
            }
        }

        return null;
    }

    /// <summary>
    /// The page of a file on its host rather than its raw content, at a line, for the hosts whose urls are known; the
    /// url of the Source Link data otherwise. Null when it is not a web address.
    /// </summary>
    internal static string? Page(string url, int? line)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        {
            return null;
        }

        var anchor = line is { } number ? "#L" + number : "";

        if (uri.Host == "raw.githubusercontent.com" && uri.AbsolutePath.Split('/', 5) is { Length: 5 } parts)
        {
            return $"https://github.com/{parts[1]}/{parts[2]}/blob/{parts[3]}/{parts[4]}{anchor}";
        }

        if (uri.AbsolutePath.Contains("/-/raw/", StringComparison.Ordinal))
        {
            return url.Replace("/-/raw/", "/-/blob/", StringComparison.Ordinal) + anchor;
        }

        return url;
    }

    public void Dispose() => _provider?.Dispose();
}
