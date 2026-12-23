using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using Douze.FileSystems;
using Douze.Git;
using Douze.Nodes;
using Douze.Progress;
using Douze.Workflow.Commands;

namespace Douze.Workflow.Steps;

/// <summary>
/// <c>uses: git</c>. Sets <c>page.updated</c>, <c>page.created</c> and <c>page.commit</c> from the last and the first
/// commit of the source file of a page, following renames, and <c>page.authors</c>: every author and co-author, with
/// their number of commits, completed or replaced by the <c>authors</c> of the front matter. A file that is not
/// committed, or changed since, has <c>page.uncommitted: true</c> and its modification time as <c>page.updated</c>
/// (<see cref="FileDateNode"/>).
/// </summary>
/// <remarks>
/// The commits come from one <c>git log</c> per repository (<see cref="GitRepository"/>): the repository of the source
/// folder, and those of the submodules that have pages. The commits read are kept in the cache as a memo, and the unit
/// of a page has its commits as its version (<see cref="IVersionedMapStep"/>): a new commit runs the units of the pages
/// it changed.
/// </remarks>
internal sealed class GitStep : Step, IVersionedMapStep
{
    private const string Authors = "authors";
    private const string NameKey = "name";
    private const int MinimumHashLength = 7;

    private static readonly GlobSet Templates = GlobSet.Parse(["**/*.{md,html,liquid}"]);

    private readonly GitOptions _options;
    private readonly IReadOnlyList<string> _ignoreAuthors;
    private readonly bool _required;
    private readonly bool _emailHash;
    private readonly string? _date;

    // By folder, kept between the builds of a watch session; null for a folder that is not the top of a repository.
    private readonly ConcurrentDictionary<string, GitRepository?> _repositories = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _warned = new(StringComparer.Ordinal);

    // The pages of the previous builds of the session, with what their history came from.
    private readonly ConcurrentDictionary<FPath, KnownPage> _known = new();

    // Those of the current build.
    private ConcurrentDictionary<string, Lazy<Task<GitRepository?>>> _loaded = new(StringComparer.Ordinal);
    private ConcurrentDictionary<FPath, Lazy<Task<PageHistory>>> _pages = new();

    // Pages share their authors: one node, whose hash is computed once, for all those with the same number of commits.
    private readonly ConcurrentDictionary<GitAuthor, NodeObject> _authorNodes = new();
    private ConcurrentDictionary<string, string> _realDirectories = new(StringComparer.Ordinal);
    private BuildContext? _build;
    private CancellationToken _cancellation;

    public GitStep(StepDefinition definition) : base(definition)
    {
        var options = new WithOptions(definition, "required", "date", "ignore-commits", "ignore-authors", "email-hash");
        _required = options.GetBool("required");
        _emailHash = options.GetBool("email-hash");
        _date = options.GetString("date");
        _options = new GitOptions(options.GetStrings("ignore-commits"));
        _ignoreAuthors = options.Has("ignore-authors") ? options.GetStrings("ignore-authors") : ["*[bot]"];

        if (_date is not (null or "created" or "updated"))
        {
            throw new WorkflowValidationException($"option 'date' of step '{Name}' must be 'created' or 'updated', not '{_date}'", definition.Location);
        }

        if (_options.IgnoreCommits.FirstOrDefault(x => x.Length < MinimumHashLength || !x.All(char.IsAsciiHexDigit)) is { } invalid)
        {
            throw new WorkflowValidationException($"option 'ignore-commits' of step '{Name}' must be a list of commit hashes of at least {MinimumHashLength} digits, not '{invalid}'", definition.Location);
        }
    }

    public override StepShape NativeShape => StepShape.Map;

    public override GlobSet DefaultMatch => Templates;

    public override bool ReadsScopes => false;

    public override bool RecordsOwnReads => true;

    public override IEnumerable<string> WatchedFiles => _repositories.Values.OfType<GitRepository>().Select(x => x.HeadLog);

