using System.Text.Json;
using TgMcp.Server.Accounts;
using TgMcp.Server.Admin;
using TgMcp.Server.Http;

namespace TgMcp.Server.Cli;

/// <summary>
/// Owner CLI for the accounts of <c>serve-http</c>: <c>account list|add|remove|disable|enable|import</c>. Never contacts Telegram.
/// A running daemon picks up changes on its next request (removing or disabling closes the account's TDLib client).
/// </summary>
public static class AccountCommandsCli
{
    /// <summary>Usage text.</summary>
    public const string Usage = """
        usage: tgmcp account list
               tgmcp account add <name> [--note <text>]           (then log in: admin page, or `tgmcp login --account <name>`)
               tgmcp account disable <name> | account enable <name>
               tgmcp account remove <name> --yes                  (data moved to accounts/.removed/, nothing deleted)
               tgmcp account import <name> --from-data <dir> [--policy <file>] [--database-key-file <path>]
                   copies an existing single-account data dir (TDLib session, drafts, sent-log) into accounts/<name>/
                   without changing the source, and turns the policy file into the preset "imported" for tokens;
                   the policy's limits become the account limits
               tgmcp account limits <name> [--set key=value[,key=value...]]
                   shows or changes the account limits: Telegram-side budgets shared by ALL tokens of the account
                   (a token's own limits are a lower cap on top). Keys: ratePerMinute, sendsPerMinute, newChatsPerDay,
                   joinsPerHour, joinsPerDay, addsPerHour, addsPerDay, publicSearchesPerHour
        """;

    /// <summary>Files of a single-account data dir that are not copied by <c>import</c> (daemon-wide state).</summary>
    public static readonly IReadOnlySet<string> NotImported = new HashSet<string>(StringComparer.Ordinal)
    {
        "http-tokens.json", "http-token-usage.json", "accounts.json", "accounts", "admin.json", "admin-audit.jsonl",
        AccountLimits.FileName, AccountBudget.StateFileName,
    };

