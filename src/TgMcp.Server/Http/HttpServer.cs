using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using TgMcp.Domain;
using TgMcp.Server.Hosting;
using TgMcp.Server.Mcp;

namespace TgMcp.Server.Http;

/// <summary>
/// <c>serve-http</c>: the same tools over MCP Streamable HTTP at <c>/mcp</c>, for many clients at once. One process
/// owns TDLib; every session shares the same singletons (Telegram client, policy, rate limits, drafts, audit).
/// Every request needs a bearer token (<see cref="BearerAuthMiddleware"/>); <c>/healthz</c> is open and says only "ok".
/// The transport is stateless; the token name is logged on every <c>initialize</c> (a new client connection).
/// Channel events are off in this mode (see README, «HTTP mode»).
/// </summary>
public static partial class HttpServer
{
    /// <summary>MCP endpoint path.</summary>
    public const string McpPath = "/mcp";

    /// <summary>Largest request body (tool arguments are small; media is passed by path).</summary>
    public const long MaxRequestBodyBytes = 1024 * 1024;

    /// <summary>
    /// A configured builder: policy, tools, token auth and the MCP HTTP transport. <paramref name="configure"/> (tests)
    /// can add configuration sources before the HTTP settings are read.
    /// </summary>
    public static WebApplicationBuilder CreateBuilder(string[] args, Action<IConfigurationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = args });
        Composition.ConfigureCommon(builder);
        configure?.Invoke(builder.Configuration);
        var http = new HttpOptions();
        builder.Configuration.Bind(http);
        builder.Services.AddSingleton(http);

        builder.WebHost.UseUrls(http.EffectiveUrl);
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = MaxRequestBodyBytes;
        });

        builder.Services.AddTelegramTools();
        builder.Services.AddSingleton(sp => new HttpTokenStore(sp.GetRequiredService<HttpOptions>().EffectiveTokensFile, sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<TokenAuthenticator>();
        builder.Services.AddSingleton(sp => new AuthFailureLimiter(sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(sp => new ClientIpResolver(sp.GetRequiredService<HttpOptions>().TrustedProxies));
        builder.Services
            .AddMcpServer(o => McpSetup.Configure(o, channelEvents: false))
            // Stateless: no Mcp-Session-Id, no per-session server state, nothing to hijack or leak between clients;
            // every POST is authenticated on its own. Server-to-client pushes are impossible, which is fine: channel
            // events are off in HTTP mode.
            .WithHttpTransport(o => o.SessionMode = HttpServerSessionMode.Stateless)
            .WithMessageFilters(f => f.AddIncomingFilter(next => (context, ct) =>
            {
                if (context.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.Initialize })
                {
                    var user = context.User;
                    LogSession(context.Services?.GetService<ILoggerFactory>()?.CreateLogger(typeof(HttpServer)) ?? NullLogger.Instance,
                        user?.Identity?.Name ?? "?", user?.FindFirst(BearerAuthMiddleware.ClientClaim)?.Value ?? "unknown");
                }
                return next(context, ct);
            }))
            .WithTools<TelegramTools>();
        return builder;
    }

    /// <summary>Builds the app and maps <c>/healthz</c> and <c>/mcp</c> behind the bearer-token middleware.</summary>
    public static WebApplication Build(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var app = builder.Build();
        app.UseMiddleware<BearerAuthMiddleware>();
        app.MapGet(BearerAuthMiddleware.HealthPath, (HttpContext context) =>
        {
            context.Response.ContentType = "text/plain";
            return context.Response.WriteAsync("ok", context.RequestAborted);
        });
        app.MapMcp(McpPath);
        return app;
    }

    /// <summary>Runs the server until stopped; refuses to start without tokens. Returns the exit code.</summary>
    public static async Task<int> RunAsync(string[] args)
    {
        var builder = CreateBuilder(args);
        await using var app = Build(builder);
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(HttpServer));
        var http = app.Services.GetRequiredService<HttpOptions>();
        try
        {
            _ = app.Services.GetRequiredService<ClientIpResolver>();
        }
        catch (FormatException e)
        {
            await Console.Error.WriteLineAsync("serve-http: " + e.Message).ConfigureAwait(false);
            return 2;
        }
        if (app.Services.GetRequiredService<TokenAuthenticator>().Count == 0)
        {
            await Console.Error.WriteLineAsync(
                $"serve-http: no tokens in {http.EffectiveTokensFile}; create one with `tgmcp token add <name>` first. Refusing to start.").ConfigureAwait(false);
            return 1;
        }
        if (app.Services.GetRequiredService<PolicyConfig>().EventsEnabled) LogEventsOff(log);
        LogListening(log, http.EffectiveUrl, McpPath);
        await app.RunAsync().ConfigureAwait(false);
        return 0;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "http: new MCP client (initialize) with token '{Name}' from {Client}")]
    private static partial void LogSession(ILogger log, string name, string client);

    [LoggerMessage(Level = LogLevel.Warning, Message = "http: inbound events are enabled in the policy but are not delivered in HTTP mode (use `serve` on stdio for channel events)")]
    private static partial void LogEventsOff(ILogger log);

    [LoggerMessage(Level = LogLevel.Information, Message = "http: listening on {Url}, MCP endpoint {Path}")]
    private static partial void LogListening(ILogger log, string url, string path);
}
