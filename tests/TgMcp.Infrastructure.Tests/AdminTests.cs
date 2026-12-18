using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using TgMcp.Infrastructure.Telegram;
using TgMcp.Server.Admin;
using TgMcp.Server.Http;

namespace TgMcp.Infrastructure.Tests;

/// <summary>A browser stand-in for the admin: keeps cookies by hand (Secure cookies over loopback http) and reads CSRF fields.</summary>
internal sealed partial class AdminClient : IDisposable
{
    private readonly HttpClient _http = new(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
    private readonly Dictionary<string, string> _cookies = new(StringComparer.Ordinal);
    private readonly Uri _base;

    public AdminClient(Uri baseAddress) => _base = baseAddress;

    public string LastBody { get; private set; } = "";

    public string? Csrf => CsrfRegex().Match(LastBody) is { Success: true } m ? m.Groups[1].Value : null;

    public IReadOnlyDictionary<string, string> Cookies => _cookies;

    public List<string> SetCookieHeaders { get; } = [];

    /// <summary>Extra headers on every request (e.g. what a reverse proxy adds).</summary>
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);

    public async Task<HttpResponseMessage> GetAsync(string path)
    {
        using var r = new HttpRequestMessage(HttpMethod.Get, new Uri(_base, path));
        return await SendAsync(r);
    }

    public async Task<HttpResponseMessage> PostAsync(string path, IEnumerable<KeyValuePair<string, string>> form)
    {
        using var r = new HttpRequestMessage(HttpMethod.Post, new Uri(_base, path)) { Content = new FormUrlEncodedContent(form) };
        return await SendAsync(r);
    }

    /// <summary>Posts with the CSRF token of the last page.</summary>
    public Task<HttpResponseMessage> PostFormAsync(string path, params (string Key, string Value)[] fields) =>
        PostAsync(path, fields.Select(f => KeyValuePair.Create(f.Key, f.Value)).Prepend(KeyValuePair.Create("_csrf", Csrf ?? "")));

    public async Task<HttpResponseMessage> LoginAsync(string secret)
    {
        await GetAsync("/admin/login");
        return await PostFormAsync("/admin/login", ("secret", secret));
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r)
    {
        if (_cookies.Count > 0) r.Headers.Add("Cookie", string.Join("; ", _cookies.Select(c => c.Key + "=" + c.Value)));
        foreach (var (k, v) in Headers) r.Headers.TryAddWithoutValidation(k, v);
        var response = await _http.SendAsync(r, TestContext.Current.CancellationToken);
        if (response.Headers.TryGetValues("Set-Cookie", out var set))
        {
            foreach (var header in set)
            {
                SetCookieHeaders.Add(header);
                var pair = header.Split(';')[0];
                var i = pair.IndexOf('=', StringComparison.Ordinal);
                var (name, value) = (pair[..i], pair[(i + 1)..]);
                if (value.Length == 0 || header.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase)) _cookies.Remove(name);
                else _cookies[name] = value;
            }
        }
        LastBody = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return response;
    }

    public void Dispose() => _http.Dispose();

    [GeneratedRegex("name=\"_csrf\" value=\"([^\"]+)\"")]
    private static partial Regex CsrfRegex();
}

/// <summary>The admin listener: separation from the MCP port, login, CSRF, rate limit, tokens and the login flow.</summary>
public sealed class AdminTests
{
    private const string Password = "correct horse battery staple";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(HttpTestServer Server, AdminClient Admin)> StartAsync(LoginDriverFactory? login = null)
    {
        var s = await HttpTestServer.StartAsync(new HttpTestServer.Options { WithAdmin = true, Login = login });
        s.App.Services.GetRequiredService<AdminCredentials>().SetPassword(Password);
        return (s, new AdminClient(s.AdminAddress!));
    }

