using System.Collections;
using System.Text.Json;
using TgMcp.Server.Accounts;
using TgMcp.Server.Http;

namespace TgMcp.Server.Admin;

/// <summary>
/// Account and token changes shared by the admin pages and the CLI. Every change is written to the admin audit log with its
/// actor ("admin" or "cli"); permission changes carry a before/after diff of the effective policy. Token values never are.
/// </summary>
public sealed class AdminActions
{
    private readonly HttpTokenStore _tokens;
    private readonly AccountStore _accounts;
    private readonly AdminAudit _audit;
    private readonly IDictionary _environment;
    private readonly AccountManager? _manager;

    /// <summary>Creates the actions; <paramref name="manager"/> (daemon only) closes TDLib clients before an account is removed.</summary>
    public AdminActions(HttpTokenStore tokens, AccountStore accounts, AdminAudit audit, IDictionary environment, AccountManager? manager = null)
    {
        _tokens = tokens;
        _accounts = accounts;
        _audit = audit;
        _environment = environment;
        _manager = manager;
    }

    /// <summary>The token store.</summary>
    public HttpTokenStore Tokens => _tokens;

    /// <summary>The account store.</summary>
    public AccountStore Accounts => _accounts;

    /// <summary>The audit log.</summary>
    public AdminAudit Audit => _audit;

    /// <summary>The environment used for environment-only policy keys.</summary>
    public IDictionary Environment => _environment;

    /// <summary>The imported policy preset of an account, or null.</summary>
    public JsonElement? ImportedPolicy(string account)
    {
        var path = _accounts.ImportedPolicyPath(account);
        if (!File.Exists(path)) return null;
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        return doc.RootElement.Clone();
    }

    /// <summary>Creates a token (permissions from <paramref name="preset"/> on every bound account) and returns it once.</summary>
    public string AddToken(string actor, string name, IReadOnlyList<string> accounts, DateTimeOffset? expiresAt, string? note, PermissionPreset preset)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        foreach (var a in accounts)
        {
            if (_accounts.Get(a) is null) throw new ArgumentException($"no account named '{a}'");
        }
        var permissions = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var a in accounts) permissions[a] = TokenPermissions.Preset(preset, null, ImportedPolicy(a));
        var token = _tokens.Add(name, accounts, expiresAt, note, permissions);
        _audit.Write(actor, "token.add", new Dictionary<string, object?>
        {
            ["token"] = name,
            ["accounts"] = accounts,
            ["expires_at"] = expiresAt?.UtcDateTime,
            ["preset"] = preset.ToString().ToLowerInvariant(),
            ["policy_sha256"] = accounts.ToDictionary(a => a, a => TokenPermissions.ShortSha(TokenPermissions.Parse(permissions[a], _environment))),
        });
        return token;
    }

    /// <summary>Deletes a token; false if there was none.</summary>
    public bool RevokeToken(string actor, string name)
    {
        if (!_tokens.Revoke(name)) return false;
        _audit.Write(actor, "token.revoke", new Dictionary<string, object?> { ["token"] = name });
        return true;
    }

    /// <summary>Changes a token's expiry; false if there is no such token.</summary>
    public bool SetExpiry(string actor, string name, DateTimeOffset? expiresAt)
    {
        var r = _tokens.Change(name, e => e with { ExpiresAt = expiresAt?.ToUniversalTime() });
        if (r is null) return false;
        _audit.Write(actor, "token.expiry", new Dictionary<string, object?>
        {
            ["token"] = name, ["before"] = r.Value.Before.ExpiresAt?.UtcDateTime, ["after"] = r.Value.After.ExpiresAt?.UtcDateTime,
        });
        return true;
    }

    /// <summary>Changes the accounts a token is bound to (permissions of newly bound accounts start deny-all).</summary>
    public bool SetAccounts(string actor, string name, IReadOnlyList<string> accounts)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        foreach (var a in accounts)
        {
            if (_accounts.Get(a) is null) throw new ArgumentException($"no account named '{a}'");
        }
        var r = _tokens.Change(name, e => e with { Accounts = accounts });
        if (r is null) return false;
        _audit.Write(actor, "token.accounts", new Dictionary<string, object?>
        {
            ["token"] = name, ["before"] = r.Value.Before.Accounts ?? [], ["after"] = r.Value.After.Accounts ?? [],
        });
        return true;
    }

    /// <summary>
    /// Replaces a token's permissions on one account (validated with the policy rules; invalid permissions are refused) and
    /// audits the diff. Effective from the next request.
    /// </summary>
    public (IReadOnlyList<string> Removed, IReadOnlyList<string> Added) SetPermissions(string actor, string name, string account, JsonElement permissions)
    {
        var after = TokenPermissions.Parse(permissions, _environment);
        if (!after.IsValid) throw new ArgumentException(string.Join("; ", after.Errors));
        var r = _tokens.Change(name, e =>
        {
            if (!e.Allows(account)) throw new ArgumentException($"token '{name}' is not bound to account '{account}'");
            var map = new Dictionary<string, JsonElement>(e.Permissions ?? new Dictionary<string, JsonElement>(), StringComparer.Ordinal)
            {
                [account] = permissions,
            };
            return e with { Permissions = map };
        }) ?? throw new ArgumentException($"no token named '{name}'");
        var before = TokenPermissions.Parse(r.Before.PermissionsFor(account), _environment);
        var diff = TokenPermissions.Diff(before, after);
        _audit.Write(actor, "token.permissions", new Dictionary<string, object?>
        {
            ["token"] = name,
            ["account"] = account,
            ["before_sha256"] = TokenPermissions.ShortSha(before),
            ["after_sha256"] = TokenPermissions.ShortSha(after),
            ["removed"] = diff.Removed,
            ["added"] = diff.Added,
        });
        return diff;
    }

    /// <summary>Adds an account (empty data dir; log in next).</summary>
    public AccountEntry AddAccount(string actor, string name, string? note)
    {
        var entry = _accounts.Add(name, note);
        _audit.Write(actor, "account.add", new Dictionary<string, object?> { ["account"] = name });
        return entry;
    }

    /// <summary>Disables or enables an account; a disabled account's TDLib client is closed.</summary>
    public async Task<bool> SetDisabledAsync(string actor, string name, bool disabled)
    {
        if (_accounts.Change(name, a => a with { Disabled = disabled }) is null) return false;
        _manager?.Refresh();
        if (disabled && _manager is not null) await _manager.CloseAsync(name).ConfigureAwait(false);
        _audit.Write(actor, disabled ? "account.disable" : "account.enable", new Dictionary<string, object?> { ["account"] = name });
        return true;
    }

    /// <summary>
    /// Removes an account: closes its client, unbinds it from every token and moves its directory to
    /// <c>accounts/.removed/</c> (nothing is deleted). Returns the new directory, or null if there was no such account.
    /// </summary>
    public async Task<string?> RemoveAccountAsync(string actor, string name)
    {
        if (_accounts.Get(name) is null) return null;
        _accounts.Change(name, a => a with { Disabled = true });
        _manager?.Refresh();
        if (_manager is not null) await _manager.CloseAsync(name).ConfigureAwait(false);
        var movedTo = _accounts.Remove(name);
        var unbound = _tokens.RemoveAccount(name);
        _audit.Write(actor, "account.remove", new Dictionary<string, object?> { ["account"] = name, ["unbound_tokens"] = unbound, ["moved_to"] = movedTo });
        return movedTo;
    }
}
