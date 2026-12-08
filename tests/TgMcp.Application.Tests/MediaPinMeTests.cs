using System.Text.Json;
using TgMcp.Application.Telegram;
using TgMcp.Application.Tools;
using TgMcp.Domain;
using static TgMcp.Application.Tests.Harness;

namespace TgMcp.Application.Tests;

public class MediaPinMeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TgChat Source = new(-100111, "Source", [], ChatKind.Group);
    private static readonly TgChat Channel = new(-100222, "Channel", ["pubchan"], ChatKind.Channel);
    private static readonly TgChat Forum = new(-100333, "Forum", [], ChatKind.Group, IsForum: true);

    private static readonly TgMedia Video = new(10, 5000, "video", "clip.mp4", "video/mp4");

    private static readonly (string, string)[] Global =
        [("Enabled", "true"), ("Features__Read", "true"), ("Features__Send", "true"), ("Features__SendMedia", "true"), ("Features__Pin", "true")];

    private static readonly (string, string)[] Readable = [("Chats__0__Id", "-100111"), ("Chats__0__Read", "true")];

    private static (string, string)[] Target(string write, string features = "send_media,pin", string id = "-100222") =>
        [("Chats__1__Id", id), ("Chats__1__Write", write), ("Chats__1__Features", features)];

    private static Harness H(params (string, string)[] env)
    {
        var h = new Harness(env);
        Assert.True(h.Policy.Config.IsValid, string.Join("; ", h.Policy.Config.Errors));
        h.Telegram.Add(Source,
            Msg(-100111, 1, "[video] old caption", media: Video) with { Kind = "video" },
            Msg(-100111, 2, "just text") with { Kind = "text" },
            Msg(-100111, 3, "[sticker]") with { Kind = "sticker" },
            Msg(-100111, 4, "[voice 3s]", media: new TgMedia(11, 10, "voice", null, "audio/ogg")) with { Kind = "voice" },
            Msg(-100111, 5, "[photo]", daysAgo: 40, media: new TgMedia(12, 10, "photo", null, "image/jpeg")) with { Kind = "photo" });
        h.Telegram.Add(Channel, Msg(-100222, 7L << 20, "post"));
        h.Telegram.Add(Forum, Msg(-100333, 8, "in topic 5", topic: 5));
        return h;
    }

    private static JsonElement Json(ToolResult r)
    {
        Assert.False(r.IsError, r.Text);
        return JsonDocument.Parse(r.Text).RootElement;
    }

    // ------------------------------------------------------------- send_media

    [Fact]
    public async Task Send_media_sends_a_new_message_and_returns_the_final_id_and_link()
    {
        var h = H([.. Global, .. Readable, .. Target("on")]);
        var root = Json(await h.SendMedia.RunAsync("-100222", "-100111", 1, "new caption", 0, true, Ct));
        Assert.Equal("sent", root.GetProperty("status").GetString());
        Assert.Equal("video", root.GetProperty("kind").GetString());
        var id = root.GetProperty("message_id").GetInt64();
        Assert.Equal(5001L << 20, id);
        Assert.Equal("https://t.me/pubchan/5001", root.GetProperty("link").GetString());
        var sent = Assert.Single(h.Telegram.SentMedia);
        Assert.Equal(new OutgoingMedia(-100111, 1, -100222, "new caption", null, true), sent);
        Assert.Empty(h.Telegram.Forwards);
        Assert.Empty(h.Telegram.Sent);
        Assert.True(await h.SentLog.ContainsAsync(-100222, id, Ct));
        Assert.True(h.LastAudit.Allowed);
        Assert.Equal("video from -100111 sent, caption length 11", h.LastAudit.Reason);
        Assert.DoesNotContain("new caption", h.LastAudit.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Send_media_without_caption_is_allowed_but_long_captions_are_not()
    {
        var h = H([.. Global, .. Readable, .. Target("on")]);
        Json(await h.SendMedia.RunAsync("-100222", "-100111", 1, null, 0, false, Ct));
        Assert.Equal("", Assert.Single(h.Telegram.SentMedia).Caption);
        var r = await h.SendMedia.RunAsync("-100222", "-100111", 1, new string('x', 1025), 0, false, Ct);
        Assert.True(r.IsError);
        Assert.Contains("1024", r.Text, StringComparison.Ordinal);
        Assert.Single(h.Telegram.SentMedia);
    }

    [Fact]
    public async Task Send_media_refuses_messages_without_supported_media()
    {
        var h = H([.. Global, .. Readable, .. Target("on")]);
        var text = await h.SendMedia.RunAsync("-100222", "-100111", 2, "c", 0, false, Ct);
        Assert.True(text.IsError);
        Assert.Contains("has no media", text.Text, StringComparison.Ordinal);
        var sticker = await h.SendMedia.RunAsync("-100222", "-100111", 3, "c", 0, false, Ct);
        Assert.Contains("has no media", sticker.Text, StringComparison.Ordinal);
        var voice = await h.SendMedia.RunAsync("-100222", "-100111", 4, "c", 0, false, Ct);
        Assert.Contains("has voice media", voice.Text, StringComparison.Ordinal);
        var missing = await h.SendMedia.RunAsync("-100222", "-100111", 99, "c", 0, false, Ct);
        Assert.Contains("not found", missing.Text, StringComparison.Ordinal);
        Assert.Empty(h.Telegram.SentMedia);
    }

    [Fact]
    public async Task Send_media_needs_the_global_switch()
    {
        var h = H([("Enabled", "true"), ("Features__Read", "true"), ("Features__Send", "true"), .. Readable, .. Target("on")]);
        var r = await h.SendMedia.RunAsync("-100222", "-100111", 1, "c", 0, false, Ct);
        Assert.True(r.IsError);
        Assert.Contains("features.sendMedia", r.Text, StringComparison.Ordinal);
        Assert.Empty(h.Telegram.SentMedia);
        Assert.False(h.LastAudit.Allowed);
        Assert.Equal(0, h.Telegram.Calls);
    }

    [Fact]
    public async Task Send_media_needs_the_feature_on_the_target_rule()
    {
        var h = H([.. Global, .. Readable, .. Target("on", features: "pin")]);
        var r = await h.SendMedia.RunAsync("-100222", "-100111", 1, "c", 0, false, Ct);
        Assert.True(r.IsError);
        Assert.Contains("'send_media' feature", r.Text, StringComparison.Ordinal);
        Assert.Contains("\"pin\", \"send_media\"", r.Text, StringComparison.Ordinal);
        Assert.Empty(h.Telegram.SentMedia);
    }

    [Fact]
    public async Task Send_media_refuses_write_off_and_draft_targets()
    {
        var off = H([.. Global, .. Readable, .. Target("off")]);
        var r = await off.SendMedia.RunAsync("-100222", "-100111", 1, "c", 0, false, Ct);
        Assert.Contains("may not be written to", r.Text, StringComparison.Ordinal);

        var draft = H([.. Global, .. Readable, .. Target("draft")]);
        var d = await draft.SendMedia.RunAsync("-100222", "-100111", 1, "c", 0, false, Ct);
        Assert.True(d.IsError);
        Assert.Contains("no draft mode", d.Text, StringComparison.Ordinal);
        Assert.Contains("\"write\": \"on\"", d.Text, StringComparison.Ordinal);
        Assert.Empty(draft.Telegram.SentMedia);
        Assert.Empty(draft.DraftStore.Drafts);
        Assert.False(draft.LastAudit.Allowed);
    }

    [Fact]
    public async Task Send_media_needs_read_on_the_source()
    {
        var h = H([.. Global, .. Target("on")]);
        var r = await h.SendMedia.RunAsync("-100222", "-100111", 1, "c", 0, false, Ct);
        Assert.True(r.IsError);
        Assert.Contains("Chat -100111", r.Text, StringComparison.Ordinal);
        Assert.Empty(h.Telegram.SentMedia);
    }

    [Fact]
    public async Task Send_media_honours_source_since_days_and_protected_content()
    {
        var old = H([.. Global, ("Chats__0__Id", "-100111"), ("Chats__0__Read", "true"), ("Chats__0__SinceDays", "30"), .. Target("on")]);
        Assert.Contains("older than", (await old.SendMedia.RunAsync("-100222", "-100111", 5, "c", 0, false, Ct)).Text, StringComparison.Ordinal);

        var prot = H([.. Global, .. Readable, .. Target("on")]);
        prot.Telegram.Protected.Add((-100111, 1));
        Assert.Contains("protected", (await prot.SendMedia.RunAsync("-100222", "-100111", 1, "c", 0, false, Ct)).Text, StringComparison.Ordinal);
        Assert.Empty(old.Telegram.SentMedia);
        Assert.Empty(prot.Telegram.SentMedia);
    }

    [Fact]
    public async Task Send_media_respects_target_topics()
    {
        var h = H([.. Global, .. Readable, ("Chats__1__Id", "-100333"), ("Chats__1__Write", "on"), ("Chats__1__Features", "send_media"), ("Chats__1__Topics", "5")]);
        Assert.Contains("pass topic_id", (await h.SendMedia.RunAsync("-100333", "-100111", 1, "c", 0, false, Ct)).Text, StringComparison.Ordinal);
        Assert.True((await h.SendMedia.RunAsync("-100333", "-100111", 1, "c", 6, false, Ct)).IsError);
        Json(await h.SendMedia.RunAsync("-100333", "-100111", 1, "c", 5, false, Ct));
        Assert.Equal(5, Assert.Single(h.Telegram.SentMedia).TopicId);
    }

    [Fact]
    public async Task Send_media_is_denied_by_deny_rules()
    {
        var h = H([.. Global, .. Readable, .. Target("on"), ("Deny__0__Id", "-100222")]);
        var r = await h.SendMedia.RunAsync("-100222", "-100111", 1, "c", 0, false, Ct);
        Assert.Equal(Denials.HardDeny, r.Text);
        Assert.Empty(h.Telegram.SentMedia);
    }

    [Fact]
    public async Task Send_media_uses_the_per_chat_send_limit()
    {
        var h = H([.. Global, .. Readable, .. Target("on"), ("Limits__SendsPerMinute", "1")]);
        Json(await h.SendMedia.RunAsync("-100222", "-100111", 1, "c", 0, false, Ct));
        var r = await h.SendMedia.RunAsync("-100222", "-100111", 1, "c", 0, false, Ct);
        Assert.Contains("send limit", r.Text, StringComparison.Ordinal);
        Assert.Single(h.Telegram.SentMedia);
    }

    [Fact]
    public async Task Send_message_is_unchanged_by_the_new_features()
    {
        var h = H([.. Global, .. Readable, .. Target("on", features: "")]);
        var root = Json(await h.Send.RunAsync("-100222", "hello", 0, 0, false, Ct));
        Assert.Equal("sent", root.GetProperty("status").GetString());
        Assert.Equal("hello", Assert.Single(h.Telegram.Sent).Text);
        Assert.Empty(h.Telegram.SentMedia);
    }

    // ------------------------------------------------------------- pin_message

    [Fact]
    public async Task Pin_pins_silently_by_default()
    {
        var h = H([.. Global, .. Target("on")]);
        var root = Json(await h.Pin.RunAsync("-100222", 7L << 20, true, Ct));
        Assert.Equal("pinned", root.GetProperty("status").GetString());
        Assert.Equal("https://t.me/pubchan/7", root.GetProperty("link").GetString());
        Assert.Equal((-100222L, 7L << 20, true), Assert.Single(h.Telegram.Pins));
        Assert.Equal($"pinned message {7L << 20}", h.LastAudit.Reason);
    }

    [Fact]
    public async Task Pin_needs_the_global_switch_and_the_rule_feature()
    {
        var noSwitch = H([("Enabled", "true"), ("Features__Send", "true"), .. Target("on")]);
        Assert.Contains("features.pin", (await noSwitch.Pin.RunAsync("-100222", 7L << 20, true, Ct)).Text, StringComparison.Ordinal);
        var noFeature = H([.. Global, .. Target("on", features: "send_media")]);
        Assert.Contains("'pin' feature", (await noFeature.Pin.RunAsync("-100222", 7L << 20, true, Ct)).Text, StringComparison.Ordinal);
        Assert.Empty(noSwitch.Telegram.Pins);
        Assert.Empty(noFeature.Telegram.Pins);
    }

    [Fact]
    public async Task Pin_refuses_draft_and_off()
    {
        var draft = H([.. Global, .. Target("draft")]);
        var r = await draft.Pin.RunAsync("-100222", 7L << 20, true, Ct);
        Assert.Contains("no draft mode", r.Text, StringComparison.Ordinal);
        var off = H([.. Global, .. Target("off")]);
        Assert.Contains("may not be written to", (await off.Pin.RunAsync("-100222", 7L << 20, true, Ct)).Text, StringComparison.Ordinal);
        Assert.Empty(draft.Telegram.Pins);
        Assert.Empty(off.Telegram.Pins);
    }

    [Fact]
    public async Task Pin_checks_the_message_and_topics()
    {
        var h = H([.. Global, .. Target("on")]);
        Assert.Contains("not found", (await h.Pin.RunAsync("-100222", 99, true, Ct)).Text, StringComparison.Ordinal);
        var forum = H([.. Global, ("Chats__1__Id", "-100333"), ("Chats__1__Write", "on"), ("Chats__1__Features", "pin"), ("Chats__1__Topics", "6")]);
        Assert.True((await forum.Pin.RunAsync("-100333", 8, false, Ct)).IsError);
        Assert.Empty(forum.Telegram.Pins);
        var ok = H([.. Global, ("Chats__1__Id", "-100333"), ("Chats__1__Write", "on"), ("Chats__1__Features", "pin"), ("Chats__1__Topics", "5")]);
        Json(await ok.Pin.RunAsync("-100333", 8, false, Ct));
        Assert.Equal((-100333L, 8L, false), Assert.Single(ok.Telegram.Pins));
    }

    // ------------------------------------------------------------- get_me

    [Fact]
    public async Task Get_me_returns_the_account()
    {
        var h = H([("Enabled", "true"), ("Features__Read", "true")]);
        var root = Json(await h.GetMe.RunAsync(Ct));
        Assert.Equal(777, root.GetProperty("id").GetInt64());
        Assert.Equal("Owner", root.GetProperty("first_name").GetString());
        Assert.Equal("@owner_user", root.GetProperty("username").GetString());
        Assert.False(root.TryGetProperty("last_name", out _));
        Assert.True(h.LastAudit.Allowed);
        Assert.Equal("get_me", h.LastAudit.Tool);
    }

    [Fact]
    public async Task Get_me_needs_the_global_read_switch()
    {
        var off = H([("Enabled", "true"), ("Features__Send", "true")]);
        var r = await off.GetMe.RunAsync(Ct);
        Assert.True(r.IsError);
        Assert.Contains("features.read", r.Text, StringComparison.Ordinal);
        Assert.Equal(0, off.Telegram.Calls);
        var disabled = H([("Features__Read", "true")]);
        Assert.True((await disabled.GetMe.RunAsync(Ct)).IsError);
    }
}
