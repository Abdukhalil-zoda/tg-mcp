using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using TgMcp.Server.Accounts;
using TgMcp.Server.Admin;

namespace TgMcp.Server.Http;

/// <summary>
/// Requires <c>Authorization: Bearer &lt;token&gt;</c> on every request except <c>GET /healthz</c>, and a token that is bound to
/// the account in the path <c>/mcp/&lt;account&gt;</c>. Missing, unknown, revoked and expired tokens, tokens of another account
/// and unknown accounts all get the same bare 401 with <c>WWW-Authenticate: Bearer</c>; after
/// <see cref="AuthFailureLimiter.Limit"/> failures per minute the client address gets 429. A disabled account answers 403, an
/// account in the middle of an admin login 503. On success the caller (<see cref="CallScope"/>) is set for the rest of the
/// request: the account's services and the token's permissions on it. Tokens and headers are never logged.
/// </summary>
public sealed partial class BearerAuthMiddleware
{
    /// <summary>The authentication type of the request user.</summary>
    public const string AuthenticationType = "tgmcp-bearer";

    /// <summary>Claim with the client address (after X-Forwarded-For handling), for logs.</summary>
    public const string ClientClaim = "tgmcp:client";

    /// <summary>Claim with the account in the path.</summary>
    public const string AccountClaim = "tgmcp:account";

    /// <summary>Unauthenticated health path.</summary>
    public const string HealthPath = "/healthz";

    /// <summary>A token seen again from the same address after this long is logged again.</summary>
    public static readonly TimeSpan ActivityLogInterval = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<(string Name, string Account, string Client), DateTimeOffset> _lastSeen = new();
    private readonly ConcurrentDictionary<(string Event, string Key), DateTimeOffset> _audited = new();
    private readonly TimeProvider _time;
    private readonly RequestDelegate _next;
    private readonly TokenAuthenticator _tokens;
    private readonly AuthFailureLimiter _limiter;
    private readonly ClientIpResolver _ips;
    private readonly AccountManager _accounts;
    private readonly PermissionCache _permissions;
    private readonly TokenUsage _usage;
    private readonly AdminAudit _audit;
    private readonly ILogger<BearerAuthMiddleware> _log;

    /// <summary>Creates the middleware.</summary>
    public BearerAuthMiddleware(RequestDelegate next, TokenAuthenticator tokens, AuthFailureLimiter limiter, ClientIpResolver ips,
        AccountManager accounts, PermissionCache permissions, TokenUsage usage, AdminAudit audit, TimeProvider time,
        ILogger<BearerAuthMiddleware> log)
    {
        _time = time;
        _next = next;
        _tokens = tokens;
        _limiter = limiter;
        _ips = ips;
        _accounts = accounts;
        _permissions = permissions;
        _usage = usage;
        _audit = audit;
        _log = log;
    }

