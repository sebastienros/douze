namespace Douze.FileSystems;

/// <summary>
/// Comparisons of full disk paths, by the case rule of the system: <c>C:\Repo</c> and <c>C:\repo</c> are one folder on
/// Windows, and <see cref="Path.GetFullPath(string)"/> keeps the case it is given.
/// </summary>
internal static class DiskPath
{
    public static readonly StringComparer Comparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly StringComparison Comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Whether a path is in a folder, at any depth. The folder itself is not.
    /// </summary>
    public static bool IsIn(string folder, string fullPath)
    {
        return fullPath.Length > folder.Length && fullPath.StartsWith(folder, Comparison)
            && (Path.EndsInDirectorySeparator(folder) || fullPath[folder.Length] == Path.DirectorySeparatorChar);
    }
}
