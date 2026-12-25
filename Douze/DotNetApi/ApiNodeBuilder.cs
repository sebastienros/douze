using System.Collections.Concurrent;
using System.Text;
using System.Xml.Linq;
using Douze.Nodes;
using Douze.Workflow;

namespace Douze.DotNetApi;

/// <summary>
/// Turns the assemblies read by <see cref="AssemblyReader"/> and their documentation into the data templates read:
/// namespaces, types and members with their urls, signatures, type references (with HTML that links each type to its
/// page) and documentation as HTML. The urls are made from the documentation comment IDs: <c>{url}{slug}/</c>, slugs in
/// lowercase and unique, <c>`</c> written <c>-</c> (<c>contoso.widgets.list-1</c>).
/// </summary>
internal sealed class ApiNodeBuilder
{
    /// <summary>
    /// The documentation of another library: the types whose namespace is <paramref name="Prefix"/> or under it link
    /// to <paramref name="Pattern"/>, where <c>{slug}</c> is their slug (<c>system.string.join</c>) and <c>{name}</c>
    /// their ID without its kind and its parameters (<c>System.String.Join</c>).
    /// </summary>
    public sealed record ExternalDocs(string Prefix, string Pattern);

    public static readonly IReadOnlyList<ExternalDocs> DefaultExternal =
    [
        new("System", "https://learn.microsoft.com/dotnet/api/{slug}"),
        new("Microsoft", "https://learn.microsoft.com/dotnet/api/{slug}"),
    ];

    private static readonly string[] KindOrder = ["constructor", "property", "method", "event", "field", "operator"];

    private readonly string _url;
    private readonly bool _memberPages;
    private readonly IReadOnlyList<ExternalDocs> _external;
    private readonly ExcludedNames _excluded;
    private readonly DocSet _docs;
    private readonly DocHtml _html;

    private readonly Dictionary<string, ApiType> _types = new(StringComparer.Ordinal);

    // The types that are left out: they and their members have no url, and what derives from them still has their bases and
    // comments.
    private readonly Dictionary<string, ApiType> _excludedTypes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ApiMember> _members = new(StringComparer.Ordinal);
    private readonly HashSet<string> _defined = new(StringComparer.Ordinal);

    // The namespaces that the assemblies use from others.
    private readonly HashSet<string> _otherNamespaces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _urls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _anchors = new(StringComparer.Ordinal);
    private readonly HashSet<string> _slugs = new(StringComparer.Ordinal);

    // The nodes that many types and members share, made by the types that are built in parallel.
    private readonly ConcurrentDictionary<string, Node> _typeRefs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<ApiMember, NodeObject> _memberRefs = new();
    private readonly ConcurrentDictionary<string, NodeArray> _modifiers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<ApiMember, NodeObject> _extensionRefs = new();

    // The IDs of the comments that are shown: of a type or a member, and what it inherits.
    private readonly ConcurrentDictionary<string, bool> _comments = new(StringComparer.Ordinal);

    // Most lists are empty: nodes are not changed once published, so one serves them all.
    private static readonly NodeArray Empty = new();

    // The extension methods of the assemblies by the ID of the type they extend.
    private readonly Dictionary<string, List<ApiMember>> _extensions = new(StringComparer.Ordinal);
    private ILookup<string, ApiType> _implementations = Enumerable.Empty<ApiType>().ToLookup(x => x.Id);

    public ApiNodeBuilder(string url, bool memberPages, IReadOnlyList<ExternalDocs> external, ExcludedNames excluded, DocSet docs)
    {
        _url = url;
        _memberPages = memberPages;
        _external = external;
        _excluded = excluded;
        _docs = docs;
        _html = new DocHtml(ResolveCref);
    }

    /// <summary>
    /// What happened that the build should say: a type defined twice, a comment that is lost or that references nothing.
    /// </summary>
    public List<string> Warnings { get; } = [];

