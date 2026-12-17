using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TgMcp.Application.Telegram;
using TgMcp.Domain;
using TgMcp.Infrastructure.Telegram;
using TgMcp.Server.Accounts;
using TgMcp.Server.Admin;
using TgMcp.Server.Http;

namespace TgMcp.Infrastructure.Tests;

/// <summary>
/// The real serve-http app on 127.0.0.1 (random port) with fake Telegram clients per account, a temp data dir and,
/// optionally, the admin app on its own random port.
/// </summary>
internal sealed class HttpTestServer : IAsyncDisposable
{
    /// <summary>Permissions used by the simple overload: read everything that is not denied.</summary>
    public const string ReadAll = """{ "enabled": true, "features": { "read": true }, "defaults": { "read": true } }""";

    private readonly TempDir _dir = new();

    private HttpTestServer() { }

    public WebApplication App { get; private set; } = null!;

    public WebApplication? Admin { get; private set; }

    public Uri BaseAddress { get; private set; } = null!;

    public Uri? AdminAddress { get; private set; }

    /// <summary>The endpoint of the first account.</summary>
    public Uri McpEndpoint => Endpoint(Accounts[0]);

    public Uri Endpoint(string account) => new(BaseAddress, HttpServer.McpPath + "/" + account);

    public HttpTokenStore Store { get; private set; } = null!;

    public AdminActions Actions => App.Services.GetRequiredService<AdminActions>();

    public AccountManager Manager => App.Services.GetRequiredService<AccountManager>();

    public string DataDir => _dir.Path;

    public IReadOnlyList<string> Accounts { get; private set; } = [];

    /// <summary>The fake Telegram client of the first account.</summary>
    public FakeTelegramProxy Telegram => Fakes[Accounts[0]];

    public Dictionary<string, FakeTelegramProxy> Fakes { get; } = new(StringComparer.Ordinal);

    public CapturingLoggerProvider Logs { get; } = new();

    public Dictionary<string, string> Tokens { get; } = new(StringComparer.Ordinal);

    /// <summary>One account "a"; every token is bound to it with <see cref="ReadAll"/>.</summary>
    public static Task<HttpTestServer> StartAsync(string? trustedProxies = null, params string[] tokenNames) =>
        StartAsync(new Options { TrustedProxies = trustedProxies, TokenNames = tokenNames });

    public sealed class Options
    {
        public string? TrustedProxies { get; init; }

        public IReadOnlyList<string> AccountNames { get; init; } = ["a"];

        public IReadOnlyList<string> TokenNames { get; init; } = [];

        /// <summary>Permissions for tokens from <see cref="TokenNames"/> (on every account).</summary>
        public string Permissions { get; init; } = ReadAll;

        public bool WithAdmin { get; init; }

        public LoginDriverFactory? Login { get; init; }

        public TimeProvider? Time { get; init; }
    }

    public static async Task<HttpTestServer> StartAsync(Options options)
    {
        var s = new HttpTestServer();
        var tokensFile = Path.Combine(s._dir.Path, "http-tokens.json");
        var time = options.Time ?? TimeProvider.System;
        s.Store = new HttpTokenStore(tokensFile, time);
        var accounts = new AccountStore(s._dir.Path, time);
        foreach (var a in options.AccountNames)
        {
            accounts.Add(a);
            s.Fakes[a] = FakeTelegramProxy.Create();
        }
        s.Accounts = options.AccountNames;
        using (var doc = JsonDocument.Parse(options.Permissions))
        {
            var perms = options.AccountNames.ToDictionary(a => a, _ => doc.RootElement.Clone(), StringComparer.Ordinal);
            foreach (var n in options.TokenNames) s.Tokens[n] = s.Store.Add(n, options.AccountNames, null, null, perms);
        }

        var settings = new Dictionary<string, string?>
        {
            ["DataDir"] = s._dir.Path,
            ["HttpUrl"] = "http://127.0.0.1:0",
            ["AdminUrl"] = options.WithAdmin ? "http://127.0.0.1:0" : "off",
            ["HttpTokensFile"] = tokensFile,
            ["TrustedProxies"] = options.TrustedProxies,
        };
        var builder = HttpServer.CreateBuilder([], c => c.AddInMemoryCollection(settings));
        builder.Logging.AddProvider(s.Logs);
        builder.Services.AddSingleton(time);
        builder.Services.AddSingleton<AccountServicesHook>((account, services) =>
        {
            if (s.Fakes.TryGetValue(account, out var fake)) services.AddSingleton<ITelegramClient>(fake.Client);
        });
        if (options.Login is not null) builder.Services.AddSingleton(options.Login);
        s.App = HttpServer.Build(builder);
        await s.App.StartAsync(TestContext.Current.CancellationToken);
        s.BaseAddress = new Uri(s.App.Urls.First());
        if (options.WithAdmin)
        {
            s.Admin = HttpServer.BuildAdmin(s.App)!;
            await s.Admin.StartAsync(TestContext.Current.CancellationToken);
            s.AdminAddress = new Uri(s.Admin.Urls.First());
        }
        return s;
    }

