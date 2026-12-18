using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using TgMcp.Domain;
using TgMcp.Server.Http;

namespace TgMcp.Server.Accounts;

/// <summary>One account-level budget: its policy key (<c>limits.&lt;Key&gt;</c>), refill period and whether it is per chat.</summary>
/// <param name="Key">The key as in the policy file, e.g. <c>newChatsPerDay</c>.</param>
/// <param name="Period">The bucket holds the limit's value and refills over this period.</param>
/// <param name="PerChat">One bucket per chat (sendsPerMinute).</param>
/// <param name="Help">Short text for the admin page and the CLI.</param>
public sealed record LimitKey(string Key, TimeSpan Period, bool PerChat, string Help);

/// <summary>
/// The Telegram-side budgets of one account, shared by every token of that account (a token's own <c>limits</c> are a lower
/// cap on top). Stored in <c>{DataDir}/accounts/&lt;name&gt;/limits.json</c> (0600); the counters live next to it in
/// <c>limits-state.json</c> (<see cref="AccountBudget"/>). Defaults: the policy defaults, or the imported policy's limits.
/// </summary>
public sealed class AccountLimits
{
    /// <summary>File name of the settings in the account directory.</summary>
    public const string FileName = "limits.json";

    /// <summary>Largest value accepted for any key.</summary>
    public const int MaxValue = 100_000;

    /// <summary>limits.ratePerMinute: tool calls per minute.</summary>
    public const string RatePerMinute = "ratePerMinute";

    /// <summary>limits.sendsPerMinute: sends per chat per minute.</summary>
    public const string SendsPerMinute = "sendsPerMinute";

    /// <summary>limits.newChatsPerDay.</summary>
    public const string NewChatsPerDay = "newChatsPerDay";

    /// <summary>limits.joinsPerHour.</summary>
    public const string JoinsPerHour = "joinsPerHour";

    /// <summary>limits.joinsPerDay.</summary>
    public const string JoinsPerDay = "joinsPerDay";

    /// <summary>limits.addsPerHour.</summary>
    public const string AddsPerHour = "addsPerHour";

    /// <summary>limits.addsPerDay.</summary>
    public const string AddsPerDay = "addsPerDay";

    /// <summary>limits.publicSearchesPerHour.</summary>
    public const string PublicSearchesPerHour = "publicSearchesPerHour";

    /// <summary>Every account-level budget, in display order.</summary>
    public static readonly IReadOnlyList<LimitKey> Keys =
    [
        new(RatePerMinute, TimeSpan.FromMinutes(1), false, "tool calls per minute (every call, reads included)"),
        new(SendsPerMinute, TimeSpan.FromMinutes(1), true, "sends, reactions, forwards, pins per chat per minute"),
        new(NewChatsPerDay, TimeSpan.FromDays(1), false, "messages to new people by phone per 24 h"),
        new(JoinsPerHour, TimeSpan.FromHours(1), false, "joins (chats and folders) per hour"),
        new(JoinsPerDay, TimeSpan.FromDays(1), false, "joins per 24 h"),
        new(AddsPerHour, TimeSpan.FromHours(1), false, "add_member per hour"),
        new(AddsPerDay, TimeSpan.FromDays(1), false, "add_member per 24 h"),
        new(PublicSearchesPerHour, TimeSpan.FromHours(1), false, "search_public per hour"),
    ];

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private readonly Dictionary<string, int> _values;

    private AccountLimits(Dictionary<string, int> values) => _values = values;

    /// <summary>The policy defaults (the same values a policy file without <c>limits</c> has).</summary>
    public static AccountLimits Defaults { get; } = FromConfig(TokenPermissions.Parse(TokenPermissions.Empty));

    /// <summary>The value of every key.</summary>
    public IReadOnlyDictionary<string, int> Values => _values;

    /// <summary>The value of <paramref name="key"/>.</summary>
    public int this[string key] => _values[key];

