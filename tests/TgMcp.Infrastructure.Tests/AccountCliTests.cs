using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using TgMcp.Server.Accounts;
using TgMcp.Server.Admin;
using TgMcp.Server.Cli;
using TgMcp.Server.Http;

namespace TgMcp.Infrastructure.Tests;

/// <summary>account/token CLI: import of a single-account data dir and its policy, presets, binding, expiry.</summary>
public sealed class AccountCliTests : IDisposable
{
    private const string Policy = """
        {
          // today's policy of the account
          "enabled": true,
          "features": { "read": true, "send": true },
          "chats": [ { "id": -1001234567890, "name": "Work", "read": true, "write": "draft" }, ],
          "deny": [ { "type": "bot" } ],
          "media": { "dir": "/media", "hostDir": "/var/lib/tgmcp/media" },
        }
        """;

    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private AdminActions Actions(string data) =>
        new(new HttpTokenStore(Path.Combine(data, "http-tokens.json")), new AccountStore(data),
            new AdminAudit(Path.Combine(data, "admin-audit.jsonl"), TimeProvider.System, NullLogger<AdminAudit>.Instance), new Dictionary<string, string>());

    private string OldDataDir()
    {
        var old = Path.Combine(_dir.Path, "old");
        Directory.CreateDirectory(Path.Combine(old, "tdlib", "db"));
        File.WriteAllText(Path.Combine(old, "tdlib", "td.binlog"), "session");
        File.WriteAllText(Path.Combine(old, "tdlib", "db", "x.sqlite"), "db");
        File.WriteAllText(Path.Combine(old, "sent-log.jsonl"), "{}");
        File.WriteAllText(Path.Combine(old, "http-tokens.json"), "{\"tokens\":[]}");
        return old;
    }

