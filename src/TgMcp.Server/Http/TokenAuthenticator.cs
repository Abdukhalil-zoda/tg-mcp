using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace TgMcp.Server.Http;

/// <summary>
/// Checks presented bearer tokens against the hashes in the tokens file. The file is checked (size, modification and creation
/// time) on every call and re-read when it changed, so <c>token revoke</c> takes effect on the next request without a
/// restart. A missing or unreadable file fails closed: no token is accepted.
/// </summary>
public sealed partial class TokenAuthenticator
{
    /// <summary>Longest accepted token (a real one is 43 characters).</summary>
    public const int MaxTokenLength = 256;

    private readonly HttpTokenStore _store;
    private readonly ILogger<TokenAuthenticator> _log;
    private readonly Lock _gate = new();
    private (long Length, DateTime Write, DateTime Change)? _stamp;
    private (string Name, byte[] Hash)[] _entries = [];

    /// <summary>Creates the authenticator for <paramref name="store"/>.</summary>
    public TokenAuthenticator(HttpTokenStore store, ILogger<TokenAuthenticator> log)
    {
        _store = store;
        _log = log;
    }

    /// <summary>Number of tokens currently accepted (re-reads the file if it changed).</summary>
    public int Count => Current().Length;

    /// <summary>The token's name, or null if it is not (or no longer) valid. Every stored hash is compared in fixed time.</summary>
    public string? Authenticate(string? token)
    {
        var entries = Current();
        if (string.IsNullOrEmpty(token) || token.Length > MaxTokenLength) return null;
        var presented = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        string? match = null;
        foreach (var (name, hash) in entries)
        {
            // No early exit: the time taken does not depend on which entry (if any) matched.
            if (CryptographicOperations.FixedTimeEquals(presented, hash)) match = name;
        }
        return match;
    }

    private (string Name, byte[] Hash)[] Current()
    {
        lock (_gate)
        {
            var stamp = Stamp(_store.Path);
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
                _entries = [.. _store.Load().Select(e => (e.Name, Convert.FromHexString(e.Sha256)))];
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

    private static (long, DateTime, DateTime)? Stamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            // HttpTokenStore replaces the file by rename, so a new file means a new creation time as well.
            return (info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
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