    /// <param name="assemblies">The assemblies, sorted by name.</param>
    /// <param name="maxDegreeOfParallelism">How many types are turned into nodes, and hashed, at once.</param>
    /// <param name="ct">Cancels the build.</param>
    public NodeObject Build(IReadOnlyList<ApiAssembly> assemblies, int maxDegreeOfParallelism = 1, CancellationToken ct = default)
    {
        foreach (var assembly in assemblies)
        {
            _defined.UnionWith(assembly.DefinedTypes);

            foreach (var type in assembly.Types)
            {
                if (_excluded.Contains(type.Ref.MetadataName))
                {
                    _excludedTypes.TryAdd(type.Id, type);

                    foreach (var member in type.Members)
                    {
                        _members.TryAdd(member.Id, member);
                    }
                }
                else if (!_types.TryAdd(type.Id, type))
                {
                    Warnings.Add($"the type '{type.FullName}' is defined by both '{_types[type.Id].Assembly.Path}' and '{assembly.Path}': the first one is documented");

                    // The members of the second one exist, without a page.
                    _types[type.Id].HiddenMembers.UnionWith(type.HiddenMembers.Concat(type.Members.Select(x => MemberName(x.Id))));
                }
            }
        }

        var names = assemblies.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _otherNamespaces.UnionWith(assemblies.SelectMany(x => x.UsedNamespaces).Where(x => !names.Contains(x.Assembly)).Select(x => x.Namespace));

        var types = _types.Values.OrderBy(x => x.Id, StringComparer.Ordinal).ToList();
        var namespaces = types.GroupBy(x => x.Namespace, StringComparer.Ordinal).OrderBy(x => x.Key, StringComparer.Ordinal).ToList();

        // Urls first: the documentation of any item links to any other.
        foreach (var ns in namespaces)
        {
            _urls["N:" + ns.Key] = _url + Unique(ns.Key.Length == 0 ? "global" : Slug(ns.Key)) + "/";
        }

        var groupsByType = new Dictionary<ApiType, List<List<ApiMember>>>();

        foreach (var type in types)
        {
            var typeSlug = Unique(Slug(type.Ref.MetadataName));
            var typeUrl = _url + typeSlug + "/";
            _urls[type.Id] = typeUrl;

            var groups = Sort(type.Members).GroupBy(x => x.MetadataName, StringComparer.Ordinal).Select(x => x.ToList()).ToList();
            groupsByType[type] = groups;
            var pageAnchors = new HashSet<string>(StringComparer.Ordinal);

            // The values of an enum are anchors of its page.
            var memberPages = _memberPages && type.Kind != "enum";

            foreach (var group in groups)
            {
                var nameSlug = MemberSlug(group[0].MetadataName);
                string? groupUrl = null;

                if (memberPages)
                {
                    groupUrl = _url + Unique(typeSlug + "." + nameSlug) + "/";
                    pageAnchors = new HashSet<string>(StringComparer.Ordinal);
                }

                foreach (var member in group)
                {
                    _members.TryAdd(member.Id, member);
                    var anchorBase = nameSlug.TrimStart('-');

                    if (group.Count > 1 && member.ParametersId.Length > 0)
                    {
                        anchorBase += "-" + Slug(member.ParametersId.Trim('(', ')').Replace(',', '-'));
                    }

                    var anchor = UniqueIn(pageAnchors, anchorBase);
                    _anchors[member.Id] = anchor;
                    _urls[member.Id] = (groupUrl ?? typeUrl) + "#" + anchor;
                }

                _urls[GroupKey(group[0])] = groupUrl ?? _urls[group[0].Id];
            }
        }

        FindExtensionMethods(types);

        // The types that implement each interface, by its ID.
        _implementations = types.Where(x => x.Kind != "interface")
            .SelectMany(x => x.Interfaces.Select(i => i.LinkTarget?.DefinitionId).OfType<string>().Distinct(StringComparer.Ordinal).Select(id => (Id: id, Type: x)))
            .ToLookup(x => x.Id, x => x.Type, StringComparer.Ordinal);

        // The types derived from each type, by its ID.
        var derived = types.Where(x => x.BaseType?.LinkTarget != null).ToLookup(x => x.BaseType!.LinkTarget!.DefinitionId, StringComparer.Ordinal);
        var typeNodes = new Dictionary<ApiType, NodeObject>();
        var allTypes = new NodeArray();
        var allGroups = new NodeArray();
        var ids = new NodeObject();

        // Everything a node is made from is read only by now: the types are independent.
        var built = new TypeNodes[types.Count];

        Parallel.For(0, types.Count, new ParallelOptions { MaxDegreeOfParallelism = maxDegreeOfParallelism, CancellationToken = ct }, i =>
        {
            built[i] = TypeNode(types[i], derived[types[i].Id], groupsByType[types[i]]);
            NodeHash.Of(built[i].Node);
        });

        for (var i = 0; i < built.Length; i++)
        {
            var (node, groups, members) = built[i];
            typeNodes[types[i]] = node;
            allTypes.Add(node);
            ids[types[i].Id] = node;

            foreach (var group in groups)
            {
                allGroups.Add(group);
            }

            foreach (var (id, member) in members)
            {
                ids[id] = member;
            }
        }

        var namespaceNodes = new NodeArray();

        foreach (var ns in namespaces)
        {
            var nsTypes = new NodeArray();

            foreach (var type in ns.OrderBy(x => x.DisplayName, StringComparer.Ordinal).ThenBy(x => x.Id, StringComparer.Ordinal))
            {
                nsTypes.Add(typeNodes[type]);
            }

            var name = ns.Key;
            var node = new NodeObject
            {
                ["kind"] = "namespace",
                ["id"] = "N:" + name,
                ["name"] = name,
                ["title"] = (name.Length == 0 ? "Global" : name) + " namespace",
                ["url"] = _urls["N:" + name],
                ["assemblies"] = Strings(ns.Select(x => x.Assembly.Name).Distinct().Order(StringComparer.Ordinal)),
                ["types"] = nsTypes,
            };

            // A namespace is documented by a comment of its own, or by the class NamespaceDoc in it.
            var doc = Comment("N:" + name) ?? Comment("T:" + (name.Length == 0 ? "" : name + ".") + "NamespaceDoc");
            Set(node, "summary", _html.Render(doc?.Element("summary")));
            Set(node, "remarks", _html.Render(doc?.Element("remarks")));
            namespaceNodes.Add(node);
            ids["N:" + name] = node;
        }

        CheckComments();

        var assemblyNodes = new NodeArray();

        foreach (var assembly in assemblies)
        {
            var node = new NodeObject
            {
                ["name"] = assembly.Name,
                ["version"] = assembly.Version,
                ["namespaces"] = Strings(assembly.Types.Where(x => !_excludedTypes.ContainsKey(x.Id)).Select(x => x.Namespace).Distinct().Order(StringComparer.Ordinal)),
            };

            Set(node, "informationalVersion", assembly.InformationalVersion);
            Set(node, "targetFramework", assembly.TargetFramework);
            assemblyNodes.Add(node);
        }

        return new NodeObject
        {
            ["url"] = _url,
            ["assemblies"] = assemblyNodes,
            ["namespaces"] = namespaceNodes,
            ["types"] = allTypes,
            ["members"] = allGroups,
            ["ids"] = ids,
        };
    }