    private static Dictionary<string, string> Snapshot(string dir) =>
        Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(dir, f), File.ReadAllText);

    [Fact]
    public async Task Import_copies_the_session_keeps_the_source_and_turns_the_policy_into_a_preset()
    {
        var old = OldDataDir();
        var before = Snapshot(old);
        var policy = Path.Combine(_dir.Path, "tgmcp.json");
        File.WriteAllText(policy, Policy);
        var data = Path.Combine(_dir.Path, "data");
        var actions = Actions(data);
        var output = new StringWriter();

        Assert.Equal(0, await AccountCommandsCli.RunAsync(["import", "support", "--from-data", old, "--policy", policy], actions, output, new StringWriter()));

        Assert.Equal(before, Snapshot(old)); // the source is untouched
        var dest = actions.Accounts.AccountDir("support");
        Assert.Equal("session", File.ReadAllText(Path.Combine(dest, "tdlib", "td.binlog")));
        Assert.True(File.Exists(Path.Combine(dest, "tdlib", "db", "x.sqlite")));
        Assert.True(File.Exists(Path.Combine(dest, "sent-log.jsonl")));
        Assert.False(File.Exists(Path.Combine(dest, "http-tokens.json")));
        var entry = actions.Accounts.Get("support")!;
        Assert.Equal("/media", entry.MediaDir);
        Assert.Equal("/var/lib/tgmcp/media", entry.MediaHostDir);

        // A token with the preset "imported" gets exactly the file's rights (minus the media section, now an account setting).
        var err = new StringWriter();
        Assert.Equal(0, TokenCommandsCli.Run(["add", "support-claude", "--account", "support", "--preset", "imported", "--expires", "2027-01-31"], actions, new StringWriter(), err));
        var t = actions.Tokens.Get("support-claude")!;
        Assert.Equal(new DateTimeOffset(2027, 2, 1, 0, 0, 0, TimeSpan.Zero), t.ExpiresAt);
        var tokenPolicy = TokenPermissions.Parse(t.PermissionsFor("support"));
        var filePolicy = TgMcp.Server.Hosting.PolicyConfigLoader.Load(new Dictionary<string, string> { ["TGMCP_ConfigFile"] = policy }).Policy;
        Assert.True(tokenPolicy.IsValid);
        Assert.Equal(filePolicy.Normalized(), tokenPolicy.Normalized());

        // Importing the same name again, or into a non-empty dir, is refused.
        Assert.Equal(1, await AccountCommandsCli.RunAsync(["import", "support", "--from-data", old], actions, new StringWriter(), new StringWriter()));
        Assert.Contains(actions.Audit.ReadLast(10), e => e.GetProperty("event").GetString() == "account.import");
    }

    [Fact]
    public async Task Import_refuses_a_dir_without_a_session_and_an_invalid_policy()
    {
        var data = Path.Combine(_dir.Path, "data");
        var actions = Actions(data);
        var empty = Path.Combine(_dir.Path, "empty");
        Directory.CreateDirectory(empty);
        Assert.Equal(1, await AccountCommandsCli.RunAsync(["import", "x", "--from-data", empty], actions, new StringWriter(), new StringWriter()));
        var bad = Path.Combine(_dir.Path, "bad.json");
        File.WriteAllText(bad, """{ "enabled": true, "nope": 1 }""");
        Assert.Equal(1, await AccountCommandsCli.RunAsync(["import", "x", "--from-data", OldDataDir(), "--policy", bad], actions, new StringWriter(), new StringWriter()));
        Assert.Empty(actions.Accounts.Load());
    }

    [Fact]
    public async Task Token_cli_binds_grants_and_expires()
    {
        var data = Path.Combine(_dir.Path, "data");
        var actions = Actions(data);
        Assert.Equal(0, await AccountCommandsCli.RunAsync(["add", "main"], actions, new StringWriter(), new StringWriter()));
        Assert.Equal(0, await AccountCommandsCli.RunAsync(["add", "support"], actions, new StringWriter(), new StringWriter()));
        Assert.Equal(1, TokenCommandsCli.Run(["add", "t", "--account", "ghost"], actions, new StringWriter(), new StringWriter()));
        Assert.Equal(0, TokenCommandsCli.Run(["add", "t", "--account", "main"], actions, new StringWriter(), new StringWriter()));
        Assert.False(TokenPermissions.Parse(actions.Tokens.Get("t")!.PermissionsFor("main")).Enabled); // deny-all by default

        var perms = Path.Combine(_dir.Path, "perms.json");
        File.WriteAllText(perms, """{ "enabled": true, "features": { "read": true }, "chats": [ { "id": 1, "read": true } ] }""");
        var output = new StringWriter();
        Assert.Equal(0, TokenCommandsCli.Run(["grant", "t", "--account", "main", "--file", perms], actions, output, new StringWriter()));
        Assert.Contains("+ enabled=true", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, TokenCommandsCli.Run(["grant", "t", "--account", "support", "--preset", "readonly"], actions, new StringWriter(), new StringWriter()));

        Assert.Equal(0, TokenCommandsCli.Run(["bind", "t", "--account", "main,support"], actions, new StringWriter(), new StringWriter()));
        Assert.Equal(["main", "support"], actions.Tokens.Get("t")!.Accounts);
        Assert.Equal(0, TokenCommandsCli.Run(["expire", "t", "2020-01-01"], actions, new StringWriter(), new StringWriter()));
        var list = new StringWriter();
        Assert.Equal(0, TokenCommandsCli.Run(["list"], actions, list, new StringWriter()));
        Assert.Contains("EXPIRED", list.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, TokenCommandsCli.Run(["expire", "t", "never"], actions, new StringWriter(), new StringWriter()));
        Assert.Null(actions.Tokens.Get("t")!.ExpiresAt);

        // Removing an account unbinds it.
        Assert.Equal(2, await AccountCommandsCli.RunAsync(["remove", "support"], actions, new StringWriter(), new StringWriter()));
        Assert.Equal(0, await AccountCommandsCli.RunAsync(["remove", "support", "--yes"], actions, new StringWriter(), new StringWriter()));
        Assert.Equal(["main"], actions.Tokens.Get("t")!.Accounts);
        Assert.Null(actions.Tokens.Get("t")!.PermissionsFor("support"));
    }

    [Fact]
    public void Admin_cli_sets_a_password_from_stdin_and_prints_a_bootstrap_token_once()
    {
        var data = Path.Combine(_dir.Path, "data");
        var creds = new AdminCredentials(AdminCredentials.PathIn(data));
        var audit = new AdminAudit(Path.Combine(data, "admin-audit.jsonl"), TimeProvider.System, NullLogger<AdminAudit>.Instance);
        Assert.Equal(1, AdminCommandsCli.Run(["set-password"], creds, audit, _ => "", false, new StringReader("short\n"), new StringWriter(), new StringWriter()));
        Assert.Equal(0, AdminCommandsCli.Run(["set-password"], creds, audit, _ => "", false, new StringReader("a long enough password\n"), new StringWriter(), new StringWriter()));
        Assert.Equal(AdminCredentials.Match.Password, creds.Verify("a long enough password"));
        Assert.Equal(AdminCredentials.Match.None, creds.Verify("a long enough passworD"));
        Assert.DoesNotContain("a long enough password", File.ReadAllText(creds.Path), StringComparison.Ordinal);

        var output = new StringWriter();
        Assert.Equal(0, AdminCommandsCli.Run(["bootstrap-token"], creds, audit, _ => "", false, TextReader.Null, output, new StringWriter()));
        var token = output.ToString().Trim();
        Assert.Equal(AdminCredentials.Match.Bootstrap, creds.Verify(token));
        Assert.Equal(AdminCredentials.Match.None, creds.Verify(token));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(creds.Path));
    }

    [Fact]
    public void Permissions_refuse_media_and_add_chat_turns_on_the_needed_switches()
    {
        Assert.False(TokenPermissions.Parse(JsonDocument.Parse("""{"enabled":true,"media":{"dir":"/x"}}""").RootElement).IsValid);
        Assert.False(TokenPermissions.Parse(null).Enabled);
        var p = TokenPermissions.AddChat(null, 42, "Chat", read: true, write: "draft", ["forward", "search"]);
        var c = TokenPermissions.Parse(p);
        Assert.True(c.IsValid);
        Assert.True(c.Enabled);
        Assert.Contains("features.Send=true", c.Normalized(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("features.Forward=true", c.Normalized(), StringComparison.OrdinalIgnoreCase);
        Assert.Throws<ArgumentException>(() => TokenPermissions.AddChat(null, 1, null, true, "maybe", []));
        var removed = TokenPermissions.RemoveRule(p, 0);
        Assert.Empty(TokenPermissions.Rules(removed));
    }
}
