using System.Collections;
using System.Collections.Concurrent;
using System.Text.Json;
using TgMcp.Application;
using TgMcp.Application.Tools;
using TgMcp.Domain;

namespace TgMcp.Server.Accounts;

/// <summary>
/// The permissions of one token on one account: the policy engine plus the token's own rate limiters (from the token's
/// <c>limits</c>). The account's shared budget (<see cref="AccountBudget"/>) applies on top; both must have room.
/// </summary>
public sealed class PermissionSet
{
    private readonly JsonElement? _raw;
    private readonly IDictionary? _environment;
    private (AccountLimits Caps, PolicyConfig View)? _view;

    internal PermissionSet(PolicyConfig config, TimeProvider time, PermissionSet? previous, JsonElement? raw = null, IDictionary? environment = null)
    {
        Config = config;
        _raw = raw;
        _environment = environment;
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

    /// <summary>The token's validated policy (its hash is what the audit log records).</summary>
    public PolicyConfig Config { get; }

    /// <summary>The engine (holds folder membership for folder deny rules).</summary>
    public IPolicy Policy { get; }

    /// <summary>limits.ratePerMinute.</summary>
    public TokenBucket Rate { get; }

    /// <summary>limits.sendsPerMinute.</summary>
    public PerChatRateLimiter Sends { get; }

    /// <summary>limits.newChatsPerDay.</summary>
    public NewChatRateLimiter NewChats { get; }

    /// <summary>limits.joinsPerHour/joinsPerDay.</summary>
    public JoinRateLimiter Joins { get; }

    /// <summary>limits.addsPerHour/addsPerDay.</summary>
    public AddMemberRateLimiter Adds { get; }

    /// <summary>limits.publicSearchesPerHour.</summary>
    public PublicSearchRateLimiter PublicSearches { get; }

    /// <summary>
    /// <see cref="Config"/> with every account-level limit lowered to the account's value where that is lower: what the tools
    /// show in "limit reached" texts. Decisions still come from <see cref="Policy"/>; only limit values differ.
    /// </summary>
    public PolicyConfig ConfigWithCaps(AccountLimits? caps)
    {
        if (caps is null || !Config.IsValid) return Config;
        var view = _view;
        if (view is { } v && ReferenceEquals(v.Caps, caps)) return v.View;
        var own = AccountLimits.FromConfig(Config);
        var result = AccountLimits.Keys.All(k => own[k.Key] <= caps[k.Key]) ? Config : TokenPermissions.WithLimitCaps(_raw, caps, _environment);
        if (!result.IsValid) result = Config;
        _view = (caps, result);
        return result;
    }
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
        var set = new PermissionSet(TokenPermissions.Parse(permissions, _environment), _time, hit.Set, permissions, _environment);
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
/// <param name="Budget">The account's shared Telegram-side budgets (all tokens of the account count against it).</param>
public sealed record CallContext(string Account, string Token, PermissionSet Permissions, AccountRuntime Runtime, AccountBudget Budget);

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
    /// <remarks>The token's policy with limit values capped by the account's (see <see cref="PermissionSet.ConfigWithCaps"/>).</remarks>
    public PolicyConfig Config => CallScope.Current is { } c ? c.Permissions.ConfigWithCaps(c.Budget.Limits) : Target.Config;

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

/// <summary>
/// The caller's limiters: the calling token's own limit AND the account's shared budget (<see cref="AccountBudget"/>) must
/// both have room; one unit is taken from both or from neither, atomically per account.
/// </summary>
public sealed class ScopedLimiters : IRateLimiter, ISendLimiter, INewChatLimiter, IJoinLimiter, IAddMemberLimiter, IPublicSearchLimiter
{
    private static readonly string[] RateKeys = [AccountLimits.RatePerMinute];
    private static readonly string[] SendKeys = [AccountLimits.SendsPerMinute];
    private static readonly string[] NewChatKeys = [AccountLimits.NewChatsPerDay];
    private static readonly string[] JoinKeys = [AccountLimits.JoinsPerDay, AccountLimits.JoinsPerHour];
    private static readonly string[] AddKeys = [AccountLimits.AddsPerDay, AccountLimits.AddsPerHour];
    private static readonly string[] SearchKeys = [AccountLimits.PublicSearchesPerHour];

    bool IRateLimiter.TryAcquire() => CallScope.Current is { } c
        ? c.Budget.TryTake(RateKeys, null, () => c.Permissions.Rate.CanAcquire() ? null : RateKeys[0], () => c.Permissions.Rate.TryAcquire()) is null
        : CallScope.Nobody.Rate.TryAcquire();

    bool ISendLimiter.TryAcquire(long chatId) => CallScope.Current is { } c
        ? c.Budget.TryTake(SendKeys, chatId, () => c.Permissions.Sends.CanAcquire(chatId) ? null : SendKeys[0], () => c.Permissions.Sends.TryAcquire(chatId)) is null
        : CallScope.Nobody.Sends.TryAcquire(chatId);

    bool INewChatLimiter.TryAcquire() => CallScope.Current is { } c
        ? c.Budget.TryTake(NewChatKeys, null, () => c.Permissions.NewChats.CanAcquire() ? null : NewChatKeys[0], () => c.Permissions.NewChats.TryAcquire()) is null
        : CallScope.Nobody.NewChats.TryAcquire();

    PaceLimit IJoinLimiter.TryAcquire() => CallScope.Current is { } c
        ? Paced(c.Budget, JoinKeys, c.Permissions.Joins)
        : CallScope.Nobody.Joins.TryAcquire();

    PaceLimit IAddMemberLimiter.TryAcquire() => CallScope.Current is { } c
        ? Paced(c.Budget, AddKeys, c.Permissions.Adds)
        : CallScope.Nobody.Adds.TryAcquire();

    bool IPublicSearchLimiter.TryAcquire() => CallScope.Current is { } c
        ? c.Budget.TryTake(SearchKeys, null, () => c.Permissions.PublicSearches.CanAcquire() ? null : SearchKeys[0], () => c.Permissions.PublicSearches.TryAcquire()) is null
        : CallScope.Nobody.PublicSearches.TryAcquire();

    // keys = [day, hour]
    private static PaceLimit Paced(AccountBudget budget, string[] keys, PacedLimiter own)
    {
        var refused = budget.TryTake(keys, null, () => own.Check() switch
        {
            PaceLimit.Day => keys[0],
            PaceLimit.Hour => keys[1],
            _ => null,
        }, () => own.TryAcquire());
        return refused is null ? PaceLimit.None : refused == keys[0] ? PaceLimit.Day : PaceLimit.Hour;
    }
}
