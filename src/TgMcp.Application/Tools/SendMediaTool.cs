using TgMcp.Application.Telegram;
using TgMcp.Domain;

namespace TgMcp.Application.Tools;

/// <summary>
/// send_media: sends the media (video, photo, document, animation, audio) of a message in a readable chat to another
/// chat as a NEW message from the owner, with a new plain-text caption and no "forwarded from" header. The file is
/// reused by its remote id, so nothing is downloaded or uploaded. Source: read, the message within sinceDays/topics and
/// not protected. Target: <c>"write": "on"</c> and the <c>send_media</c> feature (<c>features.send</c> and
/// <c>features.sendMedia</c>). There is no draft mode: a target with <c>"write": "draft"</c> is refused.
/// The caption is never audited, only its length.
/// </summary>
public sealed class SendMediaTool
{
    private readonly ToolContext _c;
    private readonly ISendLimiter _sends;

    /// <summary>Creates the tool.</summary>
    public SendMediaTool(ToolContext context, ISendLimiter sends)
    {
        _c = context;
        _sends = sends;
    }

    /// <summary>Runs the tool.</summary>
    public Task<ToolResult> RunAsync(string chat, string sourceChat, long sourceMessageId, string? caption, int topicId,
        bool disableNotification, CancellationToken ct) =>
        _c.Runner.RunAsync("send_media", [Need.Read, Need.SendMedia, Need.Write], async token =>
        {
            var text = caption ?? "";
            if (text.Length > OutgoingMedia.MaxCaption)
                throw new ArgumentException($"caption is {text.Length} characters; the limit is {OutgoingMedia.MaxCaption}", nameof(caption));
            if (sourceMessageId <= 0) throw new ArgumentException("source_message_id must be positive", nameof(sourceMessageId));
            if (topicId < 0) throw new ArgumentException("topic_id must not be negative", nameof(topicId));
            if (string.IsNullOrWhiteSpace(chat)) throw new ArgumentException("chat is required", nameof(chat));
            if (string.IsNullOrWhiteSpace(sourceChat)) throw new ArgumentException("source_chat is required", nameof(sourceChat));

            var target = await _c.Chats.ResolveAsync(chat, token).ConfigureAwait(false);
            var dt = _c.Policy.Check(target.Info, Need.Write, Need.SendMedia);
            if (!dt.Allowed) return _c.Deny(dt, target);
            if (dt.Write != WriteMode.On)
                return ToolOutcome.Denied(dt.Deny("write=draft (send_media needs on)"), target.Id, Denials.NoDraft(_c.Policy.Config, dt, target, "send_media"));
            var topic = topicId > 0 ? topicId : (int?)null;
            if (dt.Topics is not null)
            {
                if (topic is null)
                {
                    return ToolOutcome.Denied(dt.Deny("topic_id required"), target.Id,
                        $"{Denials.Describe(target)} may only be written to in topics [{string.Join(", ", dt.Topics.Order())}]; pass topic_id.");
                }
                if (!dt.TopicOk(topic)) return _c.Deny(dt.Deny($"topic {topic} not in topics"), target, DenialKind.Topic, topic);
            }

            var source = await _c.Chats.ResolveAsync(sourceChat, token).ConfigureAwait(false);
            var ds = _c.Policy.Check(source.Info, Need.Read);
            if (!ds.Allowed) return _c.Deny(ds, source);
            var m = await _c.Telegram.GetMessageAsync(source.Id, sourceMessageId, token).ConfigureAwait(false);
            if (m is null) return ToolOutcome.Failed("source message not found", source.Id, ds.Rule);
            if (!ds.DateOk(m.Date, _c.Time.GetUtcNow())) return _c.Deny(ds.Deny("older than SinceDays"), source, DenialKind.TooOld);
            if (!ds.TopicOk(m.TopicId)) return _c.Deny(ds.Deny("message is outside allowed topics"), source, DenialKind.Topic, m.TopicId);
            var kind = m.Kind ?? m.Media?.Kind;
            if (m.Media is null || kind is null || !OutgoingMedia.Kinds.Contains(kind))
            {
                var what = m.Media is null ? "has no media" : $"has {kind} media";
                return ToolOutcome.Failed($"source message {sourceMessageId} {what}; send_media sends only {string.Join(", ", OutgoingMedia.Kinds)}",
                    source.Id, ds.Rule);
            }
            var props = await _c.Telegram.GetMessagePropertiesAsync(source.Id, sourceMessageId, token).ConfigureAwait(false);
            if (!props.CanBeForwarded)
                return ToolOutcome.Failed($"source message {sourceMessageId} has protected content and can't be sent again", source.Id, ds.Rule);

            if (!_sends.TryAcquire(target.Id))
                return ToolOutcome.Refused($"send limit for this chat reached (limits.sendsPerMinute={_c.Policy.Config.SendsPerMinute})", target.Id, "limits");

            var sent = await _c.Telegram.SendMediaAsync(
                new OutgoingMedia(source.Id, sourceMessageId, target.Id, text, topic, disableNotification), token).ConfigureAwait(false);
            await _c.SentLog.RecordAsync(sent.ChatId, sent.MessageId, token).ConfigureAwait(false);
            var payload = new
            {
                status = "sent",
                chat = sent.ChatId,
                message_id = sent.MessageId,
                date_utc = sent.Date.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
                kind,
                link = ReadNewTool.Link(target, target.Usernames is [var u, ..] ? u : null, sent.MessageId),
            };
            return ToolOutcome.Ok(payload, target.Id, 1, dt, $"{kind} from {source.Id} sent, caption length {text.Length}");
        }, ct);
}
