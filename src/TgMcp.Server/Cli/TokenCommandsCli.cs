using TgMcp.Server.Accounts;
using TgMcp.Server.Admin;
using TgMcp.Server.Http;

namespace TgMcp.Server.Cli;

/// <summary>
/// Owner CLI for <c>serve-http</c> tokens: <c>token add|list|show|revoke|expire|bind|grant</c>. Never contacts Telegram. A running
/// daemon applies every change from the next request.
/// </summary>
public static class TokenCommandsCli
{
    /// <summary>Usage text.</summary>
    public const string Usage = """
        usage: tgmcp token add <name> [--account a[,b]] [--expires yyyy-mm-dd|<ISO time>|never] [--note <text>]
                                      [--preset none|readonly|imported]
               tgmcp token list | token show <name> | token revoke <name>
               tgmcp token expire <name> <yyyy-mm-dd|ISO time|never>
               tgmcp token bind <name> --account a[,b]
               tgmcp token grant <name> --account <a> (--preset none|readonly|imported | --file <permissions.json>)
        """;

    /// <summary>Runs one token command against <paramref name="store"/> only (no accounts): add, list, revoke.</summary>
    public static int Run(string[] args, HttpTokenStore store, TextWriter output, TextWriter error) =>
        Run(args, new AdminActions(store, new AccountStore(Path.GetDirectoryName(store.Path)!),
            new AdminAudit(Path.Combine(Path.GetDirectoryName(store.Path)!, "admin-audit.jsonl"), TimeProvider.System,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<AdminAudit>.Instance), new Dictionary<string, string>()), output, error);

    /// <summary>Runs one token command; returns the process exit code.</summary>
    public static int Run(string[] args, AdminActions actions, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(actions);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        var store = actions.Tokens;
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        try
        {
            var a = CliArgs.Parse(args.Skip(1));
            switch (sub)
            {
                case "add" when a.Positional.Count == 1:
                {
                    a.Only("account", "expires", "note", "preset");
                    var name = a.Positional[0];
                    var accounts = CliArgs.List(a.Get("account"));
                    if (!a.Has("account"))
                    {
                        var all = actions.Accounts.Load();
                        if (all.Count == 1) accounts = [all[0].Name];
                    }
                    var preset = ParsePreset(a.Get("preset"));
                    var token = actions.AddToken("cli", name, accounts, Expiry.Parse(a.Get("expires")), a.Get("note"), preset);
                    error.WriteLine($"token '{name}' created; it is shown only once, store it now (only its SHA-256 is kept in {store.Path}):");
                    output.WriteLine(token);
                    if (accounts.Count == 0)
                        error.WriteLine("note: the token is bound to no account and cannot be used yet (`tgmcp token bind <name> --account <a>`)");
                    else if (preset == PermissionPreset.None)
                        error.WriteLine($"note: permissions are deny-all until granted (`tgmcp token grant {name} --account <a> --preset ...` or the admin)");
                    return 0;
                }
                case "list" when a.Positional.Count == 0:
                {
                    var list = store.Load();
                    var usage = TokenUsage.Load(TokenUsage.PathFor(store.Path));
                    if (list.Count == 0) output.WriteLine("no tokens");
                    foreach (var t in list.OrderBy(t => t.CreatedAt))
                    {
                        var used = usage.TryGetValue(t.Name, out var u) ? $"{u.UtcDateTime:yyyy-MM-dd HH:mm}Z" : "never";
                        var expired = t.IsExpired(DateTimeOffset.UtcNow) ? " EXPIRED" : "";
                        output.WriteLine($"{t.Name}  created {t.CreatedAt.UtcDateTime:yyyy-MM-dd HH:mm}Z  accounts {(t.Accounts is { Count: > 0 } ac ? string.Join(",", ac) : "-")}"
                            + $"  expires {Expiry.Describe(t.ExpiresAt)}{expired}  last used {used}");
                    }
                    return 0;
                }
                case "show" when a.Positional.Count == 1:
                {
                    var t = store.Get(a.Positional[0]) ?? throw new ArgumentException($"no token named '{a.Positional[0]}'");
                    output.WriteLine($"{t.Name}: expires {Expiry.Describe(t.ExpiresAt)}{(t.Note is null ? "" : "; note: " + t.Note)}");
                    foreach (var acc in t.Accounts ?? [])
                    {
                        var c = TokenPermissions.Parse(t.PermissionsFor(acc), actions.Environment);
                        output.WriteLine($"-- account {acc}: {(c.IsValid ? (c.Enabled ? "enabled" : "deny all") : "INVALID (denies all)")} sha256 {TokenPermissions.ShortSha(c)}");
                        output.Write(c.IsValid ? c.Normalized() : string.Join("\n", c.Errors) + "\n");
                    }
                    return 0;
                }
                case "revoke" when a.Positional.Count == 1:
                    if (!actions.RevokeToken("cli", a.Positional[0]))
                    {
                        error.WriteLine($"no token named '{a.Positional[0]}'");
                        return 1;
                    }
                    output.WriteLine($"token '{a.Positional[0]}' revoked; a running serve-http refuses it from the next request");
                    return 0;
                case "expire" when a.Positional.Count == 2:
                {
                    var at = Expiry.Parse(a.Positional[1]);
                    if (!actions.SetExpiry("cli", a.Positional[0], at)) throw new ArgumentException($"no token named '{a.Positional[0]}'");
                    output.WriteLine($"token '{a.Positional[0]}' expires: {Expiry.Describe(at)}");
                    return 0;
                }
                case "bind" when a.Positional.Count == 1 && a.Has("account"):
                    a.Only("account");
                    if (!actions.SetAccounts("cli", a.Positional[0], CliArgs.List(a.Get("account")))) throw new ArgumentException($"no token named '{a.Positional[0]}'");
                    output.WriteLine($"token '{a.Positional[0]}' bound to: {a.Get("account")}");
                    return 0;
                case "grant" when a.Positional.Count == 1 && a.Get("account") is { } account && (a.Has("preset") ^ a.Has("file")):
                {
                    a.Only("account", "preset", "file");
                    var t = store.Get(a.Positional[0]) ?? throw new ArgumentException($"no token named '{a.Positional[0]}'");
                    var next = a.Get("file") is { } file
                        ? TokenPermissions.FromText(File.ReadAllText(file), actions.Environment)
                        : TokenPermissions.Preset(ParsePreset(a.Get("preset")), t.PermissionsFor(account), actions.ImportedPolicy(account));
                    var (removed, added) = actions.SetPermissions("cli", t.Name, account, next);
                    output.WriteLine($"token '{t.Name}' on '{account}': {removed.Count} line(s) removed, {added.Count} added; effective from the next request");
                    foreach (var l in removed) output.WriteLine("- " + l);
                    foreach (var l in added) output.WriteLine("+ " + l);
                    return 0;
                }
                default:
                    error.WriteLine(Usage);
                    return 2;
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or InvalidDataException or IOException
            or UnauthorizedAccessException or FormatException or System.Text.Json.JsonException)
        {
            error.WriteLine("token: " + e.Message);
            return 1;
        }
    }

    internal static PermissionPreset ParsePreset(string? value) => (value ?? "none").ToLowerInvariant() switch
    {
        "none" => PermissionPreset.None,
        "readonly" or "read-only" => PermissionPreset.ReadOnly,
        "imported" => PermissionPreset.Imported,
        _ => throw new ArgumentException("--preset must be none, readonly or imported"),
    };
}