    [Fact]
    public async Task Admin_is_only_on_its_own_listener_and_mcp_is_not_there()
    {
        var (s, admin) = await StartAsync();
        await using var _ = s;
        using var __ = admin;
        Assert.NotEqual(s.BaseAddress.Port, s.AdminAddress!.Port);

        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        // Public port: no admin pages (the bearer middleware answers first).
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(new Uri(s.BaseAddress, "/admin/login"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(new Uri(s.BaseAddress, "/admin/accounts"), Ct)).StatusCode);
        // Admin port: the login page, but no MCP endpoint and no health check.
        var login = await http.GetAsync(new Uri(s.AdminAddress, "/admin/login"), Ct);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Contains("default-src 'none'", login.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsync(new Uri(s.AdminAddress, "/mcp/a"), new StringContent("{}"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(new Uri(s.AdminAddress, "/healthz"), Ct)).StatusCode);
        // Pages need a session.
        var accounts = await http.GetAsync(new Uri(s.AdminAddress, "/admin/accounts"), Ct);
        Assert.Equal(HttpStatusCode.SeeOther, accounts.StatusCode);
        Assert.Equal("/admin/login", accounts.Headers.Location!.ToString());
    }

    [Fact]
    public void Admin_url_must_not_share_the_public_port()
    {
        Assert.NotNull(new HttpOptions { HttpUrl = "http://0.0.0.0:8080", AdminUrl = "http://127.0.0.1:8080" }.ListenProblem());
        Assert.Null(new HttpOptions { HttpUrl = "http://0.0.0.0:8080" }.ListenProblem());
        Assert.Equal("http://127.0.0.1:8081", new HttpOptions().EffectiveAdminUrl);
        Assert.Null(new HttpOptions { AdminUrl = "off" }.EffectiveAdminUrl);
    }

    [Fact]
    public async Task Login_sets_a_strict_secure_httponly_cookie_and_wrong_passwords_are_limited()
    {
        var (s, admin) = await StartAsync();
        await using var _ = s;
        using var __ = admin;

        for (var i = 0; i < AdminApp.LoginFailuresPerClient; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await admin.LoginAsync("wrong password " + i)).StatusCode);
        var blocked = await admin.LoginAsync(Password);
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        Assert.NotNull(blocked.Headers.RetryAfter);
        Assert.DoesNotContain(admin.Cookies.Keys, k => k == AdminApp.SessionCookie);

        var events = s.Actions.Audit.ReadLast(20).Select(e => e.GetProperty("event").GetString()).ToList();
        Assert.Contains("admin.login_failed", events);
        Assert.Contains("admin.login_blocked", events);
        var auditText = File.ReadAllText(s.Actions.Audit.Path);
        Assert.DoesNotContain("wrong password", auditText, StringComparison.Ordinal);
        Assert.DoesNotContain("127.0.0.1", auditText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Correct_login_gets_a_session_cookie_with_the_right_flags()
    {
        var (s, admin) = await StartAsync();
        await using var _ = s;
        using var __ = admin;
        var ok = await admin.LoginAsync(Password);
        Assert.Equal(HttpStatusCode.SeeOther, ok.StatusCode);
        var cookie = admin.SetCookieHeaders.Single(h => h.StartsWith(AdminApp.SessionCookie + "=", StringComparison.Ordinal)).ToLowerInvariant();
        Assert.Contains("httponly", cookie, StringComparison.Ordinal);
        Assert.Contains("secure", cookie, StringComparison.Ordinal);
        Assert.Contains("samesite=strict", cookie, StringComparison.Ordinal);
        Assert.Contains("path=/", cookie, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/admin/accounts")).StatusCode);

        // Logout ends the session server-side.
        var session = admin.Cookies[AdminApp.SessionCookie];
        await admin.PostFormAsync("/admin/logout");
        Assert.Null(s.App.Services.GetRequiredService<AdminSessions>().Get(session));
    }

    [Fact]
    public async Task Every_post_needs_the_sessions_csrf_token()
    {
        var (s, admin) = await StartAsync();
        await using var _ = s;
        using var __ = admin;
        await admin.LoginAsync(Password);
        await admin.GetAsync("/admin/tokens");
        var csrf = admin.Csrf!;

        var form = new[] { KeyValuePair.Create("name", "laptop"), KeyValuePair.Create("account", "a"), KeyValuePair.Create("preset", "none") };
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsync("/admin/tokens/add", form)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsync("/admin/tokens/add", form.Append(KeyValuePair.Create("_csrf", "forged")))).StatusCode);
        Assert.Null(s.Store.Get("laptop"));

        // The login form has its own double-submit token.
        using var stranger = new AdminClient(s.AdminAddress!);
        Assert.Equal(HttpStatusCode.BadRequest, (await stranger.PostAsync("/admin/login", [KeyValuePair.Create("secret", Password), KeyValuePair.Create("_csrf", "x")])).StatusCode);

        var created = await admin.PostAsync("/admin/tokens/add", form.Append(KeyValuePair.Create("_csrf", csrf)));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        Assert.NotNull(s.Store.Get("laptop"));
    }

    [Fact]
    public async Task Tokens_created_in_the_admin_work_until_expired_or_revoked()
    {
        var (s, admin) = await StartAsync();
        await using var _ = s;
        using var __ = admin;
        await admin.LoginAsync(Password);
        await admin.GetAsync("/admin/tokens");
        Assert.Equal(HttpStatusCode.OK, (await admin.PostFormAsync("/admin/tokens/add",
            ("name", "phone"), ("account", "a"), ("expires", "2099-12-31"), ("note", "test"), ("preset", "readonly"))).StatusCode);
        var token = Regex.Match(admin.LastBody, "<p class=\"secret\">([^<]+)</p>").Groups[1].Value;
        Assert.Equal(43, token.Length);
        Assert.Equal(new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero), s.Store.Get("phone")!.ExpiresAt);
        Assert.DoesNotContain(token, File.ReadAllText(s.Store.Path), StringComparison.Ordinal);

        using var http = new HttpClient();
        Task<HttpResponseMessage> Mcp() => http.SendAsync(Mcp_(s, token), Ct);
        Assert.Equal(HttpStatusCode.OK, (await Mcp()).StatusCode);

        await admin.GetAsync("/admin/tokens");
        Assert.Contains("Last used", admin.LastBody, StringComparison.Ordinal);
        await admin.PostFormAsync("/admin/tokens/phone/expiry", ("expires", "2020-01-01"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Mcp()).StatusCode);
        await admin.GetAsync("/admin/tokens");
        await admin.PostFormAsync("/admin/tokens/phone/expiry", ("expires", ""));
        Assert.Equal(HttpStatusCode.OK, (await Mcp()).StatusCode);

        await admin.GetAsync("/admin/tokens");
        await admin.PostFormAsync("/admin/tokens/phone/revoke"); // no confirm: refused
        Assert.NotNull(s.Store.Get("phone"));
        await admin.GetAsync("/admin/tokens");
        await admin.PostFormAsync("/admin/tokens/phone/revoke", ("confirm", "yes"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Mcp()).StatusCode);
        Assert.DoesNotContain(token, File.ReadAllText(s.Actions.Audit.Path), StringComparison.Ordinal);
    }

