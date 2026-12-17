using TgMcp.Server.Http;

namespace TgMcp.Server.Cli;

/// <summary>Owner CLI for <c>serve-http</c> credentials: <c>token add|list|revoke</c>. Never contacts Telegram.</summary>
public static class TokenCommandsCli
{
    /// <summary>Runs one token command against <paramref name="store"/>; returns the process exit code.</summary>
    public static int Run(string[] args, HttpTokenStore store, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        var sub = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        try
        {
            switch (sub)
            {
                case "add" when args.Length == 2:
                    var token = store.Add(args[1]);
                    error.WriteLine($"token '{args[1]}' created; it is shown only once, store it now (only its SHA-256 is kept in {store.Path}):");
                    output.WriteLine(token);
                    return 0;
                case "list" when args.Length == 1:
                    var list = store.Load();
                    if (list.Count == 0) output.WriteLine("no tokens");
                    foreach (var t in list.OrderBy(t => t.CreatedAt))
                        output.WriteLine($"{t.Name}  created {t.CreatedAt.UtcDateTime:yyyy-MM-dd HH:mm}Z");
                    return 0;
                case "revoke" when args.Length == 2:
                    if (!store.Revoke(args[1]))
                    {
                        error.WriteLine($"no token named '{args[1]}'");
                        return 1;
                    }
                    output.WriteLine($"token '{args[1]}' revoked; a running serve-http refuses it from the next request");
                    return 0;
                default:
                    error.WriteLine("usage: tgmcp token add <name> | token list | token revoke <name>");
                    return 2;
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            error.WriteLine("token: " + e.Message);
            return 1;
        }
    }
}
