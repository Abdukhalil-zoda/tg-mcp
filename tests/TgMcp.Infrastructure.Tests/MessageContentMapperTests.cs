using TgMcp.Infrastructure.Telegram;
using static TdLib.TdApi;
using static TdLib.TdApi.MessageContent;

namespace TgMcp.Infrastructure.Tests;

public class MessageContentMapperTests
{
    private static TdLib.TdApi.File F(int id, long size) => new() { Id = id, Size = size };

    private static FormattedText T(string s) => new() { Text = s, Entities = [] };

    [Fact]
    public void Describes_media_without_downloading()
    {
        Assert.Equal("hello", MessageContentMapper.Map(new MessageText { Text = T("hello") }).Text);
        Assert.Equal("[photo]", MessageContentMapper.Map(new MessagePhoto { Photo = new Photo { Sizes = [new PhotoSize { Photo = F(1, 10), Width = 2, Height = 2 }] }, Caption = T("") }).Text);
        Assert.Equal("[photo] look", MessageContentMapper.Map(new MessagePhoto { Photo = new Photo { Sizes = [] }, Caption = T("look") }).Text);

        var doc = MessageContentMapper.Map(new MessageDocument { Document = new Document { FileName = "report.pdf", MimeType = "application/pdf", Document_ = F(7, 1234) }, Caption = T("Q3") });
        Assert.Equal("[document report.pdf] Q3", doc.Text);
        Assert.Equal(7, doc.Media!.FileId);
        Assert.Equal(1234, doc.Media.Size);

        Assert.Equal("[voice 12s]", MessageContentMapper.Map(new MessageVoiceNote { VoiceNote = new VoiceNote { Duration = 12, Voice = F(2, 5) }, Caption = T("") }).Text);
        Assert.Equal("[video 30s] clip", MessageContentMapper.Map(new MessageVideo { Video = new Video { Duration = 30, Video_ = F(3, 5) }, Caption = T("clip") }).Text);
        Assert.Equal("[audio Band - Song 200s]", MessageContentMapper.Map(new MessageAudio { Audio = new Audio { Title = "Song", Performer = "Band", Duration = 200, Audio_ = F(4, 5) }, Caption = T("") }).Text);
        Assert.Equal("[video note 9s]", MessageContentMapper.Map(new MessageVideoNote { VideoNote = new VideoNote { Duration = 9, Video = F(5, 5) } }).Text);
        Assert.Equal("[sticker 👍]", MessageContentMapper.Map(new MessageSticker { Sticker = new Sticker { Emoji = "👍" } }).Text);
        Assert.Equal("[location]", MessageContentMapper.Map(new MessageLocation()).Text);
    }

    [Fact]
    public void Names_the_content_kind()
    {
        Assert.Equal("text", MessageContentMapper.Kind(new MessageText { Text = T("hi") }));
        Assert.Equal("photo", MessageContentMapper.Kind(new MessagePhoto()));
        Assert.Equal("voice", MessageContentMapper.Kind(new MessageVoiceNote()));
        Assert.Equal("video_note", MessageContentMapper.Kind(new MessageVideoNote()));
        Assert.Equal("chataddmembers", MessageContentMapper.Kind(new MessageChatAddMembers()));
        Assert.Equal("empty", MessageContentMapper.Kind(null));
    }

    private static TdLib.TdApi.File R(int id, string remote) => new() { Id = id, Remote = new RemoteFile { Id = remote, UniqueId = remote + "u" } };

    [Fact]
    public void Resend_content_reuses_the_remote_file_with_the_new_caption()
    {
        var caption = T("new");
        var video = Assert.IsType<InputMessageContent.InputMessageVideo>(TdTelegramClient.ResendContent(new MessageVideo
        {
            Video = new Video { Duration = 30, Width = 1280, Height = 720, SupportsStreaming = true, Video_ = R(3, "vid") },
            Caption = T("old"),
        }, caption));
        Assert.Equal("vid", Assert.IsType<InputFile.InputFileRemote>(video.Video.Video).Id);
        Assert.Equal((30, 1280, 720, true), (video.Video.Duration, video.Video.Width, video.Video.Height, video.Video.SupportsStreaming));
        Assert.Same(caption, video.Caption);

        var photo = Assert.IsType<InputMessageContent.InputMessagePhoto>(TdTelegramClient.ResendContent(new MessagePhoto
        {
            Photo = new Photo { Sizes = [new PhotoSize { Photo = R(1, "small"), Width = 90, Height = 90 }, new PhotoSize { Photo = R(2, "big"), Width = 1280, Height = 960 }] },
        }, caption));
        Assert.Equal("big", Assert.IsType<InputFile.InputFileRemote>(photo.Photo.Photo).Id);

        var doc = Assert.IsType<InputMessageContent.InputMessageDocument>(TdTelegramClient.ResendContent(new MessageDocument { Document = new Document { Document_ = R(4, "doc") } }, caption));
        Assert.Equal("doc", Assert.IsType<InputFile.InputFileRemote>(doc.Document.Document).Id);
        Assert.IsType<InputMessageContent.InputMessageAnimation>(TdTelegramClient.ResendContent(new MessageAnimation { Animation = new Animation { Animation_ = R(5, "gif") } }, caption));
        Assert.IsType<InputMessageContent.InputMessageAudio>(TdTelegramClient.ResendContent(new MessageAudio { Audio = new Audio { Audio_ = R(6, "mp3") } }, caption));
    }

    [Fact]
    public void Resend_content_refuses_messages_without_supported_media()
    {
        Assert.Throws<TgMcp.Application.Telegram.TelegramCallException>(() => TdTelegramClient.ResendContent(new MessageText { Text = T("hi") }, T("")));
        Assert.Throws<TgMcp.Application.Telegram.TelegramCallException>(() => TdTelegramClient.ResendContent(new MessageVoiceNote { VoiceNote = new VoiceNote { Voice = R(1, "v") } }, T("")));
        Assert.Throws<TgMcp.Application.Telegram.TelegramCallException>(() => TdTelegramClient.ResendContent(new MessageVideo { Video = new Video { Video_ = new TdLib.TdApi.File { Id = 1 } } }, T("")));
    }
}
