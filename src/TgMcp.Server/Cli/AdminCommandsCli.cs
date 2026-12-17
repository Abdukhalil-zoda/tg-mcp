using TgMcp.Server.Admin;

namespace TgMcp.Server.Cli;

/// <summary>Owner CLI for the admin credential: <c>admin set-password</c> and <c>admin bootstrap-token</c>.</summary>
public static class AdminCommandsCli
{
    /// <summary>Usage text.</summary>
    public const string Usage = """
        usage: tgmcp admin set-password      (asks twice without echo on a terminal; otherwise reads one line from stdin)
               tgmcp admin bootstrap-token   (prints a one-time admin login token, valid 1 hour; set a password after logging in)
        """;

    /// <summary>Runs one admin command; returns the process exit code.</summary>
    public static int Run(string[] args, AdminCredentials credentials, AdminAudit audit, Func<string, string> askSecret, bool interactive,
        TextReader input, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(askSecret);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        try
        {
            switch (args.Length == 1 ? args[0].ToLowerInvariant() : "")
            {
                case "set-password":
                {
                    string password;
                    if (interactive)
                    {
                        password = askSecret("New admin password: ");
                        if (askSecret("Repeat: ") != password)
                        {
                            error.WriteLine("admin: the two passwords differ; nothing changed");
                            return 1;
                        }
                    }
                    else password = input.ReadLine() ?? "";
                    credentials.SetPassword(password);
                    audit.Write("cli", "admin.password_set");
                    output.WriteLine($"admin password set ({credentials.Path}); running admin sessions stay logged in until they expire or log out");
                    return 0;
                }
                case "bootstrap-token":
                {
                    var token = credentials.CreateBootstrapToken();
                    audit.Write("cli", "admin.bootstrap_token");
                    error.WriteLine($"one-time admin login token, valid {AdminCredentials.BootstrapLifetime.TotalMinutes:0} minutes; it is shown only once:");
                    output.WriteLine(token);
                    return 0;
                }
                default:
                    error.WriteLine(Usage);
                    return 2;
            }
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
        {
            error.WriteLine("admin: " + e.Message);
            return 1;
        }
    }
}
