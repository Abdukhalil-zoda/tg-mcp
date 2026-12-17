using System.Collections;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TgMcp.Application;
using TgMcp.Application.Audit;
using TgMcp.Application.Telegram;
using TgMcp.Application.Tools;
using TgMcp.Domain;
using TgMcp.Infrastructure.Telegram;
using TgMcp.Server.Hosting;
using TgMcp.Server.Mcp;

namespace TgMcp.Server.Accounts;

/// <summary>Lets tests replace an account's services (e.g. a fake Telegram client) before its container is built.</summary>
public delegate void AccountServicesHook(string account, IServiceCollection services);

/// <summary>An account's state as shown in the admin.</summary>
public enum AccountState
{
    /// <summary>No TDLib session on disk.</summary>
    NeedsLogin,

    /// <summary>A login is running in the admin (MCP calls get 503).</summary>
    LoginInProgress,

    /// <summary>Connected and logged in.</summary>
    Ready,

    /// <summary>A session is saved; TDLib starts on the first call.</summary>
    Idle,

    /// <summary>The last start failed.</summary>
    Error,
}

/// <summary>
/// One account's services: its own TDLib client, stores, audit log and tools, in its own DI container. The policy and the
/// rate limiters in that container are the calling token's (<see cref="ScopedPolicy"/>, <see cref="ScopedLimiters"/>).
/// </summary>
public sealed partial class AccountRuntime : IAsyncDisposable
{
    /// <summary>A login left alone this long is cancelled (the database is released).</summary>
    public static readonly TimeSpan LoginIdleTimeout = TimeSpan.FromMinutes(10);

    private readonly ServiceProvider _services;
    private readonly LoginDriverFactory _loginFactory;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly SemaphoreSlim _loginGate = new(1, 1);
    private ILoginDriver? _login;
    private DateTimeOffset _loginTouched;
    private bool _checkedOk;

    /// <summary>Builds the account's container (nothing is started).</summary>
    public AccountRuntime(AccountEntry entry, AccountStore store, IConfiguration rootConfig, ILoggerFactory loggers, TimeProvider time,
        AccountServicesHook? hook, LoginDriverFactory? loginFactory)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(rootConfig);
        ArgumentNullException.ThrowIfNull(loggers);
        Entry = entry;
        _time = time;
        _log = loggers.CreateLogger("TgMcp.Account." + entry.Name);
        var dir = store.AccountDir(entry.Name);
        var o = new TelegramOptions();
        rootConfig.Bind(o);
        o.DataDir = dir;
        o.MediaDir = entry.MediaDir;
        o.MediaHostDir = entry.MediaHostDir;
        if (!string.IsNullOrWhiteSpace(entry.DatabaseKeyFile))
        {
            o.DatabaseKey = null;
            o.DatabaseKeyFile = entry.DatabaseKeyFile;
        }
        Options = o;
        var auditPath = Path.Combine(dir, "audit.jsonl");