    /// <summary>The account named by <c>/mcp/&lt;account&gt;</c>, or null for any other path.</summary>
    public static string? AccountFromPath(PathString path)
    {
        var p = path.Value ?? "";
        const string Prefix = HttpServer.McpPath + "/";
        if (!p.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var name = p[Prefix.Length..];
        return AccountStore.IsValidName(name) ? name : null;
    }

    /// <summary>Handles one request.</summary>
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var request = context.Request;
        if (request.Path.Equals(HealthPath, StringComparison.Ordinal) && (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var client = _ips.Resolve(context.Connection.RemoteIpAddress, request.Headers["X-Forwarded-For"]);
        if (_limiter.BlockedFor(client) is { } wait)
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            return;
        }

        var (check, entry) = _tokens.Check(BearerToken(request));
        if (check != TokenCheck.Ok || entry is null)
        {
            if (check == TokenCheck.Expired && entry is not null)
                AuditOnce("mcp.token_expired", entry.Name, new Dictionary<string, object?> { ["token"] = entry.Name });
            Fail(context, client, check == TokenCheck.Expired ? "expired token" : "unknown token");
            return;
        }

        var account = AccountFromPath(request.Path);
        if (account is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        var accountEntry = _accounts.Entry(account);
        if (!entry.Allows(account) || accountEntry is null)
        {
            AuditOnce("mcp.account_denied", entry.Name + "/" + account, new Dictionary<string, object?> { ["token"] = entry.Name, ["account"] = account });
            Fail(context, client, "token not bound to this account");
            return;
        }
        if (accountEntry.Disabled || _accounts.Runtime(account) is not { } runtime || _accounts.Budget(account) is not { } budget)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (runtime.LoginActive)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers.RetryAfter = "30";
            return;
        }

        var permissions = _permissions.Get(entry.Name, account, entry.PermissionsFor(account));
        _usage.Touch(entry.Name);
        NoteActivity(entry.Name, account, client);
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, entry.Name), new Claim(ClaimTypes.Name, entry.Name),
            new Claim(ClientClaim, client), new Claim(AccountClaim, account),
        ], AuthenticationType));
        CallScope.Current = new CallContext(account, entry.Name, permissions, runtime, budget);
        try
        {
            await _next(context).ConfigureAwait(false);
        }
        finally
        {
            CallScope.Current = null;
        }
    }

    private void Fail(HttpContext context, string client, string reason)
    {
        if (_limiter.RecordFailure(client))
        {
            LogBlocked(client, _limiter.Limit);
            _audit.Write("http", "mcp.auth_blocked", new Dictionary<string, object?> { ["limit_per_minute"] = _limiter.Limit });
        }
        else if (_limiter.Failures(client) == 1)
        {
            LogFailed(client);
            // No client address in the admin audit (it is in the process log, as before).
            _audit.Write("http", "mcp.auth_failed", new Dictionary<string, object?> { ["reason"] = reason });
        }
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.WWWAuthenticate = "Bearer";
    }

    // At most one audit record per event and key every ActivityLogInterval (a stuck client must not flood the file).
    private void AuditOnce(string evt, string key, Dictionary<string, object?> fields)
    {
        var now = _time.GetUtcNow();
        if (_audited.TryGetValue((evt, key), out var last) && now - last < ActivityLogInterval) return;
        if (_audited.Count >= AuthFailureLimiter.MaxTracked) _audited.Clear();
        _audited[(evt, key)] = now;
        _audit.Write("http", evt, fields);
    }

    // Clients on the 2026-07-28 protocol send no initialize, so besides the initialize log in HttpServer the first
    // request of a token from an address (and the first after ActivityLogInterval of silence) is logged too.
    private void NoteActivity(string name, string account, string client)
    {
        var now = _time.GetUtcNow();
        var key = (name, account, client);
        if (_lastSeen.TryGetValue(key, out var last) && now - last < ActivityLogInterval)
        {
            _lastSeen[key] = now;
            return;
        }
        if (_lastSeen.Count >= AuthFailureLimiter.MaxTracked) _lastSeen.Clear();
        _lastSeen[key] = now;
        LogActive(name, account, client);
    }

    /// <summary>The token from a single <c>Authorization: Bearer</c> header, or null.</summary>
    public static string? BearerToken(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var values = request.Headers.Authorization;
        if (values.Count != 1) return null;
        var value = values[0];
        const string Scheme = "Bearer ";
        if (value is null || value.Length <= Scheme.Length || !value.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase)) return null;
        var token = value[Scheme.Length..].Trim();
        return token.Length == 0 ? null : token;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "http: token '{Name}' in use on account '{Account}' from {Client}")]
    private partial void LogActive(string name, string account, string client);

    [LoggerMessage(Level = LogLevel.Warning, Message = "http: authentication failed from {Client}")]
    private partial void LogFailed(string client);

    [LoggerMessage(Level = LogLevel.Warning, Message = "http: {Client} failed authentication {Limit} times in a minute; answering 429 until the minute is over")]
    private partial void LogBlocked(string client, int limit);
}
