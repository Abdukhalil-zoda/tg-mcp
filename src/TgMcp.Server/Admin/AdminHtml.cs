using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;

namespace TgMcp.Server.Admin;

/// <summary>Server-rendered HTML for the admin: no scripts, one same-origin stylesheet, phone-width friendly.</summary>
internal static class AdminHtml
{
    public const string Css = """
        *{box-sizing:border-box}
        body{font:15px/1.45 system-ui,-apple-system,Segoe UI,Roboto,sans-serif;margin:0;color:#1b1b1b;background:#f5f5f2}
        header{background:#1f2d3d;color:#fff;padding:.6rem 1rem;display:flex;flex-wrap:wrap;gap:.4rem 1rem;align-items:center}
        header a,header button{color:#fff;text-decoration:none;background:none;border:0;padding:0;font:inherit;cursor:pointer}
        header .brand{font-weight:600;margin-right:auto}
        main{padding:1rem;max-width:1000px;margin:auto}
        h1{font-size:1.3rem;margin:.2rem 0 .8rem}
        h2{font-size:1.1rem;margin:1rem 0 .5rem}
        table{border-collapse:collapse;width:100%;background:#fff}
        th,td{border-bottom:1px solid #ddd;padding:.45rem;text-align:left;vertical-align:top}
        th{background:#eceae4;font-weight:600}
        .card{background:#fff;border:1px solid #ddd;border-radius:6px;padding:.8rem;margin:.8rem 0}
        label{display:block;margin:.35rem 0}
        label.inline{display:inline-block;margin-right:.8rem}
        input[type=text],input[type=password],input[type=tel],input[type=date],select,textarea{font:inherit;padding:.4rem;border:1px solid #bbb;border-radius:4px;width:100%;max-width:28rem}
        textarea{max-width:100%;min-height:18rem;font-family:ui-monospace,Menlo,Consolas,monospace;font-size:13px}
        button{font:inherit;padding:.4rem .8rem;border:1px solid #888;border-radius:4px;background:#fff;cursor:pointer}
        button.primary{background:#1f5fa8;color:#fff;border-color:#1f5fa8}
        button.danger{background:#b3261e;color:#fff;border-color:#b3261e}
        form.inline{display:inline-block;margin:.1rem .2rem .1rem 0}
        .msg{padding:.6rem .8rem;border-radius:4px;margin:.6rem 0}
        .ok{background:#e6f4ea;border:1px solid #9bd0a8}
        .err{background:#fce8e6;border:1px solid #e3a29c}
        .tag{display:inline-block;padding:0 .4rem;border-radius:3px;font-size:.85em;background:#e3e3e3}
        .tag.good{background:#d4edda}.tag.bad{background:#f8d7da}.tag.warn{background:#fff3cd}
        .secret{font-family:ui-monospace,Menlo,Consolas,monospace;word-break:break-all;background:#fff3cd;padding:.6rem;border:1px solid #e0c36c;border-radius:4px}
        pre{white-space:pre-wrap;word-break:break-word;background:#fafafa;border:1px solid #e3e3e3;padding:.5rem;font-size:12.5px}
        .muted{color:#666;font-size:.9em}
        @media (max-width:700px){
          table.resp thead{display:none}
          table.resp,table.resp tbody,table.resp tr,table.resp td{display:block;width:100%}
          table.resp tr{border-bottom:2px solid #ccc;padding:.3rem 0}
          table.resp td{border:0;padding:.2rem .4rem}
          table.resp td[data-l]::before{content:attr(data-l) ": ";font-weight:600}
        }
        """;

    public static string E(string? s) => HtmlEncoder.Default.Encode(s ?? "");

    public static string Time(DateTimeOffset? t) =>
        t is { } v ? v.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC" : "—";

    public static string Page(string title, string body, AdminSession? session, string? ok = null, string? err = null)
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\">")
          .Append("<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">")
          .Append("<meta name=\"referrer\" content=\"no-referrer\">")
          .Append("<title>").Append(E(title)).Append(" · tgmcp admin</title>")
          .Append("<link rel=\"stylesheet\" href=\"/admin/style.css\"></head><body><header><span class=\"brand\">tgmcp admin</span>");
        if (session is not null)
        {
            sb.Append("<a href=\"/admin/accounts\">Accounts</a><a href=\"/admin/tokens\">Tokens</a><a href=\"/admin/audit\">Audit</a>")
              .Append("<a href=\"/admin/password\">Password</a>")
              .Append(Form("/admin/logout", session, "<button type=\"submit\">Log out</button>", "inline"));
        }
        sb.Append("</header><main><h1>").Append(E(title)).Append("</h1>");
        if (session?.ViaBootstrap == true) sb.Append("<div class=\"msg err\">You logged in with the one-time bootstrap token. <a href=\"/admin/password\">Set a password</a> now.</div>");
        if (!string.IsNullOrEmpty(ok)) sb.Append("<div class=\"msg ok\">").Append(E(ok)).Append("</div>");
        if (!string.IsNullOrEmpty(err)) sb.Append("<div class=\"msg err\">").Append(E(err)).Append("</div>");
        sb.Append(body).Append("</main></body></html>");
        return sb.ToString();
    }

    /// <summary>A POST form carrying the session's CSRF token.</summary>
    public static string Form(string action, AdminSession session, string inner, string? cssClass = null) =>
        $"<form method=\"post\" action=\"{E(action)}\"{(cssClass is null ? "" : $" class=\"{cssClass}\"")}>"
        + $"<input type=\"hidden\" name=\"_csrf\" value=\"{E(session.Csrf)}\">{inner}</form>";

    public static string Hidden(string name, string value) => $"<input type=\"hidden\" name=\"{E(name)}\" value=\"{E(value)}\">";

    public static string Td(string label, string html) => $"<td data-l=\"{E(label)}\">{html}</td>";
}
