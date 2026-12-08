using TgMcp.Application.Telegram;
using TgMcp.Domain;

namespace TgMcp.Application.Tools;

/// <summary>
/// pin_message: pins a message for everyone in the chat, as the owner (pinChatMessage). Needs <c>"write": "on"</c> and
/// the <c>pin</c> feature (<c>features.send</c> and <c>features.pin</c>). There is no draft mode: a chat with
/// <c>"write": "draft"</c> is refused. If the rule has <c>topics</c>, the message must be in one of them.
/// </summary>
public sealed class PinMessageTool
{
    private readonly ToolContext _c;
    private readonly ISendLimiter _limiter;

    /// <summary>Creates the tool.</summary>
    public PinMessageTool(ToolContext context, ISendLimiter limiter)
    {
        _c = context;
        _limiter = limiter;
    }

    /// <summary>Runs the tool.</summary>
    public Task<ToolResult> RunAsync(string chat, long messageId, bool disableNotification, CancellationToken ct) =>
        _c.Runner.RunAsync("pin_message", [Need.Pin, Need.Write], async token =>
        {
            if (messageId <= 0) throw new ArgumentException("message_id must be positive", nameof(messageId));
            var target = await _c.Chats.ResolveAsync(chat, token).ConfigureAwait(false);
            var d = _c.Policy.Check(target.Info, Need.Write, Need.Pin);
            if (!d.Allowed) return _c.Deny(d, target);
            if (d.Write != WriteMode.On)
                return ToolOutcome.Denied(d.Deny("write=draft (pin_message needs on)"), target.Id, Denials.NoDraft(_c.Policy.Config, d, target, "pin_message"));
            var m = await _c.Telegram.GetMessageAsync(target.Id, messageId, token).ConfigureAwait(false);
            if (m is null) return ToolOutcome.Failed("message not found", target.Id, d.Rule);
            if (!d.TopicOk(m.TopicId)) return _c.Deny(d.Deny("message is outside allowed topics"), target, DenialKind.Topic, m.TopicId);
            if (!_limiter.TryAcquire(target.Id))
                return ToolOutcome.Refused($"send limit for this chat reached (limits.sendsPerMinute={_c.Policy.Config.SendsPerMinute})", target.Id, "limits");

            await _c.Telegram.PinMessageAsync(target.Id, messageId, disableNotification, token).ConfigureAwait(false);
            var payload = new
            {
                status = "pinned",
                chat = target.Id,
                message_id = messageId,
                notified = !disableNotification,
                link = ReadNewTool.Link(target, target.Usernames is [var u, ..] ? u : null, messageId),
            };
            return ToolOutcome.Ok(payload, target.Id, 1, d, $"pinned message {messageId}");
        }, ct);
}