    private static IEnumerable<ApiMember> Sort(IEnumerable<ApiMember> members)
    {
        return members
            .OrderBy(x => Array.IndexOf(KindOrder, x.Kind))
            .ThenBy(x => x.ExplicitInterface != null)
            .ThenBy(x => x.Name, StringComparer.Ordinal)
            .ThenBy(x => x.Parameters.Count)
            .ThenBy(x => x.Id, StringComparer.Ordinal);
    }

    private static string GroupKey(ApiMember member) => "O:" + member.DeclaringType.Id[2..] + "." + member.MetadataName;

    private sealed record TypeNodes(NodeObject Node, List<NodeObject> Groups, List<(string Id, NodeObject Node)> Members);

    private TypeNodes TypeNode(ApiType type, IEnumerable<ApiType> derivedTypes, List<List<ApiMember>> groups)
    {
        var allGroups = new List<NodeObject>();
        var members = new List<(string Id, NodeObject Node)>(type.Members.Count);
        var doc = Comment(type.Id);

        var node = new NodeObject(capacity: 40)
        {
            ["kind"] = type.Kind,
            ["id"] = type.Id,
            ["name"] = type.Name,
            ["displayName"] = type.DisplayName,
            ["fullName"] = type.FullName,
            ["title"] = type.DisplayName + " " + type.Kind,
            ["namespace"] = type.Namespace,
            ["namespaceUrl"] = _urls["N:" + type.Namespace],
            ["assembly"] = type.Assembly.Name,
            ["url"] = _urls[type.Id],
            ["accessibility"] = type.Accessibility,
            ["modifiers"] = Modifiers(type.Modifiers),
            ["signature"] = type.Signature.ToString(),
            ["signatureHtml"] = type.Signature.ToHtml(x => Url(x.DefinitionId)),
            ["interfaces"] = TypeRefs(type.Interfaces),
            ["inheritance"] = TypeRefs(Inheritance(type)),
            ["derivedTypes"] = TypeRefs(derivedTypes.Select(x => DeclaredRef(x))),
            ["nestedTypes"] = TypeRefs(type.NestedTypes.Where(x => !_excludedTypes.ContainsKey(x.Id)).OrderBy(x => x.Name, StringComparer.Ordinal).Select(x => DeclaredRef(x))),
            ["typeParameters"] = TypeParameters(type.TypeParameters, doc),
        };

        if (type.DeclaringType != null)
        {
            node["declaringType"] = TypeRef(type.DeclaringType.Ref);
        }

        if (type.BaseType != null)
        {
            node["baseType"] = TypeRef(type.BaseType);
        }

        if (type.UnderlyingType != null)
        {
            node["underlyingType"] = TypeRef(type.UnderlyingType);
        }

        if (type.Kind == "delegate")
        {
            node["parameters"] = Parameters(type.Parameters, doc);

            if (type.ReturnType != null)
            {
                node["returns"] = Returns(type.ReturnType, null, doc);
            }
        }

        if (type.Kind == "interface")
        {
            node["implementations"] = TypeRefs(_implementations[type.Id].Select(x => DeclaredRef(x)));
        }

        node["inheritedMembers"] = InheritedMembers(type);
        node["extensionMethods"] = ExtensionMethods(type);
        Set(node, "sourceUrl", type.SourceUrl);
        Obsolete(node, type.Obsolete);
        Documentation(node, doc);

        var lists = KindOrder.ToDictionary(x => x, _ => new NodeArray(), StringComparer.Ordinal);

        foreach (var group in groups)
        {
            var overloads = new NodeArray();
            var first = group[0];
            var title = GroupTitle(first);

            foreach (var member in group)
            {
                var memberNode = MemberNode(member, title);
                lists[member.Kind].Add(memberNode);
                overloads.Add(memberNode);
                members.Add((member.Id, memberNode));
            }

            if (type.Kind == "enum")
            {
                continue;
            }

            allGroups.Add(new NodeObject
            {
                ["kind"] = first.Kind,
                ["name"] = GroupName(first),
                ["title"] = title,
                ["url"] = _urls[GroupKey(first)],
                ["type"] = TypeRef(type.Ref),
                ["overloads"] = overloads,
            });
        }

        node["constructors"] = OrEmpty(lists["constructor"]);
        node["properties"] = OrEmpty(lists["property"]);
        node["methods"] = OrEmpty(lists["method"]);
        node["events"] = OrEmpty(lists["event"]);
        node["fields"] = OrEmpty(lists["field"]);
        node["operators"] = OrEmpty(lists["operator"]);

        return new TypeNodes(node, allGroups, members);
    }

