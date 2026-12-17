using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TgMcp.Application.Audit;

namespace TgMcp.Server.Hosting;

/// <summary>Appends audit records as JSON lines. Failures are logged to stderr, reported as false and never thrown.</summary>
public sealed partial class JsonlAuditSink : IAuditSink
{
    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string _path;
    private readonly ILogger<JsonlAuditSink> _log;
    private readonly Lock _lock = new();
    private readonly Func<IEnumerable<KeyValuePair<string, object?>>>? _context;

    /// <summary>Creates the sink for <see cref="ServerOptions.EffectiveAuditPath"/>.</summary>
    public JsonlAuditSink(IOptions<ServerOptions> options, ILogger<JsonlAuditSink> log)
    {
        ArgumentNullException.ThrowIfNull(options);
        _path = options.Value.EffectiveAuditPath;
        _log = log;
    }

    /// <summary>
    /// Creates a sink for <paramref name="path"/> that adds <paramref name="context"/>'s fields to every tool record
    /// (multi-account HTTP mode: the calling token's name and its policy hash).
    /// </summary>
    public JsonlAuditSink(string path, ILogger<JsonlAuditSink> log, Func<IEnumerable<KeyValuePair<string, object?>>>? context)
    {
        _path = path;
        _log = log;
        _context = context;
    }

    /// <inheritdoc />
    public bool IsAvailable()
    {
        try
        {
            lock (_lock)
            {
                if (Path.GetDirectoryName(_path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
                using var _ = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogFailed(_path, e.Message);
            return false;
        }
    }

    /// <inheritdoc />
    public bool Write(AuditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var row = new Dictionary<string, object?>
        {
            ["ts"] = entry.TimeUtc.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            ["tool"] = entry.Tool,
            ["chat"] = entry.ChatId,
            ["count"] = entry.Count,
            ["allowed"] = entry.Allowed,
            ["rule"] = entry.Rule,
            ["reason"] = entry.Reason,
        };
        if (_context is not null)
        {
            foreach (var (k, v) in _context()) row[k] = v;
        }
        return Append(row);
    }

    /// <inheritdoc />
    public bool WriteEvent(string name, IReadOnlyDictionary<string, object?> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var row = new Dictionary<string, object?>
        {
            ["ts"] = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            ["event"] = name,
        };
        foreach (var (k, v) in fields) row[k] = v;
        return Append(row);
    }

    private bool Append(Dictionary<string, object?> row)
    {
        var line = JsonSerializer.Serialize(row, Json) + "\n";
        try
        {
            lock (_lock)
            {
                if (Path.GetDirectoryName(_path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
                File.AppendAllText(_path, line);
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogFailed(_path, e.Message);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "audit write to {Path} failed: {Error}")]
    private partial void LogFailed(string path, string error);
}
