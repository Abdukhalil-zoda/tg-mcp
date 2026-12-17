using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TgMcp.Server.Http;

namespace TgMcp.Server.Admin;

/// <summary>
/// The admin credential in <c>{DataDir}/admin.json</c> (0600): a PBKDF2-SHA256 password hash and/or a one-time bootstrap token
/// (SHA-256, expires, consumed on first use). Neither the password nor the token is ever stored or logged.
/// </summary>
public sealed class AdminCredentials
{
    /// <summary>PBKDF2 iterations (OWASP 2023 guidance for PBKDF2-HMAC-SHA256).</summary>
    public const int Iterations = 600_000;

    /// <summary>Shortest accepted password.</summary>
    public const int MinPasswordLength = 12;

    /// <summary>How long a bootstrap token is valid.</summary>
    public static readonly TimeSpan BootstrapLifetime = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly TimeProvider _time;

    /// <summary>Creates the store for <paramref name="path"/>.</summary>
    public AdminCredentials(string path, TimeProvider? time = null)
    {
        Path = System.IO.Path.GetFullPath(path);
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The credential file.</summary>
    public string Path { get; }

    /// <summary>The file next to the data root.</summary>
    public static string PathIn(string dataDir) => System.IO.Path.Combine(dataDir, "admin.json");

    /// <summary>True if a password is set or an unexpired bootstrap token exists.</summary>
    public bool IsConfigured
    {
        get
        {
            var f = Load();
            return f.Password is not null || (f.Bootstrap is { } b && b.ExpiresAt > _time.GetUtcNow());
        }
    }

    /// <summary>Sets (replaces) the password. Throws <see cref="ArgumentException"/> if it is too short.</summary>
    public void SetPassword(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        if (password.Length < MinPasswordLength) throw new ArgumentException($"the password must have at least {MinPasswordLength} characters");
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);
        Update(f => f with
        {
            Password = new PasswordHash("pbkdf2-sha256", Iterations, Convert.ToBase64String(salt), Convert.ToBase64String(hash), _time.GetUtcNow()),
            Bootstrap = null,
        });
    }

    /// <summary>Creates a one-time bootstrap token (replacing an older one) and returns it; show it once.</summary>
    public string CreateBootstrapToken()
    {
        var token = HttpTokenStore.NewToken();
        Update(f => f with { Bootstrap = new BootstrapToken(HttpTokenStore.Hash(token), _time.GetUtcNow() + BootstrapLifetime) });
        return token;
    }

    /// <summary>How a login secret matched.</summary>
    public enum Match
    {
        /// <summary>Neither the password nor a bootstrap token.</summary>
        None,

        /// <summary>The password.</summary>
        Password,

        /// <summary>The bootstrap token (now consumed).</summary>
        Bootstrap,
    }

    /// <summary>Checks a login secret in fixed time; a matching bootstrap token is consumed.</summary>
    public Match Verify(string? secret)
    {
        if (string.IsNullOrEmpty(secret) || secret.Length > 1024) return Match.None;
        var f = Load();
        if (f.Password is { Algorithm: "pbkdf2-sha256" } p)
        {
            var salt = Convert.FromBase64String(p.Salt);
            var expected = Convert.FromBase64String(p.Hash);
            var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(secret), salt, p.Iterations, HashAlgorithmName.SHA256, expected.Length);
            if (CryptographicOperations.FixedTimeEquals(actual, expected)) return Match.Password;
        }
        if (f.Bootstrap is { } b && b.ExpiresAt > _time.GetUtcNow()
            && CryptographicOperations.FixedTimeEquals(Convert.FromHexString(HttpTokenStore.Hash(secret)), Convert.FromHexString(b.Sha256)))
        {
            var consumed = false;
            Update(cur =>
            {
                consumed = cur.Bootstrap?.Sha256 == b.Sha256;
                return cur with { Bootstrap = null };
            });
            return consumed ? Match.Bootstrap : Match.None;
        }
        return Match.None;
    }

    private CredentialFile Load()
    {
        try
        {
            return File.Exists(Path) ? JsonSerializer.Deserialize<CredentialFile>(File.ReadAllBytes(Path), Json) ?? new CredentialFile() : new CredentialFile();
        }
        catch (JsonException)
        {
            return new CredentialFile(); // unreadable = no credential: nobody can log in until it is set again
        }
    }

    private void Update(Func<CredentialFile, CredentialFile> change) =>
        JsonFiles.Locked(Path, () =>
        {
            var next = change(Load());
            JsonFiles.WriteAtomic(Path, s => JsonSerializer.Serialize(s, next, Json));
            return true;
        });

    private sealed record CredentialFile
    {
        [JsonPropertyName("password")]
        public PasswordHash? Password { get; init; }

        [JsonPropertyName("bootstrap")]
        public BootstrapToken? Bootstrap { get; init; }
    }

    private sealed record PasswordHash(
        [property: JsonPropertyName("alg")] string Algorithm,
        [property: JsonPropertyName("iterations")] int Iterations,
        [property: JsonPropertyName("salt")] string Salt,
        [property: JsonPropertyName("hash")] string Hash,
        [property: JsonPropertyName("set_at")] DateTimeOffset SetAt);

    private sealed record BootstrapToken(
        [property: JsonPropertyName("sha256")] string Sha256,
        [property: JsonPropertyName("expires_at")] DateTimeOffset ExpiresAt);
}