    private NodeObject MemberNode(ApiMember member, string title)
    {
        var doc = Comment(member.Id);

        var node = new NodeObject(capacity: 22)
        {
            ["kind"] = member.Kind,
            ["id"] = member.Id,
            ["name"] = member.Name,
            ["displayName"] = member.DisplayName,
            ["title"] = title,
            ["url"] = _urls[member.Id],
            ["anchor"] = _anchors[member.Id],
            ["accessibility"] = member.Accessibility,
            ["modifiers"] = Modifiers(member.Modifiers),
            ["signature"] = member.Signature.ToString(),
            ["signatureHtml"] = member.Signature.ToHtml(x => Url(x.DefinitionId)),
            ["declaringType"] = TypeRef(member.DeclaringType.Ref),
            ["typeParameters"] = TypeParameters(member.TypeParameters, doc),
            ["parameters"] = Parameters(member.Parameters, doc),
        };

        if (member.Kind is "method" or "operator")
        {
            if (member.Type != null)
            {
                node["returns"] = Returns(member.Type, member.ReturnModifier, doc);
            }
        }
        else if (member.Type != null)
        {
            node["type"] = TypeRef(member.Type);
        }

        Set(node, "value", member.Value);

        if (member.IsExtension)
        {
            node["isExtension"] = NodeValue.Create(true);
        }

        if (member.IsOverride)
        {
            node["isOverride"] = NodeValue.Create(true);
        }

        if (member.ExplicitInterface != null)
        {
            node["isExplicit"] = NodeValue.Create(true);
            node["explicitInterface"] = TypeRef(member.ExplicitInterface);
        }

        Set(node, "sourceUrl", member.SourceUrl);
        Obsolete(node, member.Obsolete);
        Documentation(node, doc);

        // The <value> of a property.
        Set(node, "valueDescription", _html.Render(doc?.Element("value")));

        return node;
    }

    private void Documentation(NodeObject node, XElement? doc)
    {
        Set(node, "summary", _html.Render(doc?.Element("summary")));
        Set(node, "remarks", _html.Render(doc?.Element("remarks")));

        if (doc?.Elements("example").Select(_html.Render).Where(x => x != null).ToList() is { Count: > 0 } examples)
        {
            node["example"] = string.Join("\n", examples);
        }

        var exceptions = new NodeArray();

        foreach (var exception in doc?.Elements("exception") ?? [])
        {
            if ((string?)exception.Attribute("cref") is not { Length: > 0 } cref)
            {
                continue;
            }

            var item = new NodeObject(capacity: 2) { ["type"] = Link(cref) };
            Set(item, "description", _html.Render(exception));
            exceptions.Add(item);
        }

        node["exceptions"] = OrEmpty(exceptions);

        var seeAlso = new NodeArray();

        foreach (var element in doc?.Elements("seealso") ?? [])
        {
            if ((string?)element.Attribute("cref") is { Length: > 0 } cref)
            {
                seeAlso.Add(Link(cref));
            }
            else if ((string?)element.Attribute("href") is { Length: > 0 } href)
            {
                var text = _html.Render(element) ?? System.Net.WebUtility.HtmlEncode(href);
                seeAlso.Add(new NodeObject
                {
                    ["name"] = string.Concat(element.Nodes().OfType<XText>().Select(x => x.Value)).Trim() is { Length: > 0 } plain ? plain : href,
                    ["url"] = href,
                    ["html"] = $"<a href=\"{System.Net.WebUtility.HtmlEncode(href)}\">{text}</a>",
                });
            }
        }

        node["seeAlso"] = OrEmpty(seeAlso);
    }

    private NodeObject Link(string cref)
    {
        var (text, url) = ResolveCref(cref);
        var encoded = System.Net.WebUtility.HtmlEncode(text);
        var node = new NodeObject
        {
            ["name"] = text,
            ["id"] = cref,
            ["html"] = url == null ? encoded : $"<a href=\"{System.Net.WebUtility.HtmlEncode(url)}\">{encoded}</a>",
        };

        Set(node, "url", url);
        return node;
    }

    private NodeArray Parameters(List<ApiParameter> parameters, XElement? doc)
    {
        var array = new NodeArray();

        foreach (var parameter in parameters)
        {
            var node = new NodeObject
            {
                ["name"] = parameter.Name,
                ["type"] = TypeRef(parameter.Type),
            };

            Set(node, "modifier", parameter.Modifier);
            Set(node, "defaultValue", parameter.DefaultValue);
            Set(node, "description", _html.Render(doc?.Elements("param").FirstOrDefault(x => (string?)x.Attribute("name") == parameter.Name)));
            array.Add(node);
        }

        return OrEmpty(array);
    }

    private NodeObject Returns(ApiTypeRef type, string? modifier, XElement? doc)
    {
        var node = new NodeObject(capacity: 2) { ["type"] = TypeRef(type) };
        Set(node, "modifier", modifier);
        Set(node, "description", _html.Render(doc?.Element("returns")));
        return node;
    }

    private NodeArray TypeParameters(List<ApiGenericParameter> parameters, XElement? doc)
    {
        var array = new NodeArray();

        foreach (var parameter in parameters)
        {
            var node = new NodeObject { ["name"] = parameter.Name };
            Set(node, "variance", parameter.Variance);

            if (parameter.Constraints.Count > 0)
            {
                node["constraints"] = string.Join(", ", parameter.Constraints.Select(x => x.Text));
                node["constraintsHtml"] = string.Join(", ", parameter.Constraints.Select(ConstraintHtml));
            }

            Set(node, "description", _html.Render(doc?.Elements("typeparam").FirstOrDefault(x => (string?)x.Attribute("name") == parameter.Name)));
            array.Add(node);
        }

        return OrEmpty(array);
    }

    private string ConstraintHtml(ApiConstraint constraint)
    {
        if (constraint.Type == null)
        {
            return System.Net.WebUtility.HtmlEncode(constraint.Text);
        }

        var html = new CSharpWriter { Links = x => Url(x.DefinitionId) };
        html.Write(constraint.Type);
        return html.ToString();
    }

