using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using TgMcp.Application;
using TgMcp.Server.Accounts;
using TgMcp.Server.Admin;
using TgMcp.Server.Cli;
using TgMcp.Server.Http;

namespace TgMcp.Infrastructure.Tests;

/// <summary>
/// Account-level limits: Telegram-side budgets counted per account and shared by all its tokens, the token's own limit as a
/// lower cap, persistence across restarts, concurrency, import, CLI and the admin page.
/// </summary>
public sealed class AccountLimitTests : IDisposable
{
    private const long X = -1001111111111;
    private const string Password = "correct horse battery staple";

    private readonly TempDir _dir = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    private static string ReadX(int? ratePerMinute = null) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["enabled"] = true,
            ["features"] = new { read = true },
            ["chats"] = new[] { new { id = X, read = true } },
            ["limits"] = ratePerMinute is { } r ? new Dictionary<string, int> { ["ratePerMinute"] = r } : new Dictionary<string, int>(),
        });

    private static Task<McpClient> ConnectAsync(Uri endpoint, string token) =>
        McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = endpoint,
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token },
        }), cancellationToken: Ct);

    private static async Task<string> ReadAsync(McpClient c)
    {
        var r = await c.CallToolAsync("read_messages", new Dictionary<string, object?> { ["chat"] = X.ToString(CultureInfo.InvariantCulture) }, cancellationToken: Ct);
        return string.Concat(r.Content.OfType<TextContentBlock>().Select(b => b.Text));
    }

    private static bool Read(string text) => text.Contains("hello from " + X, StringComparison.Ordinal);

    private static async Task<HttpTestServer> StartAsync(FakeTimeProvider time, bool admin = false, string? trustedProxies = null, params string[] accounts)
    {
        var s = await HttpTestServer.StartAsync(new HttpTestServer.Options
        {
            AccountNames = accounts.Length == 0 ? ["a"] : accounts, Time = time, WithAdmin = admin, TrustedProxies = trustedProxies,
        });
        foreach (var f in s.Fakes.Values) f.AddGroup(X, "Group X");
        return s;
    }

    private static Dictionary<string, int> Set(params (string Key, int Value)[] values) => values.ToDictionary(v => v.Key, v => v.Value);

    // ------------------------------------------------------------------ end to end (real serve-http)

    [Fact]
    public async Task Two_tokens_on_one_account_exhaust_the_shared_budget_together()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 3, 1, 9, 0, 0, TimeSpan.Zero));
        await using var s = await StartAsync(time, false, null, "a", "b");
        s.Actions.SetAccountLimits("test", "a", Set((AccountLimits.RatePerMinute, 3)));
        // Each token alone may make 30 calls a minute; the account only 3, whoever makes them.
        var one = s.AddToken("one", ReadX(), "a", "b");
        var two = s.AddToken("two", ReadX(), "a");
        await using var c1 = await ConnectAsync(s.Endpoint("a"), one);
        await using var c2 = await ConnectAsync(s.Endpoint("a"), two);

        Assert.True(Read(await ReadAsync(c1)));
        Assert.True(Read(await ReadAsync(c2)));
        Assert.True(Read(await ReadAsync(c1)));
        var refused = await ReadAsync(c2);
        Assert.False(Read(refused));
        // The text shows the effective (account) value, not the token's 30.
        Assert.Contains("rate limit exceeded (3/min)", refused, StringComparison.Ordinal);
        Assert.False(Read(await ReadAsync(c1)));

        // Another account has its own budget.
        await using var b = await ConnectAsync(s.Endpoint("b"), one);
        Assert.True(Read(await ReadAsync(b)));

        // The budget refills over the minute for both tokens again.
        time.Advance(TimeSpan.FromSeconds(20));
        Assert.True(Read(await ReadAsync(c2)));
        Assert.False(Read(await ReadAsync(c1)));
    }

    [Fact]
    public async Task A_tokens_own_limit_is_a_lower_cap_on_the_account_budget()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 3, 1, 9, 0, 0, TimeSpan.Zero));
        await using var s = await StartAsync(time);
        s.Actions.SetAccountLimits("test", "a", Set((AccountLimits.RatePerMinute, 10)));
        var small = s.AddToken("small", ReadX(ratePerMinute: 2), "a");
        var big = s.AddToken("big", ReadX(), "a");
        await using var cs = await ConnectAsync(s.McpEndpoint, small);
        await using var cb = await ConnectAsync(s.McpEndpoint, big);

        Assert.True(Read(await ReadAsync(cs)));
        Assert.True(Read(await ReadAsync(cs)));
        var refused = await ReadAsync(cs);
        Assert.Contains("rate limit exceeded (2/min)", refused, StringComparison.Ordinal);
        // A refusal by the token's own cap takes nothing from the account: 8 are left for the other token.
        for (var i = 0; i < 8; i++) Assert.True(Read(await ReadAsync(cb)));
        Assert.Contains("rate limit exceeded (10/min)", await ReadAsync(cb), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Parallel_calls_from_two_tokens_never_both_take_the_last_unit()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 3, 1, 9, 0, 0, TimeSpan.Zero));
        await using var s = await StartAsync(time);
        s.Actions.SetAccountLimits("test", "a", Set((AccountLimits.RatePerMinute, 5)));
        var clients = new List<McpClient>();
        foreach (var name in new[] { "p", "q" })
        {
            var token = s.AddToken(name, ReadX(), "a");
            for (var i = 0; i < 3; i++) clients.Add(await ConnectAsync(s.McpEndpoint, token));
        }
        try
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 24).Select(i => Task.Run(() => ReadAsync(clients[i % clients.Count]), Ct)));
            Assert.Equal(5, results.Count(Read));
        }
        finally
        {
            foreach (var c in clients) await c.DisposeAsync();
        }
    }

    // ------------------------------------------------------------------ the budget itself

    private AccountBudget Budget(FakeTimeProvider time, string? dir = null) => new(dir ?? _dir.Path, time, NullLogger.Instance);

    private static string? Take(AccountBudget b, string key, TokenBucket? own = null, long? chat = null) =>
        b.TryTake([key], chat, () => own is null || own.CanAcquire() ? null : key, () => own?.TryAcquire());

    [Fact]
    public void Budget_survives_a_restart_and_refills_with_time()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 3, 1, 9, 0, 0, TimeSpan.Zero));
        AccountLimits.Defaults.With(Set((AccountLimits.NewChatsPerDay, 2))).Save(Path.Combine(_dir.Path, AccountLimits.FileName));

        var first = Budget(time);
        Assert.Null(Take(first, AccountLimits.NewChatsPerDay));
        Assert.Null(Take(first, AccountLimits.NewChatsPerDay));
        Assert.Equal(AccountLimits.NewChatsPerDay, Take(first, AccountLimits.NewChatsPerDay));
        Assert.True(File.Exists(Path.Combine(_dir.Path, AccountBudget.StateFileName)));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(JsonFiles.OwnerOnly, File.GetUnixFileMode(Path.Combine(_dir.Path, AccountBudget.StateFileName)));

        // "Restart": a new instance reads the counters back and does not start full.
        var second = Budget(time);
        Assert.Equal(AccountLimits.NewChatsPerDay, Take(second, AccountLimits.NewChatsPerDay));
        Assert.Equal(0, second.Remaining()[AccountLimits.NewChatsPerDay]);
        time.Advance(TimeSpan.FromHours(12)); // 2 per 24 h: one back after 12 h
        Assert.Null(Take(Budget(time), AccountLimits.NewChatsPerDay));
        Assert.Equal(AccountLimits.NewChatsPerDay, Take(Budget(time), AccountLimits.NewChatsPerDay));
    }

    [Fact]
    public void Unreadable_counters_start_empty_and_invalid_settings_refuse_everything()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 3, 1, 9, 0, 0, TimeSpan.Zero));
        File.WriteAllText(Path.Combine(_dir.Path, AccountBudget.StateFileName), "{ not json");
        var b = Budget(time);
        Assert.Equal(AccountLimits.JoinsPerHour, Take(b, AccountLimits.JoinsPerHour)); // fail closed
        time.Advance(TimeSpan.FromMinutes(12)); // 5 per hour: one unit after 12 minutes
        Assert.Null(Take(b, AccountLimits.JoinsPerHour));

        File.WriteAllText(Path.Combine(_dir.Path, AccountLimits.FileName), """{ "limits": { "joinsPerHour": 0 } }""");
        Assert.Null(b.Limits);
        Assert.NotNull(b.LimitsError);
        Assert.Equal(AccountLimits.RatePerMinute, Take(b, AccountLimits.RatePerMinute));
    }

    [Fact]
    public void Changing_a_limit_keeps_what_was_used()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 3, 1, 9, 0, 0, TimeSpan.Zero));
        var path = Path.Combine(_dir.Path, AccountLimits.FileName);
        AccountLimits.Defaults.With(Set((AccountLimits.AddsPerDay, 5))).Save(path);
        var b = Budget(time);
        for (var i = 0; i < 3; i++) Assert.Null(Take(b, AccountLimits.AddsPerDay));
        AccountLimits.Defaults.With(Set((AccountLimits.AddsPerDay, 4))).Save(path);
        Assert.Equal(1, b.Remaining()[AccountLimits.AddsPerDay]);
        AccountLimits.Defaults.With(Set((AccountLimits.AddsPerDay, 10))).Save(path);
        Assert.Equal(7, b.Remaining()[AccountLimits.AddsPerDay]);
    }

    [Fact]
    public void Paced_limits_take_from_day_and_hour_of_token_and_account_or_from_nothing()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 3, 1, 9, 0, 0, TimeSpan.Zero));
        AccountLimits.Defaults.With(Set((AccountLimits.JoinsPerHour, 10), (AccountLimits.JoinsPerDay, 3))).Save(Path.Combine(_dir.Path, AccountLimits.FileName));
        var b = Budget(time);
        string[] keys = [AccountLimits.JoinsPerDay, AccountLimits.JoinsPerHour];
        var tokenA = new PacedLimiter(1, 20, time); // this token: 1 per hour
        var tokenB = new PacedLimiter(5, 20, time);
        string? Join(PacedLimiter own) => b.TryTake(keys, null,
            () => own.Check() switch { PaceLimit.Day => keys[0], PaceLimit.Hour => keys[1], _ => null }, () => own.TryAcquire());

        Assert.Null(Join(tokenA));
        Assert.Equal(AccountLimits.JoinsPerHour, Join(tokenA)); // token's hourly cap; the account keeps its units
        Assert.Null(Join(tokenB));
        Assert.Null(Join(tokenB));
        Assert.Equal(AccountLimits.JoinsPerDay, Join(tokenB)); // the account's day is used up by both tokens together
        Assert.Equal(PaceLimit.None, tokenB.Check()); // and the refusal took nothing from the token
    }

    [Fact]
    public void Sends_are_counted_per_chat_for_the_whole_account()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 3, 1, 9, 0, 0, TimeSpan.Zero));
        AccountLimits.Defaults.With(Set((AccountLimits.SendsPerMinute, 2))).Save(Path.Combine(_dir.Path, AccountLimits.FileName));
        var b = Budget(time);
        Assert.Null(Take(b, AccountLimits.SendsPerMinute, chat: 1));
        Assert.Null(Take(b, AccountLimits.SendsPerMinute, chat: 1));
        Assert.Equal(AccountLimits.SendsPerMinute, Take(b, AccountLimits.SendsPerMinute, chat: 1));
        Assert.Null(Take(b, AccountLimits.SendsPerMinute, chat: 2));
        Assert.Equal(AccountLimits.SendsPerMinute, Take(Budget(time), AccountLimits.SendsPerMinute, chat: 1)); // persisted per chat
    }

    [Fact]
    public async Task Concurrent_takes_from_two_tokens_stop_exactly_at_the_account_limit()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 3, 1, 9, 0, 0, TimeSpan.Zero));
        AccountLimits.Defaults.With(Set((AccountLimits.PublicSearchesPerHour, 50))).Save(Path.Combine(_dir.Path, AccountLimits.FileName));
        var b = Budget(time);
        var tokens = new[] { new TokenBucket(30, TimeSpan.FromHours(1), time), new TokenBucket(30, TimeSpan.FromHours(1), time) };
        var ok = new int[2];
        using var start = new ManualResetEventSlim();
        var threads = Enumerable.Range(0, 8).Select(t => Task.Run(() =>
        {
            start.Wait(Ct);
            for (var i = 0; i < 25; i++)
            {
                var own = tokens[t % 2];
                if (Take(b, AccountLimits.PublicSearchesPerHour, own) is null) Interlocked.Increment(ref ok[t % 2]);
            }
        }, Ct)).ToArray();
        start.Set();
        await Task.WhenAll(threads);

        Assert.Equal(50, ok[0] + ok[1]);
        Assert.True(ok[0] <= 30 && ok[1] <= 30);
        Assert.Equal(0, b.Remaining()[AccountLimits.PublicSearchesPerHour]);
        Assert.Equal(0, Budget(time).Remaining()[AccountLimits.PublicSearchesPerHour]);
    }

    // ------------------------------------------------------------------ import, CLI, admin

    private AdminActions Actions(string data) =>
        new(new HttpTokenStore(Path.Combine(data, "http-tokens.json")), new AccountStore(data),
            new AdminAudit(Path.Combine(data, "admin-audit.jsonl"), TimeProvider.System, NullLogger<AdminAudit>.Instance), new Dictionary<string, string>());

    [Fact]
    public async Task Import_sets_the_account_limits_from_the_policy_and_the_cli_changes_them_with_an_audit_record()
    {
        var old = Path.Combine(_dir.Path, "old");
        Directory.CreateDirectory(Path.Combine(old, "tdlib"));
        File.WriteAllText(Path.Combine(old, "tdlib", "td.binlog"), "session");
        var policy = Path.Combine(_dir.Path, "policy.json");
        File.WriteAllText(policy, """{ "enabled": true, "features": { "read": true }, "limits": { "newChatsPerDay": 7, "joinsPerHour": 2, "ratePerMinute": 12 } }""");
        var data = Path.Combine(_dir.Path, "data");
        var actions = Actions(data);
        using var output = new StringWriter();
        using var error = new StringWriter();

        Assert.Equal(0, await AccountCommandsCli.RunAsync(["import", "work", "--from-data", old, "--policy", policy], actions, output, error));
        var limits = AccountLimits.Load(actions.Accounts.LimitsPath("work"));
        Assert.Equal(7, limits[AccountLimits.NewChatsPerDay]);
        Assert.Equal(2, limits[AccountLimits.JoinsPerHour]);
        Assert.Equal(12, limits[AccountLimits.RatePerMinute]);
        Assert.Equal(AccountLimits.Defaults[AccountLimits.AddsPerDay], limits[AccountLimits.AddsPerDay]);

        // A new account gets the defaults.
        Assert.Equal(0, await AccountCommandsCli.RunAsync(["add", "home"], actions, output, error));
        Assert.True(File.Exists(actions.Accounts.LimitsPath("home")));
        Assert.True(AccountLimits.Load(actions.Accounts.LimitsPath("home")).SameAs(AccountLimits.Defaults));

        Assert.Equal(0, await AccountCommandsCli.RunAsync(["limits", "work", "--set", "newChatsPerDay=1,joinsperday=4"], actions, output, error));
        Assert.Contains("newChatsPerDay: 7 -> 1", output.ToString(), StringComparison.Ordinal);
        limits = AccountLimits.Load(actions.Accounts.LimitsPath("work"));
        Assert.Equal(1, limits[AccountLimits.NewChatsPerDay]);
        Assert.Equal(4, limits[AccountLimits.JoinsPerDay]);
        var record = actions.Audit.ReadLast(10).Last(e => e.GetProperty("event").GetString() == "account.limits");
        Assert.Equal("cli", record.GetProperty("actor").GetString());
        Assert.Equal(7, record.GetProperty("before").GetProperty("newChatsPerDay").GetInt32());
        Assert.Equal(1, record.GetProperty("after").GetProperty("newChatsPerDay").GetInt32());

        Assert.Equal(1, await AccountCommandsCli.RunAsync(["limits", "work", "--set", "newChatsPerDay=0"], actions, output, error));
        Assert.Equal(1, await AccountCommandsCli.RunAsync(["limits", "work", "--set", "maxMediaMb=5"], actions, output, error));
        Assert.Equal(1, await AccountCommandsCli.RunAsync(["limits", "nope"], actions, output, error));
        Assert.Equal(1, AccountLimits.Load(actions.Accounts.LimitsPath("work"))[AccountLimits.NewChatsPerDay]);
    }

    [Fact]
    public async Task Admin_edits_account_limits_with_csrf_and_an_audited_before_and_after()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 3, 1, 9, 0, 0, TimeSpan.Zero));
        await using var s = await StartAsync(time, admin: true);
        s.App.Services.GetRequiredService<AdminCredentials>().SetPassword(Password);
        using var admin = new AdminClient(s.AdminAddress!);
        await admin.LoginAsync(Password);

        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/admin/accounts")).StatusCode);
        Assert.Contains("/admin/accounts/a/limits", admin.LastBody, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/admin/accounts/a/limits")).StatusCode);
        Assert.Contains("name=\"newChatsPerDay\"", admin.LastBody, StringComparison.Ordinal);
        var csrf = admin.Csrf!;

        // Without the session's CSRF token nothing changes.
        var form = new[] { KeyValuePair.Create("newChatsPerDay", "1") };
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsync("/admin/accounts/a/limits", form)).StatusCode);
        Assert.Equal(AccountLimits.Defaults[AccountLimits.NewChatsPerDay], s.Actions.AccountLimitsOf("a")[AccountLimits.NewChatsPerDay]);

        var saved = await admin.PostAsync("/admin/accounts/a/limits", form.Append(KeyValuePair.Create("_csrf", csrf)));
        Assert.Equal(HttpStatusCode.SeeOther, saved.StatusCode);
        Assert.Contains("ok=", saved.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, s.Actions.AccountLimitsOf("a")[AccountLimits.NewChatsPerDay]);
        Assert.Equal(1, s.Manager.Budget("a")!.Limits![AccountLimits.NewChatsPerDay]); // the daemon sees it at once
        var record = s.Actions.Audit.ReadLast(10).Last(e => e.GetProperty("event").GetString() == "account.limits");
        Assert.Equal("admin", record.GetProperty("actor").GetString());
        Assert.Equal("a", record.GetProperty("account").GetString());
        Assert.Equal(AccountLimits.Defaults[AccountLimits.NewChatsPerDay], record.GetProperty("before").GetProperty("newChatsPerDay").GetInt32());
        Assert.Equal(1, record.GetProperty("after").GetProperty("newChatsPerDay").GetInt32());
        Assert.Equal(["newChatsPerDay"], record.GetProperty("changed").EnumerateArray().Select(e => e.GetString()).ToArray());

        // Invalid values are refused and change nothing.
        var bad = await admin.PostAsync("/admin/accounts/a/limits", [KeyValuePair.Create("_csrf", csrf), KeyValuePair.Create("joinsPerHour", "0")]);
        Assert.Contains("err=", bad.Headers.Location!.ToString(), StringComparison.Ordinal);
        Assert.Equal(AccountLimits.Defaults[AccountLimits.JoinsPerHour], s.Actions.AccountLimitsOf("a")[AccountLimits.JoinsPerHour]);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/admin/accounts/nope/limits")).StatusCode);
    }

    // ------------------------------------------------------------------ behind a reverse proxy

    [Fact]
    public async Task Behind_a_trusted_proxy_the_admin_works_over_https_and_limits_logins_per_real_client()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 3, 1, 9, 0, 0, TimeSpan.Zero));
        await using var s = await StartAsync(time, admin: true, trustedProxies: "127.0.0.1");
        s.App.Services.GetRequiredService<AdminCredentials>().SetPassword(Password);

        using var attacker = new AdminClient(s.AdminAddress!);
        attacker.Headers["X-Forwarded-Proto"] = "https";
        attacker.Headers["X-Forwarded-For"] = "198.51.100.7";
        for (var i = 0; i < AdminApp.LoginFailuresPerClient; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await attacker.LoginAsync("wrong " + i)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await attacker.LoginAsync(Password)).StatusCode);

        // Another real client behind the same proxy is not blocked, gets the __Host- cookie and a working session.
        using var owner = new AdminClient(s.AdminAddress!);
        owner.Headers["X-Forwarded-Proto"] = "https";
        owner.Headers["X-Forwarded-For"] = "203.0.113.9";
        var ok = await owner.LoginAsync(Password);
        Assert.Equal(HttpStatusCode.SeeOther, ok.StatusCode);
        var cookie = owner.SetCookieHeaders.Single(h => h.StartsWith(AdminApp.SessionCookie + "=", StringComparison.Ordinal)).ToLowerInvariant();
        Assert.Contains("secure", cookie, StringComparison.Ordinal);
        Assert.Contains("path=/", cookie, StringComparison.Ordinal);
        Assert.DoesNotContain("domain=", cookie, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/admin/accounts")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/admin/accounts/a/limits")).StatusCode);
        Assert.Equal(HttpStatusCode.SeeOther, (await owner.PostFormAsync("/admin/accounts/a/limits", ("addsPerDay", "9"))).StatusCode);
        Assert.Equal(9, s.Actions.AccountLimitsOf("a")[AccountLimits.AddsPerDay]);

        // The proxy says the browser used plain http: refused (Secure cookies and passwords need https).
        using var plain = new AdminClient(s.AdminAddress!);
        plain.Headers["X-Forwarded-Proto"] = "http";
        Assert.Equal(HttpStatusCode.Forbidden, (await plain.GetAsync("/admin/login")).StatusCode);

        // No forwarding headers (SSH tunnel to the loopback port): still works.
        using var tunnel = new AdminClient(s.AdminAddress!);
        Assert.Equal(HttpStatusCode.SeeOther, (await tunnel.LoginAsync(Password)).StatusCode);
    }

    [Fact]
    public async Task Forwarded_headers_from_an_untrusted_peer_are_ignored()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 3, 1, 9, 0, 0, TimeSpan.Zero));
        await using var s = await StartAsync(time, admin: true, trustedProxies: "10.9.8.7");
        s.App.Services.GetRequiredService<AdminCredentials>().SetPassword(Password);

        // A client that invents a new X-Forwarded-For per attempt is still one client (the TCP peer) ...
        for (var i = 0; i < AdminApp.LoginFailuresPerClient; i++)
        {
            using var c = new AdminClient(s.AdminAddress!);
            c.Headers["X-Forwarded-For"] = "192.0.2." + (i + 1).ToString(CultureInfo.InvariantCulture);
            Assert.Equal(HttpStatusCode.Unauthorized, (await c.LoginAsync("wrong " + i)).StatusCode);
        }
        using var next = new AdminClient(s.AdminAddress!);
        next.Headers["X-Forwarded-For"] = "192.0.2.200";
        Assert.Equal(HttpStatusCode.TooManyRequests, (await next.LoginAsync(Password)).StatusCode);

        // ... and its X-Forwarded-Proto neither upgrades nor blocks anything.
        using var proto = new AdminClient(s.AdminAddress!);
        proto.Headers["X-Forwarded-Proto"] = "http";
        Assert.Equal(HttpStatusCode.OK, (await proto.GetAsync("/admin/login")).StatusCode);
    }
}
