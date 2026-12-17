using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace TgMcp.Server.Http;

/// <summary>
/// Requires <c>Authorization: Bearer &lt;token&gt;</c> on every request except <c>GET /healthz</c>. Failures get 401 with
/// <c>WWW-Authenticate: Bearer</c> and no detail (missing, unknown and revoked tokens look the same); after
/// <see cref="AuthFailureLimiter.Limit"/> failures per minute the client address gets 429. On success the request
/// user is the token's name, which the MCP SDK also binds each session to. Tokens and headers are never logged.
/// </summary>
public sealed partial class BearerAuthMiddleware
{
    /// <summary>The authentication type of the request user.</summary>
    public const string AuthenticationType = "tgmcp-bearer";

    /// <summary>Unauthenticated health path.</summary>
    public const string HealthPath = "/healthz";

    private readonly RequestDelegate _next;
    private readonly TokenAuthenticator _tokens;
    private readonly AuthFailureLimiter _limiter;
    private readonly ClientIpResolver _ips;
    private readonly ILogger<BearerAuthMiddleware> _log;

    /// <summary>Creates the middleware.</summary>
    public BearerAuthMiddleware(RequestDelegate next, TokenAuthenticator tokens, AuthFailureLimiter limiter, ClientIpResolver ips,
        ILogger<BearerAuthMiddleware> log)
    {
        _next = next;
        _tokens = tokens;
        _limiter = limiter;
        _ips = ips;
        _log = log;
    }

    /// <summary>Handles one request.</summary>
    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var request = context.Request;
        if (request.Path.Equals(HealthPath, StringComparison.Ordinal) && (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)))
            return _next(context);

        var client = _ips.Resolve(context.Connection.RemoteIpAddress, request.Headers["X-Forwarded-For"]);
        if (_limiter.BlockedFor(client) is { } wait)
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            return Task.CompletedTask;
        }

        var name = _tokens.Authenticate(BearerToken(request));
        if (name is null)
        {
            if (_limiter.RecordFailure(client)) LogBlocked(client, _limiter.Limit);
            else if (_limiter.Failures(client) == 1) LogFailed(client);
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate = "Bearer";
            return Task.CompletedTask;
        }

        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, name), new Claim(ClaimTypes.Name, name)], AuthenticationType));
        return _next(context);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "http: authentication failed from {Client}")]
    private partial void LogFailed(string client);

    [LoggerMessage(Level = LogLevel.Warning, Message = "http: {Client} failed authentication {Limit} times in a minute; answering 429 until the minute is over")]
    private partial void LogBlocked(string client, int limit);
}
