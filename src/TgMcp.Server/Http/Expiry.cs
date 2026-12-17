using System.Globalization;

namespace TgMcp.Server.Http;

/// <summary>Token expiry input: a date means "valid through that day (UTC)"; a full ISO 8601 time is used as is.</summary>
public static class Expiry
{
    /// <summary>
    /// Parses "never" / empty (null), <c>yyyy-MM-dd</c> (the token works until the end of that UTC day) or an ISO 8601 time
    /// (UTC if no offset). Throws <see cref="FormatException"/>.
    /// </summary>
    public static DateTimeOffset? Parse(string? text)
    {
        var t = text?.Trim() ?? "";
        if (t.Length == 0 || t.Equals("never", StringComparison.OrdinalIgnoreCase)) return null;
        if (DateOnly.TryParseExact(t, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        if (DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at))
            return at;
        throw new FormatException($"'{t}' is not a date (yyyy-MM-dd), an ISO 8601 time or \"never\"");
    }

    /// <summary>Text for an expiry: "never", or the last valid day for a midnight expiry, else the time.</summary>
    public static string Describe(DateTimeOffset? at)
    {
        if (at is not { } a) return "never";
        var u = a.UtcDateTime;
        return u.TimeOfDay == TimeSpan.Zero
            ? "through " + u.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " (UTC)"
            : u.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";
    }

    /// <summary>The <c>yyyy-MM-dd</c> value for a date input (the last valid day), or "".</summary>
    public static string InputValue(DateTimeOffset? at)
    {
        if (at is not { } a) return "";
        var u = a.UtcDateTime;
        return (u.TimeOfDay == TimeSpan.Zero ? u.AddDays(-1) : u).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
}
