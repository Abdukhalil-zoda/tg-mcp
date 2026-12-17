using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using TgMcp.Server.Http;

namespace TgMcp.Infrastructure.Tests;

/// <summary>Bearer-token middleware against the real serve-http app on loopback.</summary>
public sealed class HttpAuthTests
{
    private const string Initialize =
        """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"t","version":"0"}}}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpRequestMessage Post(Uri uri, string? token, string? forwardedFor = null)
    {
        var r = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new StringContent(Initialize, Encoding.UTF8, "application/json") };
        r.Headers.Accept.ParseAdd("application/json");
        r.Headers.Accept.ParseAdd("text/event-stream");
        if (token is not null) r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (forwardedFor is not null) r.Headers.Add("X-Forwarded-For", forwardedFor);
        return r;
    }

    private static async Task AssertUnauthorizedAsync(HttpResponseMessage r)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("Bearer", Assert.Single(r.Headers.WwwAuthenticate).ToString());
        Assert.Equal("", await r.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Healthz_is_open_and_says_only_ok()
    {
        await using var s = await HttpTestServer.StartAsync(null, "a");
        using var http = new HttpClient();
        var r = await http.GetAsync(new Uri(s.BaseAddress, "/healthz"), Ct);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("ok", await r.Content.ReadAsStringAsync(Ct));
        Assert.False(r.Headers.Contains("Server"));
    }

    [Fact]
    public async Task Missing_bad_and_revoked_tokens_get_the_same_401_and_a_good_token_gets_through()
    {
        await using var s = await HttpTestServer.StartAsync(null, "good", "gone");
        using var http = new HttpClient();

        await AssertUnauthorizedAsync(await http.SendAsync(Post(s.McpEndpoint, null), Ct));
        await AssertUnauthorizedAsync(await http.SendAsync(Post(s.McpEndpoint, "not-a-token"), Ct));
        var basic = Post(s.McpEndpoint, null);
        basic.Headers.Authorization = new AuthenticationHeaderValue("Basic", s.Tokens["good"]);
        await AssertUnauthorizedAsync(await http.SendAsync(basic, Ct));

        var gone = await http.SendAsync(Post(s.McpEndpoint, s.Tokens["gone"]), Ct);
        Assert.Equal(HttpStatusCode.OK, gone.StatusCode);
        Assert.True(s.Store.Revoke("gone"));
        await AssertUnauthorizedAsync(await http.SendAsync(Post(s.McpEndpoint, s.Tokens["gone"]), Ct));

        var ok = await http.SendAsync(Post(s.McpEndpoint, s.Tokens["good"]), Ct);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Contains("\"serverInfo\"", await ok.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        // Other paths need a token too (no information before authentication).
        await AssertUnauthorizedAsync(await http.GetAsync(new Uri(s.BaseAddress, "/.well-known/oauth-protected-resource"), Ct));
    }

    [Fact]
    public async Task Ten_failures_per_minute_then_429_even_with_a_good_token()
    {
        await using var s = await HttpTestServer.StartAsync(null, "good");
        using var http = new HttpClient();
        for (var i = 0; i < AuthFailureLimiter.DefaultLimit; i++)
            await AssertUnauthorizedAsync(await http.SendAsync(Post(s.McpEndpoint, "wrong-" + i), Ct));

        var blocked = await http.SendAsync(Post(s.McpEndpoint, "wrong"), Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        Assert.NotNull(blocked.Headers.RetryAfter);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await http.SendAsync(Post(s.McpEndpoint, s.Tokens["good"]), Ct)).StatusCode);
        // X-Forwarded-For from an untrusted peer is ignored: changing it does not escape the limit.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await http.SendAsync(Post(s.McpEndpoint, "x", "203.0.113.9"), Ct)).StatusCode);
        // healthz stays open.
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(new Uri(s.BaseAddress, "/healthz"), Ct)).StatusCode);
    }

    [Fact]
    public async Task Behind_a_trusted_proxy_the_limit_is_per_forwarded_client()
    {
        await using var s = await HttpTestServer.StartAsync("127.0.0.1", "good");
        using var http = new HttpClient();
        for (var i = 0; i < AuthFailureLimiter.DefaultLimit; i++)
            await AssertUnauthorizedAsync(await http.SendAsync(Post(s.McpEndpoint, "wrong", "203.0.113.9"), Ct));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await http.SendAsync(Post(s.McpEndpoint, s.Tokens["good"], "203.0.113.9"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Post(s.McpEndpoint, s.Tokens["good"], "198.51.100.7"), Ct)).StatusCode);
    }

    [Fact]
    public async Task Logs_name_the_token_on_a_new_session_and_never_contain_tokens_or_headers()
    {
        await using var s = await HttpTestServer.StartAsync(null, "alice");
        using var http = new HttpClient();
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Post(s.McpEndpoint, s.Tokens["alice"]), Ct)).StatusCode);
        await http.SendAsync(Post(s.McpEndpoint, "secret-wrong-token"), Ct);

        var lines = s.Logs.Lines.ToList();
        Assert.Contains(lines, l => l.Contains("new MCP client (initialize) with token 'alice' on account 'a' from 127.0.0.1", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("authentication failed from 127.0.0.1", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains(s.Tokens["alice"], StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("secret-wrong-token", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("Bearer ", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("clientInfo", StringComparison.Ordinal));
    }

    [Fact]
    public void Limiter_window_resets_after_a_minute()
    {
        var time = new FakeTimeProvider();
        var l = new AuthFailureLimiter(time, limit: 3);
        Assert.False(l.RecordFailure("1.2.3.4"));
        Assert.False(l.RecordFailure("1.2.3.4"));
        Assert.Null(l.BlockedFor("1.2.3.4"));
        Assert.True(l.RecordFailure("1.2.3.4"));
        Assert.NotNull(l.BlockedFor("1.2.3.4"));
        Assert.Null(l.BlockedFor("5.6.7.8"));
        time.Advance(TimeSpan.FromSeconds(61));
        Assert.Null(l.BlockedFor("1.2.3.4"));
        Assert.False(l.RecordFailure("1.2.3.4"));
    }

    [Fact]
    public void Forwarded_for_is_only_honoured_from_trusted_proxies()
    {
        var none = new ClientIpResolver(null);
        Assert.Equal("10.0.0.5", none.Resolve(IPAddress.Parse("10.0.0.5"), ["203.0.113.9"]));
        Assert.Equal("10.0.0.5", none.Resolve(IPAddress.Parse("::ffff:10.0.0.5"), []));

        var proxy = new ClientIpResolver("172.17.0.1, 10.1.0.0/16");
        Assert.Equal("203.0.113.9", proxy.Resolve(IPAddress.Parse("172.17.0.1"), ["203.0.113.9"]));
        // Spoofed left-most entries are ignored: the right-most untrusted address wins.
        Assert.Equal("198.51.100.7", proxy.Resolve(IPAddress.Parse("172.17.0.1"), ["1.1.1.1, 198.51.100.7, 10.1.2.3"]));
        Assert.Equal("172.17.0.1", proxy.Resolve(IPAddress.Parse("172.17.0.1"), []));
        Assert.Equal("172.17.0.1", proxy.Resolve(IPAddress.Parse("172.17.0.1"), ["garbage"]));
        Assert.Equal("172.17.0.2", proxy.Resolve(IPAddress.Parse("172.17.0.2"), ["203.0.113.9"]));
        Assert.Throws<FormatException>(() => new ClientIpResolver("not-an-ip"));
    }
}
