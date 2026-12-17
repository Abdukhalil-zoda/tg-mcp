using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace TgMcp.Server.Admin;

/// <summary>
/// Admin audit log <c>{DataDir}/admin-audit.jsonl</c> (0600): admin and CLI actions (accounts, tokens, permission changes with
/// a before/after diff, logins) and HTTP authentication failures. Never contains tokens, passwords, login codes, phone numbers
/// or client addresses. Failures to write are logged and never thrown.
/// </summary>
public sealed partial class AdminAudit
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly Lock _lock = new();

    /// <summary>Creates the log at <paramref name="path"/>.</summary>
    public AdminAudit(string path, TimeProvider time, ILogger<AdminAudit> log)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Path = System.IO.Path.GetFullPath(path);
        _time = time;
        _log = log;
    }

    /// <summary>The file.</summary>
    public string Path { get; }

    /// <summary>Appends one record. <paramref name="actor"/> is "admin", "cli" or "http".</summary>
    public bool Write(string actor, string evt, IReadOnlyDictionary<string, object?>? fields = null)
    {
        var row = new Dictionary<string, object?>
        {
            ["ts"] = _time.GetUtcNow().UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            ["actor"] = actor,
            ["event"] = evt,
        };
        if (fields is not null)
        {
            foreach (var (k, v) in fields) row[k] = v;
        }
        var line = JsonSerializer.Serialize(row, Json) + "\n";
        try
        {
            lock (_lock)
            {
                var dir = System.IO.Path.GetDirectoryName(Path)!;
                Directory.CreateDirectory(dir);
                var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.ReadWrite };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using var stream = new FileStream(Path, options);
                stream.Write(System.Text.Encoding.UTF8.GetBytes(line));
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogFailed(Path, e.Message);
            return false;
        }
    }

    /// <summary>The last <paramref name="count"/> records, newest first (each a parsed JSON object).</summary>
    public IReadOnlyList<JsonElement> ReadLast(int count)
    {
        try
        {
            if (!File.Exists(Path)) return [];
            List<string> lines;
            lock (_lock)
            {
                using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                // Only the tail is read: the file grows forever.
                const int TailBytes = 512 * 1024;
                if (stream.Length > TailBytes) stream.Seek(-TailBytes, SeekOrigin.End);
                using var reader = new StreamReader(stream);
                var text = reader.ReadToEnd();
                lines = [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries)];
                if (stream.Length > TailBytes && lines.Count > 0) lines.RemoveAt(0); // probably cut in the middle
            }
            var result = new List<JsonElement>();
            for (var i = lines.Count - 1; i >= 0 && result.Count < count; i--)
            {
                try
                {
                    using var doc = JsonDocument.Parse(lines[i]);
                    result.Add(doc.RootElement.Clone());
                }
                catch (JsonException)
                {
                    // skip a damaged line
                }
            }
            return result;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogFailed(Path, e.Message);
            return [];
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "admin audit {Path}: {Error}")]
    private partial void LogFailed(string path, string error);
}