/// <summary>One admin browser session (server-side; the cookie holds only a random id).</summary>
public sealed class AdminSession
{
    internal AdminSession(string csrf, DateTimeOffset created)
    {
        Csrf = csrf;
        Created = created;
        LastSeen = created;
    }

    /// <summary>The CSRF token every form of this session carries.</summary>
    public string Csrf { get; }

    /// <summary>Login time.</summary>
    public DateTimeOffset Created { get; }

    /// <summary>Last request.</summary>
    public DateTimeOffset LastSeen { get; internal set; }

    /// <summary>True if the login used the bootstrap token (the UI then asks for a password).</summary>
    public bool ViaBootstrap { get; internal set; }
}

/// <summary>
/// In-memory admin sessions keyed by the SHA-256 of a random 32-byte id: 30 minutes idle, 12 hours at most, at most 20 at a
/// time. A restart logs everybody out.
/// </summary>
public sealed class AdminSessions
{
    /// <summary>Idle timeout.</summary>
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(30);

    /// <summary>Absolute lifetime.</summary>
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromHours(12);

    /// <summary>Most concurrent sessions (the oldest is dropped).</summary>
    public const int MaxSessions = 20;

    private readonly Dictionary<string, AdminSession> _sessions = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly TimeProvider _time;

    /// <summary>Creates the store.</summary>
    public AdminSessions(TimeProvider time) => _time = time;

    /// <summary>Starts a session and returns its cookie value.</summary>
    public (string Id, AdminSession Session) Create(bool viaBootstrap)
    {
        var id = HttpTokenStore.NewToken();
        var session = new AdminSession(HttpTokenStore.NewToken(), _time.GetUtcNow()) { ViaBootstrap = viaBootstrap };
        lock (_gate)
        {
            Prune();
            if (_sessions.Count >= MaxSessions)
                _sessions.Remove(_sessions.MinBy(kv => kv.Value.LastSeen).Key);
            _sessions[HttpTokenStore.Hash(id)] = session;
        }
        return (id, session);
    }

    /// <summary>The live session for a cookie value, or null.</summary>
    public AdminSession? Get(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 128) return null;
        var key = HttpTokenStore.Hash(id);
        lock (_gate)
        {
            if (!_sessions.TryGetValue(key, out var s)) return null;
            var now = _time.GetUtcNow();
            if (now - s.LastSeen > IdleTimeout || now - s.Created > MaxLifetime)
            {
                _sessions.Remove(key);
                return null;
            }
            s.LastSeen = now;
            return s;
        }
    }

    /// <summary>Ends a session.</summary>
    public void Remove(string? id)
    {
        if (string.IsNullOrEmpty(id)) return;
        lock (_gate) _sessions.Remove(HttpTokenStore.Hash(id));
    }

    /// <summary>Ends every session except <paramref name="keep"/> (after a password change).</summary>
    public void RemoveOthers(AdminSession keep)
    {
        lock (_gate)
        {
            foreach (var key in _sessions.Where(kv => !ReferenceEquals(kv.Value, keep)).Select(kv => kv.Key).ToList()) _sessions.Remove(key);
        }
    }

    private void Prune()
    {
        var now = _time.GetUtcNow();
        foreach (var key in _sessions.Where(kv => now - kv.Value.LastSeen > IdleTimeout || now - kv.Value.Created > MaxLifetime).Select(kv => kv.Key).ToList())
            _sessions.Remove(key);
    }
}
