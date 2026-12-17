using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using TgMcp.Application.Telegram;
using TgMcp.Infrastructure.Telegram;
using TgMcp.Server.Hosting;
using TgMcp.Server.Http;
using TgMcp.Server.Mcp;

namespace TgMcp.Infrastructure.Tests;

/// <summary>Several MCP HTTP clients at once against one process (one Telegram client).</summary>
public sealed class HttpServerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<McpClient> ConnectAsync(HttpTestServer s, string token) =>
        McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = s.McpEndpoint,
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token },
        }), cancellationToken: Ct);

    private static string Text(CallToolResult r) => string.Concat(r.Content.OfType<TextContentBlock>().Select(b => b.Text));

    [Fact]
    public async Task Two_clients_share_one_telegram_client_and_one_leaving_does_not_affect_the_other()
    {
        await using var s = await HttpTestServer.StartAsync(null, "alice", "bob");
        var alice = await ConnectAsync(s, s.Tokens["alice"]);
        await using var bob = await ConnectAsync(s, s.Tokens["bob"]);

        var tools = await Task.WhenAll(alice.ListToolsAsync(cancellationToken: Ct).AsTask(), bob.ListToolsAsync(cancellationToken: Ct).AsTask());
        Assert.Contains(tools[0], t => t.Name == "get_me");
        Assert.Equal(tools[0].Select(t => t.Name).Order(), tools[1].Select(t => t.Name).Order());

        var results = await Task.WhenAll(
            Enumerable.Range(0, 4).Select(i => (i % 2 == 0 ? alice : bob).CallToolAsync("get_me", cancellationToken: Ct).AsTask()));
        foreach (var r in results)
        {
            Assert.NotEqual(true, r.IsError);
            Assert.Contains("owner_user", Text(r), StringComparison.Ordinal);
        }
        Assert.Equal(4, s.Telegram.GetMeCalls);
        var lines = s.Logs.Lines.ToList();
        Assert.Contains(lines, l => l.Contains("token 'alice' in use on account 'a' from 127.0.0.1", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("token 'bob' in use on account 'a' from 127.0.0.1", StringComparison.Ordinal));

        await alice.DisposeAsync();

        var after = await bob.CallToolAsync("get_me", cancellationToken: Ct);
        Assert.NotEqual(true, after.IsError);
        Assert.Equal(5, s.Telegram.GetMeCalls);
        var account = s.Manager.Runtime("a")!;
        Assert.Same(s.Telegram.Client, account.Services.GetRequiredService<ITelegramClient>());

        // The real TDLib wrapper is an account singleton: not disposed with a session (it would throw ObjectDisposedException).
        var td = account.Services.GetRequiredService<TdTelegramClient>();
        await Assert.ThrowsAsync<TelegramUnavailableException>(() => td.EnsureReadyAsync(Ct));
    }

    [Fact]
    public async Task Initialize_over_http_declares_no_channel_capability()
    {
        await using var s = await HttpTestServer.StartAsync(null, "a");
        await using var c = await ConnectAsync(s, s.Tokens["a"]);
        Assert.Null(c.ServerCapabilities.Experimental);
        Assert.Equal("tgmcp", c.ServerInfo?.Name);
    }

    [Fact]
    public async Task The_transport_is_stateless_so_there_is_no_session_to_take_over()
    {
        await using var s = await HttpTestServer.StartAsync(null, "alice", "bob");
        using var http = new HttpClient();
        var init = await http.SendAsync(Request(s, s.Tokens["alice"],
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"t","version":"0"}}}"""), Ct);
        Assert.Equal(HttpStatusCode.OK, init.StatusCode);
        Assert.False(init.Headers.Contains("Mcp-Session-Id"));

        var list = await http.SendAsync(Request(s, s.Tokens["bob"], """{"jsonrpc":"2.0","id":2,"method":"tools/list"}"""), Ct);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Contains("get_me", await list.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    private static HttpRequestMessage Request(HttpTestServer s, string token, string json)
    {
        var r = new HttpRequestMessage(HttpMethod.Post, s.McpEndpoint) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        r.Headers.Accept.ParseAdd("application/json");
        r.Headers.Accept.ParseAdd("text/event-stream");
        r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        r.Headers.Add("MCP-Protocol-Version", "2025-06-18");
        return r;
    }

    [Fact]
    public void Shared_state_is_registered_as_singletons()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddTelegramTools();
        Assert.Contains(builder.Services, d => d.ServiceType == typeof(ITelegramClient) && d.Lifetime == ServiceLifetime.Singleton);
        var notSingleton = builder.Services
            .Where(d => d.ServiceType.Assembly.GetName().Name!.StartsWith("TgMcp", StringComparison.Ordinal))
            .Where(d => d.Lifetime != ServiceLifetime.Singleton)
            .Select(d => d.ServiceType.Name)
            .ToList();
        Assert.Empty(notSingleton);
    }

    [Fact]
    public void McpSetup_without_channel_events_declares_nothing_experimental()
    {
        var o = new ModelContextProtocol.Server.McpServerOptions();
        McpSetup.Configure(o, channelEvents: false);
        Assert.Null(o.Capabilities?.Experimental);
    }
}
