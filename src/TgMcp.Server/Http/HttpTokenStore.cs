using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace TgMcp.Server.Http;

/// <summary>
/// One stored credential. The token itself is never stored, only its SHA-256.
/// </summary>
/// <param name="Name">Owner-chosen name, shown in logs and the admin.</param>
/// <param name="Sha256">Lower-case hex SHA-256 of the token's UTF-8 bytes.</param>
/// <param name="CreatedAt">Creation time (UTC).</param>
public sealed record HttpTokenEntry(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt)
{
    /// <summary>Accounts this token may use (<c>/mcp/&lt;account&gt;</c>); empty = none.</summary>
    [JsonPropertyName("accounts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Accounts { get; init; }

    /// <summary>When the token stops working (UTC); null = never.</summary>
    [JsonPropertyName("expires_at")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Free text for the owner.</summary>
    [JsonPropertyName("note")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; init; }

    /// <summary>
    /// Per-account permissions: a policy object in the same schema as the policy file (<c>tgmcp.example.jsonc</c>).
    /// A missing entry means deny-all.
    /// </summary>
    [JsonPropertyName("permissions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, JsonElement>? Permissions { get; init; }

    /// <summary>True if bound to <paramref name="account"/>.</summary>
    public bool Allows(string account) => Accounts?.Contains(account, StringComparer.Ordinal) == true;

    /// <summary>True if expired at <paramref name="now"/>.</summary>
    public bool IsExpired(DateTimeOffset now) => ExpiresAt is { } e && now >= e;

    /// <summary>The permission object for <paramref name="account"/>, or null (deny-all).</summary>
    public JsonElement? PermissionsFor(string account) =>
        Permissions is not null && Permissions.TryGetValue(account, out var p) ? p : null;
}

/// <summary>
/// Named bearer tokens for <c>serve-http</c> in a JSON file (mode 0600). A token is 32 random bytes, base64url,
/// returned once by <see cref="Add(string)"/>; only its SHA-256 is written. Writes are locked and atomic
/// (<see cref="JsonFiles"/>).
/// </summary>
public sealed partial class HttpTokenStore
{
    /// <summary>Random bytes per token.</summary>
    public const int TokenBytes = 32;

    /// <summary>Longest note.</summary>
    public const int MaxNoteLength = 200;

    /// <summary>File mode of the tokens file (0600).</summary>
    public const UnixFileMode FileMode = JsonFiles.OwnerOnly;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly TimeProvider _time;

    /// <summary>Creates a store for <paramref name="path"/>.</summary>
    public HttpTokenStore(string path, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Path = System.IO.Path.GetFullPath(path);
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The tokens file.</summary>
    public string Path { get; }

    /// <summary>True if <paramref name="name"/> is 1–64 characters of letters, digits, '.', '_' or '-'.</summary>
    public static bool IsValidName(string? name) => name is not null && NameRegex().IsMatch(name);

    /// <summary>Lower-case hex SHA-256 of the token's UTF-8 bytes.</summary>
    public static string Hash(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    }

    /// <summary>A new random token (32 bytes, base64url without padding).</summary>
    public static string NewToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(TokenBytes));

    /// <summary>All entries; empty if the file does not exist. Throws <see cref="InvalidDataException"/> if it cannot be parsed.</summary>
    public IReadOnlyList<HttpTokenEntry> Load()
    {
        if (!File.Exists(Path)) return [];
        return Parse(File.ReadAllBytes(Path));
    }

    /// <summary>The entry named <paramref name="name"/>, or null.</summary>
    public HttpTokenEntry? Get(string name) => Load().FirstOrDefault(t => t.Name == name);

    /// <summary>Parses file content; throws <see cref="InvalidDataException"/> on anything unexpected.</summary>
    public static IReadOnlyList<HttpTokenEntry> Parse(ReadOnlySpan<byte> content)
    {
        try
        {
            var file = JsonSerializer.Deserialize<TokenFile>(content, Json) ?? throw new InvalidDataException("empty tokens file");
            var list = file.Tokens ?? [];
            foreach (var t in list)
            {
                if (!IsValidName(t.Name) || t.Sha256 is not { Length: 64 } || !t.Sha256.All(Uri.IsHexDigit))
                    throw new InvalidDataException("tokens file has an invalid entry");
                if (t.Accounts is not null && t.Accounts.Any(a => !TgMcp.Server.Accounts.AccountStore.IsValidName(a)))
                    throw new InvalidDataException("tokens file has an invalid account name");
            }
            if (list.Select(t => t.Name).Distinct(StringComparer.Ordinal).Count() != list.Count)
                throw new InvalidDataException("tokens file has duplicate names");
            return list;
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("tokens file is not valid JSON: " + e.Message, e);
        }
    }

    /// <summary>Creates an unbound token named <paramref name="name"/> and returns it; the caller must show it once and forget it.</summary>
    public string Add(string name) => Add(name, null, null, null, null);

    /// <summary>Creates a token and returns it (shown once). Permissions default to deny-all.</summary>
    public string Add(string name, IReadOnlyList<string>? accounts, DateTimeOffset? expiresAt, string? note,
        IReadOnlyDictionary<string, JsonElement>? permissions)
    {
        if (!IsValidName(name)) throw new ArgumentException("name must be 1-64 characters: letters, digits, '.', '_' or '-'", nameof(name));
        ValidateNote(note);
        var bound = NormalizeAccounts(accounts);
        var token = NewToken();
        Update(list =>
        {
            if (list.Any(t => t.Name == name)) throw new InvalidOperationException($"a token named '{name}' already exists; revoke it first");
            list.Add(new HttpTokenEntry(name, Hash(token), _time.GetUtcNow())
            {
                Accounts = bound.Count == 0 ? null : bound,
                ExpiresAt = expiresAt?.ToUniversalTime(),
                Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
                Permissions = permissions is null || bound.Count == 0 ? null : new Dictionary<string, JsonElement>(permissions.Where(p => bound.Contains(p.Key)), StringComparer.Ordinal),
            });
            return true;
        });
        return token;
    }

    /// <summary>Removes the token named <paramref name="name"/>; false if there was none.</summary>
    public bool Revoke(string name) => Update(list => list.RemoveAll(t => t.Name == name) > 0);

    /// <summary>
    /// Replaces the entry named <paramref name="name"/> with <paramref name="change"/>(entry) under the file lock.
    /// Returns (before, after), or null if there is no such token. Name and hash cannot be changed.
    /// </summary>
    public (HttpTokenEntry Before, HttpTokenEntry After)? Change(string name, Func<HttpTokenEntry, HttpTokenEntry> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        (HttpTokenEntry, HttpTokenEntry)? result = null;
        Update(list =>
        {
            var i = list.FindIndex(t => t.Name == name);
            if (i < 0) return false;
            var before = list[i];
            var after = change(before);
            if (after.Name != before.Name || after.Sha256 != before.Sha256 || after.CreatedAt != before.CreatedAt)
                throw new InvalidOperationException("a token's name, hash and creation time cannot change");
            ValidateNote(after.Note);
            var accounts = NormalizeAccounts(after.Accounts);
            after = after with
            {
                Accounts = accounts,
                // Permissions of accounts the token is no longer bound to are dropped.
                Permissions = after.Permissions is null ? null
                    : new Dictionary<string, JsonElement>(after.Permissions.Where(p => accounts.Contains(p.Key)), StringComparer.Ordinal),
            };
            list[i] = after;
            result = (before, after);
            return true;
        });
        return result;
    }

    /// <summary>Unbinds <paramref name="account"/> from every token (and drops its permissions); returns the names changed.</summary>
    public IReadOnlyList<string> RemoveAccount(string account)
    {
        var changed = new List<string>();
        Update(list =>
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (!list[i].Allows(account)) continue;
                list[i] = list[i] with
                {
                    Accounts = [.. list[i].Accounts!.Where(a => a != account)],
                    Permissions = list[i].Permissions is null ? null
                        : new Dictionary<string, JsonElement>(list[i].Permissions!.Where(p => p.Key != account), StringComparer.Ordinal),
                };
                changed.Add(list[i].Name);
            }
            return changed.Count > 0;
        });
        return changed;
    }

    private static List<string> NormalizeAccounts(IReadOnlyList<string>? accounts)
    {
        var list = (accounts ?? []).Select(a => a.Trim()).Where(a => a.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        foreach (var a in list)
        {
            if (!TgMcp.Server.Accounts.AccountStore.IsValidName(a))
                throw new ArgumentException($"'{a}' is not a valid account name");
        }
        return list;
    }

    private static void ValidateNote(string? note)
    {
        if (note is null) return;
        if (note.Length > MaxNoteLength) throw new ArgumentException($"note is longer than {MaxNoteLength} characters");
        if (note.Any(char.IsControl)) throw new ArgumentException("note must be one line of text");
    }

    private bool Update(Func<List<HttpTokenEntry>, bool> change) =>
        JsonFiles.Locked(Path, () =>
        {
            var list = Load().ToList();
            if (!change(list)) return false;
            JsonFiles.WriteAtomic(Path, s => JsonSerializer.Serialize(s, new TokenFile { Tokens = list }, Json));
            return true;
        });

    private sealed class TokenFile
    {
        [JsonPropertyName("tokens")]
        public List<HttpTokenEntry>? Tokens { get; set; }
    }

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$")]
    private static partial Regex NameRegex();
}
