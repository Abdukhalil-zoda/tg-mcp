using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using TgMcp.Infrastructure.Telegram;
using TgMcp.Server.Accounts;
using TgMcp.Server.Admin;
using TgMcp.Server.Hosting;
using TgMcp.Server.Mcp;

namespace TgMcp.Server.Http;

/// <summary>
/// <c>serve-http</c>: the tools over MCP Streamable HTTP for several Telegram accounts at <c>/mcp/&lt;account&gt;</c>. Each account
/// has its own TDLib client and data dir (<c>{DataDir}/accounts/&lt;name&gt;/</c>) in one process; each token is bound to accounts
/// and carries its own permissions (the policy schema) per account. Every request needs a bearer token
/// (<see cref="BearerAuthMiddleware"/>); <c>/healthz</c> is open and says only "ok". The transport is stateless. Channel events
/// are off in this mode. The admin UI (<see cref="AdminApp"/>) runs on a separate listener.
/// </summary>
public static partial class HttpServer
{
    /// <summary>MCP endpoint prefix: <c>/mcp/&lt;account&gt;</c>.</summary>
    public const string McpPath = "/mcp";

    /// <summary>Largest request body (tool arguments are small; media is passed by path).</summary>
    public const long MaxRequestBodyBytes = 1024 * 1024;