        var services = new ServiceCollection();
        services.AddSingleton(loggers);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSingleton(time);
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(o));
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new ServerOptions { DataDir = dir, AuditPath = auditPath }));
        services.AddTelegramTools();
        // The calling token decides: policy and limits come from its permissions on this account.
        services.AddSingleton<IPolicy, ScopedPolicy>();
        services.AddSingleton<ScopedLimiters>();
        services.AddSingleton<IRateLimiter>(sp => sp.GetRequiredService<ScopedLimiters>());
        services.AddSingleton<ISendLimiter>(sp => sp.GetRequiredService<ScopedLimiters>());
        services.AddSingleton<INewChatLimiter>(sp => sp.GetRequiredService<ScopedLimiters>());
        services.AddSingleton<IJoinLimiter>(sp => sp.GetRequiredService<ScopedLimiters>());
        services.AddSingleton<IAddMemberLimiter>(sp => sp.GetRequiredService<ScopedLimiters>());
        services.AddSingleton<IPublicSearchLimiter>(sp => sp.GetRequiredService<ScopedLimiters>());
        services.AddSingleton<IAuditSink>(sp => new JsonlAuditSink(auditPath, sp.GetRequiredService<ILogger<JsonlAuditSink>>(), AuditContext));
        services.AddTransient<TelegramTools>();
        hook?.Invoke(entry.Name, services);
        _services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = false, ValidateScopes = true });
        _loginFactory = loginFactory ?? (opt => new TdLoginDriver(opt, time, _log));
    }

    /// <summary>The manifest entry this runtime was built from.</summary>
    public AccountEntry Entry { get; }

    /// <summary>Name.</summary>
    public string Name => Entry.Name;

    /// <summary>TDLib options (data dir, media dir, key source). Values are never logged.</summary>
    public TelegramOptions Options { get; }

    /// <summary>The account's services.</summary>
    public IServiceProvider Services => _services;

    /// <summary>The account's Telegram client.</summary>
    public ITelegramClient Client => _services.GetRequiredService<ITelegramClient>();

    /// <summary>Why the last start failed, or null.</summary>
    public string? LastError { get; private set; }

    /// <summary>True while an admin login holds the database.</summary>
    public bool LoginActive => Volatile.Read(ref _login) is not null;

    /// <summary>The step the admin login waits for, or null.</summary>
    public LoginStep? LoginStep { get; private set; }

    /// <summary>Current state for the admin.</summary>
    public AccountState State
    {
        get
        {
            if (LoginActive) return AccountState.LoginInProgress;
            var ready = Client is TdTelegramClient td ? td.IsReady : _checkedOk;
            if (ready) return AccountState.Ready;
            if (LastError is not null) return AccountState.Error;
            if (Client is TdTelegramClient && !Options.HasSession()) return AccountState.NeedsLogin;
            return AccountState.Idle;
        }
    }

    private static IEnumerable<KeyValuePair<string, object?>> AuditContext()
    {
        var c = CallScope.Current;
        yield return new("token", c?.Token);
        if (c is not null) yield return new("policy_sha256", TokenPermissions.ShortSha(c.Permissions.Config));
    }

    /// <summary>Connects (starts TDLib if needed) and records the result.</summary>
    public async Task<AccountState> CheckAsync(CancellationToken ct)
    {
        if (LoginActive) return AccountState.LoginInProgress;
        try
        {
            await Client.EnsureReadyAsync(ct).ConfigureAwait(false);
            LastError = null;
            _checkedOk = true;
        }
        catch (TelegramUnavailableException e)
        {
            LastError = e.Message;
            _checkedOk = false;
        }
        return State;
    }

    /// <summary>The account's chats whose title or @username contains <paramref name="query"/> (admin chat picker; at most 50).</summary>
    public async Task<IReadOnlyList<TgChat>> SearchChatsAsync(string query, CancellationToken ct)
    {
        if (LoginActive) throw new TelegramUnavailableException("a login is in progress");
        await Client.EnsureReadyAsync(ct).ConfigureAwait(false);
        var ids = await Client.GetChatIdsAsync(500, ct).ConfigureAwait(false);
        var q = (query ?? "").Trim();
        var found = new List<TgChat>();
        foreach (var id in ids)
        {
            var chat = await Client.GetChatAsync(id, ct).ConfigureAwait(false);
            if (q.Length == 0 || chat.Title.Contains(q, StringComparison.OrdinalIgnoreCase) || chat.Usernames.Any(u => u.Contains(q.TrimStart('@'), StringComparison.OrdinalIgnoreCase))
                || chat.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) == q)
            {
                found.Add(chat);
                if (found.Count >= 50) break;
            }
        }
        return found;
    }

    /// <summary>Starts an admin login (opens TDLib on the account's data dir). Refused while the account's client is connected.</summary>
    public async Task<LoginStep> StartLoginAsync(CancellationToken ct)
    {
        await _loginGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_login is not null) return LoginStep ?? new LoginStep(LoginStepKind.Failed, "a login is already running");
            if (Client is TdTelegramClient { IsStarted: true })
                return new LoginStep(LoginStepKind.Failed, "the account is connected (already logged in); disable and enable it to disconnect first");
            var driver = _loginFactory(Options);
            Volatile.Write(ref _login, driver);
            _loginTouched = _time.GetUtcNow();
            LogLogin(Name, "started");
            return await AfterStepAsync(await StepAsync(() => driver.StartAsync(ct)).ConfigureAwait(false)).ConfigureAwait(false);
        }
        finally
        {
            _loginGate.Release();
        }
    }

    /// <summary>Submits one login step. The value goes to TDLib only.</summary>
    public async Task<LoginStep> SubmitLoginAsync(LoginStepKind kind, string value, CancellationToken ct)
    {
        await _loginGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var driver = _login;
            if (driver is null) return new LoginStep(LoginStepKind.Failed, "no login is running; start again");
            _loginTouched = _time.GetUtcNow();
            return await AfterStepAsync(await StepAsync(() => driver.SubmitAsync(kind, value, ct)).ConfigureAwait(false)).ConfigureAwait(false);
        }
        finally
        {
            _loginGate.Release();
        }
    }

    /// <summary>Cancels a running login and releases the database.</summary>
    public async Task CancelLoginAsync()
    {
        await _loginGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await EndLoginAsync().ConfigureAwait(false);
        }
        finally
        {
            _loginGate.Release();
        }
    }

    /// <summary>Cancels a login nobody touched for <see cref="LoginIdleTimeout"/>.</summary>
    public async Task ExpireIdleLoginAsync()
    {
        if (!LoginActive || _time.GetUtcNow() - _loginTouched < LoginIdleTimeout) return;
        if (!await _loginGate.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            if (_login is not null && _time.GetUtcNow() - _loginTouched >= LoginIdleTimeout)
            {
                LogLogin(Name, "expired");
                await EndLoginAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _loginGate.Release();
        }
    }

    private static async Task<LoginStep> StepAsync(Func<Task<LoginStep>> step)
    {
        try
        {
            return await step().ConfigureAwait(false);
        }
        catch (Exception e) when (e is TelegramCallException or TelegramUnavailableException or IOException or TimeoutException or InvalidOperationException)
        {
            return new LoginStep(LoginStepKind.Failed, e.Message);
        }
    }

    private async Task<LoginStep> AfterStepAsync(LoginStep step)
    {
        LoginStep = step;
        if (step.Kind is LoginStepKind.Ready or LoginStepKind.Failed)
        {
            // Release the database so the account's own client can open it on the next call.
            await EndLoginAsync().ConfigureAwait(false);
            LoginStep = step;
            LastError = step.Kind == LoginStepKind.Failed ? step.Message : null;
            LogLogin(Name, step.Kind == LoginStepKind.Ready ? "completed" : "failed");
        }
        return step;
    }

    private async Task EndLoginAsync()
    {
        var driver = Interlocked.Exchange(ref _login, null);
        LoginStep = null;
        if (driver is not null) await driver.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await EndLoginAsync().ConfigureAwait(false);
        await _services.DisposeAsync().ConfigureAwait(false);
        _loginGate.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "account {Account}: admin login {What}")]
    private partial void LogLogin(string account, string what);
}
