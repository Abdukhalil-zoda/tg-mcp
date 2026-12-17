namespace TgMcp.Server.Cli;

/// <summary>Minimal argument parsing for the owner CLI: positionals plus <c>--key value</c> options (and bare flags).</summary>
internal sealed class CliArgs
{
    private readonly Dictionary<string, string?> _options = new(StringComparer.Ordinal);

    private CliArgs() { }

    public List<string> Positional { get; } = [];

    /// <summary>Parses; <paramref name="flags"/> are options without a value.</summary>
    public static CliArgs Parse(IEnumerable<string> args, params string[] flags)
    {
        var r = new CliArgs();
        using var e = args.GetEnumerator();
        while (e.MoveNext())
        {
            var a = e.Current;
            if (a.StartsWith("--", StringComparison.Ordinal) && a.Length > 2)
            {
                var key = a[2..];
                if (flags.Contains(key)) r._options[key] = null;
                else if (e.MoveNext()) r._options[key] = e.Current;
                else throw new ArgumentException($"--{key} needs a value");
            }
            else r.Positional.Add(a);
        }
        return r;
    }

    public bool Has(string key) => _options.ContainsKey(key);

    public string? Get(string key) => _options.TryGetValue(key, out var v) ? v : null;

    /// <summary>Throws if an option other than <paramref name="known"/> was given.</summary>
    public void Only(params string[] known)
    {
        var unknown = _options.Keys.FirstOrDefault(k => !known.Contains(k));
        if (unknown is not null) throw new ArgumentException($"unknown option --{unknown}");
    }

    public static List<string> List(string? value) =>
        [.. (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
}
