using System.Collections;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using TgMcp.Domain;

namespace TgMcp.Server.Accounts;

/// <summary>Named starting points for a token's permissions on one account.</summary>
public enum PermissionPreset
{
    /// <summary>Deny everything (the default for a new token).</summary>
    None,

    /// <summary>Read and search only, in the chats the current permissions already list (add more with the chat picker).</summary>
    ReadOnly,

    /// <summary>Exactly the account's imported policy file (<c>account import --policy</c>): today's rights.</summary>
    Imported,
}

/// <summary>
/// A token's permissions on one account are a policy object in the SAME schema as the policy file
/// (<c>tgmcp.example.jsonc</c>: enabled, features, defaults, chats, deny, limits, contacts, join, addMember, folders, react, delete,
/// events). This class parses them into the existing <see cref="PolicyConfig"/> (same validation, fail closed) and edits them.
/// Only <c>media</c> is refused: the media directory is an account setting.
/// </summary>
public static class TokenPermissions
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>Chat-rule features (snake case) and the global switch each one needs.</summary>
    public static readonly IReadOnlyDictionary<string, string> ChatFeatureSwitch = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["search"] = "search",
        ["media_download"] = "mediaDownload",
        ["mark_read"] = "markRead",
        ["react"] = "react",
        ["forward"] = "forward",
        ["edit_own"] = "editOwn",
        ["delete_own"] = "deleteOwn",
        ["summarize"] = "summarize",
        ["translate"] = "translate",
        ["send_media"] = "sendMedia",
        ["pin"] = "pin",
    };

    /// <summary>The deny-all permission object (<c>{}</c>: <c>enabled</c> defaults to false).</summary>
    public static JsonElement Empty { get; } = Element("{}");

    /// <summary>
    /// The effective policy for a permission object. Null means deny-all. Environment-only policy keys
    /// (<c>TGMCP_ContactsAllow</c>) are taken from <paramref name="environment"/>; nothing else from the environment applies.
    /// </summary>
    public static PolicyConfig Parse(JsonElement? permissions, IDictionary? environment = null)
    {
        if (permissions is not { } p) return PolicyConfig.Parse(Array.Empty<ConfigEntry>());
        if (p.ValueKind != JsonValueKind.Object) return PolicyConfig.Invalid("permissions: must be a JSON object");
        if (p.EnumerateObject().Any(o => o.Name.Equals("media", StringComparison.OrdinalIgnoreCase)))
            return PolicyConfig.Invalid("permissions: \"media\" is an account setting, not a token permission");
        IEnumerable<ConfigEntry> entries;
        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(p.GetRawText()));
            var root = new ConfigurationBuilder().AddJsonStream(stream).Build();
            entries = [.. root.AsEnumerable().Select(kv => new ConfigEntry(kv.Key, kv.Value, ConfigOrigin.File))];
        }
        catch (Exception e) when (e is FormatException or InvalidDataException or JsonException)
        {
            return PolicyConfig.Invalid("permissions: " + e.GetBaseException().Message);
        }
        var env = environment is null ? [] : PolicyConfig.EnvironmentEntries(environment)
            .Where(e => PolicyConfig.EnvOnlyPolicyKeys.Contains(e.Key));
        return PolicyConfig.Parse(entries.Concat(env));
    }

    /// <summary>Parses JSON text typed by the owner (comments and trailing commas allowed). Throws <see cref="ArgumentException"/> if invalid.</summary>
    public static JsonElement FromText(string text, IDictionary? environment = null)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text, documentOptions: Lenient);
        }
        catch (JsonException e)
        {
            throw new ArgumentException("not valid JSON: " + e.Message, e);
        }
        if (node is not JsonObject obj) throw new ArgumentException("permissions must be a JSON object");
        var element = ToElement(obj);
        var config = Parse(element, environment);
        if (!config.IsValid) throw new ArgumentException(string.Join("; ", config.Errors));
        return element;
    }

    /// <summary>Indented JSON for display and editing.</summary>
    public static string ToText(JsonElement? permissions) =>
        permissions is { } p ? JsonSerializer.Serialize(p, Indented) : "{}";

    /// <summary>
    /// Converts a policy file (JSONC) into a permission object: <c>media</c> is removed and returned separately (it becomes an
    /// account setting). Throws <see cref="ArgumentException"/> if the file is not a valid policy.
    /// </summary>
    public static (JsonElement Permissions, string? MediaDir, string? MediaHostDir) FromPolicyFile(string text, IDictionary? environment = null)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text, documentOptions: Lenient);
        }
        catch (JsonException e)
        {
            throw new ArgumentException("policy file is not valid JSON: " + e.Message, e);
        }
        if (node is not JsonObject obj) throw new ArgumentException("policy file must be a JSON object");
        string? mediaDir = null, mediaHostDir = null;
        var mediaKey = obj.Select(kv => kv.Key).FirstOrDefault(k => k.Equals("media", StringComparison.OrdinalIgnoreCase));
        if (mediaKey is not null)
        {
            if (obj[mediaKey] is JsonObject media)
            {
                mediaDir = Str(media, "dir");
                mediaHostDir = Str(media, "hostDir");
            }
            obj.Remove(mediaKey);
        }
        var element = ToElement(obj);
        var config = Parse(element, environment);
        if (!config.IsValid) throw new ArgumentException("policy file is not valid: " + string.Join("; ", config.Errors));
        return (element, mediaDir, mediaHostDir);

        static string? Str(JsonObject o, string key) =>
            o.FirstOrDefault(kv => kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value?.GetValue<string>();
    }

    /// <summary>The permission object for <paramref name="preset"/>; <paramref name="current"/> supplies the chats for ReadOnly.</summary>
    public static JsonElement Preset(PermissionPreset preset, JsonElement? current, JsonElement? imported)
    {
        switch (preset)
        {
            case PermissionPreset.None:
                return Empty;
            case PermissionPreset.Imported:
                return imported ?? throw new ArgumentException("this account has no imported policy (run `tgmcp account import ... --policy <file>`)");
            case PermissionPreset.ReadOnly:
                var chats = new JsonArray();
                foreach (var rule in Rules(current))
                {
                    var r = new JsonObject();
                    foreach (var key in new[] { "id", "username", "title", "name", "note", "sinceDays", "topics" })
                    {
                        var hit = rule.FirstOrDefault(kv => kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
                        if (hit.Value is not null) r[key] = hit.Value.DeepClone();
                    }
                    r["read"] = true;
                    r["features"] = new JsonArray("search");
                    chats.Add(r);
                }
                return ToElement(new JsonObject
                {
                    ["enabled"] = true,
                    ["features"] = new JsonObject { ["read"] = true, ["search"] = true },
                    ["defaults"] = new JsonObject { ["read"] = false, ["write"] = "off" },
                    ["chats"] = chats,
                    ["deny"] = new JsonArray(new JsonObject { ["id"] = 777000, ["name"] = "Telegram service notifications (login codes)" }),
                });
            default:
                throw new ArgumentOutOfRangeException(nameof(preset));
        }
    }

    /// <summary>The chat rules (<c>chats</c>) of a permission object, in order.</summary>
    public static IReadOnlyList<JsonObject> Rules(JsonElement? permissions)
    {
        if (permissions is not { ValueKind: JsonValueKind.Object } p) return [];
        var obj = JsonNode.Parse(p.GetRawText()) as JsonObject;
        var chats = obj?.FirstOrDefault(kv => kv.Key.Equals("chats", StringComparison.OrdinalIgnoreCase)).Value as JsonArray;
        return chats is null ? [] : [.. chats.OfType<JsonObject>()];
    }

    /// <summary>
    /// Adds (or replaces) a rule for chat <paramref name="chatId"/> at the top of <c>chats</c> and turns on the master switch and
    /// the global switches the rule needs (read, send for a write mode, one per chat feature). Nothing else changes.
    /// </summary>
    public static JsonElement AddChat(JsonElement? current, long chatId, string? title, bool read, string write, IReadOnlyCollection<string> features)
    {
        ArgumentNullException.ThrowIfNull(features);
        if (write is not ("off" or "draft" or "on")) throw new ArgumentException("write must be off, draft or on");
        var unknown = features.FirstOrDefault(f => !ChatFeatureSwitch.ContainsKey(f));
        if (unknown is not null) throw new ArgumentException($"unknown chat feature '{unknown}'");
        var obj = Mutable(current);
        obj[Key(obj, "enabled")] = true;
        var switches = Child(obj, "features");
        if (read) switches[Key(switches, "read")] = true;
        if (write != "off") switches[Key(switches, "send")] = true;
        foreach (var f in features) switches[Key(switches, ChatFeatureSwitch[f])] = true;

        var chats = obj.FirstOrDefault(kv => kv.Key.Equals("chats", StringComparison.OrdinalIgnoreCase)).Value as JsonArray;
        if (chats is null) obj["chats"] = chats = [];
        foreach (var old in chats.OfType<JsonObject>().Where(r => IdOf(r) == chatId).ToList()) chats.Remove(old);
        var rule = new JsonObject { ["id"] = chatId };
        if (!string.IsNullOrWhiteSpace(title)) rule["name"] = title.Length > 64 ? title[..64] : title;
        rule["read"] = read;
        rule["write"] = write;
        if (features.Count > 0) rule["features"] = new JsonArray([.. features.Order(StringComparer.Ordinal).Select(f => (JsonNode?)JsonValue.Create(f))]);
        chats.Insert(0, rule);
        return ToElement(obj);
    }

    /// <summary>Removes the chat rule at <paramref name="index"/>.</summary>
    public static JsonElement RemoveRule(JsonElement? current, int index)
    {
        var obj = Mutable(current);
        if (obj.FirstOrDefault(kv => kv.Key.Equals("chats", StringComparison.OrdinalIgnoreCase)).Value is not JsonArray chats
            || index < 0 || index >= chats.Count)
            throw new ArgumentException("no such chat rule");
        chats.RemoveAt(index);
        return ToElement(obj);
    }

    /// <summary>
    /// The policy of <paramref name="permissions"/> with every account-level limit set to the lower of the token's value and
    /// <paramref name="caps"/> (the effective limit values when the account's shared budget is lower).
    /// </summary>
    public static PolicyConfig WithLimitCaps(JsonElement? permissions, AccountLimits caps, IDictionary? environment = null)
    {
        ArgumentNullException.ThrowIfNull(caps);
        var own = AccountLimits.FromConfig(Parse(permissions, environment));
        var obj = Mutable(permissions);
        var limits = Child(obj, "limits");
        foreach (var k in AccountLimits.Keys) limits[Key(limits, k.Key)] = Math.Min(own[k.Key], caps[k.Key]);
        return Parse(ToElement(obj), environment);
    }

    /// <summary>Lines removed and added between two effective policies (<see cref="PolicyConfig.Normalized"/>, secret-free).</summary>
    public static (IReadOnlyList<string> Removed, IReadOnlyList<string> Added) Diff(PolicyConfig before, PolicyConfig after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var a = Lines(before);
        var b = Lines(after);
        return ([.. a.Except(b)], [.. b.Except(a)]);

        static List<string> Lines(PolicyConfig c) =>
            c.IsValid ? [.. c.Normalized().Split('\n', StringSplitOptions.RemoveEmptyEntries)] : [.. c.Errors.Select(e => "invalid: " + e)];
    }

    /// <summary>Short sha256 prefix of the effective policy, as written to the audit log.</summary>
    public static string ShortSha(PolicyConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.Sha256.Length >= 12 ? config.Sha256[..12] : config.Sha256;
    }

    private static long? IdOf(JsonObject rule) =>
        rule.FirstOrDefault(kv => kv.Key.Equals("id", StringComparison.OrdinalIgnoreCase)).Value is JsonValue v && v.TryGetValue<long>(out var id) ? id : null;

    private static JsonObject Mutable(JsonElement? current) =>
        current is { ValueKind: JsonValueKind.Object } c ? (JsonObject)JsonNode.Parse(c.GetRawText())! : [];

    private static JsonObject Child(JsonObject obj, string name)
    {
        var key = Key(obj, name);
        if (obj[key] is JsonObject child) return child;
        var created = new JsonObject();
        obj[key] = created;
        return created;
    }

    // Policy keys are case-insensitive: reuse the spelling already in the object, so no duplicate key is created.
    private static string Key(JsonObject obj, string name) =>
        obj.Select(kv => kv.Key).FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? name;

    private static JsonElement ToElement(JsonNode node) => Element(node.ToJsonString());

    private static JsonElement Element(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}
