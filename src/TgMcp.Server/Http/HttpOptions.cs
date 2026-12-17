namespace TgMcp.Server.Http;

/// <summary><c>serve-http</c> settings bound from TGMCP_HttpUrl, TGMCP_HttpTokensFile and TGMCP_TrustedProxies.</summary>
public sealed class HttpOptions
{
    /// <summary>Default listen URL inside the container (publish it on 127.0.0.1 only).</summary>
    public const string DefaultUrl = "http://0.0.0.0:8080";

    /// <summary>Default tokens file.</summary>
    public const string DefaultTokensFile = "/data/http-tokens.json";

    /// <summary>Listen URL (default <see cref="DefaultUrl"/>).</summary>
    public string? HttpUrl { get; set; }

    /// <summary>Tokens file (default <see cref="DefaultTokensFile"/>).</summary>
    public string? HttpTokensFile { get; set; }

    /// <summary>
    /// Comma-separated IP addresses or CIDR networks of reverse proxies whose X-Forwarded-For header is honoured.
    /// Empty (default): the header is ignored and the TCP peer address is the client.
    /// </summary>
    public string? TrustedProxies { get; set; }

    /// <summary>The effective listen URL.</summary>
    public string EffectiveUrl => string.IsNullOrWhiteSpace(HttpUrl) ? DefaultUrl : HttpUrl.Trim();

    /// <summary>The effective tokens file.</summary>
    public string EffectiveTokensFile => string.IsNullOrWhiteSpace(HttpTokensFile) ? DefaultTokensFile : HttpTokensFile.Trim();

    /// <summary>The tokens file from a raw environment (for the CLI, which does not build a host).</summary>
    public static string TokensFileFrom(System.Collections.IDictionary environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        foreach (System.Collections.DictionaryEntry e in environment)
        {
            if (string.Equals(e.Key?.ToString(), "TGMCP_HttpTokensFile", StringComparison.OrdinalIgnoreCase) && e.Value?.ToString() is { Length: > 0 } v)
                return v.Trim();
        }
        return DefaultTokensFile;
    }
}
