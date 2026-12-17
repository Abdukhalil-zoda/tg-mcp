using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace TgMcp.Server.Http;

/// <summary>One stored credential: a name, the SHA-256 of the token (hex) and when it was created. The token itself is never stored.</summary>
/// <param name="Name">Owner-chosen name, shown in logs when a session starts.</param>
/// <param name="Sha256">Lower-case hex SHA-256 of the token's UTF-8 bytes.</param>
/// <param name="CreatedAt">Creation time (UTC).</param>
public sealed record HttpTokenEntry(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt);

/// <summary>
/// Named bearer tokens for <c>serve-http</c> in a JSON file (mode 0600). A token is 32 random bytes, base64url,
/// returned once by <see cref="Add"/>; only its SHA-256 is written. Writes go to a temp file that is renamed over the
/// old one, so a reader never sees a half-written file.
/// </summary>
public sealed partial class HttpTokenStore
{
    /// <summary>Random bytes per token.</summary>
    public const int TokenBytes = 32;

    /// <summary>File mode of the tokens file (0600).</summary>
    public const UnixFileMode FileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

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

    /// <summary>Creates a token named <paramref name="name"/> and returns it; the caller must show it once and forget it.</summary>
    public string Add(string name)
    {
        if (!IsValidName(name)) throw new ArgumentException("name must be 1-64 characters: letters, digits, '.', '_' or '-'", nameof(name));
        var token = NewToken();
        Update(list =>
        {
            if (list.Any(t => t.Name == name)) throw new InvalidOperationException($"a token named '{name}' already exists; revoke it first");
            list.Add(new HttpTokenEntry(name, Hash(token), _time.GetUtcNow()));
            return true;
        });
        return token;
    }

    /// <summary>Removes the token named <paramref name="name"/>; false if there was none.</summary>
    public bool Revoke(string name) => Update(list => list.RemoveAll(t => t.Name == name) > 0);

    private bool Update(Func<List<HttpTokenEntry>, bool> change)
    {
        var dir = System.IO.Path.GetDirectoryName(Path)!;
        Directory.CreateDirectory(dir);
        using var _ = AcquireLock(dir);
        var list = Load().ToList();
        if (!change(list)) return false;
        var tmp = System.IO.Path.Combine(dir, "." + System.IO.Path.GetFileName(Path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        var options = new FileStreamOptions { Mode = System.IO.FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = FileMode;
        try
        {
            using (var stream = new FileStream(tmp, options))
            {
                JsonSerializer.Serialize(stream, new TokenFile { Tokens = list }, Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, Path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
        return true;
    }

    private FileStream AcquireLock(string dir)
    {
        var lockPath = System.IO.Path.Combine(dir, "." + System.IO.Path.GetFileName(Path) + ".lock");
        var options = new FileStreamOptions { Mode = System.IO.FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = FileMode;
        for (var i = 0; ; i++)
        {
            try
            {
                return new FileStream(lockPath, options);
            }
            catch (IOException) when (i < 50)
            {
                Thread.Sleep(100);
            }
        }
    }

    private sealed class TokenFile
    {
        [JsonPropertyName("tokens")]
        public List<HttpTokenEntry>? Tokens { get; set; }
    }

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$")]
    private static partial Regex NameRegex();
}