    /// <summary>The limit values of a policy (e.g. the imported policy file).</summary>
    public static AccountLimits FromConfig(PolicyConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new(new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [RatePerMinute] = config.RatePerMinute,
            [SendsPerMinute] = config.SendsPerMinute,
            [NewChatsPerDay] = config.NewChatsPerDay,
            [JoinsPerHour] = config.JoinsPerHour,
            [JoinsPerDay] = config.JoinsPerDay,
            [AddsPerHour] = config.AddsPerHour,
            [AddsPerDay] = config.AddsPerDay,
            [PublicSearchesPerHour] = config.PublicSearchesPerHour,
        });
    }

    /// <summary>The canonical key for <paramref name="key"/> (case-insensitive), or null if it is not an account limit.</summary>
    public static string? Canonical(string? key) =>
        Keys.FirstOrDefault(k => string.Equals(k.Key, key?.Trim(), StringComparison.OrdinalIgnoreCase))?.Key;

    /// <summary>A copy with <paramref name="changes"/> applied. Throws <see cref="ArgumentException"/> on an unknown key or a bad value.</summary>
    public AccountLimits With(IEnumerable<KeyValuePair<string, int>> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var copy = new Dictionary<string, int>(_values, StringComparer.Ordinal);
        foreach (var (key, value) in changes)
        {
            var k = Canonical(key) ?? throw new ArgumentException($"unknown account limit '{key}' (known: {string.Join(", ", Keys.Select(x => x.Key))})");
            if (value is < 1 or > MaxValue) throw new ArgumentException($"{k} must be between 1 and {MaxValue}");
            copy[k] = value;
        }
        return new(copy);
    }

    /// <summary>Parses <c>key=value</c> (CLI and forms). Throws <see cref="ArgumentException"/>.</summary>
    public static KeyValuePair<string, int> ParseAssignment(string text)
    {
        var i = (text ?? "").IndexOf('=', StringComparison.Ordinal);
        if (i <= 0) throw new ArgumentException($"'{text}' is not key=value");
        var key = Canonical(text![..i]) ?? throw new ArgumentException($"unknown account limit '{text[..i]}' (known: {string.Join(", ", Keys.Select(x => x.Key))})");
        if (!int.TryParse(text[(i + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var v))
            throw new ArgumentException($"{key}: '{text[(i + 1)..]}' is not a whole number");
        return KeyValuePair.Create(key, v);
    }

    /// <summary>Reads <paramref name="path"/>; a missing file gives <see cref="Defaults"/>. Throws <see cref="InvalidDataException"/> if invalid.</summary>
    public static AccountLimits Load(string path)
    {
        if (!File.Exists(path)) return Defaults;
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(File.ReadAllBytes(path));
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{FileName} is not valid JSON: {e.Message}", e);
        }
        if (node?["limits"] is not JsonObject obj) throw new InvalidDataException($"{FileName} has no \"limits\" object");
        var changes = new List<KeyValuePair<string, int>>();
        foreach (var (key, value) in obj)
        {
            if (value is not JsonValue v || !v.TryGetValue<int>(out var n)) throw new InvalidDataException($"{FileName}: {key} must be a whole number");
            changes.Add(KeyValuePair.Create(key, n));
        }
        try
        {
            // Keys missing from the file keep their defaults.
            return Defaults.With(changes);
        }
        catch (ArgumentException e)
        {
            throw new InvalidDataException($"{FileName}: {e.Message}", e);
        }
    }

    /// <summary>Writes the settings atomically (0600) under the file's lock.</summary>
    public void Save(string path) =>
        JsonFiles.Locked(path, () =>
        {
            JsonFiles.WriteAtomic(path, s => JsonSerializer.Serialize(s, new JsonObject { ["limits"] = ToJson() }, Indented));
            return true;
        });

    /// <summary>The values as a JSON object.</summary>
    public JsonObject ToJson()
    {
        var o = new JsonObject();
        foreach (var k in Keys) o[k.Key] = _values[k.Key];
        return o;
    }

    /// <summary>Copies the values to a dictionary in display order (for audit records).</summary>
    public Dictionary<string, int> ToDictionary() => Keys.ToDictionary(k => k.Key, k => _values[k.Key], StringComparer.Ordinal);

    /// <summary>Same values.</summary>
    public bool SameAs(AccountLimits other) => other is not null && Keys.All(k => _values[k.Key] == other._values[k.Key]);

    /// <inheritdoc />
    public override string ToString() => string.Join(" ", Keys.Select(k => $"{k.Key}={_values[k.Key]}"));
}
