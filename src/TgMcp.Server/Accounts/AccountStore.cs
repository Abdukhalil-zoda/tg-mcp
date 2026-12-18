using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using TgMcp.Server.Http;

namespace TgMcp.Server.Accounts;

/// <summary>One Telegram account served by the daemon. Its TDLib data lives in <c>{DataDir}/accounts/&lt;name&gt;/</c>.</summary>
/// <param name="Name">Lower-case name, also the MCP path <c>/mcp/&lt;name&gt;</c>.</param>
/// <param name="CreatedAt">When it was added (UTC).</param>
public sealed record AccountEntry(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt)
{
    /// <summary>A disabled account keeps its data but answers 403 and has no TDLib client running.</summary>
    [JsonPropertyName("disabled")]
    public bool Disabled { get; init; }

    /// <summary>Free text for the owner.</summary>
    [JsonPropertyName("note")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; init; }

    /// <summary>Optional file with this account's TDLib database key; default: the daemon's TGMCP_DatabaseKey(File).</summary>
    [JsonPropertyName("database_key_file")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DatabaseKeyFile { get; init; }

    /// <summary>Media directory for download_media (default {account dir}/media); from an imported policy's media.dir.</summary>
    [JsonPropertyName("media_dir")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MediaDir { get; init; }

    /// <summary>Host-side path of <see cref="MediaDir"/> (string mapping only).</summary>
    [JsonPropertyName("media_host_dir")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MediaHostDir { get; init; }
}

/// <summary>
/// The account manifest <c>{DataDir}/accounts.json</c> (0600) and the per-account directories (0700). Locked, atomic writes
/// shared by the daemon (admin) and the CLI; the daemon re-reads the manifest when it changes.
/// </summary>
public sealed partial class AccountStore
{
    /// <summary>Most accounts in one daemon (each runs its own TDLib client).</summary>
    public const int MaxAccounts = 16;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly TimeProvider _time;

    /// <summary>Creates the store under <paramref name="dataDir"/>.</summary>
    public AccountStore(string dataDir, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDir);
        DataDir = Path.GetFullPath(dataDir);
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Data root.</summary>
    public string DataDir { get; }

    /// <summary>The manifest.</summary>
    public string ManifestPath => Path.Combine(DataDir, "accounts.json");

    /// <summary>Parent of the account directories.</summary>
    public string AccountsRoot => Path.Combine(DataDir, "accounts");

    /// <summary>The data directory of <paramref name="name"/>.</summary>
    public string AccountDir(string name) => Path.Combine(AccountsRoot, name);

    /// <summary>The imported policy preset of <paramref name="name"/> (written by <c>account import</c>).</summary>
    public string ImportedPolicyPath(string name) => Path.Combine(AccountDir(name), "imported-policy.json");

    /// <summary>The account-level limits of <paramref name="name"/> (<see cref="AccountLimits"/>), shared by all its tokens.</summary>
    public string LimitsPath(string name) => Path.Combine(AccountDir(name), AccountLimits.FileName);

    /// <summary>True for 1–32 characters: lower-case letters, digits, '_' or '-', starting with a letter or digit.</summary>
    public static bool IsValidName(string? name) => name is not null && NameRegex().IsMatch(name);

    /// <summary>All accounts; empty if there is no manifest. Throws <see cref="InvalidDataException"/> on a corrupt file.</summary>
    public IReadOnlyList<AccountEntry> Load()
    {
        if (!File.Exists(ManifestPath)) return [];
        try
        {
            var file = JsonSerializer.Deserialize<ManifestFile>(File.ReadAllBytes(ManifestPath), Json) ?? throw new InvalidDataException("empty accounts file");
            var list = file.Accounts ?? [];
            if (list.Any(a => !IsValidName(a.Name))) throw new InvalidDataException("accounts file has an invalid name");
            if (list.Select(a => a.Name).Distinct(StringComparer.Ordinal).Count() != list.Count) throw new InvalidDataException("accounts file has duplicate names");
            return list;
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("accounts file is not valid JSON: " + e.Message, e);
        }
    }

    /// <summary>The account named <paramref name="name"/>, or null.</summary>
    public AccountEntry? Get(string name) => Load().FirstOrDefault(a => a.Name == name);

    /// <summary>Adds an account and creates its directory (0700). Throws if the name is invalid or taken.</summary>
    public AccountEntry Add(string name, string? note = null, Func<AccountEntry, AccountEntry>? configure = null)
    {
        if (!IsValidName(name)) throw new ArgumentException("account name must be 1-32 characters: a-z, 0-9, '_' or '-' (start with a letter or digit)", nameof(name));
        if (note is { Length: > HttpTokenStore.MaxNoteLength } || note?.Any(char.IsControl) == true) throw new ArgumentException("note must be one line of at most 200 characters");
        AccountEntry? added = null;
        Update(list =>
        {
            if (list.Any(a => a.Name == name)) throw new InvalidOperationException($"an account named '{name}' already exists");
            if (list.Count >= MaxAccounts) throw new InvalidOperationException($"at most {MaxAccounts} accounts");
            if (Directory.Exists(AccountDir(name)) && Directory.EnumerateFileSystemEntries(AccountDir(name)).Any())
                throw new InvalidOperationException($"{AccountDir(name)} already exists and is not empty; move it away first");
            CreatePrivateDir(AccountsRoot);
            CreatePrivateDir(AccountDir(name));
            added = new AccountEntry(name, _time.GetUtcNow()) { Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim() };
            if (configure is not null) added = configure(added) with { Name = name };
            list.Add(added);
            return true;
        });
        return added!;
    }

    /// <summary>Changes an account under the lock; returns the new entry or null if there is none.</summary>
    public AccountEntry? Change(string name, Func<AccountEntry, AccountEntry> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        AccountEntry? result = null;
        Update(list =>
        {
            var i = list.FindIndex(a => a.Name == name);
            if (i < 0) return false;
            result = change(list[i]) with { Name = name, CreatedAt = list[i].CreatedAt };
            list[i] = result;
            return true;
        });
        return result;
    }

    /// <summary>
    /// Removes the account from the manifest and moves its directory to <c>accounts/.removed/&lt;name&gt;-&lt;UTC time&gt;</c>
    /// (nothing is deleted). Returns the new location, or null if there was no such account.
    /// </summary>
    public string? Remove(string name)
    {
        string? movedTo = null;
        var removed = Update(list =>
        {
            if (list.RemoveAll(a => a.Name == name) == 0) return false;
            var dir = AccountDir(name);
            if (Directory.Exists(dir))
            {
                var bin = Path.Combine(AccountsRoot, ".removed");
                CreatePrivateDir(bin);
                movedTo = Path.Combine(bin, $"{name}-{_time.GetUtcNow().UtcDateTime:yyyyMMddTHHmmssZ}");
                Directory.Move(dir, movedTo);
            }
            return true;
        });
        return removed ? movedTo ?? "" : null;
    }

    /// <summary>Creates <paramref name="path"/> with mode 0700 if missing.</summary>
    public static void CreatePrivateDir(string path)
    {
        if (Directory.Exists(path)) return;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private bool Update(Func<List<AccountEntry>, bool> change) =>
        JsonFiles.Locked(ManifestPath, () =>
        {
            var list = Load().ToList();
            if (!change(list)) return false;
            JsonFiles.WriteAtomic(ManifestPath, s => JsonSerializer.Serialize(s, new ManifestFile { Accounts = list }, Json));
            return true;
        });

    private sealed class ManifestFile
    {
        [JsonPropertyName("accounts")]
        public List<AccountEntry>? Accounts { get; set; }
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,31}$")]
    private static partial Regex NameRegex();
}
