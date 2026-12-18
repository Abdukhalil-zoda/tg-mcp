using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TgMcp.Application.Telegram;
using TgMcp.Infrastructure.Telegram;
using TgMcp.Server.Accounts;
using TgMcp.Server.Http;
using static TgMcp.Server.Admin.AdminHtml;

namespace TgMcp.Server.Admin;

/// <summary>Everything the admin pages use (the daemon's singletons).</summary>
/// <param name="Actions">Audited changes.</param>
/// <param name="Manager">Account runtimes.</param>
/// <param name="Usage">Last use of tokens.</param>
/// <param name="Credentials">The admin credential.</param>
/// <param name="Sessions">Admin sessions.</param>
/// <param name="Ips">Client address resolution (X-Forwarded-For from trusted proxies only).</param>
/// <param name="Time">Clock.</param>
public sealed record AdminContext(AdminActions Actions, AccountManager Manager, TokenUsage Usage, AdminCredentials Credentials,
    AdminSessions Sessions, ClientIpResolver Ips, TimeProvider Time)
{
    /// <summary>Failed logins per client address per window.</summary>
    public AuthFailureLimiter PerClient { get; } = new(Time, AdminApp.LoginFailuresPerClient, AdminApp.LoginWindow);

    /// <summary>Failed logins from all addresses per window (slows down guessing from many addresses).</summary>
    public AuthFailureLimiter Global { get; } = new(Time, AdminApp.LoginFailuresGlobal, AdminApp.LoginWindow);
}

/// <summary>
/// The admin web UI at <c>/admin</c>, on its own listener (default <c>http://127.0.0.1:8081</c>), never on the MCP port.
/// Server-rendered HTML without scripts or external resources. Session cookie <c>__Host-tgmcp_admin</c> (HttpOnly, Secure,
/// SameSite=Strict), a CSRF token in every POST form (double-submit cookie on the login form), login rate limit per client
/// and overall.
/// </summary>
public static partial class AdminApp
{
    /// <summary>Session cookie.</summary>
    public const string SessionCookie = "__Host-tgmcp_admin";

    /// <summary>Login-form CSRF cookie.</summary>
    public const string LoginCookie = "__Host-tgmcp_login";

    /// <summary>Failed logins per client address per <see cref="LoginWindow"/>.</summary>
    public const int LoginFailuresPerClient = 5;

    /// <summary>Failed logins from all addresses per <see cref="LoginWindow"/>.</summary>
    public const int LoginFailuresGlobal = 30;

    /// <summary>Login rate-limit window.</summary>
    public static readonly TimeSpan LoginWindow = TimeSpan.FromMinutes(15);

    private const string ContentSecurityPolicy =
        "default-src 'none'; style-src 'self'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";

