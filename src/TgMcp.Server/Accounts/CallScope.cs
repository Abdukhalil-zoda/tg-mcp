using System.Collections;
using System.Collections.Concurrent;
using System.Text.Json;
using TgMcp.Application;
using TgMcp.Application.Tools;
using TgMcp.Domain;

namespace TgMcp.Server.Accounts;

/// <summary>
/// The effective permissions of one token on one account: the policy engine plus its own rate limiters (limits come from the
/// token's permissions, so two tokens on one account have independent budgets).
/// </summary>
public sealed class PermissionSet
{
    internal PermissionSet(PolicyConfig config, TimeProvider time, PermissionSet? previous)
    {
        Config = config;
        Policy = new PolicyEngine(config);
        // Keep the counters of an unchanged limit, so editing other permissions does not refill a budget.
        Rate = previous?.Config.RatePerMinute == config.RatePerMinute ? previous.Rate : new TokenBucket(config.RatePerMinute, time);
        Sends = previous?.Config.SendsPerMinute == config.SendsPerMinute ? previous.Sends : new PerChatRateLimiter(config.SendsPerMinute, time);
        NewChats = previous?.Config.NewChatsPerDay == config.NewChatsPerDay ? previous.NewChats : new NewChatRateLimiter(config.NewChatsPerDay, time);
        Joins = previous is not null && previous.Config.JoinsPerHour == config.JoinsPerHour && previous.Config.JoinsPerDay == config.JoinsPerDay
            ? previous.Joins : new JoinRateLimiter(config.JoinsPerHour, config.JoinsPerDay, time);
        Adds = previous is not null && previous.Config.AddsPerHour == config.AddsPerHour && previous.Config.AddsPerDay == config.AddsPerDay
            ? previous.Adds : new AddMemberRateLimiter(config.AddsPerHour, config.AddsPerDay, time);
        PublicSearches = previous?.Config.PublicSearchesPerHour == config.PublicSearchesPerHour
            ? previous.PublicSearches : new PublicSearchRateLimiter(config.PublicSearchesPerHour, time);
    }

    /// <summary>The validated policy.</summary>
    public PolicyConfig Config { get; }

    /// <summary>The engine (holds folder membership for folder deny rules).</summary>
    public IPolicy Policy { get; }

    /// <summary>limits.ratePerMinute.</summary>
    public IRateLimiter Rate { get; }

    /// <summary>limits.sendsPerMinute.</summary>
    public ISendLimiter Sends { get; }

    /// <summary>limits.newChatsPerDay.</summary>
    public INewChatLimiter NewChats { get; }

    /// <summary>limits.joinsPerHour/joinsPerDay.</summary>
    public IJoinLimiter Joins { get; }

    /// <summary>limits.addsPerHour/addsPerDay.</summary>
    public IAddMemberLimiter Adds { get; }

    /// <summary>limits.publicSearchesPerHour.</summary>
    public IPublicSearchLimiter PublicSearches { get; }
}

/// <summary>
/// Builds and caches <see cref="PermissionSet"/>s per (token, account). A changed permission object (compared by its JSON
/// text) gives a new set on the next request, so admin changes apply without a restart.
/// </summary>
public sealed class PermissionCache
{
    private readonly ConcurrentDictionary<(string Token, string Account), (string Raw, PermissionSet Set)> _sets = new();
    private readonly TimeProvider _time;
    private readonly IDictionary _environment;

    /// <summary>Creates the cache; <paramref name="environment"/> supplies environment-only policy keys.</summary>
    public PermissionCache(TimeProvider time, IDictionary environment)
    {
        _time = time;
        _environment = environment;
    }

    /// <summary>The permission set of <paramref name="token"/> on <paramref name="account"/>.</summary>
    public PermissionSet Get(string token, string account, JsonElement? permissions)
    {
        var raw = permissions?.GetRawText() ?? "";
        var key = (token, account);
        if (_sets.TryGetValue(key, out var hit) && hit.Raw == raw) return hit.Set;
        var set = new PermissionSet(TokenPermissions.Parse(permissions, _environment), _time, hit.Set);
        _sets[key] = (raw, set);
        return set;
    }

