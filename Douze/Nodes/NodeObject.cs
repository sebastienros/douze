using System.Diagnostics;

namespace Douze.Nodes;

internal partial class NodeObject : Node
{
    /// <summary>
    ///   Initializes a new instance of the <see cref="NodeObject"/> class that is empty.
    /// </summary>
    public NodeObject() { }

    /// <summary>
    ///   Initializes an empty <see cref="NodeObject"/> with room for <paramref name="capacity"/> properties.
    /// </summary>
    /// <param name="capacity">How many properties it will have, about.</param>
    public NodeObject(int capacity)
    {
        _items = new KeyValuePair<string, Node?>[capacity];
    }

    /// <summary>
    ///   Initializes a new instance of the <see cref="NodeObject"/> class that contains the specified <paramref name="properties"/>.
    /// </summary>
    /// <param name="properties">The properties to be added.</param>
    public NodeObject(IEnumerable<KeyValuePair<string, Node?>> properties)
    {
        foreach (var node in properties)
        {
            Add(node.Key, node.Value);
        }
    }

    internal bool TryGetItem(string propertyName, out Node? node)
    {
        var at = IndexOf(propertyName);
        node = at < 0 ? null : DeferredNode.Resolve(_items[at].Value);
        return at >= 0;
    }

    internal Node? GetItem(string propertyName)
    {
        // Null for a missing property.
        return TryGetItem(propertyName, out var value) ? value : null;
    }

    internal void SetItem(string propertyName, Node? value)
    {
        if (IndexOf(propertyName) is >= 0 and var at)
        {
            _items[at] = new(_items[at].Key, value);
        }
        else
        {
            Append(propertyName, value);
        }

        HashCache.Reset();
    }

    public override T GetValue<T>()
    {
        throw new NotImplementedException();
    }

    public override Node Clone()
    {
        var obj = new NodeObject();

        foreach (var item in this)
        {
            obj.Add(item.Key, item.Value?.Clone());
        }

        return obj;
    }

    /// <summary>
    ///   Copies the top-level properties into a new <see cref="NodeObject"/>. Nested nodes are shared, not cloned.
    /// </summary>
    public NodeObject ShallowClone()
    {
        return new NodeObject
        {
            _items = Items.ToArray(),
            _count = _count,
            _index = _index == null ? null : new Dictionary<string, int>(_index, StringComparer.Ordinal),
        };
    }

    public void Merge(NodeObject? node, MergeSettings? mergeSettings = null)
    {
        if (node == null)
        {
            return;
        }

        mergeSettings ??= MergeSettings.Default;

        foreach (var property in node)
        {
            // If there is no property with this name, assign it
            if (!TryGetItem(property.Key, out var localNode))
            {
                SetItem(property.Key, property.Value);

                continue;
            }

            if (mergeSettings.MergeObjectHandling == MergeObjectHandling.Union)
            {
                // Don't update the property in Union mode

                continue;
            }

            if (property.Value is NodeValue value)
            {
                // If the current entry is an array and the merged node a value, use array merge
                if (localNode is NodeArray localArray)
                {
                    localArray.Merge(new NodeArray(value), mergeSettings);
                }
                else
                {
                    // Otherwise replace value
                    SetItem(property.Key, value);
                }
            }
            else if (property.Value is NodeArray array)
            {
                // If the current entry is a value and the merged node an array, use array merge
                if (localNode is NodeValue localValue)
                {
                    var newArray = new NodeArray(localValue);
                    newArray.Merge(array, mergeSettings);

                    SetItem(property.Key, newArray);
                }
                else
                {
                    // If the current entry is an array value and the merged node an array, use array merge
                    if (localNode is NodeArray localArray)
                    {
                        localArray.Merge(array, mergeSettings);
                    }
                    else
                    {
                        // Otherwise replace value
                        SetItem(property.Key, array);
                    }
                }
            }
            else if (property.Value is NodeObject obj)
            {
                if (localNode is NodeObject localObject)
                {
                    localObject.Merge(obj, mergeSettings);
                }
                else
                {
                    // Otherwise replace value
                    SetItem(property.Key, obj);
                }
            }
        }
    }

    public override bool Equals(Node? other)
    {
        if (other is not NodeObject nodeObject || nodeObject == null)
        {
            return false;
        }

        if (nodeObject.Count != Count)
        {
            return false;
        }

        foreach (var item in this)
        {
            var otherItem = nodeObject.GetItem(item.Key);

            if (item.Value == null)
            {
                return otherItem == null;
            }

            if (!item.Value.Equals(otherItem))
            {
                return false;
            }
        }

        return true;
    }

    public override int GetHashCode()
    {
        if (_count == 0)
        {
            return 0;
        }

        var hashCode = new HashCode();

        foreach (var item in this)
        {
            hashCode.Add(item.Key);
            hashCode.Add(item.Value);
        }

        return hashCode.ToHashCode();
    }
}
