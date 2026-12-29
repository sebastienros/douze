namespace Douze.Workflow.Scheduling;

/// <summary>
/// The identity of a unit of work inside a step: the file path for map, the group key for group, "*" for reduce.
/// </summary>
internal readonly record struct UnitKey(string Step, string Unit)
{
    public const string ReduceUnit = "*";

    /// <summary>
    /// The unit that computes the group of every file of a group step, which only the cache sees. Not a group key, which
    /// is trimmed.
    /// </summary>
    public const string GroupKeysUnit = " group-by";

    public override string ToString() => $"{Step}:{Unit}";
}
