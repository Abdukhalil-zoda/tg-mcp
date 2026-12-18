using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TgMcp.Infrastructure.Telegram;
using TgMcp.Server.Http;

namespace TgMcp.Server.Accounts;

/// <summary>
/// The daemon's accounts: re-reads the manifest when it changes (admin or CLI), creates an <see cref="AccountRuntime"/> per
/// enabled account on first use and disposes runtimes of accounts that were removed or disabled (closing their TDLib client).
/// </summary>
public sealed partial class AccountManager : IAsyncDisposable
{
    private readonly AccountStore _store;
    private readonly IConfiguration _config;
    private readonly ILoggerFactory _loggers;
    private readonly TimeProvider _time;
    private readonly AccountServicesHook? _hook;
    private readonly LoginDriverFactory? _loginFactory;
    private readonly ILogger _log;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, AccountRuntime> _runtimes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task> _closing = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AccountBudget> _budgets = new(StringComparer.Ordinal);
    private (long, DateTime, DateTime)? _stamp;
    private IReadOnlyList<AccountEntry> _entries = [];
    private bool _loaded;

    /// <summary>Creates the manager.</summary>
    public AccountManager(AccountStore store, IConfiguration config, ILoggerFactory loggers, TimeProvider time,
        AccountServicesHook? hook = null, LoginDriverFactory? loginFactory = null)
    {
        _store = store;
        _config = config;
        _loggers = loggers;
        _time = time;
        _hook = hook;
        _loginFactory = loginFactory;
        _log = loggers.CreateLogger<AccountManager>();
    }

    /// <summary>The store.</summary>
    public AccountStore Store => _store;

    /// <summary>All accounts in the manifest (re-read if it changed).</summary>
    public IReadOnlyList<AccountEntry> Accounts
    {
        get
        {
            Refresh();
            lock (_gate) return _entries;
        }
    }

    /// <summary>The manifest entry, or null.</summary>
    public AccountEntry? Entry(string name) => Accounts.FirstOrDefault(a => a.Name == name);

    /// <summary>The runtime of an enabled account (created on first use), or null if there is no such enabled account.</summary>
    public AccountRuntime? Runtime(string name)
    {
        Refresh();
        lock (_gate)
        {
            if (_runtimes.TryGetValue(name, out var rt)) return rt;
            var entry = _entries.FirstOrDefault(a => a.Name == name);
            if (entry is null || entry.Disabled) return null;
            rt = new AccountRuntime(entry, _store, _config, _loggers, _time, _hook, _loginFactory);
            _runtimes[name] = rt;
            return rt;
        }
    }

    /// <summary>
    /// The shared Telegram-side budget of an account (one per account and process, whatever happens to its runtime), or null
    /// if there is no such account.
    /// </summary>
    public AccountBudget? Budget(string name)
    {
        Refresh();
        lock (_gate)
        {
            if (_budgets.TryGetValue(name, out var b)) return b;
            if (_entries.All(a => a.Name != name)) return null;
            b = new AccountBudget(_store.AccountDir(name), _time, _loggers.CreateLogger("TgMcp.Account." + name));
            _budgets[name] = b;
            return b;
        }
    }

    /// <summary>The runtime if it already exists (does not create one).</summary>
    public AccountRuntime? ExistingRuntime(string name)
    {
        lock (_gate) return _runtimes.TryGetValue(name, out var rt) ? rt : null;
    }

    /// <summary>Re-reads the manifest if it changed and closes runtimes that are no longer wanted.</summary>
    public void Refresh()
    {
        List<AccountRuntime> close = [];
        lock (_gate)
        {
            var stamp = JsonFiles.Stamp(_store.ManifestPath);
            if (_loaded && stamp == _stamp) return;
            _loaded = true;
            _stamp = stamp;
            try
            {
                _entries = _store.Load();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // Fail closed: no accounts are served until the manifest is fixed.
                _entries = [];
                LogUnreadable(_store.ManifestPath, e.Message);
            }
            foreach (var name in _budgets.Keys.ToList())
            {
                if (_entries.All(a => a.Name != name)) _budgets.Remove(name); // removed: its directory was moved aside
            }
            foreach (var (name, rt) in _runtimes.ToList())
            {
                var entry = _entries.FirstOrDefault(a => a.Name == name);
                if (entry is null || entry.Disabled || !SameSettings(entry, rt.Entry))
                {
                    _runtimes.Remove(name);
                    close.Add(rt);
                }
            }
        }
        foreach (var rt in close)
        {
            LogClosing(rt.Name);
            var task = CloseAsync(rt);
            lock (_gate) _closing[rt.Name] = task;
        }
    }

    /// <summary>Cancels admin logins nobody touched for a while.</summary>
    public async Task ExpireIdleLoginsAsync()
    {
        List<AccountRuntime> all;
        lock (_gate) all = [.. _runtimes.Values];
        foreach (var rt in all) await rt.ExpireIdleLoginAsync().ConfigureAwait(false);
    }

    /// <summary>Closes an account's runtime now (its TDLib client releases the database); a later call creates a new one.</summary>
    public async Task CloseAsync(string name)
    {
        AccountRuntime? rt;
        Task? pending;
        lock (_gate)
        {
            if (_runtimes.Remove(name, out rt)) LogClosing(name);
            _closing.Remove(name, out pending);
        }
        if (pending is not null) await pending.ConfigureAwait(false);
        if (rt is not null) await CloseAsync(rt).ConfigureAwait(false);
    }

    private static bool SameSettings(AccountEntry a, AccountEntry b) =>
        a.DatabaseKeyFile == b.DatabaseKeyFile && a.MediaDir == b.MediaDir && a.MediaHostDir == b.MediaHostDir;

    private async Task CloseAsync(AccountRuntime rt)
    {
        try
        {
            await rt.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            LogCloseFailed(rt.Name, e.Message);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        List<AccountRuntime> all;
        lock (_gate)
        {
            all = [.. _runtimes.Values];
            _runtimes.Clear();
        }
        foreach (var rt in all) await CloseAsync(rt).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "accounts file {Path} cannot be read ({Error}); no account is served")]
    private partial void LogUnreadable(string path, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "account {Account}: removed, disabled or changed; closing its Telegram client")]
    private partial void LogClosing(string account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "account {Account}: closing failed: {Error}")]
    private partial void LogCloseFailed(string account, string error);
}