    /// <summary>Runs one account command; returns the process exit code.</summary>
    public static async Task<int> RunAsync(string[] args, AdminActions actions, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(actions);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        var store = actions.Accounts;
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        try
        {
            var a = CliArgs.Parse(args.Skip(1), "yes");
            switch (sub)
            {
                case "list" when a.Positional.Count == 0:
                {
                    var list = store.Load();
                    if (list.Count == 0) output.WriteLine("no accounts");
                    var tokens = actions.Tokens.Load();
                    foreach (var e in list)
                    {
                        var dir = store.AccountDir(e.Name);
                        var session = Directory.Exists(Path.Combine(dir, "tdlib")) && Directory.EnumerateFileSystemEntries(Path.Combine(dir, "tdlib")).Any();
                        output.WriteLine($"{e.Name}  {(e.Disabled ? "disabled" : "enabled")}  session {(session ? "saved" : "none (log in)")}"
                            + $"  imported policy {(File.Exists(store.ImportedPolicyPath(e.Name)) ? "yes" : "no")}"
                            + $"  tokens {Names(tokens.Where(t => t.Allows(e.Name)).Select(t => t.Name))}"
                            + $"  created {e.CreatedAt.UtcDateTime:yyyy-MM-dd HH:mm}Z");
                    }
                    return 0;
                }
                case "add" when a.Positional.Count == 1:
                    a.Only("note");
                    actions.AddAccount("cli", a.Positional[0], a.Get("note"));
                    output.WriteLine($"account '{a.Positional[0]}' added ({store.AccountDir(a.Positional[0])}); log in from the admin page or with `tgmcp login --account {a.Positional[0]}`");
                    return 0;
                case "disable" or "enable" when a.Positional.Count == 1:
                    a.Only();
                    if (!await actions.SetDisabledAsync("cli", a.Positional[0], sub == "disable").ConfigureAwait(false))
                        throw new ArgumentException($"no account named '{a.Positional[0]}'");
                    output.WriteLine($"account '{a.Positional[0]}' {sub}d");
                    return 0;
                case "remove" when a.Positional.Count == 1:
                {
                    a.Only("yes");
                    if (!a.Has("yes"))
                    {
                        error.WriteLine("account remove: add --yes to confirm (the data dir is moved to accounts/.removed/, tokens are unbound)");
                        return 2;
                    }
                    var moved = await actions.RemoveAccountAsync("cli", a.Positional[0]).ConfigureAwait(false) ?? throw new ArgumentException($"no account named '{a.Positional[0]}'");
                    output.WriteLine($"account '{a.Positional[0]}' removed; its data is in {moved}. The Telegram session is still valid: end it in Telegram, Settings, Devices, if needed.");
                    return 0;
                }
                case "import" when a.Positional.Count == 1 && a.Get("from-data") is { } from:
                    a.Only("from-data", "policy", "database-key-file");
                    Import(actions, a.Positional[0], from, a.Get("policy"), a.Get("database-key-file"), output);
                    return 0;
                case "limits" when a.Positional.Count == 1:
                {
                    a.Only("set");
                    var name = a.Positional[0];
                    AccountLimits shown;
                    if (a.Get("set") is { } set)
                    {
                        var (before, after) = actions.SetAccountLimits("cli", name, CliArgs.List(set).Select(AccountLimits.ParseAssignment));
                        foreach (var k in AccountLimits.Keys.Where(k => before[k.Key] != after[k.Key]))
                            output.WriteLine($"{k.Key}: {before[k.Key]} -> {after[k.Key]}");
                        shown = after;
                    }
                    else shown = actions.AccountLimitsOf(name);
                    output.WriteLine($"account '{name}' limits (shared by all its tokens; a token's own limits are a lower cap):");
                    foreach (var k in AccountLimits.Keys) output.WriteLine($"  {k.Key,-22} {shown[k.Key],6}   {k.Help}");
                    return 0;
                }
                default:
                    error.WriteLine(Usage);
                    return 2;
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            error.WriteLine("account: " + e.Message);
            return 1;
        }
    }

    /// <summary>
    /// Imports a single-account data dir as account <paramref name="name"/>: validates the policy file first, adds the account,
    /// COPIES the data (the source is only read; mount it read-only), writes the preset "imported". On a copy error the new
    /// account is removed again (its partial copy goes to accounts/.removed/).
    /// </summary>
    public static void Import(AdminActions actions, string name, string fromDataDir, string? policyFile, string? databaseKeyFile, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(actions);
        ArgumentNullException.ThrowIfNull(output);
        var store = actions.Accounts;
        var source = Path.GetFullPath(fromDataDir);
        var tdlib = Path.Combine(source, "tdlib");
        if (!Directory.Exists(tdlib) || !Directory.EnumerateFileSystemEntries(tdlib).Any())
            throw new ArgumentException($"{source} has no TDLib session (tdlib/ is missing or empty)");
        if (store.AccountDir(name).StartsWith(source + Path.DirectorySeparatorChar, StringComparison.Ordinal) || source == store.DataDir)
            throw new ArgumentException("the source must be another directory than the multi-account data dir (copy, do not convert in place)");
        if (databaseKeyFile is not null && !File.Exists(databaseKeyFile)) throw new ArgumentException($"{databaseKeyFile} does not exist");

        JsonElement? permissions = null;
        string? mediaDir = null, mediaHostDir = null;
        if (policyFile is not null)
            (permissions, mediaDir, mediaHostDir) = TokenPermissions.FromPolicyFile(File.ReadAllText(policyFile), actions.Environment);

        store.Add(name, "imported", e => e with { MediaDir = mediaDir, MediaHostDir = mediaHostDir, DatabaseKeyFile = databaseKeyFile });
        var dest = store.AccountDir(name);
        long files = 0;
        AccountLimits limits;
        try
        {
            foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
            {
                if (NotImported.Contains(entry.Name) || entry.Name.StartsWith('.')) continue;
                files += Copy(entry, Path.Combine(dest, entry.Name));
            }
            if (permissions is { } p)
                JsonFiles.WriteAtomic(store.ImportedPolicyPath(name), s => JsonSerializer.Serialize(s, p, new JsonSerializerOptions { WriteIndented = true }));
            // The account's shared budgets start at the imported policy's limits (the old single-account behaviour).
            limits = permissions is null ? AccountLimits.Defaults : AccountLimits.FromConfig(TokenPermissions.Parse(permissions, actions.Environment));
            limits.Save(store.LimitsPath(name));
        }
        catch
        {
            store.Remove(name);
            throw;
        }
        actions.Audit.Write("cli", "account.import", new Dictionary<string, object?>
        {
            ["account"] = name,
            ["files"] = files,
            ["policy_imported"] = permissions is not null,
            ["policy_sha256"] = permissions is null ? null : TokenPermissions.ShortSha(TokenPermissions.Parse(permissions, actions.Environment)),
            ["media_dir"] = mediaDir,
            ["limits"] = limits.ToDictionary(),
        });
        output.WriteLine($"account '{name}' imported: {files} file(s) copied from {source} to {dest} (the source was not changed)");
        output.WriteLine(permissions is null
            ? "no policy imported: new tokens start deny-all"
            : $"policy imported as preset \"imported\"; give a token today's rights with: tgmcp token add <name> --account {name} --preset imported");
        output.WriteLine($"account limits (shared by all tokens of '{name}'): {limits}");
        if (mediaDir is not null) output.WriteLine($"media.dir {mediaDir} is now an account setting (mount it at the same path in the serve-http container)");
        output.WriteLine("Do not start the old single-account container again while serve-http serves this account: one Telegram session must not run in two places.");
    }

    private static string Names(IEnumerable<string> names) => string.Join(",", names) is { Length: > 0 } n ? n : "-";

    private static long Copy(FileSystemInfo entry, string target)
    {
        switch (entry)
        {
            case DirectoryInfo dir:
                AccountStore.CreatePrivateDir(target);
                long n = 0;
                foreach (var child in dir.EnumerateFileSystemInfos()) n += Copy(child, Path.Combine(target, child.Name));
                return n;
            case FileInfo file when file.LinkTarget is null:
                file.CopyTo(target, overwrite: false);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                return 1;
            default:
                return 0; // symlinks are not followed
        }
    }
}
