using System.Collections.Concurrent;
using Meziantou.Framework.Http.Caching;

namespace Douze.Workflow.Steps;

/// <summary>
/// Thread-safe, NativeAOT-compatible <see cref="IHttpCacheStore"/> backed by in-memory entries and persisted to a
/// compact binary file under <c>&lt;cache&gt;/http-links/cache.bin</c> for cross-build external link check caching.
/// </summary>
internal sealed class HttpLinkCacheStore : IHttpCacheStore
{
    private const uint Magic = 0x43485A44; // "DZHC"
    private const int FormatVersion = 1;

    private readonly ConcurrentDictionary<string, List<HttpCachePersistenceEntry>> _entries = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private readonly TimeProvider _timeProvider;
    private volatile bool _dirty;

    public HttpLinkCacheStore(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool IsDirty => _dirty;

    public int EntryCount
    {
        get
        {
            lock (_lock)
            {
                var count = 0;

                foreach (var list in _entries.Values)
                {
                    count += list.Count;
                }

                return count;
            }
        }
    }

    public ValueTask<IReadOnlyCollection<HttpCachePersistenceEntry>> GetEntriesAsync(string primaryKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_lock)
        {
            if (!_entries.TryGetValue(primaryKey, out var list) || list.Count == 0)
            {
                return new(Array.Empty<HttpCachePersistenceEntry>());
            }

            var copy = new HttpCachePersistenceEntry[list.Count];

            for (var i = 0; i < list.Count; i++)
            {
                copy[i] = list[i].Clone();
            }

            return new(copy);
        }
    }

    public ValueTask SetEntryAsync(string primaryKey, HttpCachePersistenceEntry entry, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var clone = entry.Clone();

        lock (_lock)
        {
            if (!_entries.TryGetValue(primaryKey, out var list))
            {
                list = [];
                _entries[primaryKey] = list;
            }

            var replaced = false;

            for (var i = 0; i < list.Count; i++)
            {
                if (HttpCachePersistenceEntry.HasSameSecondaryKey(list[i], clone))
                {
                    list[i] = clone;
                    replaced = true;
                    break;
                }
            }

            if (!replaced)
            {
                list.Add(clone);
            }

            _dirty = true;
        }

        return default;
    }

    public ValueTask RemoveEntriesAsync(string primaryKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_lock)
        {
            if (_entries.TryRemove(primaryKey, out _))
            {
                _dirty = true;
            }
        }

