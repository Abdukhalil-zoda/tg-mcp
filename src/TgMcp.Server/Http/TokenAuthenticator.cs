using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace TgMcp.Server.Http;

/// <summary>Outcome of checking a presented token.</summary>
public enum TokenCheck
{
    /// <summary>No usable token was presented, or it matches no entry.</summary>
    Unknown,

    /// <summary>The token matches an entry whose expiry has passed.</summary>
    Expired,

    /// <summary>Valid.</summary>
    Ok,
}

/// <summary>
/// Checks presented bearer tokens against the hashes in the tokens file. The file is checked (size, modification and creation
/// time) on every call and re-read when it changed, so revoking, expiring, rebinding or changing permissions takes effect on
/// the next request without a restart. Expiry is evaluated on every call. A missing or unreadable file fails closed.
/// </summary>
public sealed partial class TokenAuthenticator
{
    /// <summary>Longest accepted token (a real one is 43 characters).</summary>
    public const int MaxTokenLength = 256;

    private readonly HttpTokenStore _store;
    private readonly TimeProvider _time;
    private readonly ILogger<TokenAuthenticator> _log;
    private readonly Lock _gate = new();
    private (long Length, DateTime Write, DateTime Change)? _stamp;
    private (HttpTokenEntry Entry, byte[] Hash)[] _entries = [];

    /// <summary>Creates the authenticator for <paramref name="store"/>.</summary>
    public TokenAuthenticator(HttpTokenStore store, ILogger<TokenAuthenticator> log)
        : this(store, TimeProvider.System, log)
    {
    }

    /// <summary>Creates the authenticator for <paramref name="store"/> with a clock for expiry.</summary>
    public TokenAuthenticator(HttpTokenStore store, TimeProvider time, ILogger<TokenAuthenticator> log)
    {
        _store = store;
        _time = time;
        _log = log;
    }

    /// <summary>Number of tokens in the file (re-reads it if it changed), expired ones included.</summary>
    public int Count => Current().Length;

    /// <summary>All current entries (re-reads the file if it changed).</summary>
    public IReadOnlyList<HttpTokenEntry> Entries => [.. Current().Select(e => e.Entry)];

    /// <summary>The token's name, or null if it is not (or no longer) valid.</summary>
    public string? Authenticate(string? token) => Check(token) is (TokenCheck.Ok, { } e) ? e.Name : null;

    /// <summary>Checks a token. Every stored hash is compared in fixed time; the entry is returned for Ok and Expired.</summary>
    public (TokenCheck Result, HttpTokenEntry? Entry) Check(string? token)
    {
        var entries = Current();
        if (string.IsNullOrEmpty(token) || token.Length > MaxTokenLength) return (TokenCheck.Unknown, null);
        var presented = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        HttpTokenEntry? match = null;
        foreach (var (entry, hash) in entries)
        {
            // No early exit: the time taken does not depend on which entry (if any) matched.
            if (CryptographicOperations.FixedTimeEquals(presented, hash)) match = entry;
        }
        if (match is null) return (TokenCheck.Unknown, null);
        return match.IsExpired(_time.GetUtcNow()) ? (TokenCheck.Expired, match) : (TokenCheck.Ok, match);
    }

    private (HttpTokenEntry Entry, byte[] Hash)[] Current()
    {
        lock (_gate)
        {
            var stamp = JsonFiles.Stamp(_store.Path);
            if (stamp == _stamp) return _entries;
            _stamp = stamp;
            if (stamp is null)
            {
                _entries = [];
                LogNoFile(_store.Path);
                return _entries;
            }
            try
            {
                _entries = [.. _store.Load().Select(e => (e, Convert.FromHexString(e.Sha256)))];
                if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(_store.Path) & ~HttpTokenStore.FileMode) != 0)
                    LogWideMode(_store.Path);
                LogLoaded(_entries.Length);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                _entries = [];
                LogUnreadable(_store.Path, e.Message);
            }
            return _entries;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "http: {Count} token(s) loaded")]
    private partial void LogLoaded(int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "http: tokens file {Path} not found; every request is refused")]
    private partial void LogNoFile(string path);

    [LoggerMessage(Level = LogLevel.Error, Message = "http: tokens file {Path} cannot be read ({Error}); every request is refused")]
    private partial void LogUnreadable(string path, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "http: tokens file {Path} is readable by others; run chmod 600 on it")]
    private partial void LogWideMode(string path);
}