    /// <summary>Builds the admin app listening on <paramref name="url"/> with the daemon's services.</summary>
    public static WebApplication Build(string url, AdminContext admin, ILoggerFactory loggers)
    {
        ArgumentNullException.ThrowIfNull(admin);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(loggers);
        builder.WebHost.UseUrls(url);
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = 256 * 1024;
        });
        var app = builder.Build();
        var log = loggers.CreateLogger(typeof(AdminApp));

        app.Use(async (ctx, next) =>
        {
            var h = ctx.Response.Headers;
            h.ContentSecurityPolicy = ContentSecurityPolicy;
            h.XContentTypeOptions = "nosniff";
            h.XFrameOptions = "DENY";
            h["Referrer-Policy"] = "no-referrer";
            h.CacheControl = "no-store";
            await next(ctx).ConfigureAwait(false);
        });
        app.Use((ctx, next) => Forwarded(ctx, next, admin));
        app.Use((ctx, next) => Gate(ctx, next, admin));

        app.MapGet("/", (RequestDelegate)(ctx => SeeOther(ctx, "/admin/accounts")));
        app.MapGet("/admin", (RequestDelegate)(ctx => SeeOther(ctx, "/admin/accounts")));
        app.MapGet("/admin/style.css", (RequestDelegate)(ctx =>
        {
            ctx.Response.ContentType = "text/css; charset=utf-8";
            return ctx.Response.WriteAsync(Css, ctx.RequestAborted);
        }));
        app.MapGet("/admin/login", (RequestDelegate)(ctx => LoginPage(ctx, admin, null, StatusCodes.Status200OK)));
        app.MapPost("/admin/login", (RequestDelegate)(ctx => LoginAsync(ctx, admin, log)));
        app.MapPost("/admin/logout", (RequestDelegate)(ctx => Logout(ctx, admin)));
        app.MapGet("/admin/password", (RequestDelegate)(ctx => PasswordPage(ctx, null, null)));
        app.MapPost("/admin/password", (RequestDelegate)(ctx => SetPasswordAsync(ctx, admin)));

        app.MapGet("/admin/accounts", (RequestDelegate)(ctx => AccountsPage(ctx, admin)));
        app.MapPost("/admin/accounts/add", (RequestDelegate)(ctx => AddAccountAsync(ctx, admin)));
        app.MapPost("/admin/accounts/{a}/check", (RequestDelegate)(ctx => CheckAccountAsync(ctx, admin)));
        app.MapPost("/admin/accounts/{a}/disable", (RequestDelegate)(ctx => SetDisabledAsync(ctx, admin, true)));
        app.MapPost("/admin/accounts/{a}/enable", (RequestDelegate)(ctx => SetDisabledAsync(ctx, admin, false)));
        app.MapGet("/admin/accounts/{a}/remove", (RequestDelegate)(ctx => RemovePage(ctx, admin, null)));
        app.MapPost("/admin/accounts/{a}/remove", (RequestDelegate)(ctx => RemoveAccountAsync(ctx, admin)));
        app.MapGet("/admin/accounts/{a}/limits", (RequestDelegate)(ctx => LimitsPage(ctx, admin)));
        app.MapPost("/admin/accounts/{a}/limits", (RequestDelegate)(ctx => SetLimitsAsync(ctx, admin)));
        app.MapGet("/admin/accounts/{a}/login", (RequestDelegate)(ctx => AccountLoginPage(ctx, admin, null, null)));
        app.MapPost("/admin/accounts/{a}/login/start", (RequestDelegate)(ctx => AccountLoginAsync(ctx, admin, "start")));
        app.MapPost("/admin/accounts/{a}/login/submit", (RequestDelegate)(ctx => AccountLoginAsync(ctx, admin, "submit")));
        app.MapPost("/admin/accounts/{a}/login/cancel", (RequestDelegate)(ctx => AccountLoginAsync(ctx, admin, "cancel")));

        app.MapGet("/admin/tokens", (RequestDelegate)(ctx => TokensPage(ctx, admin)));
        app.MapPost("/admin/tokens/add", (RequestDelegate)(ctx => AddTokenAsync(ctx, admin)));
        app.MapPost("/admin/tokens/{t}/revoke", (RequestDelegate)(ctx => RevokeTokenAsync(ctx, admin)));
        app.MapPost("/admin/tokens/{t}/expiry", (RequestDelegate)(ctx => TokenExpiryAsync(ctx, admin)));
        app.MapPost("/admin/tokens/{t}/accounts", (RequestDelegate)(ctx => TokenAccountsAsync(ctx, admin)));
        app.MapGet("/admin/tokens/{t}/perm/{a}", (RequestDelegate)(ctx => PermissionsPage(ctx, admin)));
        app.MapPost("/admin/tokens/{t}/perm/{a}/{op}", (RequestDelegate)(ctx => PermissionsChangeAsync(ctx, admin)));

        app.MapGet("/admin/audit", (RequestDelegate)(ctx => AuditPage(ctx, admin)));
        return app;
    }

    // ------------------------------------------------------------------ plumbing

    /// <summary>
    /// Behind a TLS-terminating reverse proxy (nginx on the same host): <c>X-Forwarded-Proto</c> and <c>X-Forwarded-For</c> are
    /// honoured only when the TCP peer is in TGMCP_TrustedProxies (<see cref="ClientIpResolver"/>); from anyone else they are
    /// ignored. A trusted proxy that says the browser used plain http is refused: the <c>__Host-</c> Secure cookies would not be
    /// kept by the browser, and credentials must not cross the network in clear. No header (SSH tunnel) is plain loopback use.
    /// </summary>
    private static Task Forwarded(HttpContext ctx, RequestDelegate next, AdminContext admin)
    {
        var request = ctx.Request;
        var peer = ctx.Connection.RemoteIpAddress;
        if (peer is not null && admin.Ips.IsTrustedProxy(peer))
        {
            var proto = request.Headers["X-Forwarded-Proto"].ToString().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
            if (proto is not null)
            {
                if (!proto.Equals("https", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    ctx.Response.ContentType = "text/plain; charset=utf-8";
                    return ctx.Response.WriteAsync("The admin is served over HTTPS only.", ctx.RequestAborted);
                }
                request.Scheme = "https";
            }
        }
        ctx.Items[ClientKey] = admin.Ips.Resolve(peer, request.Headers["X-Forwarded-For"]);
        return next(ctx);
    }

    /// <summary>The resolved client address of the request (real client behind a trusted proxy), for rate limits and logs.</summary>
    internal static string Client(HttpContext ctx) => ctx.Items[ClientKey] as string ?? "unknown";

    private const string ClientKey = "tgmcp:admin-client";

    private static async Task Gate(HttpContext ctx, RequestDelegate next, AdminContext admin)
    {
        var path = ctx.Request.Path;
        if (path == "/" || path == "/admin/style.css" || path == "/admin/login")
        {
            await next(ctx).ConfigureAwait(false);
            return;
        }
        if (!path.StartsWithSegments("/admin", StringComparison.Ordinal))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        var session = admin.Sessions.Get(ctx.Request.Cookies[SessionCookie]);
        if (session is null)
        {
            if (HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method)) await SeeOther(ctx, "/admin/login").ConfigureAwait(false);
            else ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (HttpMethods.IsPost(ctx.Request.Method))
        {
            if (!ctx.Request.HasFormContentType)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted).ConfigureAwait(false);
            if (!SameSecret(form["_csrf"].ToString(), session.Csrf))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await Html(ctx, Page("Forbidden", "<p>The form is out of date (CSRF check failed). Reload the page and try again.</p>", session), StatusCodes.Status403Forbidden).ConfigureAwait(false);
                return;
            }
        }
        else if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method))
        {
            ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }
        ctx.Items[typeof(AdminSession)] = session;
        await next(ctx).ConfigureAwait(false);
    }

    private static bool SameSecret(string? a, string? b) =>
        !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b)
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static AdminSession S(HttpContext ctx) => (AdminSession)ctx.Items[typeof(AdminSession)]!;

    private static Task SeeOther(HttpContext ctx, string location)
    {
        ctx.Response.StatusCode = StatusCodes.Status303SeeOther;
        ctx.Response.Headers.Location = location;
        return Task.CompletedTask;
    }

    private static Task Back(HttpContext ctx, string path, string? ok = null, string? err = null)
    {
        var q = ok is not null ? "?ok=" + Uri.EscapeDataString(ok) : err is not null ? "?err=" + Uri.EscapeDataString(err) : "";
        return SeeOther(ctx, path + q);
    }

    private static Task Html(HttpContext ctx, string html, int status = StatusCodes.Status200OK)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "text/html; charset=utf-8";
        return ctx.Response.WriteAsync(html, ctx.RequestAborted);
    }

    private static (string? Ok, string? Err) Flash(HttpContext ctx) =>
        (ctx.Request.Query["ok"].FirstOrDefault(), ctx.Request.Query["err"].FirstOrDefault());

    private static string? Route(HttpContext ctx, string key) => ctx.Request.RouteValues[key] as string;

    private static string? AccountRoute(HttpContext ctx) => Route(ctx, "a") is { } a && AccountStore.IsValidName(a) ? a : null;

    private static string? TokenRoute(HttpContext ctx) => Route(ctx, "t") is { } t && HttpTokenStore.IsValidName(t) ? t : null;

    private static string F(IFormCollection form, string key) => form[key].ToString().Trim();

    private static CookieOptions Cookie(TimeSpan? maxAge = null) => new()
    {
        HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true, MaxAge = maxAge,
    };

    private static Task NotFound(HttpContext ctx) => Html(ctx, Page("Not found", "<p>Nothing here.</p>", S(ctx)), StatusCodes.Status404NotFound);

    // ------------------------------------------------------------------ login

    private static Task LoginPage(HttpContext ctx, AdminContext admin, string? error, int status)
    {
        if (admin.Sessions.Get(ctx.Request.Cookies[SessionCookie]) is not null) return SeeOther(ctx, "/admin/accounts");
        var nonce = HttpTokenStore.NewToken();
        ctx.Response.Cookies.Append(LoginCookie, nonce, Cookie(TimeSpan.FromMinutes(15)));
        var body = new StringBuilder();
        if (!admin.Credentials.IsConfigured)
        {
            body.Append("<div class=\"msg err\">No admin credential is set. On the server run <code>tgmcp admin set-password</code> ")
                .Append("(or <code>tgmcp admin bootstrap-token</code> for a one-time login).</div>");
        }
        body.Append("<div class=\"card\"><form method=\"post\" action=\"/admin/login\">")
            .Append(Hidden("_csrf", nonce))
            .Append("<label>Password or bootstrap token<input type=\"password\" name=\"secret\" autocomplete=\"current-password\" required autofocus></label>")
            .Append("<p><button class=\"primary\" type=\"submit\">Log in</button></p></form></div>");
        return Html(ctx, Page("Log in", body.ToString(), null, null, error), status);
    }

    private static async Task LoginAsync(HttpContext ctx, AdminContext admin, ILogger log)
    {
        var client = Client(ctx);
        if ((admin.PerClient.BlockedFor(client) ?? admin.Global.BlockedFor("*")) is { } wait)
        {
            ctx.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            await LoginPage(ctx, admin, "Too many failed logins. Try again later.", StatusCodes.Status429TooManyRequests).ConfigureAwait(false);
            return;
        }
        if (!ctx.Request.HasFormContentType)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted).ConfigureAwait(false);
        if (!SameSecret(form["_csrf"].ToString(), ctx.Request.Cookies[LoginCookie]))
        {
            await LoginPage(ctx, admin, "The login form expired. Try again.", StatusCodes.Status400BadRequest).ConfigureAwait(false);
            return;
        }
        var match = admin.Credentials.Verify(form["secret"].ToString());
        if (match == AdminCredentials.Match.None)
        {
            var blocked = admin.PerClient.RecordFailure(client) | admin.Global.RecordFailure("*");
            admin.Actions.Audit.Write("admin", blocked ? "admin.login_blocked" : "admin.login_failed");
            LogLoginFailed(log);
            await LoginPage(ctx, admin, "Wrong password or token.", StatusCodes.Status401Unauthorized).ConfigureAwait(false);
            return;
        }
        var (id, _) = admin.Sessions.Create(match == AdminCredentials.Match.Bootstrap);
        ctx.Response.Cookies.Append(SessionCookie, id, Cookie());
        ctx.Response.Cookies.Delete(LoginCookie, Cookie());
        admin.Actions.Audit.Write("admin", "admin.login", new Dictionary<string, object?> { ["method"] = match.ToString().ToLowerInvariant() });
        LogLogin(log, match.ToString().ToLowerInvariant());
        await SeeOther(ctx, match == AdminCredentials.Match.Bootstrap ? "/admin/password" : "/admin/accounts").ConfigureAwait(false);
    }

    private static Task Logout(HttpContext ctx, AdminContext admin)
    {
        admin.Sessions.Remove(ctx.Request.Cookies[SessionCookie]);
        ctx.Response.Cookies.Delete(SessionCookie, Cookie());
        admin.Actions.Audit.Write("admin", "admin.logout");
        return SeeOther(ctx, "/admin/login");
    }

    private static Task PasswordPage(HttpContext ctx, string? ok, string? err)
    {
        var s = S(ctx);
        var body = "<div class=\"card\">" + Form("/admin/password", s,
            $"<label>New password (at least {AdminCredentials.MinPasswordLength} characters)<input type=\"password\" name=\"password\" autocomplete=\"new-password\" required minlength=\"{AdminCredentials.MinPasswordLength}\"></label>"
            + "<label>Repeat<input type=\"password\" name=\"confirm\" autocomplete=\"new-password\" required></label>"
            + "<p><button class=\"primary\" type=\"submit\">Set password</button></p>") + "<p class=\"muted\">Other admin sessions are logged out.</p></div>";
        return Html(ctx, Page("Admin password", body, s, ok, err));
    }

    private static async Task SetPasswordAsync(HttpContext ctx, AdminContext admin)
    {
        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted).ConfigureAwait(false);
        var password = form["password"].ToString();
        if (password != form["confirm"].ToString())
        {
            await PasswordPage(ctx, null, "The two passwords differ.").ConfigureAwait(false);
            return;
        }
        try
        {
            admin.Credentials.SetPassword(password);
        }
        catch (ArgumentException e)
        {
            await PasswordPage(ctx, null, e.Message).ConfigureAwait(false);
            return;
        }
        var s = S(ctx);
        s.ViaBootstrap = false;
        admin.Sessions.RemoveOthers(s);
        admin.Actions.Audit.Write("admin", "admin.password_set");
        await PasswordPage(ctx, "Password set.", null).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ accounts

    private static string StateText(AccountEntry entry, AccountRuntime? rt) =>
        entry.Disabled ? "<span class=\"tag\">disabled</span>"
        : rt is null ? "<span class=\"tag\">—</span>"
        : rt.State switch
        {
            AccountState.Ready => "<span class=\"tag good\">logged in</span>",
            AccountState.Idle => "<span class=\"tag\">session saved</span> <span class=\"muted\">(connects on first call)</span>",
            AccountState.NeedsLogin => "<span class=\"tag warn\">needs login</span>",
            AccountState.LoginInProgress => $"<span class=\"tag warn\">login: needs {E(rt.LoginStep?.Kind.ToString().ToLowerInvariant() ?? "…")}</span>",
            _ => $"<span class=\"tag bad\">error</span> <span class=\"muted\">{E(rt.LastError)}</span>",
        };

    private static Task AccountsPage(HttpContext ctx, AdminContext admin)
    {
        var s = S(ctx);
        var (ok, err) = Flash(ctx);
        var tokens = admin.Actions.Tokens.Load();
        var sb = new StringBuilder();
        var accounts = admin.Manager.Accounts;
        if (accounts.Count == 0) sb.Append("<p>No accounts yet. Add one below, or import an existing data directory with <code>tgmcp account import</code>.</p>");
        else
        {
            sb.Append("<table class=\"resp\"><thead><tr><th>Account</th><th>Status</th><th>Tokens</th><th>Imported policy</th><th>Actions</th></tr></thead><tbody>");
            foreach (var a in accounts)
            {
                var rt = a.Disabled ? null : admin.Manager.Runtime(a.Name);
                var bound = tokens.Where(t => t.Allows(a.Name)).Select(t => t.Name).ToList();
                var imported = File.Exists(admin.Actions.Accounts.ImportedPolicyPath(a.Name));
                var actions = new StringBuilder();
                if (!a.Disabled)
                {
                    actions.Append(Form($"/admin/accounts/{a.Name}/check", s, "<button type=\"submit\">Connect / check</button>", "inline"));
                    if (rt?.State != AccountState.Ready) actions.Append($"<a href=\"/admin/accounts/{a.Name}/login\">Log in…</a> ");
                    actions.Append(Form($"/admin/accounts/{a.Name}/disable", s, "<button type=\"submit\">Disable</button>", "inline"));
                }
                else actions.Append(Form($"/admin/accounts/{a.Name}/enable", s, "<button type=\"submit\">Enable</button>", "inline"));
                actions.Append($" <a href=\"/admin/accounts/{a.Name}/limits\">Limits…</a>");
                actions.Append($" <a href=\"/admin/accounts/{a.Name}/remove\">Remove…</a>");
                sb.Append("<tr>")
                  .Append(Td("Account", $"<strong>{E(a.Name)}</strong><br><span class=\"muted\">/mcp/{E(a.Name)}{(a.Note is null ? "" : " · " + E(a.Note))}</span>"))
                  .Append(Td("Status", StateText(a, rt)))
                  .Append(Td("Tokens", bound.Count == 0 ? "—" : string.Join(", ", bound.Select(E))))
                  .Append(Td("Imported policy", imported ? "yes (preset \"imported\")" : "—"))
                  .Append(Td("Actions", actions.ToString()))
                  .Append("</tr>");
            }
            sb.Append("</tbody></table>");
        }
        sb.Append("<p class=\"muted\">Permissions are set per token (Tokens page). An account has no policy of its own (an imported policy file is kept only as the preset \"imported\"), but it has <strong>limits</strong>: Telegram-side budgets shared by all its tokens.</p>");
        sb.Append("<div class=\"card\"><h2>Add account</h2>").Append(Form("/admin/accounts/add", s,
            "<label>Name (a-z, 0-9, '_' or '-'; becomes /mcp/&lt;name&gt;)<input type=\"text\" name=\"name\" required pattern=\"[a-z0-9][a-z0-9_-]{0,31}\" autocomplete=\"off\"></label>"
            + "<label>Note (optional)<input type=\"text\" name=\"note\" maxlength=\"200\" autocomplete=\"off\"></label>"
            + "<p><button class=\"primary\" type=\"submit\">Add and log in…</button></p>")).Append("</div>");
        return Html(ctx, Page("Accounts", sb.ToString(), s, ok, err));
    }

    private static async Task AddAccountAsync(HttpContext ctx, AdminContext admin)
    {
        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted).ConfigureAwait(false);
        var name = F(form, "name");
        try
        {
            admin.Actions.AddAccount("admin", name, F(form, "note"));
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException)
        {
            await Back(ctx, "/admin/accounts", err: e.Message).ConfigureAwait(false);
            return;
        }
        await SeeOther(ctx, $"/admin/accounts/{name}/login").ConfigureAwait(false);
    }

    private static async Task CheckAccountAsync(HttpContext ctx, AdminContext admin)
    {
        if (AccountRoute(ctx) is not { } a || admin.Manager.Runtime(a) is not { } rt)
        {
            await NotFound(ctx).ConfigureAwait(false);
            return;
        }
        var state = await rt.CheckAsync(ctx.RequestAborted).ConfigureAwait(false);
        await (state == AccountState.Ready
            ? Back(ctx, "/admin/accounts", ok: $"{a}: connected")
            : Back(ctx, "/admin/accounts", err: $"{a}: {rt.LastError ?? state.ToString()}")).ConfigureAwait(false);
    }

    private static async Task SetDisabledAsync(HttpContext ctx, AdminContext admin, bool disabled)
    {
        if (AccountRoute(ctx) is not { } a || !await admin.Actions.SetDisabledAsync("admin", a, disabled).ConfigureAwait(false))
        {
            await NotFound(ctx).ConfigureAwait(false);
            return;
        }
        await Back(ctx, "/admin/accounts", ok: disabled ? $"{a} disabled (its Telegram client is closed; MCP calls get 403)" : $"{a} enabled").ConfigureAwait(false);
    }

    private static Task LimitsPage(HttpContext ctx, AdminContext admin)
    {
        if (AccountRoute(ctx) is not { } a || admin.Manager.Entry(a) is null) return NotFound(ctx);
        var s = S(ctx);
        var (ok, err) = Flash(ctx);
        AccountLimits limits;
        try
        {
            limits = admin.Actions.AccountLimitsOf(a);
        }
        catch (InvalidDataException e)
        {
            err ??= e.Message + " (every rate-limited call is refused; saving the form replaces the file)";
            limits = AccountLimits.Defaults;
        }
        var left = admin.Manager.Budget(a)?.Remaining() ?? new Dictionary<string, int>();
        var rows = new StringBuilder();
        foreach (var k in AccountLimits.Keys)
        {
            var now = k.PerChat ? "per chat" : left.TryGetValue(k.Key, out var n) ? n.ToString(CultureInfo.InvariantCulture) : "—";
            rows.Append("<tr>")
                .Append(Td("Limit", $"<label for=\"l-{k.Key}\"><code>{E(k.Key)}</code></label><br><span class=\"muted\">{E(k.Help)}</span>"))
                .Append(Td("Value", $"<input id=\"l-{k.Key}\" type=\"number\" name=\"{E(k.Key)}\" min=\"1\" max=\"{AccountLimits.MaxValue}\" required value=\"{limits[k.Key]}\">"))
                .Append(Td("Left now", E(now)))
                .Append("</tr>");
        }
        var body = "<p>These budgets are counted per <strong>account</strong> and shared by every token bound to it, so two clients together "
            + "never get more of Telegram than one. A token's own <code>limits</code> still apply as a lower cap: a call needs room in both. "
            + "Counters survive restarts; a changed value keeps what was already used.</p>"
            + Form($"/admin/accounts/{a}/limits", s,
                "<table class=\"resp\"><thead><tr><th>Limit</th><th>Value</th><th>Left now</th></tr></thead><tbody>" + rows + "</tbody></table>"
                + "<p><button class=\"primary\" type=\"submit\">Save limits</button> <a href=\"/admin/accounts\">Back</a></p>");
        return Html(ctx, Page("Limits of " + a, body, s, ok, err));
    }

    private static async Task SetLimitsAsync(HttpContext ctx, AdminContext admin)
    {
        if (AccountRoute(ctx) is not { } a || admin.Manager.Entry(a) is null)
        {
            await NotFound(ctx).ConfigureAwait(false);
            return;
        }
        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted).ConfigureAwait(false);
        var path = $"/admin/accounts/{a}/limits";
        try
        {
            var changes = AccountLimits.Keys.Where(k => form.ContainsKey(k.Key))
                .Select(k => AccountLimits.ParseAssignment(k.Key + "=" + F(form, k.Key))).ToList();
            var (before, after) = admin.Actions.SetAccountLimits("admin", a, changes);
            var changed = AccountLimits.Keys.Where(k => before[k.Key] != after[k.Key]).Select(k => $"{k.Key} {before[k.Key]} → {after[k.Key]}").ToList();
            await Back(ctx, path, ok: changed.Count == 0 ? "nothing changed" : "saved: " + string.Join(", ", changed)).ConfigureAwait(false);
        }
        catch (Exception e) when (e is ArgumentException or IOException)
        {
            await Back(ctx, path, err: e.Message).ConfigureAwait(false);
        }
    }

    private static Task RemovePage(HttpContext ctx, AdminContext admin, string? err)
    {
        if (AccountRoute(ctx) is not { } a || admin.Manager.Entry(a) is null) return NotFound(ctx);
        var s = S(ctx);
        var body = "<div class=\"card\"><p>Removing <strong>" + E(a) + "</strong> closes its Telegram client, unbinds it from every token and moves "
            + "its data directory to <code>accounts/.removed/</code> on the server (nothing is deleted). The Telegram session itself stays valid: "
            + "end it in Telegram, Settings, Devices, if the account should not be used again.</p>"
            + Form($"/admin/accounts/{a}/remove", s,
                "<label>Type the account name to confirm<input type=\"text\" name=\"confirm\" required autocomplete=\"off\"></label>"
                + "<p><button class=\"danger\" type=\"submit\">Remove account</button> <a href=\"/admin/accounts\">Cancel</a></p>") + "</div>";
        return Html(ctx, Page("Remove account " + a, body, s, null, err));
    }

    private static async Task RemoveAccountAsync(HttpContext ctx, AdminContext admin)
    {
        if (AccountRoute(ctx) is not { } a || admin.Manager.Entry(a) is null)
        {
            await NotFound(ctx).ConfigureAwait(false);
            return;
        }
        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted).ConfigureAwait(false);
        if (F(form, "confirm") != a)
        {
            await RemovePage(ctx, admin, "The name does not match; nothing was removed.").ConfigureAwait(false);
            return;
        }
        var movedTo = await admin.Actions.RemoveAccountAsync("admin", a).ConfigureAwait(false);
        await Back(ctx, "/admin/accounts", ok: $"{a} removed; its data was moved to {movedTo}").ConfigureAwait(false);
    }

    private static Task AccountLoginPage(HttpContext ctx, AdminContext admin, string? ok, string? err)
    {
        if (AccountRoute(ctx) is not { } a || admin.Manager.Runtime(a) is not { } rt) return NotFound(ctx);
        var s = S(ctx);
        var sb = new StringBuilder("<div class=\"card\">");
        sb.Append("<p>Status: ").Append(StateText(rt.Entry, rt)).Append("</p>");
        sb.Append("<p class=\"muted\">The phone number, code and password go straight to TDLib (Telegram's library) and are not logged or stored by TgMcp. ")
          .Append("While the login runs, MCP calls to this account get 503.</p>");
        if (rt.LoginStep is { } step && rt.LoginActive)
        {
            if (step.Message is { } m) sb.Append("<p class=\"msg err\">").Append(E(m)).Append("</p>");
            var (label, input) = step.Kind switch
            {
                LoginStepKind.Phone => ("Phone number (international format)", "<input type=\"tel\" name=\"value\" required autocomplete=\"off\">"),
                LoginStepKind.Code => ("Login code (sent to the Telegram app)", "<input type=\"text\" name=\"value\" required inputmode=\"numeric\" autocomplete=\"one-time-code\">"),
                _ => ("Two-step verification password", "<input type=\"password\" name=\"value\" required autocomplete=\"off\">"),
            };
            sb.Append(Form($"/admin/accounts/{a}/login/submit", s,
                Hidden("kind", step.Kind.ToString().ToLowerInvariant()) + $"<label>{E(label)}{input}</label><p><button class=\"primary\" type=\"submit\">Continue</button></p>"));
            sb.Append(Form($"/admin/accounts/{a}/login/cancel", s, "<button type=\"submit\">Cancel login</button>"));
        }
        else if (rt.State == AccountState.Ready)
        {
            sb.Append("<p>This account is connected and logged in.</p>");
        }
        else
        {
            sb.Append(Form($"/admin/accounts/{a}/login/start", s, "<button class=\"primary\" type=\"submit\">Start login</button>"));
        }
        sb.Append("<p><a href=\"/admin/accounts\">Back to accounts</a></p></div>");
        return Html(ctx, Page("Log in: " + a, sb.ToString(), s, ok, err));
    }

    private static async Task AccountLoginAsync(HttpContext ctx, AdminContext admin, string op)
    {
        if (AccountRoute(ctx) is not { } a || admin.Manager.Runtime(a) is not { } rt)
        {
            await NotFound(ctx).ConfigureAwait(false);
            return;
        }
        var audit = admin.Actions.Audit;
        LoginStep? step = null;
        switch (op)
        {
            case "start":
                audit.Write("admin", "account.login_start", new Dictionary<string, object?> { ["account"] = a });
                step = await rt.StartLoginAsync(ctx.RequestAborted).ConfigureAwait(false);
                break;
            case "submit":
                var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted).ConfigureAwait(false);
                var kind = F(form, "kind") switch
                {
                    "phone" => LoginStepKind.Phone,
                    "code" => LoginStepKind.Code,
                    "password" => LoginStepKind.Password,
                    _ => LoginStepKind.Failed,
                };
                if (kind == LoginStepKind.Failed)
                {
                    ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }
                // Only the step name is audited, never the value.
                audit.Write("admin", "account.login_step", new Dictionary<string, object?> { ["account"] = a, ["step"] = kind.ToString().ToLowerInvariant() });
                step = await rt.SubmitLoginAsync(kind, form["value"].ToString(), ctx.RequestAborted).ConfigureAwait(false);
                break;
            default:
                await rt.CancelLoginAsync().ConfigureAwait(false);
                audit.Write("admin", "account.login_cancel", new Dictionary<string, object?> { ["account"] = a });
                break;
        }
        if (step?.Kind == LoginStepKind.Ready)
        {
            audit.Write("admin", "account.login_ok", new Dictionary<string, object?> { ["account"] = a });
            await AccountLoginPage(ctx, admin, step.Message, null).ConfigureAwait(false);
        }
        else if (step?.Kind == LoginStepKind.Failed)
        {
            audit.Write("admin", "account.login_failed", new Dictionary<string, object?> { ["account"] = a, ["reason"] = step.Message });
            await AccountLoginPage(ctx, admin, null, step.Message).ConfigureAwait(false);
        }
        else
        {
            await AccountLoginPage(ctx, admin, null, null).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ tokens

    private static string AccountChecks(IEnumerable<string> all, IReadOnlyCollection<string> selected) =>
        string.Concat(all.Select(a =>
            $"<label class=\"inline\"><input type=\"checkbox\" name=\"account\" value=\"{E(a)}\"{(selected.Contains(a) ? " checked" : "")}> {E(a)}</label>"));

    private static Task TokensPage(HttpContext ctx, AdminContext admin)
    {
        var s = S(ctx);
        var (ok, err) = Flash(ctx);
        var now = admin.Time.GetUtcNow();
        var accounts = admin.Manager.Accounts.Select(a => a.Name).ToList();
        var sb = new StringBuilder();
        var tokens = admin.Actions.Tokens.Load().OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
        if (tokens.Count == 0) sb.Append("<p>No tokens yet.</p>");
        else
        {
            sb.Append("<table class=\"resp\"><thead><tr><th>Token</th><th>Accounts and permissions</th><th>Expires</th><th>Last used</th><th>Change</th></tr></thead><tbody>");
            foreach (var t in tokens)
            {
                var perms = new StringBuilder();
                foreach (var a in t.Accounts ?? [])
                {
                    var c = TokenPermissions.Parse(t.PermissionsFor(a), admin.Actions.Environment);
                    var summary = !c.IsValid ? "<span class=\"tag bad\">invalid: denies all</span>"
                        : !c.Enabled ? "<span class=\"tag\">deny all</span>"
                        : $"<span class=\"tag good\">{c.Chats.Count} chat rule(s)</span>";
                    perms.Append($"<div><a href=\"/admin/tokens/{E(t.Name)}/perm/{E(a)}\">{E(a)}</a> {summary}</div>");
                }
                if (perms.Length == 0) perms.Append("<span class=\"tag warn\">no account</span>");
                var expired = t.IsExpired(now) ? " <span class=\"tag bad\">expired</span>" : "";
                var change = new StringBuilder();
                change.Append(Form($"/admin/tokens/{t.Name}/expiry", s,
                    $"<label>Valid through (UTC day; empty = never)<input type=\"date\" name=\"expires\" value=\"{E(Expiry.InputValue(t.ExpiresAt))}\"></label><button type=\"submit\">Set expiry</button>"));
                if (accounts.Count > 0)
                    change.Append(Form($"/admin/tokens/{t.Name}/accounts", s, "<div>" + AccountChecks(accounts, t.Accounts ?? []) + "</div><button type=\"submit\">Set accounts</button>"));
                change.Append(Form($"/admin/tokens/{t.Name}/revoke", s,
                    "<label class=\"inline\"><input type=\"checkbox\" name=\"confirm\" value=\"yes\" required> confirm</label><button class=\"danger\" type=\"submit\">Revoke</button>"));
                sb.Append("<tr>")
                  .Append(Td("Token", $"<strong>{E(t.Name)}</strong><br><span class=\"muted\">created {Time(t.CreatedAt)}{(t.Note is null ? "" : "<br>" + E(t.Note))}</span>"))
                  .Append(Td("Accounts", perms.ToString()))
                  .Append(Td("Expires", E(Expiry.Describe(t.ExpiresAt)) + expired))
                  .Append(Td("Last used", Time(admin.Usage.LastUsed(t.Name))))
                  .Append(Td("Change", change.ToString()))
                  .Append("</tr>");
            }
            sb.Append("</tbody></table>");
        }
        sb.Append("<div class=\"card\"><h2>Create token</h2>");
        if (accounts.Count == 0) sb.Append("<p>Add an account first.</p>");
        else
        {
            sb.Append(Form("/admin/tokens/add", s,
                "<label>Name (letters, digits, '.', '_' or '-'; shown in logs)<input type=\"text\" name=\"name\" required pattern=\"[A-Za-z0-9._-]{1,64}\" autocomplete=\"off\"></label>"
                + "<div>Accounts: " + AccountChecks(accounts, accounts.Count == 1 ? accounts : []) + "</div>"
                + "<label>Valid through (UTC day; empty = never)<input type=\"date\" name=\"expires\"></label>"
                + "<label>Note (optional)<input type=\"text\" name=\"note\" maxlength=\"200\" autocomplete=\"off\"></label>"
                + "<label>Starting permissions<select name=\"preset\">"
                + "<option value=\"none\">deny all (grant later)</option>"
                + "<option value=\"readonly\">read-only (pick chats later)</option>"
                + "<option value=\"imported\">imported policy of the account (today's rights)</option></select></label>"
                + "<p><button class=\"primary\" type=\"submit\">Create token</button></p>"));
        }
        sb.Append("</div>");
        return Html(ctx, Page("Tokens", sb.ToString(), s, ok, err));
    }

    private static PermissionPreset ParsePreset(string value) => value switch
    {
        "readonly" => PermissionPreset.ReadOnly,
        "imported" => PermissionPreset.Imported,
        "none" or "" => PermissionPreset.None,
        _ => throw new ArgumentException("unknown preset"),
    };

    private static async Task AddTokenAsync(HttpContext ctx, AdminContext admin)
    {
        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted).ConfigureAwait(false);
        var name = F(form, "name");
        var accounts = form["account"].Select(v => v ?? "").Where(v => v.Length > 0).ToList();
        string token;
        DateTimeOffset? expires;
        try
        {
            expires = Expiry.Parse(F(form, "expires"));
            if (expires is { } e && e <= admin.Time.GetUtcNow()) throw new ArgumentException("the expiry date is in the past");
            if (accounts.Count == 0) throw new ArgumentException("choose at least one account");
            token = admin.Actions.AddToken("admin", name, accounts, expires, F(form, "note"), ParsePreset(F(form, "preset")));
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or FormatException or IOException)
        {
            await Back(ctx, "/admin/tokens", err: e.Message).ConfigureAwait(false);
            return;
        }
        var s = S(ctx);
        var body = new StringBuilder("<div class=\"card\"><p><strong>Copy this token now.</strong> It is shown only once; only its SHA-256 is stored.</p>")
            .Append("<p class=\"secret\">").Append(E(token)).Append("</p>")
            .Append("<p>Use it as <code>Authorization: Bearer &lt;token&gt;</code> on:</p><ul>");
        foreach (var a in accounts) body.Append("<li><code>/mcp/").Append(E(a)).Append("</code></li>");
        body.Append("</ul><p>Expires: ").Append(E(Expiry.Describe(expires))).Append("</p>")
            .Append("<p><a href=\"/admin/tokens\">Back to tokens</a></p></div>");
        await Html(ctx, Page("Token created: " + name, body.ToString(), s)).ConfigureAwait(false);
    }

    private static async Task RevokeTokenAsync(HttpContext ctx, AdminContext admin)
    {
        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted).ConfigureAwait(false);
        if (TokenRoute(ctx) is not { } t)
        {
            await NotFound(ctx).ConfigureAwait(false);
            return;
        }
        if (F(form, "confirm") != "yes")
        {
            await Back(ctx, "/admin/tokens", err: "tick confirm to revoke").ConfigureAwait(false);
            return;
        }
        await (admin.Actions.RevokeToken("admin", t)
            ? Back(ctx, "/admin/tokens", ok: $"token '{t}' revoked; refused from the next request")
            : Back(ctx, "/admin/tokens", err: $"no token '{t}'")).ConfigureAwait(false);
    }

    private static async Task TokenExpiryAsync(HttpContext ctx, AdminContext admin)
    {
        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted).ConfigureAwait(false);
        if (TokenRoute(ctx) is not { } t)
        {
            await NotFound(ctx).ConfigureAwait(false);
            return;
        }
        try
        {
            var expires = Expiry.Parse(F(form, "expires"));
            if (!admin.Actions.SetExpiry("admin", t, expires)) throw new ArgumentException($"no token '{t}'");
            await Back(ctx, "/admin/tokens", ok: $"token '{t}' expires: {Expiry.Describe(expires)}").ConfigureAwait(false);
        }
        catch (Exception e) when (e is ArgumentException or FormatException or IOException)
        {
            await Back(ctx, "/admin/tokens", err: e.Message).ConfigureAwait(false);
        }
    }

    private static async Task TokenAccountsAsync(HttpContext ctx, AdminContext admin)
    {
        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted).ConfigureAwait(false);
        if (TokenRoute(ctx) is not { } t)
        {
            await NotFound(ctx).ConfigureAwait(false);
            return;
        }
        try
        {
            var accounts = form["account"].Select(v => v ?? "").Where(v => v.Length > 0).ToList();
            if (!admin.Actions.SetAccounts("admin", t, accounts)) throw new ArgumentException($"no token '{t}'");
            await Back(ctx, "/admin/tokens", ok: $"token '{t}' accounts: {(accounts.Count == 0 ? "none" : string.Join(", ", accounts))}").ConfigureAwait(false);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException)
        {
            await Back(ctx, "/admin/tokens", err: e.Message).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ permissions

    private static async Task PermissionsPage(HttpContext ctx, AdminContext admin)
    {
        var s = S(ctx);
        if (TokenRoute(ctx) is not { } t || AccountRoute(ctx) is not { } a || admin.Actions.Tokens.Get(t) is not { } entry || !entry.Allows(a))
        {
            await NotFound(ctx).ConfigureAwait(false);
            return;
        }
        var (ok, err) = Flash(ctx);
        var perms = entry.PermissionsFor(a);
        var config = TokenPermissions.Parse(perms, admin.Actions.Environment);
        var self = $"/admin/tokens/{t}/perm/{a}";
        var sb = new StringBuilder();
        sb.Append("<p class=\"muted\">Same schema as the policy file (tgmcp.example.jsonc). Changes apply to the next request of this token; ")
          .Append("every change is in the audit log with a before/after diff. A new token denies everything until permissions are granted.</p>");

        sb.Append("<div class=\"card\"><h2>Effective policy</h2>");
        sb.Append(config.IsValid
            ? (config.Enabled ? "<p><span class=\"tag good\">enabled</span>" : "<p><span class=\"tag\">deny all (enabled=false)</span>")
              + $" sha256 <code>{E(TokenPermissions.ShortSha(config))}</code></p><pre>{E(config.Normalized())}</pre>"
            : "<p><span class=\"tag bad\">invalid: everything is denied</span></p><pre>" + E(string.Join("\n", config.Errors)) + "</pre>");
        sb.Append("</div>");

        sb.Append("<div class=\"card\"><h2>Chat rules</h2>");
        var rules = TokenPermissions.Rules(perms);
        if (rules.Count == 0) sb.Append("<p>No chat rules.</p>");
        else
        {
            sb.Append("<table class=\"resp\"><thead><tr><th>#</th><th>Rule</th><th></th></tr></thead><tbody>");
            for (var i = 0; i < rules.Count; i++)
            {
                sb.Append("<tr>").Append(Td("#", i.ToString(CultureInfo.InvariantCulture)))
                  .Append(Td("Rule", "<code>" + E(rules[i].ToJsonString()) + "</code>"))
                  .Append(Td("", Form(self + "/chat-remove", s, Hidden("index", i.ToString(CultureInfo.InvariantCulture)) + "<button type=\"submit\">Remove</button>", "inline")))
                  .Append("</tr>");
            }
            sb.Append("</tbody></table>");
        }
        sb.Append("</div>");

        sb.Append("<div class=\"card\"><h2>Add a chat</h2>")
          .Append($"<form method=\"get\" action=\"{E(self)}\"><label>Search this account's chats (title, @username or id)")
          .Append($"<input type=\"text\" name=\"q\" value=\"{E(ctx.Request.Query["q"].FirstOrDefault())}\" autocomplete=\"off\"></label><button type=\"submit\">Search</button></form>");
        if (ctx.Request.Query["q"].FirstOrDefault() is { } q)
        {
            try
            {
                var rt = admin.Manager.Runtime(a) ?? throw new TelegramUnavailableException("the account is disabled");
                var chats = await rt.SearchChatsAsync(q, ctx.RequestAborted).ConfigureAwait(false);
                admin.Actions.Audit.Write("admin", "account.chat_search", new Dictionary<string, object?> { ["account"] = a, ["results"] = chats.Count });
                if (chats.Count == 0) sb.Append("<p>No chat found.</p>");
                foreach (var c in chats)
                {
                    var features = string.Concat(TokenPermissions.ChatFeatureSwitch.Keys.Select(f =>
                        $"<label class=\"inline\"><input type=\"checkbox\" name=\"feature\" value=\"{f}\"{(f == "search" ? " checked" : "")}> {f}</label>"));
                    sb.Append("<div class=\"card\"><strong>").Append(E(c.Title)).Append("</strong> <span class=\"muted\">")
                      .Append(E(c.Kind.ToString().ToLowerInvariant())).Append(" · id ").Append(c.Id.ToString(CultureInfo.InvariantCulture))
                      .Append(c.Usernames.Count > 0 ? " · @" + E(c.Usernames[0]) : "").Append("</span>")
                      .Append(Form(self + "/chat-add", s,
                          Hidden("chat_id", c.Id.ToString(CultureInfo.InvariantCulture)) + Hidden("title", c.Title)
                          + "<label class=\"inline\"><input type=\"checkbox\" name=\"read\" value=\"on\" checked> read</label>"
                          + "<label class=\"inline\">write <select name=\"write\"><option>off</option><option>draft</option><option>on</option></select></label>"
                          + "<div>" + features + "</div><button class=\"primary\" type=\"submit\">Add rule</button>"))
                      .Append("</div>");
                }
            }
            catch (TelegramUnavailableException e)
            {
                sb.Append("<p class=\"msg err\">").Append(E("Cannot search: " + e.Message)).Append("</p>");
            }
            catch (TelegramCallException e)
            {
                sb.Append("<p class=\"msg err\">").Append(E("Telegram error: " + e.Message)).Append("</p>");
            }
        }
        sb.Append("</div>");

        var imported = admin.Actions.ImportedPolicy(a) is not null;
        sb.Append("<div class=\"card\"><h2>Preset</h2>").Append(Form(self + "/preset", s,
            "<label>Replace these permissions with<select name=\"preset\">"
            + "<option value=\"none\">deny all</option>"
            + "<option value=\"readonly\">read-only: read + search in the chats listed above</option>"
            + (imported ? "<option value=\"imported\">imported policy of the account (today's file)</option>" : "")
            + "</select></label><p><button type=\"submit\">Apply preset</button></p>")).Append("</div>");

        sb.Append("<div class=\"card\"><h2>Edit as JSON</h2>").Append(Form(self + "/json", s,
            "<textarea name=\"json\" spellcheck=\"false\">" + E(TokenPermissions.ToText(perms)) + "</textarea>"
            + "<p><button class=\"primary\" type=\"submit\">Save</button> <span class=\"muted\">Invalid JSON or an invalid policy is refused; nothing changes.</span></p>"))
          .Append("</div><p><a href=\"/admin/tokens\">Back to tokens</a></p>");
        await Html(ctx, Page($"Permissions: {t} on {a}", sb.ToString(), s, ok, err)).ConfigureAwait(false);
    }

    private static async Task PermissionsChangeAsync(HttpContext ctx, AdminContext admin)
    {
        if (TokenRoute(ctx) is not { } t || AccountRoute(ctx) is not { } a || admin.Actions.Tokens.Get(t) is not { } entry || !entry.Allows(a))
        {
            await NotFound(ctx).ConfigureAwait(false);
            return;
        }
        var self = $"/admin/tokens/{t}/perm/{a}";
        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted).ConfigureAwait(false);
        var current = entry.PermissionsFor(a);
        try
        {
            JsonElement next = Route(ctx, "op") switch
            {
                "preset" => TokenPermissions.Preset(ParsePreset(F(form, "preset")), current, admin.Actions.ImportedPolicy(a)),
                "chat-add" => TokenPermissions.AddChat(current,
                    long.Parse(F(form, "chat_id"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture),
                    F(form, "title"), F(form, "read") == "on", F(form, "write"),
                    [.. form["feature"].Select(v => v ?? "").Where(v => v.Length > 0)]),
                "chat-remove" => TokenPermissions.RemoveRule(current, int.Parse(F(form, "index"), NumberStyles.None, CultureInfo.InvariantCulture)),
                "json" => TokenPermissions.FromText(form["json"].ToString(), admin.Actions.Environment),
                _ => throw new ArgumentException("unknown change"),
            };
            var (removed, added) = admin.Actions.SetPermissions("admin", t, a, next);
            await Back(ctx, self, ok: removed.Count + added.Count == 0 ? "saved (no effective change)" : $"saved: {removed.Count} line(s) removed, {added.Count} added; applies to the next request").ConfigureAwait(false);
        }
        catch (Exception e) when (e is ArgumentException or FormatException or OverflowException or InvalidOperationException or IOException)
        {
            await Back(ctx, self, err: e.Message).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ audit

    private static Task AuditPage(HttpContext ctx, AdminContext admin)
    {
        var s = S(ctx);
        var sb = new StringBuilder("<p class=\"muted\">Newest first, the last 200 records of ").Append(E(admin.Actions.Audit.Path))
            .Append(". No token values, passwords, login inputs or client addresses are recorded.</p>");
        sb.Append("<table class=\"resp\"><thead><tr><th>Time</th><th>Actor</th><th>Event</th><th>Details</th></tr></thead><tbody>");
        foreach (var row in admin.Actions.Audit.ReadLast(200))
        {
            string Prop(string n) => row.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            var details = new StringBuilder();
            foreach (var p in row.EnumerateObject().Where(p => p.Name is not ("ts" or "actor" or "event")))
            {
                details.Append("<div><strong>").Append(E(p.Name)).Append("</strong>: ");
                if (p.Value.ValueKind == JsonValueKind.Array && p.Name is "removed" or "added")
                    details.Append("<pre>").Append(E(string.Join("\n", p.Value.EnumerateArray().Select(x => (p.Name == "removed" ? "- " : "+ ") + x.ToString())))).Append("</pre>");
                else details.Append("<code>").Append(E(p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.GetRawText())).Append("</code>");
                details.Append("</div>");
            }
            sb.Append("<tr>").Append(Td("Time", E(Prop("ts")))).Append(Td("Actor", E(Prop("actor"))))
              .Append(Td("Event", E(Prop("event")))).Append(Td("Details", details.ToString())).Append("</tr>");
        }
        sb.Append("</tbody></table>");
        return Html(ctx, Page("Audit log", sb.ToString(), s));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "admin: failed login")]
    private static partial void LogLoginFailed(ILogger log);

    [LoggerMessage(Level = LogLevel.Information, Message = "admin: login ({Method})")]
    private static partial void LogLogin(ILogger log, string method);
}