    /// <summary>
    /// The members a type inherits from the types of the assemblies: of its base types, the closest first, or of the
    /// interfaces an interface extends; without those it overrides or hides.
    /// </summary>
    private NodeArray InheritedMembers(ApiType type)
    {
        var result = new NodeArray();

        if (type.Kind is "enum" or "delegate" || type.Modifiers.Contains("static"))
        {
            return result;
        }

        var (bases, interfaces) = Ancestors(type);
        var seen = new HashSet<string>(type.Members.Select(Key), StringComparer.Ordinal);

        // The parameters of a member of a generic base type are written with its type parameters, and those of its
        // override with the arguments: such an override is known by its name and the number of its parameters.
        var overridden = new HashSet<(string, int)>(type.Members.Where(x => x.IsOverride).Select(x => (x.InheritedName, x.Parameters.Count)));

        foreach (var ancestor in type.Kind == "interface" ? interfaces : bases)
        {
            if (!_types.TryGetValue(ancestor.DefinitionId, out var local))
            {
                continue;
            }

            var members = new NodeArray();

            foreach (var member in Sort(local.Members))
            {
                if (member.Kind is "constructor" or "operator" || member.ExplicitInterface != null || type.IsSealed && member.Accessibility != "public" || member.ParametersId.Contains('`') && overridden.Contains((member.InheritedName, member.Parameters.Count)) || !seen.Add(Key(member)))
                {
                    continue;
                }

                members.Add(MemberRef(member));
            }

            overridden.UnionWith(local.Members.Where(x => x.IsOverride).Select(x => (x.InheritedName, x.Parameters.Count)));

            if (members.Count > 0)
            {
                result.Add(new NodeObject { ["type"] = TypeRef(DeclaredRef(local)), ["members"] = members });
            }
        }

        return OrEmpty(result);

        static string Key(ApiMember member) => member.InheritedName + member.ParametersId;
    }

    /// <summary>
    /// The extension methods of the assemblies whose <c>this</c> parameter is the type, a base type or an interface of
    /// it, or a type parameter constrained to one.
    /// </summary>
    private NodeArray ExtensionMethods(ApiType type)
    {
        var result = new NodeArray();

        if (_extensions.Count == 0 || type.Modifiers.Contains("static"))
        {
            return result;
        }

        var (bases, interfaces) = Ancestors(type);
        var ids = new List<string> { type.Id };
        ids.AddRange(bases.Concat(interfaces).Select(x => x.DefinitionId));

        foreach (var member in Sort(ids.SelectMany(x => _extensions.GetValueOrDefault(x) ?? []).Distinct()))
        {
            result.Add(_extensionRefs.GetOrAdd(member, x =>
            {
                var node = MemberRef(x).ShallowClone();
                node["declaringType"] = TypeRef(x.DeclaringType.Ref);
                Set(node, "summary", _html.Render(Comment(x.Id)?.Element("summary")));
                return node;
            }));
        }

        return OrEmpty(result);
    }

    private void FindExtensionMethods(IEnumerable<ApiType> types)
    {
        foreach (var member in types.SelectMany(x => x.Members).Where(x => x.IsExtension && x.Parameters.Count > 0))
        {
            var receiver = member.Parameters[0].Type is NullableTypeRef nullable ? nullable.Element : member.Parameters[0].Type;

            IEnumerable<ApiTypeRef?> targets = receiver switch
            {
                NamedTypeRef => [receiver],
                GenericParameterRef { IsMethod: true } parameter => member.TypeParameters.FirstOrDefault(x => x.Name == parameter.Name)?.Constraints.Select(x => x.Type) ?? [],
                _ => [],
            };

            foreach (var id in targets.OfType<NamedTypeRef>().Select(x => x.DefinitionId).Distinct(StringComparer.Ordinal))
            {
                if (!_extensions.TryGetValue(id, out var members))
                {
                    _extensions[id] = members = [];
                }

                members.Add(member);
            }
        }
    }

    /// <summary>
    /// A member on the page of another type: what a link to it needs.
    /// </summary>
    private NodeObject MemberRef(ApiMember member)
    {
        return _memberRefs.GetOrAdd(member, x => new NodeObject
        {
            ["kind"] = x.Kind,
            ["id"] = x.Id,
            ["name"] = x.Name,
            ["displayName"] = x.DisplayName,
            ["url"] = _urls[x.Id],
        });
    }

    private static void Obsolete(NodeObject node, string? obsolete)
    {
        if (obsolete != null)
        {
            node["obsolete"] = new NodeObject { ["message"] = obsolete };
        }
    }

    /// <summary>
    /// The base types of a class from <c>object</c> to its direct base, as far as the assemblies tell; the fixed chain
    /// of a struct, an enum or a delegate.
    /// </summary>
    private List<ApiTypeRef> Inheritance(ApiType type)
    {
        var chain = new List<ApiTypeRef>();
        var objectType = NamedTypeRef.Create("System", "Object");

        switch (type.Kind)
        {
            case "interface":
                return chain;
            case "struct" or "record struct":
                return [objectType, NamedTypeRef.Create("System", "ValueType")];
            case "enum":
                return [objectType, NamedTypeRef.Create("System", "ValueType"), NamedTypeRef.Create("System", "Enum")];
            case "delegate":
                return [objectType, NamedTypeRef.Create("System", "Delegate"), NamedTypeRef.Create("System", "MulticastDelegate")];
        }

        var visited = new HashSet<string>(StringComparer.Ordinal);

        for (var current = type.BaseType; current != null;)
        {
            chain.Insert(0, current);

            if (current.LinkTarget is not { } target || !visited.Add(target.DefinitionId) || FindType(target.DefinitionId) is not { } local)
            {
                break;
            }

            current = local.BaseType;
        }

        if (!type.Ref.Is("System", "Object") && (chain.Count == 0 || chain[0] is not NamedTypeRef first || !first.Is("System", "Object")))
        {
            chain.Insert(0, objectType);
        }

        return chain;
    }

