using Douze.Workflow;

namespace Douze.Nodes;

/// <summary>
/// A large value of an object read from the disk cache, which is read when the property is: a step that needs the title
/// of a page does not load what the page shows. It stays inside <see cref="NodeObject"/>, whose readers get the value;
/// only the code that copies, hashes or stores objects sees it (<see cref="NodeObject.Items"/>).
/// </summary>
internal sealed class DeferredNode(Hash128 hash, Func<Hash128, Node> load) : Node
{
    // The same instance whatever the thread: the cache keeps the nodes it read.
    private volatile Node? _value;

    public Hash128 Hash { get; } = hash;

    public Node Value => _value ??= load(Hash);

    /// <summary>
    /// The value itself, of a property that may be deferred.
    /// </summary>
    public static Node? Resolve(Node? node) => node is DeferredNode deferred ? deferred.Value : node;

    public override T GetValue<T>() => Value.GetValue<T>();

    public override Node Clone() => Value.Clone();

    public override bool Equals(Node? other) => Value.Equals(other);

    public override int GetHashCode() => Value.GetHashCode();
}
