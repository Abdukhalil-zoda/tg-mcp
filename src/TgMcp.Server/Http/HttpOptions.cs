namespace TgMcp.Server.Http;

/// <summary>
/// <c>serve-http</c> settings bound from TGMCP_HttpUrl, TGMCP_HttpTokensFile, TGMCP_TrustedProxies, TGMCP_AdminUrl and
/// TGMCP_DataDir.
/// </summary>
public sealed class HttpOptions
{
    /// <summary>Default listen URL inside the container (publish it on 127.0.0.1 only).</summary>
    public const string DefaultUrl = "http://0.0.0.0:8080";

    /// <summary>Default admin listen URL: loopback only, a separate port.</summary>
    public const string DefaultAdminUrl = "http://127.0.0.1:8081";

    /// <summary>Default tokens file.</summary>
    public const string DefaultTokensFile = "/data/http-tokens.json";

    /// <summary>Data root (default /data): accounts.json, accounts/, admin.json, admin-audit.jsonl.</summary>
    public string DataDir { get; set; } = "/data";

    /// <summary>Listen URL (default <see cref="DefaultUrl"/>).</summary>
    public string? HttpUrl { get; set; }

    /// <summary>Admin listen URL (default <see cref="DefaultAdminUrl"/>); "off" disables the admin.</summary>
    public string? AdminUrl { get; set; }

    /// <summary>Tokens file (default <see cref="DefaultTokensFile"/>).</summary>
    public string? HttpTokensFile { get; set; }

    /// <summary>
    /// Comma-separated IP addresses or CIDR networks of reverse proxies whose X-Forwarded-For header is honoured.
    /// Empty (default): the header is ignored and the TCP peer address is the client.
    /// </summary>
    public string? TrustedProxies { get; set; }

    /// <summary>The effective listen URL.</summary>
    public string EffectiveUrl => string.IsNullOrWhiteSpace(HttpUrl) ? DefaultUrl : HttpUrl.Trim();

    /// <summary>The effective admin URL, or null if the admin is off.</summary>
    public string? EffectiveAdminUrl =>
        string.IsNullOrWhiteSpace(AdminUrl) ? DefaultAdminUrl
        : AdminUrl.Trim().Equals("off", StringComparison.OrdinalIgnoreCase) ? null : AdminUrl.Trim();

    /// <summary>The effective tokens file.</summary>
    public string EffectiveTokensFile => string.IsNullOrWhiteSpace(HttpTokensFile) ? DefaultTokensFile : HttpTokensFile.Trim();

    /// <summary>The tokens file from a raw environment (for the CLI, which does not build a host).</summary>
    public static string TokensFileFrom(System.Collections.IDictionary environment) => FromEnv(environment, "TGMCP_HttpTokensFile") ?? DefaultTokensFile;

    /// <summary>The data root from a raw environment (for the CLI).</summary>
    public static string DataDirFrom(System.Collections.IDictionary environment) => FromEnv(environment, "TGMCP_DataDir") ?? "/data";

    private static string? FromEnv(System.Collections.IDictionary environment, string key)
    {
        ArgumentNullException.ThrowIfNull(environment);
        foreach (System.Collections.DictionaryEntry e in environment)
        {
            if (string.Equals(e.Key?.ToString(), key, StringComparison.OrdinalIgnoreCase) && e.Value?.ToString() is { Length: > 0 } v)
                return v.Trim();
        }
        return null;
    }

    /// <summary>
    /// Null if the public and admin URLs can be used together, else why not: the admin must have its own port and must not
    /// listen on the public URL.
    /// </summary>
    public string? ListenProblem()
    {
        if (EffectiveAdminUrl is not { } admin) return null;
        if (!Uri.TryCreate(EffectiveUrl, UriKind.Absolute, out var pub)) return $"TGMCP_HttpUrl '{EffectiveUrl}' is not a URL";
        if (!Uri.TryCreate(admin, UriKind.Absolute, out var adm)) return $"TGMCP_AdminUrl '{admin}' is not a URL (or \"off\")";
        if (adm.Port == pub.Port && adm.Port != 0) return "TGMCP_AdminUrl must use another port than TGMCP_HttpUrl";
        return null;
    }
}