    public override IEnumerable<Requirement> Requirements(BuildContext context)
    {
        if (_required)
        {
            yield return Requirement.Create("git", $"install Git and add its folder to PATH, or remove the option 'required' of step '{Name}'", _ =>
                ValueTask.FromResult(CommandRequirements.FindOnPath("git", Environment.CurrentDirectory) is { } path ? RequirementStatus.Found(path: path) : RequirementStatus.Missing("is not on PATH")));
        }
    }

    public override async ValueTask InitializeAsync(BuildContext context, CancellationToken ct)
    {
        _build = context;
        _cancellation = ct;
        _loaded = new(StringComparer.Ordinal);
        _pages = new();
        _realDirectories = new(StringComparer.Ordinal);

        // Read while the first pages are on their way; the units wait for it. From the content folder, which can be the
        // clone of another repository than the one of the site, if any.
        if (context.Site.SourceDirectory is { } source)
        {
            var loading = FindRepositoryAsync(RealDirectory(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(source, context.Site.ContentFolder.ToRelative().FullName)))));

            // One error for the step rather than one per page.
            if (_required)
            {
                await loading;
            }
        }
    }

    public async ValueTask<Hash128> GetVersionAsync(VirtualFile file, CancellationToken ct)
    {
        return (await GetHistoryAsync(file).WaitAsync(ct)).Hash;
    }

    public async ValueTask<FileList> ProcessAsync(VirtualFile file, StepContext context, CancellationToken ct)
    {
        // A file made by a step has no history.
        if (file.SourcePath is not { } source || file.LastWriteTimeUtc is not { } modified)
        {
            return FileList.Of(file);
        }

        var (history, isCommitted) = await GetHistoryAsync(file).WaitAsync(ct);

        context.Dependencies.RecordOwn("page");
        context.Dependencies.RecordOwn(Authors);

        var authors = MergeAuthors(history?.Authors ?? [], file.Metadata.Own[Authors]);

        return FileList.Of(file.With(Name, metadata: file.Metadata.With(own =>
        {
            var page = own["page"] is NodeObject existing ? existing.ShallowClone() : new NodeObject();

            page["updated"] = isCommitted ? NodeValue.Create(history!.Updated) : new FileDateNode(source, modified);
            page["created"] = history != null ? NodeValue.Create(history.Created) : new FileDateNode(source, modified);
            page["uncommitted"] = NodeValue.Create(!isCommitted);
            page[Authors] = authors;

            if (history != null)
            {
                page["commit"] = NodeValue.Create(history.Commit);
            }

            if (_date != null)
            {
                page["date"] = page[_date]!.Clone();
            }

            own["page"] = page;
        })));
    }

    /// <summary>
    /// The authors of a page: those of its commits but the ignored ones, with what the front matter says. A list (or a
    /// name) replaces them, in its order; <c>add:</c> with a list adds to them. An author of the front matter that also
    /// has commits keeps their number.
    /// </summary>
    private NodeArray MergeAuthors(IReadOnlyList<GitAuthor> commits, Node? frontMatter)
    {
        var known = commits
            .Where(x => !_ignoreAuthors.Any(p => FileSystemName.MatchesSimpleExpression(p, x.Name) || FileSystemName.MatchesSimpleExpression(p, x.Email)))
            .Select(x => _authorNodes.GetOrAdd(x, ToNode))
            .ToList();

        if (frontMatter is null)
        {
            return new NodeArray([.. known]);
        }

        var isAddition = frontMatter is NodeObject obj && obj.ContainsKey("add") && !obj.ContainsKey(NameKey);
        var value = isAddition ? ((NodeObject)frontMatter)["add"] : frontMatter;
        var listed = new List<NodeObject>();

        foreach (var item in value switch { null => [], NodeArray array => array, _ => (IEnumerable<Node?>)[value] })
        {
            var author = item switch
            {
                NodeValue<string> { Value.Length: > 0 } s => new NodeObject { [NameKey] = NodeValue.Create(s.Value) },
                NodeObject o when o[NameKey] is NodeValue<string> { Value.Length: > 0 } => o,
                _ => throw new DouzeException("the front matter key 'authors' must be a name, a list of names or of objects with a 'name', or 'add:' followed by such a list"),
            };

            var name = Text(author);
            var index = known.FindIndex(x => Text(x) == name);

            // Its commits, or none, then the values of the front matter.
            var merged = index >= 0 ? known[index].ShallowClone() : new NodeObject { [NameKey] = NodeValue.Create(name), ["commits"] = NodeValue.Create(0) };

            foreach (var (key, field) in author)
            {
                merged[key] = field;
            }

            if (isAddition && index >= 0)
            {
                known[index] = merged;
            }
            else
            {
                listed.Add(merged);
            }
        }

        if (!isAddition)
        {
            return new NodeArray([.. listed]);
        }

        return new NodeArray([.. known.Concat(listed).OrderByDescending(x => x["commits"] is NodeValue<int> n ? n.Value : 0).ThenBy(Text, StringComparer.Ordinal)]);

        static string Text(NodeObject author) => ((NodeValue<string>)author[NameKey]!).Value;
    }

    private NodeObject ToNode(GitAuthor author)
    {
        var node = new NodeObject { [NameKey] = NodeValue.Create(author.Name), ["commits"] = NodeValue.Create(author.Commits) };

        if (_emailHash)
        {
            // What avatar services expect: the hash of the lowercase address.
            node["email_hash"] = NodeValue.Create(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(author.Email.Trim().ToLowerInvariant()))));
        }

        return node;
    }

    /// <summary>
    /// The history of the source file of a page, looked up once per build (its fallback copies have the same source).
    /// </summary>
    private Task<PageHistory> GetHistoryAsync(VirtualFile file)
    {
        if (file.SourcePath is not { } source || file.LastWriteTimeUtc is not { } modified)
        {
            return Task.FromResult(PageHistory.None);
        }

        return _pages.GetOrAdd(source, static (source, state) => new(() => state.Step.FindHistoryAsync(source, state.Modified)), (Step: this, Modified: modified)).Value;
    }

    private async Task<PageHistory> FindHistoryAsync(FPath source, DateTime modified)
    {
        if (_build!.Site.SourceDirectory is not { } root)
        {
            Report("the site is not in a folder of the disk: 'page.updated' is the date of the files, and 'page.authors' only has those of the front matter");
            return PageHistory.None;
        }

        // In a watch session, most pages have neither changed nor new commits.
        if (_known.TryGetValue(source, out var known) && known.Modified == modified && await FindRepositoryAsync(known.Repository.Root) == known.Repository && known.Version == known.Repository.Version)
        {
            return known.History;
        }

        var path = Path.GetFullPath(Path.Combine(root, source.ToRelative().FullName));

        // At most twice: the target of a link is not a link.
        while (true)
        {
            var directory = RealDirectory(Path.GetDirectoryName(path)!);

            if (await FindRepositoryAsync(directory) is not { } repository)
            {
                return PageHistory.None;
            }

            var relative = Path.GetRelativePath(repository.Root, Path.Combine(directory, Path.GetFileName(path))).Replace(Path.DirectorySeparatorChar, '/');

            if (repository.IsLink(relative) && File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName is { } target && target != path)
            {
                path = target;
                continue;
            }

            var (file, isCommitted) = await repository.GetFileAsync(relative, modified, _cancellation);
            var history = new PageHistory(file, isCommitted);
            _known[source] = new KnownPage(modified, repository, repository.Version, history);
            return history;
        }
    }

    private sealed record KnownPage(DateTime Modified, GitRepository Repository, int Version, PageHistory History);

    /// <summary>
    /// <paramref name="directory"/> without symbolic links: Git knows the files of a linked folder by their own path.
    /// </summary>
    private string RealDirectory(string directory)
    {
        return _realDirectories.GetOrAdd(directory, static (directory, step) =>
        {
            if (Path.GetDirectoryName(directory) is not { } parent)
            {
                return directory;
            }

            return Directory.ResolveLinkTarget(directory, returnFinalTarget: true)?.FullName is { } target && target != directory
                ? step.RealDirectory(Path.TrimEndingDirectorySeparator(target))
                : Path.Combine(step.RealDirectory(parent), Path.GetFileName(directory));
        }, this);
    }

    /// <summary>
    /// The repository of <paramref name="directory"/>, loaded: the one whose top folder is the nearest above it, which
    /// for the files of a submodule is the submodule. Null, once reported, when there is none or when it cannot be read.
    /// </summary>
    private Task<GitRepository?> FindRepositoryAsync(string directory)
    {
        return _loaded.GetOrAdd(directory, static (directory, step) => new(() =>
        {
            // The step keeps what each repository read for the next build of the session.
            if (step._repositories.GetOrAdd(directory, GitRepository.Open) is { } repository)
            {
                return step.LoadAsync(repository);
            }

            if (Path.GetDirectoryName(directory) is { } parent)
            {
                return step.FindRepositoryAsync(parent);
            }

            step.Report("the site is not in a Git repository: 'page.updated' is the date of the files, and 'page.authors' only has those of the front matter");
            return Task.FromResult<GitRepository?>(null);
        }), this).Value;
    }

    private async Task<GitRepository?> LoadAsync(GitRepository repository)
    {
        // Leaves the thread that starts the step.
        await Task.Yield();

        var build = _build!;

        // Relative, so that a cache restored in another folder is used.
        var key = Hash128.OfText($"git {Path.GetRelativePath(RealDirectory(Path.TrimEndingDirectorySeparator(Path.GetFullPath(build.Site.SourceDirectory!))), repository.Root)}");

        try
        {
            await repository.LoadAsync(
                () => build.Cache is { } cache && cache.TryGetMemo(Name, key, out var memo) ? memo : null,
                bytes => build.Cache?.PutMemo(Name, key, bytes),
                _options,
                new GitCommands(build.MaxDegreeOfParallelism, build.ProcessSlots, build.Trace, Name),
                _cancellation);
        }
        catch (Exception e) when (e is DouzeException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Report($"cannot read the commits of '{repository.Root}': 'page.updated' is the date of the files, and 'page.authors' only has those of the front matter. {e.Message}");
            return null;
        }

        if (repository.Warning is { } warning)
        {
            _build!.View.Message(LogLevel.Warning, Name, warning);
        }

        if (repository.IsShallow)
        {
            Report($"'{repository.Root}' is a shallow clone: the dates and authors of the pages stop at its oldest commit. Fetch the whole history ('fetch-depth: 0' in the checkout step of a CI workflow, or 'git fetch --unshallow')");
        }

        return repository;
    }

    /// <summary>
    /// Warns, once per session, or fails the step when it is <c>required</c>.
    /// </summary>
    private void Report(string message)
    {
        if (_required)
        {
            throw new DouzeException(message);
        }

        if (_warned.TryAdd(message, true))
        {
            _build!.View.Message(LogLevel.Warning, Name, message);
        }
    }

    /// <summary>
    /// What a page gets from Git.
    /// </summary>
    /// <param name="File">Null for a file no commit has.</param>
    /// <param name="IsCommitted">Whether its content is the one of its last commit.</param>
    private sealed record PageHistory(GitFile? File, bool IsCommitted)
    {
        public static readonly PageHistory None = new(null, false);

        public Hash128 Hash { get; } = ComputeHash(File, IsCommitted);

        private static Hash128 ComputeHash(GitFile? file, bool isCommitted)
        {
            // The date of an uncommitted file is a dependency of what reads it.
            if (file == null)
            {
                return new Hash128(isCommitted ? 1UL : 0, 0);
            }

            var buffer = new ArrayBufferWriter<byte>(64 + (file.Authors.Count * 48));
            Number(isCommitted ? 1 : 0);
            Number(file.Updated.Ticks);
            Number(file.Created.Ticks);
            Text(file.Commit);

            foreach (var author in file.Authors)
            {
                Number(author.Commits);
                Text(author.Name);
                Text(author.Email);
            }

            return Hash128.Of(buffer.WrittenSpan);

            void Number(long value)
            {
                BinaryPrimitives.WriteInt64LittleEndian(buffer.GetSpan(8), value);
                buffer.Advance(8);
            }

            void Text(string value)
            {
                Number(value.Length);
                Encoding.UTF8.GetBytes(value, buffer);
            }
        }
    }
}