    /// <summary>Adds a token bound to <paramref name="accounts"/> with the given permissions JSON (same for each account).</summary>
    public string AddToken(string name, string permissions, params string[] accounts)
    {
        using var doc = JsonDocument.Parse(permissions);
        var perms = accounts.ToDictionary(a => a, _ => doc.RootElement.Clone(), StringComparer.Ordinal);
        return Tokens[name] = Store.Add(name, accounts, null, null, perms);
    }

    public async ValueTask DisposeAsync()
    {
        if (Admin is not null)
        {
            await Admin.StopAsync(CancellationToken.None);
            await Admin.DisposeAsync();
        }
        await App.StopAsync(CancellationToken.None);
        await App.DisposeAsync();
        _dir.Dispose();
    }
}

/// <summary>
/// An ITelegramClient that answers EnsureReadyAsync, GetMeAsync, GetChatIdsAsync, GetChatAsync and GetChatHistoryAsync from
/// <see cref="Chats"/> and throws for everything else.
/// </summary>
public class FakeTelegramProxy : DispatchProxy
{
    private int _getMeCalls;
    private int _historyCalls;

    public ITelegramClient Client { get; private set; } = null!;

    public int GetMeCalls => Volatile.Read(ref _getMeCalls);

    public int HistoryCalls => Volatile.Read(ref _historyCalls);

    public ConcurrentDictionary<long, TgChat> Chats { get; } = new();

    public static FakeTelegramProxy Create()
    {
        var client = Create<ITelegramClient, FakeTelegramProxy>();
        var proxy = (FakeTelegramProxy)(object)client;
        proxy.Client = client;
        return proxy;
    }

    public void AddGroup(long id, string title) => Chats[id] = new TgChat(id, title, [], ChatKind.Group);

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        switch (targetMethod?.Name)
        {
            case nameof(ITelegramClient.EnsureReadyAsync):
                return Task.CompletedTask;
            case nameof(ITelegramClient.GetMeAsync):
                Interlocked.Increment(ref _getMeCalls);
                return Task.FromResult(new TgMe(777, "Owner", "", "owner_user"));
            case nameof(ITelegramClient.GetChatIdsAsync):
                return Task.FromResult<IReadOnlyList<long>>([.. Chats.Keys.Order()]);
            case nameof(ITelegramClient.GetChatAsync):
                return Chats.TryGetValue((long)args![0]!, out var chat)
                    ? Task.FromResult(chat)
                    : Task.FromException<TgChat>(new TelegramCallException(400, "Chat not found"));
            case nameof(ITelegramClient.GetChatHistoryAsync):
            {
                Interlocked.Increment(ref _historyCalls);
                var id = (long)args![0]!;
                var from = (long)args[1]!;
                IReadOnlyList<TgMessage> list = from == 0
                    ? [new TgMessage(id, 100, DateTimeOffset.UtcNow, "Someone", false, "hello from " + id, null, null)]
                    : [];
                return Task.FromResult(list);
            }
            default:
                throw new NotSupportedException(targetMethod?.Name);
        }
    }
}

/// <summary>Collects every formatted log line (all categories, all levels).</summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose() { }

    private sealed class Logger(CapturingLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner.Lines.Enqueue($"{logLevel} {category}: {formatter(state, exception)} {exception}");
    }
}
