using TgMcp.Domain;

namespace TgMcp.Application.Tools;

/// <summary>
/// get_me: the logged-in account's id, name and @username (getMe). Reads no chat, so no chat rule applies; it is gated by
/// the global <c>features.read</c> switch (and <c>enabled</c>), so turning reading off also hides who the account is.
/// </summary>
public sealed class GetMeTool
{
    private readonly ToolContext _c;

    /// <summary>Creates the tool.</summary>
    public GetMeTool(ToolContext context) => _c = context;

    /// <summary>Runs the tool.</summary>
    public Task<ToolResult> RunAsync(CancellationToken ct) =>
        _c.Runner.RunAsync("get_me", [Need.Read], async token =>
        {
            var me = await _c.Telegram.GetMeAsync(token).ConfigureAwait(false);
            var payload = new
            {
                id = me.Id,
                first_name = me.FirstName,
                last_name = string.IsNullOrEmpty(me.LastName) ? null : me.LastName,
                username = me.Username is null ? null : "@" + me.Username,
            };
            return ToolOutcome.Ok(payload, null, 1, _c.Policy.CheckSwitches(Need.Read), "own account");
        }, ct);
}
