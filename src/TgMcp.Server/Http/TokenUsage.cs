using System.Collections.Concurrent;
using System.Text.Json;

namespace TgMcp.Server.Http;

/// <summary>
/// When each token was last used. Kept in memory per request and written to <c>http-token-usage.json</c> (0600) at most once a
/// minute and on shutdown, so the tokens file itself is not rewritten on every request. Names and times only.
/// </summary>
public sealed class TokenUsage
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _seen = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    private int _dirty;

    /// <summary>Creates the tracker for <paramref name="path"/>; known times are loaded from it.</summary>
    public TokenUsage(string path, TimeProvider time)
    {
        Path = System.IO.Path.GetFullPath(path);
        _time = time;
        foreach (var (k, v) in Load(Path)) _seen[k] = v;
    }

    /// <summary>The usage file.</summary>
    public string Path { get; }

    /// <summary>The usage file next to a tokens file.</summary>
    public static string PathFor(string tokensFile) =>
        System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(tokensFile))!, "http-token-usage.json");

    /// <summary>Records a use now.</summary>
    public void Touch(string name)
    {
        _seen[name] = _time.GetUtcNow();
        Volatile.Write(ref _dirty, 1);
    }

    /// <summary>Last use, or null.</summary>
    public DateTimeOffset? LastUsed(string name) => _seen.TryGetValue(name, out var t) ? t : null;

    /// <summary>Writes the file if anything changed; names in <paramref name="keep"/> only (revoked tokens are dropped).</summary>
    public void Flush(IReadOnlySet<string>? keep = null)
    {
        if (Interlocked.Exchange(ref _dirty, 0) == 0 && keep is null) return;
        if (keep is not null)
        {
            foreach (var k in _seen.Keys.Where(k => !keep.Contains(k)).ToList()) _seen.TryRemove(k, out _);
        }
        var snapshot = _seen.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        try
        {
            JsonFiles.WriteAtomic(Path, s => JsonSerializer.Serialize(s, snapshot));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Volatile.Write(ref _dirty, 1); // try again next time
        }
    }

    /// <summary>Reads a usage file (empty if missing or unreadable).</summary>
    public static IReadOnlyDictionary<string, DateTimeOffset> Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new Dictionary<string, DateTimeOffset>();
            return JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(File.ReadAllBytes(path)) ?? [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new Dictionary<string, DateTimeOffset>();
        }
    }
}
