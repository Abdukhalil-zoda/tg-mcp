using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TgMcp.Infrastructure.Telegram;
using TgMcp.Server.Accounts;
using TgMcp.Server.Admin;
using TgMcp.Server.Cli;
using TgMcp.Server.Hosting;
using TgMcp.Server.Http;
using TgMcp.Server.Events;
using TgMcp.Server.Mcp;

const string Usage = """
    usage: tgmcp [command]

      serve           run the MCP server on stdio (default)
      serve-http      run the MCP server over Streamable HTTP for several accounts at /mcp/<account> (bearer tokens
                      with per-account permissions; TGMCP_HttpUrl, default http://0.0.0.0:8080) and the admin UI at
                      /admin on a separate listener (TGMCP_AdminUrl, default http://127.0.0.1:8081; "off" disables it).
                      See README «HTTP mode».
      token add|list|show|revoke|expire|bind|grant
                      manage serve-http tokens (TGMCP_HttpTokensFile, default /data/http-tokens.json);
                      `add` prints the new token once, only its SHA-256 is stored. `tgmcp token` for details.
      account list|add|remove|disable|enable|import|limits
                      manage serve-http accounts ({TGMCP_DataDir}/accounts.json). `tgmcp account` for details.
      admin set-password | admin bootstrap-token
                      the admin UI credential
      login [--account <name>]
                      log in to Telegram interactively (owner only, needs a TTY); --account: a serve-http account
      config check [file]
                      print the effective policy and exit (non-zero if invalid); never contacts Telegram
      drafts          list drafts waiting for approval
      approve <id>    carry out a draft as the owner (send the message / join the chat), then delete it
                      (stop the MCP server first: one TDLib process per data dir)
      reject <id>     delete a draft without sending it
      help            show this text

    The policy comes from the JSON file at TGMCP_ConfigFile (default /config/tgmcp.json),
    overridden by TGMCP_* environment variables. Secrets are environment-only. See README.md.
    """;

var command = args.Length == 0 ? "serve" : args[0].ToLowerInvariant();
switch (command)
{
    case "serve":
        return await ServeAsync(args[1..]).ConfigureAwait(false);
    case "serve-http":
        return await HttpServer.RunAsync(args[1..]).ConfigureAwait(false);
    case "token":
        return TokenCommandsCli.Run(args[1..], CliActions(), Console.Out, Console.Error);
    case "account":
        return await AccountCommandsCli.RunAsync(args[1..], CliActions(), Console.Out, Console.Error).ConfigureAwait(false);
    case "admin":
    {
        var env = Environment.GetEnvironmentVariables();
        var data = HttpOptions.DataDirFrom(env);
        var owner = new SystemOwnerConsole();
        return AdminCommandsCli.Run(args[1..], new AdminCredentials(AdminCredentials.PathIn(data)), CliAudit(data), owner.AskSecret,
            owner.IsInteractive, Console.In, Console.Out, Console.Error);
    }
    case "login" when args.Length == 3 && args[1] == "--account":
    {
        var store = new AccountStore(HttpOptions.DataDirFrom(Environment.GetEnvironmentVariables()));
        if (store.Get(args[2]) is not { } account)
        {
            await Console.Error.WriteLineAsync($"login: no account named '{args[2]}' (see `tgmcp account list`)").ConfigureAwait(false);
            return 2;
        }
        // The account's data dir (and key file, if it has its own) for this process only.
        Environment.SetEnvironmentVariable("TGMCP_DataDir", store.AccountDir(account.Name));
        if (account.DatabaseKeyFile is { } keyFile)
        {
            Environment.SetEnvironmentVariable("TGMCP_DatabaseKey", null);
            Environment.SetEnvironmentVariable("TGMCP_DatabaseKeyFile", keyFile);
        }
        return await LoginAsync().ConfigureAwait(false);
    }
    case "login" when args.Length == 1:
        return await LoginAsync().ConfigureAwait(false);
    case "config" when args.Length > 1 && args[1] == "check":
        return ConfigCheckCommand.Run(Environment.GetEnvironmentVariables(), args.Length > 2 ? args[2] : null, Console.Out);
    case "drafts" or "approve" or "reject":
        return await DraftCommandsCli.RunAsync(command, args.Length > 1 ? args[1] : null, Console.Out, CancellationToken.None).ConfigureAwait(false);
    case "help" or "--help" or "-h":
        Console.Out.WriteLine(Usage);
        return 0;
    default:
        await Console.Error.WriteLineAsync(Usage).ConfigureAwait(false);
        return 2;
}

static async Task<int> ServeAsync(string[] rest)
{
    // stdout belongs to the MCP transport; anything else that writes to Console.Out goes to stderr.
    var stdout = Console.OpenStandardOutput();
    Console.SetOut(Console.Error);

    var builder = Composition.CreateBuilder(rest);
    builder.Services.AddTelegramTools();
    builder.Services.AddHostedService<ChannelEventService>();
    builder.Services
        .AddMcpServer(o => McpSetup.Configure(o, builder.Services))
        .WithStreamServerTransport(Console.OpenStandardInput(), stdout)
        .WithTools<TelegramTools>();
    using var host = builder.Build();
    await host.RunAsync().ConfigureAwait(false);
    return 0;
}

static AdminAudit CliAudit(string dataDir) =>
    new(Path.Combine(dataDir, "admin-audit.jsonl"), TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<AdminAudit>.Instance);

static AdminActions CliActions()
{
    var env = Environment.GetEnvironmentVariables();
    var data = HttpOptions.DataDirFrom(env);
    return new AdminActions(new HttpTokenStore(HttpOptions.TokensFileFrom(env)), new AccountStore(data), CliAudit(data), env);
}

static async Task<int> LoginAsync()
{
    var builder = Composition.CreateBuilder([]);
    builder.Services.AddSingleton<IOwnerConsole, SystemOwnerConsole>();
    builder.Services.AddSingleton<LoginFlow>();
    using var host = builder.Build();
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
    };
    return await host.Services.GetRequiredService<LoginFlow>().RunAsync(cts.Token).ConfigureAwait(false);
}