    /// <summary>
    /// The comment of a type or a member with <c>&lt;inheritdoc/&gt;</c> resolved, to be shown.
    /// </summary>
    private XElement? Comment(string id) => _docs.Resolve(id, Inherited, x => _comments.TryAdd(x, true));

    /// <summary>
    /// Warns about the comments that are lost, and about the references of the shown ones that lead nowhere, with the file
    /// and the member to correct: a comment that others inherit is reported once, where it is written, and one of another
    /// library is not.
    /// </summary>
    private void CheckComments()
    {
        var warnings = new List<(string Id, string Text)>();

        foreach (var (id, path) in _docs.Malformed)
        {
            if (_urls.ContainsKey(id) && !_docs.Contains(id))
            {
                warnings.Add((id, $"'{path}': the comment of '{id[2..]}' is not well-formed XML, and the compiler left it out"));
            }
        }

        foreach (var id in _comments.Keys)
        {
            if (_docs.PathOf(id) is not { } path)
            {
                continue;
            }

            var comment = _docs.Find(id)!;

            void Warn(string text) => warnings.Add((id, $"'{path}': the comment of '{id[2..]}' {text}"));

            if ((string?)comment.Element("inheritdoc")?.Attribute("cref") is { Length: > 0 } source && !_docs.Contains(source))
            {
                Warn(source.StartsWith("!:", StringComparison.Ordinal)
                    ? $"inherits the comment of '{source[2..]}', which the compiler could not resolve"
                    : $"inherits the comment of '{WithoutKind(source)}', which no XML documentation file has");
            }

            var crefs = comment.Descendants().Where(x => x.Name.LocalName is "see" or "seealso" or "exception").Select(x => (string?)x.Attribute("cref"));

            foreach (var cref in crefs.OfType<string>().Where(x => x.Length > 0).Distinct(StringComparer.Ordinal))
            {
                if (WhyNowhere(cref) is { } reason)
                {
                    Warn($"references '{WithoutKind(cref)}', {reason}: it is written without a link");
                }
            }
        }

        // A type, then its members.
        Warnings.AddRange(warnings.OrderBy(x => x.Id[2..], StringComparer.Ordinal).ThenBy(x => x.Id, StringComparer.Ordinal).Select(x => x.Text));

        static string WithoutKind(string cref) => cref.Length > 2 && cref[1] == ':' ? cref[2..] : cref;
    }

    /// <summary>
    /// Why a reference leads nowhere, or null when it links to a page or names what has none.
    /// </summary>
    private string? WhyNowhere(string cref)
    {
        if (cref.StartsWith("!:", StringComparison.Ordinal))
        {
            return "which the compiler could not resolve";
        }

        if (cref.Length < 3 || cref[1] != ':')
        {
            return "which is not a documentation comment ID";
        }

        return Url(cref) == null && IsMissing(cref) ? "which is not in the assemblies" : null;
    }

    /// <summary>
    /// Whether the assemblies have the namespace or the type that an ID without a url is under, and not what it names.
    /// What they have but do not make public is not missing, nor is anything of another library, which can have types in
    /// the same namespace.
    /// </summary>
    private bool IsMissing(string id)
    {
        var name = DocSet.NameOf(id[2..]);
        var owner = name[..Math.Max(0, name.LastIndexOf('.'))];

        if (id[0] == 'N' && (_otherNamespaces.Contains(name) || _defined.Any(x => x.StartsWith("T:" + name + ".", StringComparison.Ordinal))))
        {
            return false;
        }

        if (id[0] is 'T' or 'N')
        {
            return !_defined.Contains("T:" + name) && (_defined.Contains("T:" + owner) || _urls.ContainsKey("N:" + owner) && !_otherNamespaces.Contains(owner));
        }

        if (_types.TryGetValue("T:" + owner, out var type))
        {
            // The compiler writes the constructor of a struct that declares none, which is not in the metadata.
            var member = MemberName(id);
            return !type.HiddenMembers.Contains(member) && !(member == "#ctor" && type.Kind is "struct" or "record struct");
        }

        return !_defined.Contains("T:" + owner) && IsMissing("T:" + owner);
    }

    /// <summary>
    /// The name of a member in its ID, which its overloads share: <c>Map</c> in <c>M:Contoso.Bag`1.Map``1(...)</c>.
    /// </summary>
    private static string MemberName(string id)
    {
        var name = DocSet.NameOf(id);
        return StripArity(name[(name.LastIndexOf('.') + 1)..]);
    }