    private static HttpRequestMessage Mcp_(HttpTestServer s, string token)
    {
        var r = new HttpRequestMessage(HttpMethod.Post, s.McpEndpoint)
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", System.Text.Encoding.UTF8, "application/json"),
        };
        r.Headers.Accept.ParseAdd("application/json");
        r.Headers.Accept.ParseAdd("text/event-stream");
        r.Headers.Add("MCP-Protocol-Version", "2025-06-18");
        r.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return r;
    }

    [Fact]
    public async Task Permission_editor_adds_a_chat_from_the_picker_and_rejects_invalid_json()
    {
        var (s, admin) = await StartAsync();
        await using var _ = s;
        using var __ = admin;
        s.Telegram.AddGroup(-1003333333333, "Team <chat>");
        s.Store.Add("t", ["a"], null, null, null);
        await admin.LoginAsync(Password);

        await admin.GetAsync("/admin/tokens/t/perm/a?q=team");
        Assert.Contains("Team &lt;chat&gt;", admin.LastBody, StringComparison.Ordinal); // encoded
        await admin.PostFormAsync("/admin/tokens/t/perm/a/chat-add", ("chat_id", "-1003333333333"), ("title", "Team <chat>"), ("read", "on"), ("write", "off"), ("feature", "search"));
        var perms = s.Store.Get("t")!.PermissionsFor("a")!.Value;
        Assert.True(perms.GetProperty("enabled").GetBoolean());
        Assert.True(perms.GetProperty("features").GetProperty("search").GetBoolean());
        Assert.Equal(-1003333333333, perms.GetProperty("chats")[0].GetProperty("id").GetInt64());

        await admin.GetAsync("/admin/tokens/t/perm/a");
        await admin.PostFormAsync("/admin/tokens/t/perm/a/json", ("json", """{ "enabled": true, "bogus": 1 }"""));
        Assert.Equal(perms.GetRawText(), s.Store.Get("t")!.PermissionsFor("a")!.Value.GetRawText());
        await admin.GetAsync("/admin/tokens/t/perm/a");
        await admin.PostFormAsync("/admin/tokens/t/perm/a/json", ("json", """{ "enabled": true, "media": { "dir": "/x" } }"""));
        Assert.Equal(perms.GetRawText(), s.Store.Get("t")!.PermissionsFor("a")!.Value.GetRawText());

        await admin.GetAsync("/admin/audit");
        Assert.Contains("token.permissions", admin.LastBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Account_login_flow_in_the_admin_never_records_the_inputs()
    {
        var (s, admin) = await StartAsync(_ => new FakeLogin());
        await using var _ = s;
        using var __ = admin;
        await admin.LoginAsync(Password);
        await admin.GetAsync("/admin/accounts");
        Assert.Equal(HttpStatusCode.SeeOther, (await admin.PostFormAsync("/admin/accounts/add", ("name", "support"), ("note", ""))).StatusCode);
        await admin.GetAsync("/admin/accounts/support/login");
        await admin.PostFormAsync("/admin/accounts/support/login/start");
        Assert.Contains("type=\"tel\"", admin.LastBody, StringComparison.Ordinal);

        // While the login runs, MCP calls to the account get 503.
        var token = s.Store.Add("t", ["support"], null, null, null);
        using var http = new HttpClient();
        using var during = Mcp_(s, token);
        during.RequestUri = new Uri(s.BaseAddress, "/mcp/support");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await http.SendAsync(during, Ct)).StatusCode);

        await admin.PostFormAsync("/admin/accounts/support/login/submit", ("kind", "phone"), ("value", "+15550000000"));
        Assert.Contains("one-time-code", admin.LastBody, StringComparison.Ordinal);
        await admin.PostFormAsync("/admin/accounts/support/login/submit", ("kind", "code"), ("value", "00000"));
        Assert.Contains("wrong code", admin.LastBody, StringComparison.Ordinal);
        await admin.PostFormAsync("/admin/accounts/support/login/submit", ("kind", "code"), ("value", "12345"));
        Assert.Contains("type=\"password\"", admin.LastBody, StringComparison.Ordinal);
        await admin.PostFormAsync("/admin/accounts/support/login/submit", ("kind", "password"), ("value", "two-step secret"));
        Assert.Contains("logged in as Test", admin.LastBody, StringComparison.Ordinal);
        Assert.False(s.Manager.Runtime("support")!.LoginActive);

        var audit = File.ReadAllText(s.Actions.Audit.Path);
        Assert.Contains("account.login_ok", audit, StringComparison.Ordinal);
        foreach (var secret in new[] { "+15550000000", "12345", "two-step secret" })
        {
            Assert.DoesNotContain(secret, audit, StringComparison.Ordinal);
            Assert.DoesNotContain(s.Logs.Lines, l => l.Contains(secret, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Bootstrap_token_works_once_and_asks_for_a_password()
    {
        var (s, admin) = await StartAsync();
        await using var _ = s;
        using var __ = admin;
        var bootstrap = s.App.Services.GetRequiredService<AdminCredentials>().CreateBootstrapToken();
        var r = await admin.LoginAsync(bootstrap);
        Assert.Equal("/admin/password", r.Headers.Location!.ToString());
        using var again = new AdminClient(s.AdminAddress!);
        Assert.Equal(HttpStatusCode.Unauthorized, (await again.LoginAsync(bootstrap)).StatusCode);
    }

    private sealed class FakeLogin : ILoginDriver
    {
        public Task<LoginStep> StartAsync(CancellationToken ct) => Task.FromResult(new LoginStep(LoginStepKind.Phone));

        public Task<LoginStep> SubmitAsync(LoginStepKind step, string value, CancellationToken ct) => Task.FromResult(step switch
        {
            LoginStepKind.Phone => new LoginStep(LoginStepKind.Code),
            LoginStepKind.Code when value == "12345" => new LoginStep(LoginStepKind.Password),
            LoginStepKind.Code => new LoginStep(LoginStepKind.Code, "Telegram rejected this step: wrong code"),
            LoginStepKind.Password => new LoginStep(LoginStepKind.Ready, "logged in as Test (user id 1)"),
            _ => new LoginStep(LoginStepKind.Failed, "unexpected"),
        });

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
