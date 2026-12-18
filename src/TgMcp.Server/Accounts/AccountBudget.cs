using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TgMcp.Server.Http;

namespace TgMcp.Server.Accounts;

/// <summary>
/// The Telegram-side budgets of ONE account (<see cref="AccountLimits"/>), shared by every token of the account. One token
/// bucket per key (per chat for sendsPerMinute). A call takes one unit from each named key and from the calling token's own
/// limiter in one step under the account's lock: both must have room, and two concurrent calls can never both take the last
/// unit. The counters are written to <c>limits-state.json</c> (0600) in the account directory after every take, so a restart
/// does not refill them; a missing file starts full, an unreadable one starts EMPTY (fail closed) and refills from then.
/// Settings (<c>limits.json</c>) are re-read when the file changes; invalid settings refuse every budgeted call.
/// </summary>
public sealed partial class AccountBudget
{
    /// <summary>File name of the counters in the account directory.</summary>
    public const string StateFileName = "limits-state.json";

    private readonly string _limitsPath;
    private readonly string _statePath;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);
    private readonly Dictionary<long, Bucket> _chats = [];
    private readonly DateTimeOffset? _emptySince;
    private (long, DateTime, DateTime)? _stamp;
    private bool _loaded;
    private AccountLimits? _limits;
    private string? _limitsError;

    /// <summary>Loads the counters of the account in <paramref name="accountDir"/>.</summary>
    public AccountBudget(string accountDir, TimeProvider time, ILogger log)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountDir);
        _limitsPath = Path.Combine(accountDir, AccountLimits.FileName);
        _statePath = Path.Combine(accountDir, StateFileName);
        _time = time;
        _log = log;
        if (!File.Exists(_statePath)) return;
        try
        {
            LoadState(File.ReadAllBytes(_statePath));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or FormatException
                                       or InvalidOperationException or KeyNotFoundException)
        {
            _buckets.Clear();
            _chats.Clear();
            _emptySince = time.GetUtcNow();
            LogStateUnreadable(_statePath, e.Message);
        }
    }

    /// <summary>The current settings, or null if <c>limits.json</c> is invalid (then every budgeted call is refused).</summary>
    public AccountLimits? Limits
    {
        get
        {
            lock (_gate)
            {
                Reload();
                return _limits;
            }
        }
    }

    /// <summary>Why the settings are invalid, or null.</summary>
    public string? LimitsError
    {
        get
        {
            lock (_gate)
            {
                Reload();
                return _limitsError;
            }
        }
    }

    /// <summary>
    /// Takes one unit from every key in <paramref name="keys"/> (for <see cref="AccountLimits.SendsPerMinute"/> the bucket of
    /// <paramref name="chatId"/>) and calls <paramref name="tokenTake"/>, or takes nothing. <paramref name="tokenRefuses"/> is
    /// asked under the same lock and returns the key the calling token's own limit refuses, or null. Returns the first key in
    /// <paramref name="keys"/> that refused (token or account), or null on success.
    /// </summary>
    public string? TryTake(IReadOnlyList<string> keys, long? chatId, Func<string?> tokenRefuses, Action tokenTake)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(tokenRefuses);
        ArgumentNullException.ThrowIfNull(tokenTake);
        if (keys.Count == 0) throw new ArgumentException("no keys", nameof(keys));
        lock (_gate)
        {
            Reload();
            if (_limits is null) return keys[0];
            var now = _time.GetUtcNow();
            var token = tokenRefuses();
            var buckets = new List<Bucket>(keys.Count);
            foreach (var key in keys)
            {
                var b = BucketFor(key, chatId, now);
                if (token == key || b.Tokens < 1) return key;
                buckets.Add(b);
            }
            foreach (var b in buckets) b.Tokens -= 1;
            tokenTake();
            Save(now);
            return null;
        }
    }

    /// <summary>Whole units left now per key (sendsPerMinute: the full per-chat value; it is counted per chat).</summary>
    public IReadOnlyDictionary<string, int> Remaining()
    {
        lock (_gate)
        {
            Reload();
            var result = new Dictionary<string, int>(StringComparer.Ordinal);
            if (_limits is null) return result;
            var now = _time.GetUtcNow();
            foreach (var k in AccountLimits.Keys)
                result[k.Key] = k.PerChat ? _limits[k.Key] : (int)Math.Floor(BucketFor(k.Key, null, now).Tokens);
            return result;
        }
    }

    private Bucket BucketFor(string key, long? chatId, DateTimeOffset now)
    {
        var def = AccountLimits.Keys.FirstOrDefault(k => k.Key == key) ?? throw new ArgumentException($"unknown account limit '{key}'", nameof(key));
        var cap = _limits![key];
        Bucket? b;
        if (def.PerChat)
        {
            var id = chatId ?? throw new ArgumentException($"{key} needs a chat id", nameof(chatId));
            if (!_chats.TryGetValue(id, out b)) _chats[id] = b = NewBucket(cap);
        }
        else if (!_buckets.TryGetValue(key, out b)) _buckets[key] = b = NewBucket(cap);
        b.Refill(now, cap, def.Period);
        return b;
    }

    // A new bucket is full, unless the state file was unreadable: then it starts empty at that moment.
    private Bucket NewBucket(int cap) => _emptySince is { } since
        ? new Bucket { Cap = cap, Tokens = 0, At = since }
        : new Bucket { Cap = cap, Tokens = cap, At = _time.GetUtcNow() };

    private void Reload()
    {
        var stamp = JsonFiles.Stamp(_limitsPath);
        if (_loaded && stamp == _stamp) return;
        _loaded = true;
        _stamp = stamp;
        try
        {
            _limits = AccountLimits.Load(_limitsPath);
            _limitsError = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _limits = null;
            _limitsError = e.Message;
            LogLimitsInvalid(_limitsPath, e.Message);
        }
    }

    private void Save(DateTimeOffset now)
    {
        // Full per-chat buckets carry no information (a new one starts full): drop them so the file stays small.
        var sendsPeriod = AccountLimits.Keys.First(k => k.PerChat).Period;
        foreach (var (id, b) in _chats.ToList())
        {
            b.Refill(now, b.Cap, sendsPeriod);
            if (b.Tokens >= b.Cap) _chats.Remove(id);
        }
        try
        {
            JsonFiles.WriteAtomic(_statePath, s =>
            {
                using var w = new Utf8JsonWriter(s, new JsonWriterOptions { Indented = false });
                w.WriteStartObject();
                w.WriteNumber("version", 1);
                w.WriteStartObject("buckets");
                foreach (var (key, b) in _buckets) Write(w, key, b);
                w.WriteEndObject();
                w.WriteStartObject("chats");
                foreach (var (id, b) in _chats) Write(w, id.ToString(CultureInfo.InvariantCulture), b);
                w.WriteEndObject();
                w.WriteEndObject();
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The counters in memory still apply; only a restart would refill them.
            LogStateWriteFailed(_statePath, e.Message);
        }

        static void Write(Utf8JsonWriter w, string name, Bucket b)
        {
            w.WriteStartObject(name);
            w.WriteNumber("cap", b.Cap);
            w.WriteNumber("tokens", Math.Round(b.Tokens, 6));
            w.WriteNumber("at", b.At.ToUnixTimeMilliseconds());
            w.WriteEndObject();
        }
    }

    private void LoadState(byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        if (root.GetProperty("version").GetInt32() != 1) throw new InvalidDataException("unknown version");
        foreach (var p in root.GetProperty("buckets").EnumerateObject())
        {
            if (AccountLimits.Canonical(p.Name) is not { } key || AccountLimits.Keys.First(k => k.Key == key).PerChat)
                throw new InvalidDataException($"unknown bucket '{p.Name}'");
            _buckets[key] = Read(p.Value);
        }
        foreach (var p in root.GetProperty("chats").EnumerateObject())
            _chats[long.Parse(p.Name, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)] = Read(p.Value);

        static Bucket Read(JsonElement e)
        {
            var b = new Bucket
            {
                Cap = e.GetProperty("cap").GetInt32(),
                Tokens = e.GetProperty("tokens").GetDouble(),
                At = DateTimeOffset.FromUnixTimeMilliseconds(e.GetProperty("at").GetInt64()),
            };
            if (b.Cap < 1 || b.Tokens < 0 || b.Tokens > b.Cap || double.IsNaN(b.Tokens)) throw new InvalidDataException("bucket out of range");
            return b;
        }
    }

    private sealed class Bucket
    {
        public int Cap { get; set; }

        public double Tokens { get; set; }

        public DateTimeOffset At { get; set; }

        /// <summary>
        /// Refills for the time since <see cref="At"/>. A changed limit keeps what was used: 3 of 5 used and the limit lowered
        /// to 4 leaves 1, raised to 10 leaves 7.
        /// </summary>
        public void Refill(DateTimeOffset now, int cap, TimeSpan period)
        {
            if (cap != Cap)
            {
                var used = Cap - Tokens;
                Tokens = Math.Max(0, cap - used);
                Cap = cap;
            }
            var elapsed = now - At;
            if (elapsed > TimeSpan.Zero) Tokens = Math.Min(Cap, Tokens + (elapsed.TotalSeconds * Cap / period.TotalSeconds));
            if (Tokens > Cap) Tokens = Cap;
            At = now;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "limits: {Path} cannot be read ({Error}); the account's budgets start EMPTY and refill from now")]
    private partial void LogStateUnreadable(string path, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "limits: {Path} cannot be written ({Error}); counting continues in memory")]
    private partial void LogStateWriteFailed(string path, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "limits: {Path} is invalid ({Error}); every rate-limited call on this account is refused until it is fixed")]
    private partial void LogLimitsInvalid(string path, string error);
}