    /// <summary>
    /// The members a member or a type without a <c>cref</c> in its <c>&lt;inheritdoc/&gt;</c> inherits from: the
    /// interface member of an explicit implementation, then the same member in the base types and the interfaces.
    /// </summary>
    private IEnumerable<(string Name, string Parameters)> Inherited(string id)
    {
        if (FindType(id) is { } type)
        {
            var (bases, interfaces) = Ancestors(type);

            foreach (var ancestor in bases.Concat(interfaces))
            {
                yield return (ancestor.DefinitionId, "");
            }

            yield break;
        }

        if (!_members.TryGetValue(id, out var member))
        {
            yield break;
        }

        if (member.ImplementedId is { } implemented)
        {
            var name = DocSet.NameOf(implemented);
            yield return (name, implemented[name.Length..]);
        }

        // An override inherits from its base types, object last; another member from the interfaces it implements.
        var kind = member.Id[..2];
        var ancestors = Ancestors(member.DeclaringType);

        foreach (var ancestor in member.IsOverride ? ancestors.Bases : ancestors.Interfaces)
        {
            yield return ($"{kind}{ancestor.MetadataName}.{member.InheritedName}", member.ParametersId);
        }

        if (member.IsOverride && kind == "M:")
        {
            yield return ($"M:System.Object.{member.InheritedName}", member.ParametersId);
        }
    }

    /// <summary>
    /// A type of the assemblies by its ID, left out or not.
    /// </summary>
    private ApiType? FindType(string id) => _types.GetValueOrDefault(id) ?? _excludedTypes.GetValueOrDefault(id);

    /// <summary>
    /// The base types of a type, and its interfaces and theirs, as definitions.
    /// </summary>
    private (List<NamedTypeRef> Bases, List<NamedTypeRef> Interfaces) Ancestors(ApiType type)
    {
        var bases = new List<NamedTypeRef>();
        var interfaces = new List<NamedTypeRef>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<ApiType>();
        pending.Enqueue(type);

        while (pending.TryDequeue(out var current))
        {
            if (current.BaseType?.LinkTarget is { } baseType && seen.Add(baseType.DefinitionId))
            {
                bases.Add(baseType.Definition);

                if (FindType(baseType.DefinitionId) is { } local)
                {
                    pending.Enqueue(local);
                }
            }

            foreach (var iface in current.Interfaces)
            {
                if (iface.LinkTarget is { } target && seen.Add(target.DefinitionId))
                {
                    interfaces.Add(target.Definition);

                    if (FindType(target.DefinitionId) is { } local)
                    {
                        pending.Enqueue(local);
                    }
                }
            }
        }

        return (bases, interfaces);
    }

    /// <summary>
    /// A type with its own type parameters: <c>Bag&lt;T&gt;.Entry&lt;TKey&gt;</c>.
    /// </summary>
    private static ApiTypeRef DeclaredRef(ApiType type)
    {
        var parameters = new List<ApiTypeRef>();

        for (var current = type; current != null; current = current.DeclaringType)
        {
            parameters.InsertRange(0, current.TypeParameters.Select(x => new GenericParameterRef(false, 0, x.Name)));
        }

        return type.Ref with { TypeArguments = [.. parameters] };
    }

    private NodeArray TypeRefs(IEnumerable<ApiTypeRef> types)
    {
        var array = new NodeArray();

        foreach (var type in types)
        {
            array.Add(TypeRef(type));
        }

        return OrEmpty(array);
    }

