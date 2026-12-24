using System.Collections;

namespace Douze.Nodes;

internal sealed partial class NodeArray : Node, IList<Node?>
{
    /// <summary>
    ///   Gets the number of elements contained in the <see cref="NodeArray"/>.
    /// </summary>
    public int Count => _list?.Count ?? 0;

    /// <summary>
    ///   Adds a <see cref="Node"/> to the end of the <see cref="NodeArray"/>.
    /// </summary>
    /// <param name="item">
    ///   The <see cref="Node"/> to be added to the end of the <see cref="NodeArray"/>.
    /// </param>
    public void Add(Node? item)
    {
        List.Add(item);
        HashCache.Reset();
    }

    /// <summary>
    ///   Removes all elements from the <see cref="NodeArray"/>.
    /// </summary>
    public void Clear()
    {
        if (_list != null)
        {
            _list.Clear();
            HashCache.Reset();
        }
    }

    /// <summary>
    ///   Determines whether an element is in the <see cref="NodeArray"/>.
    /// </summary>
    /// <param name="item">The object to locate in the <see cref="NodeArray"/>.</param>
    /// <returns>
    ///   <see langword="true"/> if <paramref name="item"/> is found in the <see cref="NodeArray"/>; otherwise, <see langword="false"/>.
    /// </returns>
    public bool Contains(Node? item) => _list != null && _list.Contains(item);

    /// <summary>
    ///   The object to locate in the <see cref="NodeArray"/>.
    /// </summary>
    /// <param name="item">The <see cref="Node"/> to locate in the <see cref="NodeArray"/>.</param>
    /// <returns>
    ///  The index of item if found in the list; otherwise, -1.
    /// </returns>
    public int IndexOf(Node? item) => _list?.IndexOf(item) ?? -1;

    /// <summary>
    ///   Inserts an element into the <see cref="NodeArray"/> at the specified index.
    /// </summary>
    /// <param name="index">The zero-based index at which <paramref name="item"/> should be inserted.</param>
    /// <param name="item">The <see cref="Node"/> to insert.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///   <paramref name="index"/> is less than 0 or <paramref name="index"/> is greater than <see cref="Count"/>.
    /// </exception>
    public void Insert(int index, Node? item)
    {
        List.Insert(index, item);
        HashCache.Reset();
    }

    /// <summary>
    ///   Removes the first occurrence of a specific <see cref="Node"/> from the <see cref="NodeArray"/>.
    /// </summary>
    /// <param name="item">
    ///   The <see cref="Node"/> to remove from the <see cref="NodeArray"/>.
    /// </param>
    /// <returns>
    ///   <see langword="true"/> if <paramref name="item"/> is successfully removed; otherwise, <see langword="false"/>.
    /// </returns>
    public bool Remove(Node? item)
    {
        if (_list != null && _list.Remove(item))
        {
            HashCache.Reset();
            return true;
        }

        return false;
    }

    /// <summary>
    ///   Removes the element at the specified index of the <see cref="NodeArray"/>.
    /// </summary>
    /// <param name="index">The zero-based index of the element to remove.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///   <paramref name="index"/> is less than 0 or <paramref name="index"/> is greater than <see cref="Count"/>.
    /// </exception>
    public void RemoveAt(int index)
    {
        List.RemoveAt(index);
        HashCache.Reset();
    }

    #region Explicit interface implementation

    /// <summary>
    ///   Copies the entire <see cref="Array"/> to a compatible one-dimensional array,
    ///   starting at the specified index of the target array.
    /// </summary>
    /// <param name="array">
    ///   The one-dimensional <see cref="Array"/> that is the destination of the elements copied
    ///   from <see cref="NodeArray"/>. The Array must have zero-based indexing.</param>
    /// <param name="index">
    ///   The zero-based index in <paramref name="array"/> at which copying begins.
    /// </param>
    /// <exception cref="ArgumentNullException">
    ///   <paramref name="array"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///   <paramref name="index"/> is less than 0.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///   The number of elements in the source ICollection is greater than the available space from <paramref name="index"/>
    ///   to the end of the destination <paramref name="array"/>.
    /// </exception>
    void ICollection<Node?>.CopyTo(Node?[] array, int index) => _list?.CopyTo(array, index);

    /// <summary>
    ///   Returns an enumerator that iterates through the <see cref="NodeArray"/>.
    /// </summary>
    /// <returns>A <see cref="IEnumerator{Node}"/> for the <see cref="Node"/>.</returns>
    public IEnumerator<Node?> GetEnumerator() => _list?.GetEnumerator() ?? Enumerable.Empty<Node?>().GetEnumerator();

    /// <summary>
    ///   Returns an enumerator that iterates through the <see cref="NodeArray"/>.
    /// </summary>
    /// <returns>
    ///   A <see cref="IEnumerator"/> for the <see cref="NodeArray"/>.
    /// </returns>
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>
    ///   Returns <see langword="false"/>.
    /// </summary>
    bool ICollection<Node?>.IsReadOnly => false;

    #endregion
}
