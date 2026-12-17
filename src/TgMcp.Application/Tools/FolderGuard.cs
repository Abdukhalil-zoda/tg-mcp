using Microsoft.Extensions.Logging;
using TgMcp.Application.Telegram;
using TgMcp.Domain;

namespace TgMcp.Application.Tools;

/// <summary>
/// Resolves chat folders for <c>"folder"</c> deny rules: on first use and then at most every
/// <see cref="RefreshInterval"/>. Any failure fails closed (the policy then denies everything).
/// </summary>
public sealed partial class FolderGuard
{
    /// <summary>How long a resolved folder membership is trusted.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(5);

    private readonly IPolicy _policy;
    private readonly ITelegramClient _client;
    private readonly TimeProvider _time;
    private readonly ILogger<FolderGuard> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    // Per policy instance: behind an IPolicyProxy every token has its own engine (and folder state).
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<IPolicy, System.Runtime.CompilerServices.StrongBox<DateTimeOffset>> _resolvedAt = [];

    /// <summary>Creates the guard.</summary>
    public FolderGuard(IPolicy policy, ITelegramClient client, TimeProvider time, ILogger<FolderGuard> log)
    {
        _policy = policy;
        _client = client;
        _time = time;
        _log = log;
    }

    /// <summary>Makes sure folder membership is fresh, if any folder deny exists.</summary>
    public async Task EnsureAsync(CancellationToken ct)
    {
        var policy = _policy is IPolicyProxy proxy ? proxy.Target : _policy;
        if (!policy.NeedsFolders) return;
        var resolvedAt = _resolvedAt.GetValue(policy, _ => new(DateTimeOffset.MinValue));
        if (policy.FoldersResolved && _time.GetUtcNow() - resolvedAt.Value < RefreshInterval) return;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (policy.FoldersResolved && _time.GetUtcNow() - resolvedAt.Value < RefreshInterval) return;
            try
            {
                policy.SetFolders(await _client.GetFolderChatsAsync(ct).ConfigureAwait(false));
                resolvedAt.Value = _time.GetUtcNow();
            }
            catch (Exception e) when (e is TelegramCallException or TelegramUnavailableException or InvalidOperationException)
            {
                policy.SetFolderError(e.Message);
                LogFailed(e.Message);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "chat folders could not be resolved, denying everything: {Reason}")]
    private partial void LogFailed(string reason);
}