        return default;
    }

    public ValueTask PruneObsoleteEntriesAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _timeProvider.GetUtcNow();

        lock (_lock)
        {
            List<string>? emptyKeys = null;

            foreach (var (key, list) in _entries)
            {
                for (var i = list.Count - 1; i >= 0; i--)
                {
                    if (list[i].IsObsolete(now))
                    {
                        list.RemoveAt(i);
                        _dirty = true;
                    }
                }

                if (list.Count == 0)
                {
                    (emptyKeys ??= []).Add(key);
                }
            }

            if (emptyKeys != null)
            {
                foreach (var key in emptyKeys)
                {
                    _entries.TryRemove(key, out _);
                }
            }
        }

        return default;
    }

    public static async Task<HttpLinkCacheStore> LoadAsync(string? path, TimeProvider? timeProvider, CancellationToken ct)
    {
        var store = new HttpLinkCacheStore(timeProvider);

        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return store;
        }

        try
        {
            var bytes = await File.ReadAllBytesAsync(path, ct);
            using var stream = new MemoryStream(bytes, writable: false);
            using var reader = new BinaryReader(stream);

            if (reader.ReadUInt32() != Magic || reader.ReadInt32() != FormatVersion)
            {
                return store;
            }

            var keyCount = reader.ReadInt32();

            if (keyCount < 0)
            {
                return store;
            }

            for (var k = 0; k < keyCount; k++)
            {
                var key = reader.ReadString();
                var count = reader.ReadInt32();

                if (count < 0)
                {
                    throw new InvalidDataException("negative entry count");
                }

                var list = new List<HttpCachePersistenceEntry>(count);

                for (var i = 0; i < count; i++)
                {
                    list.Add(ReadEntry(reader));
                }

                if (list.Count > 0)
                {
                    store._entries[key] = list;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or EndOfStreamException or FormatException or InvalidDataException or ArgumentOutOfRangeException)
        {
            // Corrupted or unreadable cache file: start fresh rather than failing the build.
            store._entries.Clear();
        }

        return store;
    }

    public async Task SaveAsync(string path, CancellationToken ct)
    {
        if (!_dirty)
        {
            return;
        }

        byte[] payload;

        lock (_lock)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);

            writer.Write(Magic);
            writer.Write(FormatVersion);
            writer.Write(_entries.Count);

            foreach (var (key, list) in _entries)
            {
                writer.Write(key);
                writer.Write(list.Count);

                foreach (var entry in list)
                {
                    WriteEntry(writer, entry);
                }
            }

            writer.Flush();
            payload = stream.ToArray();
            _dirty = false;
        }

        var directory = Path.GetDirectoryName(path);

        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            await File.WriteAllBytesAsync(temp, payload, ct);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temp);
            }
            catch
            {
                // Best effort cleanup.
            }
        }
    }

    private static void WriteEntry(BinaryWriter w, HttpCachePersistenceEntry e)
    {
        w.Write(e.SecondaryKeyMatchNone);

        if (e.SecondaryKeyHeaders is { } headers)
        {
            w.Write(headers.Count);

            foreach (var (k, v) in headers)
            {
                w.Write(k);
                w.Write(v);
            }
        }
        else
        {
            w.Write(-1);
        }

        WriteNullableString(w, e.NoVarySearch);
        WriteNullableString(w, e.NormalizedQuery);
        WriteDateTimeOffset(w, e.RequestTime);
        WriteDateTimeOffset(w, e.ResponseTime);
        WriteDateTimeOffset(w, e.ResponseDate);
        w.Write(e.AgeValue.Ticks);
        WriteNullableTimeSpan(w, e.MaxAge);
        WriteNullableTimeSpan(w, e.SharedMaxAge);
        WriteNullableDateTimeOffset(w, e.Expires);
        w.Write(e.MustRevalidate);
        w.Write(e.ProxyRevalidate);
        w.Write(e.ResponseNoCache);
        w.Write(e.Public);
        w.Write(e.Private);
        w.Write(e.NoTransform);
        w.Write(e.Immutable);
        WriteNullableTimeSpan(w, e.StaleIfError);
        WriteNullableString(w, e.ETag);
        WriteNullableDateTimeOffset(w, e.LastModified);

        var span = e.SerializedResponse.Span;
        w.Write(span.Length);
        w.Write(span);
    }

    private static HttpCachePersistenceEntry ReadEntry(BinaryReader r)
    {
        var secondaryMatchNone = r.ReadBoolean();
        Dictionary<string, string>? headers = null;
        var headerCount = r.ReadInt32();

        if (headerCount >= 0)
        {
            headers = new Dictionary<string, string>(headerCount, StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < headerCount; i++)
            {
                headers[r.ReadString()] = r.ReadString();
            }
        }

        var entry = new HttpCachePersistenceEntry
        {
            SecondaryKeyMatchNone = secondaryMatchNone,
            SecondaryKeyHeaders = headers,
            NoVarySearch = ReadNullableString(r),
            NormalizedQuery = ReadNullableString(r),
            RequestTime = ReadDateTimeOffset(r),
            ResponseTime = ReadDateTimeOffset(r),
            ResponseDate = ReadDateTimeOffset(r),
            AgeValue = new TimeSpan(r.ReadInt64()),
            MaxAge = ReadNullableTimeSpan(r),
            SharedMaxAge = ReadNullableTimeSpan(r),
            Expires = ReadNullableDateTimeOffset(r),
            MustRevalidate = r.ReadBoolean(),
            ProxyRevalidate = r.ReadBoolean(),
            ResponseNoCache = r.ReadBoolean(),
            Public = r.ReadBoolean(),
            Private = r.ReadBoolean(),
            NoTransform = r.ReadBoolean(),
            Immutable = r.ReadBoolean(),
            StaleIfError = ReadNullableTimeSpan(r),
            ETag = ReadNullableString(r),
            LastModified = ReadNullableDateTimeOffset(r),
        };

        var length = r.ReadInt32();

        if (length < 0)
        {
            throw new InvalidDataException("negative response length");
        }

        var response = r.ReadBytes(length);

        if (response.Length != length)
        {
            throw new EndOfStreamException();
        }

        entry.SerializedResponse = response;
        return entry;
    }

    private static void WriteNullableString(BinaryWriter w, string? value)
    {
        w.Write(value != null);

        if (value != null)
        {
            w.Write(value);
        }
    }

    private static string? ReadNullableString(BinaryReader r) => r.ReadBoolean() ? r.ReadString() : null;

    private static void WriteDateTimeOffset(BinaryWriter w, DateTimeOffset value)
    {
        w.Write(value.UtcTicks);
        w.Write((short)value.Offset.TotalMinutes);
    }

    private static DateTimeOffset ReadDateTimeOffset(BinaryReader r)
    {
        var utcTicks = r.ReadInt64();
        var offsetMinutes = r.ReadInt16();
        return new DateTimeOffset(utcTicks, TimeSpan.Zero).ToOffset(TimeSpan.FromMinutes(offsetMinutes));
    }

    private static void WriteNullableDateTimeOffset(BinaryWriter w, DateTimeOffset? value)
    {
        w.Write(value.HasValue);

        if (value.HasValue)
        {
            WriteDateTimeOffset(w, value.Value);
        }
    }

    private static DateTimeOffset? ReadNullableDateTimeOffset(BinaryReader r) => r.ReadBoolean() ? ReadDateTimeOffset(r) : null;

    private static void WriteNullableTimeSpan(BinaryWriter w, TimeSpan? value)
    {
        w.Write(value.HasValue);

        if (value.HasValue)
        {
            w.Write(value.Value.Ticks);
        }
    }

    private static TimeSpan? ReadNullableTimeSpan(BinaryReader r) => r.ReadBoolean() ? new TimeSpan(r.ReadInt64()) : null;
}