    /// <summary>
    /// A configured builder: accounts, tokens, auth and the MCP HTTP transport. <paramref name="configure"/> (tests) can add
    /// configuration sources before the HTTP settings are read.
    /// </summary>
    public static WebApplicationBuilder CreateBuilder(string[] args, Action<IConfigurationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = args });
        Composition.ConfigureBase(builder);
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

        var environment = Environment.GetEnvironmentVariables();
        builder.Services.AddSingleton(sp => new HttpTokenStore(http.EffectiveTokensFile, sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(sp => new TokenAuthenticator(sp.GetRequiredService<HttpTokenStore>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<TokenAuthenticator>>()));
        builder.Services.AddSingleton(sp => new AuthFailureLimiter(sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(sp => new ClientIpResolver(http.TrustedProxies));
        builder.Services.AddSingleton(sp => new AccountStore(http.DataDir, sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(sp => new AccountManager(sp.GetRequiredService<AccountStore>(), sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<ILoggerFactory>(), sp.GetRequiredService<TimeProvider>(), sp.GetService<AccountServicesHook>(), sp.GetService<LoginDriverFactory>()));
        builder.Services.AddSingleton(sp => new PermissionCache(sp.GetRequiredService<TimeProvider>(), environment));
        builder.Services.AddSingleton(sp => new TokenUsage(TokenUsage.PathFor(http.EffectiveTokensFile), sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(sp => new AdminAudit(Path.Combine(http.DataDir, "admin-audit.jsonl"), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<AdminAudit>>()));
        builder.Services.AddSingleton(sp => new AdminCredentials(AdminCredentials.PathIn(http.DataDir), sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(sp => new AdminSessions(sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(sp => new AdminActions(sp.GetRequiredService<HttpTokenStore>(), sp.GetRequiredService<AccountStore>(),
            sp.GetRequiredService<AdminAudit>(), environment, sp.GetRequiredService<AccountManager>()));
        builder.Services.AddSingleton(sp => new AdminContext(sp.GetRequiredService<AdminActions>(), sp.GetRequiredService<AccountManager>(),
            sp.GetRequiredService<TokenUsage>(), sp.GetRequiredService<AdminCredentials>(), sp.GetRequiredService<AdminSessions>(),
            sp.GetRequiredService<ClientIpResolver>(), sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddHostedService<Maintenance>();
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
                        user?.Identity?.Name ?? "?", user?.FindFirst(BearerAuthMiddleware.AccountClaim)?.Value ?? "?",
                        user?.FindFirst(BearerAuthMiddleware.ClientClaim)?.Value ?? "unknown");
                }
                return next(context, ct);
            }))
            .WithTools(AccountTools());
        return builder;
    }

    /// <summary>
    /// The tool surface: every <see cref="TelegramTools"/> method, with the instance taken from the calling account's container
    /// (<see cref="CallScope"/>), so the same tool list serves every account.
    /// </summary>
    public static IEnumerable<McpServerTool> AccountTools() =>
        typeof(TelegramTools).GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.IsDefined(typeof(McpServerToolAttribute)))
            .Select(m => McpServerTool.Create(m, _ =>
                (CallScope.Current ?? throw new InvalidOperationException("no account in this call")).Runtime.Services.GetRequiredService<TelegramTools>()))
            .ToList();

    /// <summary>Builds the app and maps <c>/healthz</c> and <c>/mcp/{account}</c> behind the bearer-token middleware.</summary>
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
        app.MapMcp(McpPath + "/{account}");
        return app;
    }

    /// <summary>The admin app for <paramref name="app"/>'s services, or null if the admin is off.</summary>
    public static WebApplication? BuildAdmin(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var http = app.Services.GetRequiredService<HttpOptions>();
        return http.EffectiveAdminUrl is { } url
            ? AdminApp.Build(url, app.Services.GetRequiredService<AdminContext>(), app.Services.GetRequiredService<ILoggerFactory>())
            : null;
    }

    /// <summary>Runs the MCP server and the admin until stopped. Returns the exit code.</summary>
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
        if (http.ListenProblem() is { } problem)
        {
            await Console.Error.WriteLineAsync("serve-http: " + problem).ConfigureAwait(false);
            return 2;
        }
        if (!Path.IsPathRooted(http.DataDir))
        {
            await Console.Error.WriteLineAsync("serve-http: TGMCP_DataDir must be an absolute path").ConfigureAwait(false);
            return 2;
        }
        var accounts = app.Services.GetRequiredService<AccountManager>().Accounts;
        if (accounts.Count == 0) LogNoAccounts(log);
        if (Environment.GetEnvironmentVariable("TGMCP_ConfigFile") is { Length: > 0 }) LogPolicyFileIgnored(log);

        await using var admin = BuildAdmin(app);
        if (admin is null) LogAdminOff(log);
        else if (!app.Services.GetRequiredService<AdminCredentials>().IsConfigured) LogNoAdminCredential(log);

        LogListening(log, http.EffectiveUrl, McpPath + "/<account>", accounts.Count);
        await app.StartAsync().ConfigureAwait(false);
        if (admin is not null)
        {
            await admin.StartAsync().ConfigureAwait(false);
            LogAdminListening(log, http.EffectiveAdminUrl!);
        }
        await app.WaitForShutdownAsync().ConfigureAwait(false);
        if (admin is not null) await admin.StopAsync().ConfigureAwait(false);
        return 0;
    }

    /// <summary>Once a minute: flush token usage, cancel abandoned admin logins, forget permissions of revoked tokens.</summary>
    private sealed class Maintenance(TokenUsage usage, AccountManager accounts, TokenAuthenticator tokens, PermissionCache permissions) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
            try
            {
                while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false)) await TickAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // stopping
            }
        }

        private async Task TickAsync()
        {
            var entries = tokens.Entries;
            usage.Flush(entries.Select(e => e.Name).ToHashSet(StringComparer.Ordinal));
            permissions.Retain((t, a) => entries.Any(e => e.Name == t && e.Allows(a)));
            accounts.Refresh();
            await accounts.ExpireIdleLoginsAsync().ConfigureAwait(false);
        }

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            await base.StopAsync(cancellationToken).ConfigureAwait(false);
            usage.Flush(); // the account runtimes are closed when the container disposes the AccountManager
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "http: new MCP client (initialize) with token '{Name}' on account '{Account}' from {Client}")]
    private static partial void LogSession(ILogger log, string name, string account, string client);

    [LoggerMessage(Level = LogLevel.Information, Message = "http: listening on {Url}, MCP endpoints {Path}, {Count} account(s)")]
    private static partial void LogListening(ILogger log, string url, string path, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "admin: listening on {Url} (/admin)")]
    private static partial void LogAdminListening(ILogger log, string url);

    [LoggerMessage(Level = LogLevel.Warning, Message = "http: no accounts yet; add one in the admin or with `tgmcp account add|import`")]
    private static partial void LogNoAccounts(ILogger log);

    [LoggerMessage(Level = LogLevel.Warning, Message = "admin: off (TGMCP_AdminUrl=off)")]
    private static partial void LogAdminOff(ILogger log);

    [LoggerMessage(Level = LogLevel.Warning, Message = "admin: no admin credential; run `tgmcp admin set-password` or `tgmcp admin bootstrap-token`")]
    private static partial void LogNoAdminCredential(ILogger log);

    [LoggerMessage(Level = LogLevel.Warning, Message = "http: TGMCP_ConfigFile is ignored by serve-http; permissions belong to tokens (import a policy file with `tgmcp account import --policy`)")]
    private static partial void LogPolicyFileIgnored(ILogger log);
}