    /// <summary>Forgets cached sets of tokens or accounts that no longer exist.</summary>
    public void Retain(Func<string, string, bool> keep)
    {
        ArgumentNullException.ThrowIfNull(keep);
        foreach (var key in _sets.Keys)
        {
            if (!keep(key.Token, key.Account)) _sets.TryRemove(key, out _);
        }
    }
}

/// <summary>Who is calling: set by the HTTP middleware for the rest of the request.</summary>
/// <param name="Account">The account in the path.</param>
/// <param name="Token">The token's name.</param>
/// <param name="Permissions">The token's effective permissions on the account.</param>
/// <param name="Runtime">The account's services.</param>
public sealed record CallContext(string Account, string Token, PermissionSet Permissions, AccountRuntime Runtime);

/// <summary>The current <see cref="CallContext"/> (flows with the request's async context).</summary>
public static class CallScope
{
    private static readonly AsyncLocal<CallContext?> Value = new();

    /// <summary>The caller, or null outside an authenticated MCP request.</summary>
    public static CallContext? Current
    {
        get => Value.Value;
        set => Value.Value = value;
    }

    /// <summary>The deny-all policy used when there is no caller.</summary>
    internal static readonly PermissionSet Nobody = new(PolicyConfig.Invalid("no token permissions in this call"), TimeProvider.System, null);

    internal static PermissionSet Permissions => Current?.Permissions ?? Nobody;
}

/// <summary>The caller's policy; deny-all outside a call. Account services see this instead of a fixed policy.</summary>
public sealed class ScopedPolicy : IPolicy, IPolicyProxy
{
    /// <inheritdoc />
    public IPolicy Target => CallScope.Permissions.Policy;

    /// <inheritdoc />
    public PolicyConfig Config => Target.Config;

    /// <inheritdoc />
    public bool NeedsFolders => Target.NeedsFolders;

    /// <inheritdoc />
    public bool FoldersResolved => Target.FoldersResolved;

    /// <inheritdoc />
    public Decision Effective(ChatInfo chat) => Target.Effective(chat);

    /// <inheritdoc />
    public Decision Check(ChatInfo chat, params Need[] needs) => Target.Check(chat, needs);

    /// <inheritdoc />
    public Decision CheckGlobal(params Need[] needs) => Target.CheckGlobal(needs);

    /// <inheritdoc />
    public Decision CheckSwitches(params Need[] needs) => Target.CheckSwitches(needs);

    /// <inheritdoc />
    public Decision? Listing(ChatInfo chat) => Target.Listing(chat);

    /// <inheritdoc />
    public string? GlobalDenyReason() => Target.GlobalDenyReason();

    /// <inheritdoc />
    public void SetFolders(IReadOnlyDictionary<string, IReadOnlySet<long>> folders) => Target.SetFolders(folders);

    /// <inheritdoc />
    public void SetFolderError(string reason) => Target.SetFolderError(reason);

    /// <inheritdoc />
    public JoinDecision CheckJoin(JoinTarget target) => Target.CheckJoin(target);

    /// <inheritdoc />
    public JoinDecision CheckPhone(string e164) => Target.CheckPhone(e164);

    /// <inheritdoc />
    public JoinDecision CheckAddMember(ChatInfo chat) => Target.CheckAddMember(chat);

    /// <inheritdoc />
    public JoinDecision CheckFolders() => Target.CheckFolders();
}

/// <summary>The caller's limiters.</summary>
public sealed class ScopedLimiters : IRateLimiter, ISendLimiter, INewChatLimiter, IJoinLimiter, IAddMemberLimiter, IPublicSearchLimiter
{
    bool IRateLimiter.TryAcquire() => CallScope.Permissions.Rate.TryAcquire();

    bool ISendLimiter.TryAcquire(long chatId) => CallScope.Permissions.Sends.TryAcquire(chatId);

    bool INewChatLimiter.TryAcquire() => CallScope.Permissions.NewChats.TryAcquire();

    PaceLimit IJoinLimiter.TryAcquire() => CallScope.Permissions.Joins.TryAcquire();

    PaceLimit IAddMemberLimiter.TryAcquire() => CallScope.Permissions.Adds.TryAcquire();

    bool IPublicSearchLimiter.TryAcquire() => CallScope.Permissions.PublicSearches.TryAcquire();
}
