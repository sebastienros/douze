namespace Contoso.Widgets.Constructs;

/// <summary>A vector, with every kind of operator.</summary>
/// <param name="X">The horizontal part.</param>
/// <param name="Y">The vertical part.</param>
public readonly record struct Vector(int X, int Y) : IComparable<Vector>
{
    /// <summary>Compares two vectors.</summary>
    /// <param name="left">The first vector.</param>
    /// <param name="right">The second vector.</param>
    /// <returns>Whether the first one is shorter.</returns>
    public static bool operator <(Vector left, Vector right) => left.CompareTo(right) < 0;

    /// <inheritdoc cref="op_LessThan"/>
    public static bool operator >(Vector left, Vector right) => left.CompareTo(right) > 0;

    /// <summary>Negates a vector.</summary>
    /// <param name="value">The vector.</param>
    /// <returns>The opposite.</returns>
    public static Vector operator -(Vector value) => new(-value.X, -value.Y);

    /// <summary>Negates a vector, checked.</summary>
    /// <param name="value">The vector.</param>
    /// <returns>The opposite.</returns>
    public static Vector operator checked -(Vector value) => new(checked(-value.X), checked(-value.Y));

    /// <summary>The length of a vector.</summary>
    /// <param name="value">The vector.</param>
    public static explicit operator double(Vector value) => Math.Sqrt(value.X * value.X + value.Y * value.Y);

    /// <inheritdoc/>
    public int CompareTo(Vector other) => X.CompareTo(other.X);
}

/// <summary>The members a type inherits, overrides and hides.</summary>
/// <typeparam name="T">The type of the value.</typeparam>
public abstract class Holder<T>
{
    /// <summary>Gets the value.</summary>
    public required T Value { get; init; }

    /// <summary>Overridden by <see cref="TextHolder"/>.</summary>
    /// <param name="value">The value.</param>
    public virtual void Accept(T value)
    {
    }

    /// <summary>An overload that <see cref="TextHolder"/> does not override.</summary>
    /// <param name="count">A count.</param>
    public void Accept(int count)
    {
    }

    /// <summary>Hidden by <see cref="TextHolder"/>.</summary>
    public void Reset()
    {
    }

    /// <summary>Kept by <see cref="TextHolder"/>.</summary>
    /// <returns>A copy, or <see langword="null"/>.</returns>
    public T? Copy() => default;
}

/// <summary>Has initializers, whose code is in its constructors.</summary>
public class Initialized
{
    private readonly List<int> _items = [1, 2, 3];

    private readonly Dictionary<string, List<int>> _names = new(StringComparer.Ordinal) { ["a"] = [1] };

    /// <summary>Creates one.</summary>
    /// <param name="count">A count.</param>
    public Initialized(int count)
    {
        _items.Add(count);
        Count = _names.Count;
    }

    /// <summary>Creates one from a text.</summary>
    /// <param name="text">A text.</param>
    public Initialized(string text) : this(text.Length)
    {
    }

    /// <summary>Gets the count.</summary>
    public int Count { get; } = 5;
}

/// <summary>Holds a text.</summary>
[Obsolete("Use <Holder<string>> instead.")]
public class TextHolder : Holder<string>
{
    /// <inheritdoc/>
    public override void Accept(string value)
    {
    }

    /// <summary>Resets the text.</summary>
    public new void Reset()
    {
    }

    /// <summary>Loads the text.</summary>
    /// <param name="names">Names, some of them unknown.</param>
    /// <param name="lookup">A lookup.</param>
    /// <param name="cancellationToken">Cancels it.</param>
    /// <returns>The text.</returns>
    public async Task<string?> LoadAsync(IReadOnlyList<string?>? names, Dictionary<string, List<int?>> lookup, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        return names?.Count > lookup.Count ? null : "";
    }
}

/// <summary>A shape with parts.</summary>
public interface ICompositeShape : IShape
{
    /// <summary>Gets a part by row and column.</summary>
    /// <param name="row">The row.</param>
    /// <param name="column">The column.</param>
    IShape? this[int row, int column] { get; set; }

    /// <summary>Creates a shape.</summary>
    /// <returns>The shape.</returns>
    static abstract ICompositeShape Create();
}

/// <summary>A buffer on the stack.</summary>
/// <typeparam name="T">The type of the items.</typeparam>
public readonly ref struct Buffer<T> where T : unmanaged
{
    /// <summary>The items.</summary>
    public readonly Span<T> Items;

    /// <summary>Runs an action.</summary>
    /// <typeparam name="TState">The state, which can be a ref struct.</typeparam>
    /// <param name="state">The state.</param>
    /// <param name="action">The action.</param>
    public void Run<TState>(scoped TState state, Action<TState> action) where TState : allows ref struct => action(state);
}

/// <summary>Extensions of interfaces and of constrained types.</summary>
public static class ShapeExtensions
{
    /// <summary>Doubles the area of any shape.</summary>
    /// <param name="shape">The shape.</param>
    /// <returns>Twice the area.</returns>
    public static double DoubleArea(this IShape shape) => shape.Area() * 2;

    /// <summary>Returns the widget itself.</summary>
    /// <typeparam name="TWidget">The type of widget.</typeparam>
    /// <param name="widget">The widget.</param>
    /// <returns>The widget.</returns>
    public static TWidget Same<TWidget>(this TWidget widget) where TWidget : WidgetBase => widget;
}
