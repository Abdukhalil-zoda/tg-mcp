using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using TgMcp.Server.Accounts;
using TgMcp.Server.Http;

namespace TgMcp.Infrastructure.Tests;

/// <summary>Accounts, token binding, expiry and per-token permissions against the real serve-http app.</summary>
public sealed class MultiAccountTests
{
    private const long X = -1001111111111;
    private const long Y = -1002222222222;

    private const string Initialize =
        """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"t","version":"0"}}}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string ReadOnly(params long[] chats) =>
        JsonSerializer.Serialize(new
        {
            enabled = true,
            features = new { read = true },
            chats = chats.Select(c => new { id = c, read = true }).ToArray(),
        });

    private static HttpRequestMessage Post(Uri uri, string? token)
    {
        var r = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new StringContent(Initialize, Encoding.UTF8, "application/json") };
        r.Headers.Accept.ParseAdd("application/json");
        r.Headers.Accept.ParseAdd("text/event-stream");
        if (token is not null) r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return r;
    }

    private static Task<McpClient> ConnectAsync(Uri endpoint, string token) =>
        McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = endpoint,
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token },
        }), cancellationToken: Ct);

    private static async Task<string> ReadAsync(McpClient c, long chat)
    {
        var r = await c.CallToolAsync("read_messages", new Dictionary<string, object?> { ["chat"] = chat.ToString(System.Globalization.CultureInfo.InvariantCulture) }, cancellationToken: Ct);
        return string.Concat(r.Content.OfType<TextContentBlock>().Select(b => b.Text));
    }

    private static bool CanRead(string text, long chat) => text.Contains("hello from " + chat, StringComparison.Ordinal);

    private static async Task<HttpTestServer> StartWithChatsAsync(FakeTimeProvider? time = null, params string[] accounts)
    {
        var s = await HttpTestServer.StartAsync(new HttpTestServer.Options { AccountNames = accounts.Length == 0 ? ["a"] : accounts, Time = time });
        foreach (var f in s.Fakes.Values)
        {
            f.AddGroup(X, "Group X");
            f.AddGroup(Y, "Group Y");
        }
        return s;
    }

    [Fact]
    public async Task Token_for_account_a_is_rejected_on_b_and_unknown_accounts_look_the_same()
    {
        await using var s = await StartWithChatsAsync(null, "a", "b");
        var token = s.AddToken("only-a", ReadOnly(X), "a");
        using var http = new HttpClient();

        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Post(s.Endpoint("a"), token), Ct)).StatusCode);
        foreach (var other in new[] { "b", "nope" })
        {
            var r = await http.SendAsync(Post(s.Endpoint(other), token), Ct);
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
            Assert.Equal("Bearer", Assert.Single(r.Headers.WwwAuthenticate).ToString());
        }
        // The plain /mcp of the single-account version is gone.
        Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(Post(new Uri(s.BaseAddress, "/mcp"), token), Ct)).StatusCode);
        Assert.Contains(s.Actions.Audit.ReadLast(50), e => e.GetProperty("event").GetString() == "mcp.account_denied");

        // Binding b too lets it in on the next request, without a restart.
        s.Actions.SetAccounts("test", "only-a", ["a", "b"]);
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Post(s.Endpoint("b"), token), Ct)).StatusCode);
    }

    [Fact]
    public async Task Expired_tokens_get_401_from_the_moment_they_expire()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2027, 1, 30, 12, 0, 0, TimeSpan.Zero));
        await using var s = await StartWithChatsAsync(time);
        var token = s.Store.Add("short", ["a"], Expiry.Parse("2027-01-31"), null, null);
        var past = s.Store.Add("past", ["a"], time.GetUtcNow().AddMinutes(-1), null, null);
        using var http = new HttpClient();

        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Post(s.McpEndpoint, token), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(Post(s.McpEndpoint, past), Ct)).StatusCode);

        time.Advance(TimeSpan.FromHours(35)); // 2027-01-31T23:00Z: still valid through that day
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Post(s.McpEndpoint, token), Ct)).StatusCode);
        time.Advance(TimeSpan.FromHours(1)); // 2027-02-01T00:00Z
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(Post(s.McpEndpoint, token), Ct)).StatusCode);

        // Extending the expiry works again from the next request; "never" removes it.
        Assert.True(s.Actions.SetExpiry("test", "short", null));
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Post(s.McpEndpoint, token), Ct)).StatusCode);
        Assert.Contains(s.Actions.Audit.ReadLast(50), e => e.GetProperty("event").GetString() == "mcp.token_expired");
    }

    [Fact]
    public async Task Revoked_token_is_refused_on_the_next_request()
    {
        await using var s = await StartWithChatsAsync();
        var token = s.AddToken("t", ReadOnly(X), "a");
        using var http = new HttpClient();
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Post(s.McpEndpoint, token), Ct)).StatusCode);
        Assert.True(s.Actions.RevokeToken("test", "t"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(Post(s.McpEndpoint, token), Ct)).StatusCode);
    }

    [Fact]
    public async Task Token_reads_x_not_y_then_widening_and_narrowing_apply_on_the_next_call()
    {
        await using var s = await StartWithChatsAsync();
        var token = s.AddToken("reader", ReadOnly(X), "a");
        await using var c = await ConnectAsync(s.McpEndpoint, token);

        Assert.True(CanRead(await ReadAsync(c, X), X));
        var denied = await ReadAsync(c, Y);
        Assert.False(CanRead(denied, Y));
        Assert.Contains("is not allowed", denied, StringComparison.Ordinal);

        // Widen in the admin (same code path): Y works on the next call, no restart, same client.
        using (var doc = JsonDocument.Parse(ReadOnly(X, Y))) s.Actions.SetPermissions("admin", "reader", "a", doc.RootElement.Clone());
        Assert.True(CanRead(await ReadAsync(c, Y), Y));

        // Narrow: X is gone.
        using (var doc = JsonDocument.Parse(ReadOnly(Y))) s.Actions.SetPermissions("admin", "reader", "a", doc.RootElement.Clone());
        Assert.False(CanRead(await ReadAsync(c, X), X));
        Assert.True(CanRead(await ReadAsync(c, Y), Y));

        // Every change is audited with a diff and no token value.
        var changes = s.Actions.Audit.ReadLast(50).Where(e => e.GetProperty("event").GetString() == "token.permissions").ToList();
        Assert.Equal(2, changes.Count);
        Assert.Contains(changes, e => e.GetProperty("removed").EnumerateArray().Any(l => l.GetString()!.Contains(X.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)));
        Assert.DoesNotContain(token, File.ReadAllText(s.Actions.Audit.Path), StringComparison.Ordinal);

        // The account audit log names the token and its policy hash on every tool call.
        var audit = File.ReadAllLines(Path.Combine(s.Manager.Store.AccountDir("a"), "audit.jsonl"));
        Assert.All(audit.Where(l => l.Contains("read_messages", StringComparison.Ordinal)), l => Assert.Contains("\"token\":\"reader\"", l, StringComparison.Ordinal));
    }

    [Fact]
    public async Task New_token_without_permissions_denies_everything()
    {
        await using var s = await StartWithChatsAsync();
        var token = s.Store.Add("fresh", ["a"], null, null, null);
        await using var c = await ConnectAsync(s.McpEndpoint, token);
        Assert.False(CanRead(await ReadAsync(c, X), X));
        Assert.Equal(0, s.Telegram.HistoryCalls);
    }

    [Fact]
    public async Task Two_tokens_on_one_account_keep_their_own_rights_concurrently()
    {
        await using var s = await StartWithChatsAsync();
        var tx = s.AddToken("tx", ReadOnly(X), "a");
        var ty = s.AddToken("ty", ReadOnly(Y), "a");
        await using var cx = await ConnectAsync(s.McpEndpoint, tx);
        await using var cy = await ConnectAsync(s.McpEndpoint, ty);

        var calls = Enumerable.Range(0, 20).Select(async i =>
        {
            var (client, own, other) = i % 2 == 0 ? (cx, X, Y) : (cy, Y, X);
            var chat = i % 4 < 2 ? own : other;
            var text = await ReadAsync(client, chat);
            return (Own: chat == own, Read: CanRead(text, chat));
        });
        foreach (var (own, read) in await Task.WhenAll(calls)) Assert.Equal(own, read);
    }

    [Fact]
    public async Task Disabled_account_answers_403_and_enabling_brings_it_back()
    {
        await using var s = await StartWithChatsAsync();
        var token = s.AddToken("t", ReadOnly(X), "a");
        using var http = new HttpClient();
        Assert.True(await s.Actions.SetDisabledAsync("test", "a", true));
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(Post(s.McpEndpoint, token), Ct)).StatusCode);
        Assert.True(await s.Actions.SetDisabledAsync("test", "a", false));
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(Post(s.McpEndpoint, token), Ct)).StatusCode);
    }

    [Fact]
    public async Task Removing_an_account_unbinds_tokens_and_keeps_the_data()
    {
        await using var s = await StartWithChatsAsync(null, "a", "b");
        s.AddToken("t", ReadOnly(X), "a", "b");
        File.WriteAllText(Path.Combine(s.Manager.Store.AccountDir("b"), "marker"), "x");
        var moved = await s.Actions.RemoveAccountAsync("test", "b");
        Assert.NotNull(moved);
        Assert.True(File.Exists(Path.Combine(moved!, "marker")));
        Assert.Equal(["a"], s.Store.Get("t")!.Accounts);
        Assert.Null(s.Manager.Entry("b"));
    }
}
