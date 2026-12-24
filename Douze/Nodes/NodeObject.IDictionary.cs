using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace Douze.Nodes;

/// <remarks>
/// The properties are kept in an array, in the order they were added: a site has far more small objects (front matter,
/// the items of data files) than large ones, and an array of pairs takes a fraction of the memory of a dictionary. An
/// object with more than <see cref="IndexThreshold"/> properties also has an index of their positions by name.
/// </remarks>
internal partial class NodeObject : IDictionary<string, Node?>
{
    /// <summary>
    /// The number of properties that are looked up by comparing their names.
    /// </summary>
    internal const int IndexThreshold = 24;

    private KeyValuePair<string, Node?>[] _items = [];
    private int _count;

    // The positions by name, kept in step by every change: a read never changes an object, which several threads read.
    private Dictionary<string, int>? _index;

    // The hash of the node (Douze.Workflow.NodeHash), cached once computed: nodes are not changed once published, and
    // every change made while a node is built resets it.
    internal NodeHashCache HashCache;

    /// <summary>
    /// Whether the disk cache stores the object once, apart from the nodes that hold it, whatever its size: for an object
    /// that many nodes share, which is then one instance again when they are read back.
    /// </summary>
    internal bool IsShared { get; init; }

    /// <summary>
    /// The number of properties.
    /// </summary>
    public int Count => _count;

    /// <summary>
    /// The properties, in the order they were added, as they are kept: a value can be a <see cref="DeferredNode"/>.
    /// </summary>
    internal ReadOnlySpan<KeyValuePair<string, Node?>> Items => _items.AsSpan(0, _count);

    /// <exception cref="ArgumentException">A property has the same name.</exception>
    public void Add(string propertyName, Node? value)
    {
        if (IndexOf(propertyName) >= 0)
        {
            throw new ArgumentException($"A property named '{propertyName}' already exists", nameof(propertyName));
        }

        Append(propertyName, value);
        HashCache.Reset();
    }

    /// <exception cref="ArgumentException">A property has the same name.</exception>
    public void Add(KeyValuePair<string, Node?> property) => Add(property.Key, property.Value);

    public void Clear()
    {
        _items = [];
        _count = 0;
        _index = null;
        HashCache.Reset();
    }

    public bool ContainsKey(string propertyName) => IndexOf(propertyName) >= 0;

    public bool Remove(string propertyName)
    {
        var at = IndexOf(propertyName);

        if (at < 0)
        {
            return false;
        }

        // A new array: an enumeration of the properties goes on over the ones it started with.
        var items = new KeyValuePair<string, Node?>[_count - 1];
        _items.AsSpan(0, at).CopyTo(items);
        _items.AsSpan(at + 1, _count - at - 1).CopyTo(items.AsSpan(at));
        _items = items;
        _count--;
        _index = _count > IndexThreshold ? CreateIndex() : null;
        HashCache.Reset();
        return true;
    }

    bool ICollection<KeyValuePair<string, Node?>>.Contains(KeyValuePair<string, Node?> item)
    {
        return TryGetItem(item.Key, out var value) && EqualityComparer<Node?>.Default.Equals(value, item.Value);
    }

    void ICollection<KeyValuePair<string, Node?>>.CopyTo(KeyValuePair<string, Node?>[] array, int index)
    {
        foreach (var item in this)
        {
            array[index++] = item;
        }
    }

    bool ICollection<KeyValuePair<string, Node?>>.Remove(KeyValuePair<string, Node?> item) => Remove(item.Key);

    ICollection<string> IDictionary<string, Node?>.Keys => Array.ConvertAll(Items.ToArray(), static x => x.Key);

    ICollection<Node?> IDictionary<string, Node?>.Values => Array.ConvertAll(Items.ToArray(), static x => DeferredNode.Resolve(x.Value));

    bool IDictionary<string, Node?>.TryGetValue(string propertyName, [MaybeNullWhen(false)] out Node? value) => TryGetItem(propertyName, out value);

    bool ICollection<KeyValuePair<string, Node?>>.IsReadOnly => false;

    public Enumerator GetEnumerator() => new(_items, _count);

    IEnumerator<KeyValuePair<string, Node?>> IEnumerable<KeyValuePair<string, Node?>>.GetEnumerator() => GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private int IndexOf(string propertyName)
    {
        ArgumentNullException.ThrowIfNull(propertyName);

        if (_index != null)
        {
            return _index.TryGetValue(propertyName, out var at) ? at : -1;
        }

        var items = Items;

        for (var i = 0; i < items.Length; i++)
        {
            if (string.Equals(items[i].Key, propertyName))
            {
                return i;
            }
        }

        return -1;
    }

    private void Append(string propertyName, Node? value)
    {
        if (_count == _items.Length)
        {
            Array.Resize(ref _items, Math.Max(4, _count * 2));
        }

        _items[_count++] = new(propertyName, value);

        if (_index != null)
        {
            _index.Add(propertyName, _count - 1);
        }
        else if (_count > IndexThreshold)
        {
            _index = CreateIndex();
        }
    }

    private Dictionary<string, int> CreateIndex()
    {
        var index = new Dictionary<string, int>(_items.Length, StringComparer.Ordinal);

        for (var i = 0; i < _count; i++)
        {
            index.Add(_items[i].Key, i);
        }

        return index;
    }

    /// <summary>
    /// Enumerates the properties an object had when the enumeration started.
    /// </summary>
    public struct Enumerator(KeyValuePair<string, Node?>[] items, int count) : IEnumerator<KeyValuePair<string, Node?>>
    {
        private int _at = -1;

        public readonly KeyValuePair<string, Node?> Current => items[_at].Value is DeferredNode deferred ? new(items[_at].Key, deferred.Value) : items[_at];

        readonly object IEnumerator.Current => Current;

        public bool MoveNext() => ++_at < count;

        public void Reset() => _at = -1;

        public readonly void Dispose()
        {
        }
    }
}