    /// <summary>
    /// A type as a signature names it: its <c>name</c> (C#), <c>fullName</c>, <c>html</c> (its named types link to their
    /// pages), and the <c>id</c> and <c>url</c> of the type a link goes to.
    /// </summary>
    private Node TypeRef(ApiTypeRef type)
    {
        var name = CSharpWriter.Plain(type);
        var key = type.DocId() + "|" + name;

        if (_typeRefs.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var html = new CSharpWriter { Links = x => Url(x.DefinitionId) };
        html.Write(type);

        var node = new NodeObject
        {
            ["name"] = name,
            ["fullName"] = CSharpWriter.Plain(type, qualified: true),
            ["html"] = html.ToString(),
        };

        if (type.LinkTarget is { } target)
        {
            node["id"] = target.DefinitionId;
            Set(node, "url", Url(target.DefinitionId));
        }

        return _typeRefs.GetOrAdd(key, node);
    }

    /// <summary>
    /// The url of a documentation comment ID: its page here, or in the documentation of another library.
    /// </summary>
    private string? Url(string id)
    {
        if (_urls.TryGetValue(id, out var url))
        {
            return url;
        }

        if (id.Length < 3 || id[1] != ':')
        {
            return null;
        }

        var name = DocSet.NameOf(id[2..]);
        var typeName = id[0] is 'T' or 'N' ? name : name[..Math.Max(0, name.LastIndexOf('.'))];

        // A type of the assemblies, or a member of one, that has no page (not public, or left out), and a namespace that is
        // left out: no other library documents it.
        if (_defined.Contains("T:" + typeName) || id[0] == 'N' && _excluded.Contains(name))
        {
            return null;
        }

        foreach (var external in _external)
        {
            if (typeName == external.Prefix || typeName.StartsWith(external.Prefix + ".", StringComparison.Ordinal))
            {
                var slug = id[0] is 'T' or 'N' ? Slug(name) : Slug(typeName) + "." + MemberSlug(StripArity(name[(name.LastIndexOf('.') + 1)..]).Replace('#', '.'));
                return external.Pattern.Replace("{slug}", slug, StringComparison.Ordinal).Replace("{name}", name, StringComparison.Ordinal);
            }
        }

        return null;
    }

    private (string Text, string? Url) ResolveCref(string cref)
    {
        if (cref.StartsWith("!:", StringComparison.Ordinal))
        {
            return (cref[2..], null);
        }

        if (FindType(cref) is { } type)
        {
            return (type.DisplayName, Url(cref));
        }

        if (_members.TryGetValue(cref, out var member))
        {
            return (member.Kind == "constructor" ? member.DisplayName : member.DeclaringType.Name + "." + member.Name, Url(cref));
        }

        if (cref.StartsWith("N:", StringComparison.Ordinal))
        {
            return (cref[2..], Url(cref));
        }

        return (CrefText(cref), Url(cref));
    }

    /// <summary>
    /// The text of a link to a type or a member of another library: <c>List&lt;T&gt;</c>, <c>String.Join</c>.
    /// </summary>
    private string CrefText(string cref)
    {
        if (cref.Length < 3 || cref[1] != ':')
        {
            return cref;
        }

        var name = DocSet.NameOf(cref[2..]);

        if (cref[0] == 'T')
        {
            return TypeText(name, cref);
        }

        var dot = name.LastIndexOf('.');

        if (dot < 0)
        {
            return name;
        }

        var typeName = name[..dot];
        var typeText = TypeText(typeName, "T:" + typeName);
        var member = StripArity(name[(dot + 1)..]);
        return member == "#ctor" ? typeText : typeText + "." + member.Replace('#', '.');
    }

    private string TypeText(string name, string id)
    {
        var dot = name.LastIndexOf('.');
        var ns = dot < 0 ? "" : name[..dot];
        var (simple, arity) = NamedTypeRef.SplitArity(name[(dot + 1)..]);

        if (arity == 0)
        {
            return CSharpWriter.Keyword(NamedTypeRef.Create(ns, simple)) ?? simple;
        }

        // The names of the type parameters when the documentation of the type has them.
        var names = _docs.Find(id)?.Elements("typeparam").Select(x => (string?)x.Attribute("name")).OfType<string>().ToList();

        if (names == null || names.Count != arity)
        {
            names = arity == 1 ? ["T"] : [.. Enumerable.Range(1, arity).Select(x => "T" + x)];
        }

        return simple + "<" + string.Join(", ", names) + ">";
    }

    private static string StripArity(string member)
    {
        var tick = member.IndexOf("``", StringComparison.Ordinal);
        return tick < 0 ? member : member[..tick];
    }

    private static string GroupTitle(ApiMember member)
    {
        var typeName = member.DeclaringType.Name;

        return member.Kind switch
        {
            "constructor" => typeName + " constructor",
            "operator" when IsConversion(member) => typeName + "." + GroupName(member),
            "operator" => typeName + "." + member.Name.Replace("operator ", "", StringComparison.Ordinal) + " operator",
            var kind => typeName + "." + member.Name + " " + kind,
        };
    }

    /// <summary>
    /// The name of a member's overloads: its name, without the target type for a conversion operator, since the
    /// overloads of <c>implicit operator</c> convert to different types.
    /// </summary>
    private static string GroupName(ApiMember member)
    {
        if (!IsConversion(member))
        {
            return member.Name;
        }

        var name = member.Name;
        var at = name.LastIndexOf("operator ", StringComparison.Ordinal);
        return name[..at] + (name.AsSpan(at + 9).StartsWith("checked ", StringComparison.Ordinal) ? "operator checked" : "operator");
    }

    private static bool IsConversion(ApiMember member)
    {
        return member.Kind == "operator" && (member.MetadataName.EndsWith("op_Implicit", StringComparison.Ordinal) || member.MetadataName.EndsWith("op_Explicit", StringComparison.Ordinal) || member.MetadataName.EndsWith("op_CheckedExplicit", StringComparison.Ordinal));
    }

    /// <summary>
    /// A name as a url segment: lowercase, <c>`</c> and characters other than letters, digits, <c>.</c>, <c>_</c> and
    /// <c>-</c> written <c>-</c>.
    /// </summary>
    internal static string Slug(string name)
    {
        var builder = new StringBuilder(name.Length);

        foreach (var c in name)
        {
            var lower = char.ToLowerInvariant(c);
            builder.Append(lower is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-' ? lower : '-');
        }

        return builder.ToString();
    }

    /// <summary>
    /// The slug of a member name: <c>.ctor</c> is <c>-ctor</c>, the dots of an explicit implementation are dashes.
    /// </summary>
    private static string MemberSlug(string metadataName)
    {
        return Slug(metadataName.Replace('.', '-'));
    }

    private string Unique(string slug) => UniqueIn(_slugs, slug);

    private static string UniqueIn(HashSet<string> used, string slug)
    {
        if (used.Add(slug))
        {
            return slug;
        }

        for (var i = 2; ; i++)
        {
            var candidate = slug + "-" + i;

            if (used.Add(candidate))
            {
                return candidate;
            }
        }
    }

    private NodeArray Modifiers(List<string> modifiers)
    {
        return modifiers.Count == 0 ? Empty : _modifiers.GetOrAdd(string.Join(' ', modifiers), static (_, x) => Strings(x), modifiers);
    }

    private static NodeArray OrEmpty(NodeArray array) => array.Count == 0 ? Empty : array;

    private static NodeArray Strings(IEnumerable<string> values)
    {
        var array = new NodeArray();

        foreach (var value in values)
        {
            array.Add(value);
        }

        return OrEmpty(array);
    }

    private static void Set(NodeObject node, string key, string? value)
    {
        if (value != null)
        {
            node[key] = value;
        }
    }
}
