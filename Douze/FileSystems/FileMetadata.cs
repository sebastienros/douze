namespace Douze.FileSystems;

/// <summary>
/// The length and modification time of a file.
/// </summary>
public readonly record struct FileMetadata(long Length, DateTime LastWriteTimeUtc);