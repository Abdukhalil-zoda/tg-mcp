using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TgMcp.Application.Telegram;
using TgMcp.Domain;
using TgMcp.Server.Http;

namespace TgMcp.Infrastructure.Tests;

/// <summary>The real serve-http app on 127.0.0.1 (random port) with a fake Telegram client and a temp data dir.</summary>
internal sealed class HttpTestServer : IAsyncDisposable
{
    private readonly TempDir _dir = new();

    private HttpTestServer() { }

    public WebApplication App { get; private set; } = null!;

    public Uri BaseAddress { get; private set; } = null!;

    public Uri McpEndpoint => new(BaseAddress, HttpServer.McpPath);

    public HttpTokenStore Store { get; private set; } = null!;

    public FakeTelegramProxy Telegram { get; private set; } = null!;

    public CapturingLoggerProvider Logs { get; } = new();

    public static async Task<HttpTestServer> StartAsync(string? trustedProxies = null, params string[] tokenNames)
    {
        var s = new HttpTestServer();
        var tokensFile = Path.Combine(s._dir.Path, "http-tokens.json");
        s.Store = new HttpTokenStore(tokensFile);
        foreach (var n in tokenNames) s.Tokens[n] = s.Store.Add(n);

        var settings = new Dictionary<string, string?>
        {
            ["DataDir"] = s._dir.Path,
            ["HttpUrl"] = "http://127.0.0.1:0",
            ["HttpTokensFile"] = tokensFile,
            ["TrustedProxies"] = trustedProxies,
        };
        var builder = HttpServer.CreateBuilder([], c => c.AddInMemoryCollection(settings));
        builder.Logging.AddProvider(s.Logs);
        var policy = PolicyConfig.FromPairs(("Enabled", "true"), ("Features__Read", "true"));
        builder.Services.AddSingleton(policy);
        builder.Services.AddSingleton<IPolicy>(new PolicyEngine(policy));
        s.Telegram = FakeTelegramProxy.Create();
        builder.Services.AddSingleton<ITelegramClient>(s.Telegram.Client);
        s.App = HttpServer.Build(builder);
        await s.App.StartAsync(TestContext.Current.CancellationToken);
        s.BaseAddress = new Uri(s.App.Urls.First());
        return s;
    }

    public Dictionary<string, string> Tokens { get; } = new(StringComparer.Ordinal);

    public async ValueTask DisposeAsync()
    {
        await App.StopAsync(CancellationToken.None);
        await App.DisposeAsync();
        _dir.Dispose();
    }
}

/// <summary>An ITelegramClient that answers EnsureReadyAsync and GetMeAsync and throws for everything else.</summary>
public class FakeTelegramProxy : DispatchProxy
{
    private int _getMeCalls;

    public ITelegramClient Client { get; private set; } = null!;

    public int GetMeCalls => Volatile.Read(ref _getMeCalls);

    public static FakeTelegramProxy Create()
    {
        var client = Create<ITelegramClient, FakeTelegramProxy>();
        var proxy = (FakeTelegramProxy)(object)client;
        proxy.Client = client;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        switch (targetMethod?.Name)
        {
            case nameof(ITelegramClient.EnsureReadyAsync):
                return Task.CompletedTask;
            case nameof(ITelegramClient.GetMeAsync):
                Interlocked.Increment(ref _getMeCalls);
                return Task.FromResult(new TgMe(777, "Owner", "", "owner_user"));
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
