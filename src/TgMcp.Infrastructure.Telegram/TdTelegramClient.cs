using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TgMcp.Application.Telegram;
using TgMcp.Domain;
using static TdLib.TdApi;
using static TdLib.TdApi.AuthorizationState;

namespace TgMcp.Infrastructure.Telegram;

/// <summary>
/// TDLib implementation of <see cref="ITelegramClient"/> for the MCP server. Starts TDLib lazily on the
/// first tool call, never prompts for login, and refuses to start when no session exists.
/// </summary>
public sealed class TdTelegramClient : ITelegramClient, IInboundMessageSource, IAsyncDisposable
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SendConfirmTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// TDLib keeps every user and chat it has seen in memory for the life of the client. A poller reading busy groups
    /// sees tens of thousands of senders a day, so a long-running client grows until the container limit kills it
    /// (11.5 days at 384 MB on 04.12). Restarting the client between calls frees that memory without an MCP reconnect.
    /// </summary>
    internal static readonly TimeSpan RecycleAfter = TimeSpan.FromHours(6);

    /// <summary>Most cached sender names; the cache is cleared when it grows past this.</summary>
    internal const int MaxCachedUsers = 20_000;

    private readonly TelegramOptions _o;
    private readonly TimeProvider _time;
    private readonly ILogger<TdTelegramClient> _log;
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private readonly ConcurrentDictionary<long, (TgChat Chat, DateTimeOffset At)> _chats = new();
    private readonly ConcurrentDictionary<long, (string Name, string? Username, bool IsBot)> _users = new();
    private TdSession? _session;
    private DateTimeOffset _sessionStarted;
    private long _myId;

    /// <summary>Creates the client; nothing is started until <see cref="EnsureReadyAsync"/>.</summary>
    public TdTelegramClient(IOptions<TelegramOptions> options, TimeProvider time, ILogger<TdTelegramClient> log)
    {
        ArgumentNullException.ThrowIfNull(options);
        _o = options.Value;
        _time = time;
        _log = log;
    }

    /// <summary>True while a TDLib session is open and logged in (false before the first call and after a failure).</summary>
    public bool IsReady => _session?.State is AuthorizationStateReady;

    /// <summary>True while a TDLib session is open (it holds the account's database).</summary>
    public bool IsStarted => _session is not null;

    private TdSession S => _session ?? throw new TelegramUnavailableException("Telegram session is not started");

    /// <inheritdoc />
    public async Task EnsureReadyAsync(CancellationToken ct)
    {
        if (_session?.State is AuthorizationStateReady && !RecycleDue()) return;
        await _startGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_session?.State is AuthorizationStateReady && !RecycleDue()) return;
            if (_o.Problem() is string problem) throw new TelegramUnavailableException(problem);
            if (!_o.HasSession()) throw new TelegramUnavailableException("not logged in: the owner must run `tgmcp login` first");
            if (_session is not null)
            {
                await _session.DisposeAsync().ConfigureAwait(false);
                _session = null;
                _users.Clear();
                _chats.Clear();
            }
            var session = new TdSession(_o, _time, _log);
            var state = await session.WaitSettledAsync(StartTimeout, ct).ConfigureAwait(false);
            if (session.ParametersError is string paramsError)
            {
                await session.DisposeAsync().ConfigureAwait(false);
                throw new TelegramUnavailableException(DatabaseProblem(paramsError));
            }
            if (state is not AuthorizationStateReady)
            {
                await session.DisposeAsync().ConfigureAwait(false);
                throw new TelegramUnavailableException(state is null
                    ? "TDLib did not start in time"
                    : $"not logged in ({state.GetType().Name}): the owner must run `tgmcp login`");
            }
            _session = session;
            _sessionStarted = _time.GetUtcNow();
            var me = await session.CallAsync(new GetMe(), ct).ConfigureAwait(false);
            _myId = me.Id;
        }
        finally
        {
            _startGate.Release();
        }
    }

    private bool RecycleDue() => _time.GetUtcNow() - _sessionStarted >= RecycleAfter;

    /// <inheritdoc />
    public async Task<IReadOnlyList<long>> GetChatIdsAsync(int limit, CancellationToken ct)
    {
        try
        {
            await S.CallAsync(new LoadChats { ChatList = new ChatList.ChatListMain(), Limit = limit }, ct).ConfigureAwait(false);
        }
        catch (TelegramCallException e) when (e.Code == 404)
        {
            // All chats are already loaded.
        }
        var chats = await S.CallAsync(new GetChats { ChatList = new ChatList.ChatListMain(), Limit = limit }, ct).ConfigureAwait(false);
        return chats.ChatIds ?? [];
    }

    /// <inheritdoc />
    public async Task<TgChat> GetChatAsync(long chatId, CancellationToken ct)
    {
        if (_chats.TryGetValue(chatId, out var hit) && _time.GetUtcNow() - hit.At < CacheTtl) return hit.Chat;
        var chat = await S.CallAsync(new GetChat { ChatId = chatId }, ct).ConfigureAwait(false);
        var result = await MapChat(chat, ct).ConfigureAwait(false);
        _chats[chatId] = (result, _time.GetUtcNow());
        return result;
    }

    /// <inheritdoc />
    public async Task<TgChat?> SearchPublicChatAsync(string username, CancellationToken ct)
    {
        try
        {
            var chat = await S.CallAsync(new SearchPublicChat { Username = username }, ct).ConfigureAwait(false);
            return await MapChat(chat, ct).ConfigureAwait(false);
        }
        catch (TelegramCallException e) when (e.Code == 400)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TgMessage>> GetChatHistoryAsync(long chatId, long fromMessageId, int limit, CancellationToken ct)
    {
        var r = await S.CallAsync(new GetChatHistory
        {
            ChatId = chatId, FromMessageId = fromMessageId, Offset = 0, Limit = limit, OnlyLocal = false,
        }, ct).ConfigureAwait(false);
        return await MapAll(r.Messages_, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TgMessage>> GetTopicHistoryAsync(long chatId, int topicId, long fromMessageId, int limit, CancellationToken ct)
    {
        var r = await S.CallAsync(new GetForumTopicHistory
        {
            ChatId = chatId, ForumTopicId = topicId, FromMessageId = fromMessageId, Offset = 0, Limit = limit,
        }, ct).ConfigureAwait(false);
        return await MapAll(r.Messages_, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<TgMessage?> GetMessageAsync(long chatId, long messageId, CancellationToken ct)
    {
        try
        {
            var m = await S.CallAsync(new GetMessage { ChatId = chatId, MessageId = messageId }, ct).ConfigureAwait(false);
            return await MapMessage(m, ct).ConfigureAwait(false);
        }
        catch (TelegramCallException e) when (e.Code == 404)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TgMessage>> SearchChatMessagesAsync(long chatId, string query, long fromMessageId, int limit, CancellationToken ct)
    {
        var r = await S.CallAsync(new SearchChatMessages
        {
            ChatId = chatId, Query = query, FromMessageId = fromMessageId, Offset = 0, Limit = limit,
        }, ct).ConfigureAwait(false);
        return await MapAll(r.Messages, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<TgPage> SearchMessagesAsync(string query, string offset, int limit, CancellationToken ct)
    {
        var r = await S.CallAsync(new SearchMessages
        {
            ChatList = null, Query = query, Offset = offset, Limit = limit, MinDate = 0, MaxDate = 0,
        }, ct).ConfigureAwait(false);
        return new TgPage(await MapAll(r.Messages, ct).ConfigureAwait(false), r.NextOffset ?? "");
    }

    /// <inheritdoc />
    public async Task<TgFile> DownloadFileAsync(int fileId, CancellationToken ct)
    {
        var f = await S.CallAsync(new DownloadFile { FileId = fileId, Priority = 1, Offset = 0, Limit = 0, Synchronous = true },
            ct, _o.DownloadTimeout).ConfigureAwait(false);
        return new TgFile(f.Id, f.Size > 0 ? f.Size : f.Local?.DownloadedSize ?? 0, f.Local?.Path, f.Local?.IsDownloadingCompleted == true);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, IReadOnlySet<long>>> GetFolderChatsAsync(CancellationToken ct)
    {
        var folders = S.Folders ?? throw new TelegramUnavailableException("chat folder list not received from Telegram yet");
        var result = new Dictionary<string, IReadOnlySet<long>>(StringComparer.Ordinal);
        foreach (var f in folders)
        {
            var list = new ChatList.ChatListFolder { ChatFolderId = f.Id };
            for (var i = 0; i < 50; i++)
            {
                try
                {
                    await S.CallAsync(new LoadChats { ChatList = list, Limit = 100 }, ct).ConfigureAwait(false);
                }
                catch (TelegramCallException e) when (e.Code == 404)
                {
                    break; // fully loaded
                }
            }
            var chats = await S.CallAsync(new GetChats { ChatList = list, Limit = 100_000 }, ct).ConfigureAwait(false);
            var title = f.Name?.Text?.Text ?? "";
            var ids = result.TryGetValue(title, out var existing) ? new HashSet<long>(existing) : [];
            ids.UnionWith(chats.ChatIds ?? []);
            result[title] = ids;
        }
        return result;
    }

    /// <summary>Turns a TDLib parameters error into an owner-facing explanation.</summary>
    public static string DatabaseProblem(string tdError) =>
        tdError.Contains("lock", StringComparison.OrdinalIgnoreCase) || tdError.Contains("already in use", StringComparison.OrdinalIgnoreCase)
            ? "the TDLib database is in use by another tgmcp process for this data directory (only one may run at a time: stop or disconnect the MCP server before `tgmcp login` / `tgmcp approve`, or the other way round)"
            : $"TDLib could not open its database: {tdError}";

    /// <inheritdoc />
    public async Task<TgReactionOptions> GetReactionOptionsAsync(long chatId, long messageId, CancellationToken ct)
    {
        var available = await S.CallAsync(new GetMessageAvailableReactions { ChatId = chatId, MessageId = messageId, RowSize = 8 }, ct).ConfigureAwait(false);
        var all = (available.TopReactions ?? []).Concat(available.RecentReactions ?? []).Concat(available.PopularReactions ?? [])
            .Where(r => r.Type is ReactionType.ReactionTypeEmoji).ToList();
        string E(AvailableReaction r) => ((ReactionType.ReactionTypeEmoji)r.Type).Emoji;
        var free = all.Where(r => !r.NeedsPremium).Select(E).Distinct().ToList();
        var premium = all.Where(r => r.NeedsPremium).Select(E).Except(free).Distinct().ToList();
        var message = await S.CallAsync(new GetMessage { ChatId = chatId, MessageId = messageId }, ct).ConfigureAwait(false);
        var chosen = (message.InteractionInfo?.Reactions?.Reactions ?? [])
            .Where(r => r.IsChosen && r.Type is ReactionType.ReactionTypeEmoji)
            .Select(r => ((ReactionType.ReactionTypeEmoji)r.Type).Emoji).ToList();
        var unavailable = available.UnavailabilityReason?.GetType().Name;
        return new TgReactionOptions(free, premium, chosen, unavailable);
    }

    /// <inheritdoc />
    public Task AddReactionAsync(long chatId, long messageId, string emoji, CancellationToken ct) =>
        S.CallAsync(new AddMessageReaction
        {
            ChatId = chatId, MessageId = messageId, ReactionType = new ReactionType.ReactionTypeEmoji { Emoji = emoji },
            IsBig = false, UpdateRecentReactions = false,
        }, ct);

    /// <inheritdoc />
    public Task RemoveReactionAsync(long chatId, long messageId, string emoji, CancellationToken ct) =>
        S.CallAsync(new RemoveMessageReaction
        {
            ChatId = chatId, MessageId = messageId, ReactionType = new ReactionType.ReactionTypeEmoji { Emoji = emoji },
        }, ct);

    /// <inheritdoc />
    public async Task<TgMessageProperties> GetMessagePropertiesAsync(long chatId, long messageId, CancellationToken ct)
    {
        var p = await S.CallAsync(new GetMessageProperties { ChatId = chatId, MessageId = messageId }, ct).ConfigureAwait(false);
        return new TgMessageProperties(p.CanBeForwarded, p.CanBeEdited, p.CanBeDeletedForAllUsers, p.CanBeDeletedOnlyForSelf);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<long>> ForwardMessagesAsync(long fromChatId, IReadOnlyList<long> messageIds, long toChatId, int? toTopicId, bool sendCopy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        var result = await S.CallAsync(new ForwardMessages
        {
            ChatId = toChatId,
            TopicId = toTopicId is int t ? new MessageTopic.MessageTopicForum { ForumTopicId = t } : null,
            FromChatId = fromChatId,
            MessageIds = [.. messageIds],
            Options = new MessageSendOptions(),
            SendCopy = sendCopy,
            RemoveCaption = false,
        }, ct).ConfigureAwait(false);
        var ids = new List<long>();
        foreach (var temp in result.Messages_ ?? [])
        {
            if (temp is null) throw new TelegramCallException(400, "a message could not be forwarded");
            ids.Add((await S.ConfirmAsync(temp, SendConfirmTimeout, ct).ConfigureAwait(false)).Id);
        }
        return ids;
    }

    /// <inheritdoc />
    public async Task<string> SummarizeMessageAsync(long chatId, long messageId, string? translateTo, CancellationToken ct) =>
        (await S.CallAsync(new SummarizeMessage
        {
            ChatId = chatId, MessageId = messageId, TranslateToLanguageCode = translateTo ?? "", Tone = "",
        }, ct).ConfigureAwait(false)).Text ?? "";

    /// <inheritdoc />
    public async Task<string> TranslateMessageAsync(long chatId, long messageId, string toLanguage, CancellationToken ct) =>
        (await S.CallAsync(new TranslateMessageText { ChatId = chatId, MessageId = messageId, ToLanguageCode = toLanguage, Tone = "" }, ct)
            .ConfigureAwait(false)).Text ?? "";

    /// <inheritdoc />
    public async Task<TgPhoneChat?> ResolvePhoneAsync(string e164, string contactName, CancellationToken ct)
    {
        long userId = 0;
        var imported = false;
        try
        {
            userId = (await S.CallAsync(new SearchUserByPhoneNumber { PhoneNumber = e164, OnlyLocal = true }, ct).ConfigureAwait(false)).Id;
        }
        catch (TelegramCallException e) when (e.Code == 404 || e.Code == 400)
        {
            // not known locally
        }
        if (userId == 0)
        {
            var result = await S.CallAsync(new ImportContacts
            {
                Contacts = [new ImportedContact { PhoneNumber = e164, FirstName = contactName, LastName = "" }],
            }, ct).ConfigureAwait(false);
            userId = result.UserIds is [var id, ..] ? id : 0;
            imported = true;
        }
        if (userId == 0) return null;
        var chat = await S.CallAsync(new CreatePrivateChat { UserId = userId, Force = false }, ct).ConfigureAwait(false);
        return new TgPhoneChat(await MapChat(chat, ct).ConfigureAwait(false), imported);
    }

    /// <inheritdoc />
    public Task EditMessageTextAsync(long chatId, long messageId, string text, CancellationToken ct) =>
        S.CallAsync(new EditMessageText
        {
            ChatId = chatId,
            MessageId = messageId,
            InputMessageContent = new InputMessageContent.InputMessageText
            {
                Text = new FormattedText { Text = text, Entities = [] },
                LinkPreviewOptions = new LinkPreviewOptions { IsDisabled = true },
                ClearDraft = false,
            },
        }, ct);

    /// <inheritdoc />
    public Task DeleteMessagesAsync(long chatId, IReadOnlyList<long> messageIds, bool forEveryone, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        return S.CallAsync(new DeleteMessages { ChatId = chatId, MessageIds = [.. messageIds], Revoke = forEveryone }, ct);
    }

    /// <inheritdoc />
    public async Task<long?> MarkReadAsync(long chatId, long? upToMessageId, CancellationToken ct)
    {
        var upTo = upToMessageId;
        if (upTo is null)
        {
            var chat = await S.CallAsync(new GetChat { ChatId = chatId }, ct).ConfigureAwait(false);
            upTo = chat.LastMessage?.Id;
        }
        if (upTo is long id)
        {
            await S.CallAsync(new ViewMessages
            {
                ChatId = chatId,
                MessageIds = [id],
                Source = new MessageSource.MessageSourceChatHistory(),
                ForceRead = true,
            }, ct).ConfigureAwait(false);
        }
        if (upToMessageId is null)
        {
            await S.CallAsync(new ReadAllChatMentions { ChatId = chatId }, ct).ConfigureAwait(false);
            await S.CallAsync(new ReadAllChatReactions { ChatId = chatId }, ct).ConfigureAwait(false);
        }
        return upTo;
    }

    /// <inheritdoc />
    public async Task<TgChatPreview> PreviewJoinAsync(JoinTarget target, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Kind == JoinTargetKind.Invite)
        {
            var info = await S.CallAsync(new CheckChatInviteLink { InviteLink = target.Canonical }, ct).ConfigureAwait(false);
            var (type, kind) = info.Type switch
            {
                InviteLinkChatType.InviteLinkChatTypeChannel => ("channel", ChatKind.Channel),
                InviteLinkChatType.InviteLinkChatTypeSupergroup => ("supergroup", ChatKind.Group),
                _ => ("group", ChatKind.Group),
            };
            long? id = info.ChatId != 0 ? info.ChatId : null;
            var member = false;
            if (id is long known)
            {
                try
                {
                    member = await IsMemberAsync(await S.CallAsync(new GetChat { ChatId = known }, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                }
                catch (TelegramCallException)
                {
                    member = false;
                }
            }
            return new TgChatPreview(id, info.Title ?? "", type, kind, [], info.MemberCount, info.CreatesJoinRequest, member);
        }

        Chat chat;
        try
        {
            chat = await S.CallAsync(new SearchPublicChat { Username = target.Value }, ct).ConfigureAwait(false);
        }
        catch (TelegramCallException e) when (e.Code == 400)
        {
            throw new ArgumentException("no public chat with that username", nameof(target));
        }
        var mapped = await MapChat(chat, ct).ConfigureAwait(false);
        if (chat.Type is ChatType.ChatTypeSupergroup sg)
        {
            var g = await S.CallAsync(new GetSupergroup { SupergroupId = sg.SupergroupId }, ct).ConfigureAwait(false);
            return new TgChatPreview(chat.Id, mapped.Title, sg.IsChannel ? "channel" : "supergroup", mapped.Kind, mapped.Usernames,
                g.MemberCount, g.JoinByRequest, IsMember(g.Status));
        }
        var other = mapped.Kind == ChatKind.Bot ? "bot" : mapped.Kind == ChatKind.Private ? "private" : "group";
        return new TgChatPreview(chat.Id, mapped.Title, other, mapped.Kind, mapped.Usernames, 0, false, false);
    }

    /// <inheritdoc />
    public async Task<TgJoinResult> JoinAsync(JoinTarget target, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        long? knownId = null;
        var title = "";
        ChatJoinResult result;
        try
        {
            if (target.Kind == JoinTargetKind.Invite)
            {
                result = await S.CallAsync(new JoinChatByInviteLink { InviteLink = target.Canonical }, ct).ConfigureAwait(false);
            }
            else
            {
                var pub = await S.CallAsync(new SearchPublicChat { Username = target.Value }, ct).ConfigureAwait(false);
                knownId = pub.Id;
                title = pub.Title ?? "";
                result = await S.CallAsync(new JoinChat { ChatId = pub.Id }, ct).ConfigureAwait(false);
            }
        }
        catch (TelegramCallException e) when (e.TdMessage.Contains("INVITE_REQUEST_SENT", StringComparison.OrdinalIgnoreCase))
        {
            return new TgJoinResult("requested", knownId, title);
        }
        switch (result)
        {
            case ChatJoinResult.ChatJoinResultSuccess ok:
                if (title.Length == 0)
                {
                    try
                    {
                        title = (await S.CallAsync(new GetChat { ChatId = ok.ChatId }, ct).ConfigureAwait(false)).Title ?? "";
                    }
                    catch (TelegramCallException)
                    {
                        // title is optional
                    }
                }
                return new TgJoinResult("joined", ok.ChatId, title);
            case ChatJoinResult.ChatJoinResultRequestSent:
                return new TgJoinResult("requested", knownId, title);
            case ChatJoinResult.ChatJoinResultGuardBotApprovalRequired:
                throw new TelegramCallException(403, "this chat requires approval from a guard bot (Web App); join it manually in Telegram");
            case ChatJoinResult.ChatJoinResultDeclined:
                throw new TelegramCallException(403, "the join was declined by the chat's guard bot");
            default:
                return new TgJoinResult("joined", knownId, title);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TgPublicChat>> SearchPublicChatsAsync(string query, int limit, CancellationToken ct)
    {
        var found = await S.CallAsync(new SearchPublicChats { Query = query, TypeFilter = null }, ct).ConfigureAwait(false);
        var list = new List<TgPublicChat>();
        foreach (var id in (found.ChatIds ?? []).Take(limit))
        {
            try
            {
                list.Add(await DescribePublicAsync(await S.CallAsync(new GetChat { ChatId = id }, ct).ConfigureAwait(false), ct).ConfigureAwait(false));
            }
            catch (TelegramCallException e) when (e.Code is 400 or 404)
            {
                // skip chats that cannot be described
            }
        }
        return list;
    }

    /// <inheritdoc />
    public async Task<TgPublicChat?> FindPublicChatAsync(string username, CancellationToken ct)
    {
        Chat chat;
        try
        {
            chat = await S.CallAsync(new SearchPublicChat { Username = username }, ct).ConfigureAwait(false);
        }
        catch (TelegramCallException e) when (e.Code == 400)
        {
            return null;
        }
        return await DescribePublicAsync(chat, ct).ConfigureAwait(false);
    }

    private async Task<TgPublicChat> DescribePublicAsync(Chat chat, CancellationToken ct)
    {
        var mapped = await MapChat(chat, ct).ConfigureAwait(false);
        switch (chat.Type)
        {
            case ChatType.ChatTypeSupergroup sg:
                var g = await S.CallAsync(new GetSupergroup { SupergroupId = sg.SupergroupId }, ct).ConfigureAwait(false);
                return new TgPublicChat(chat.Id, mapped.Title, mapped.Usernames, mapped.Kind, sg.IsChannel ? "channel" : "supergroup", g.MemberCount);
            case ChatType.ChatTypeBasicGroup bg:
                var b = await S.CallAsync(new GetBasicGroup { BasicGroupId = bg.BasicGroupId }, ct).ConfigureAwait(false);
                return new TgPublicChat(chat.Id, mapped.Title, mapped.Usernames, mapped.Kind, "group", b.MemberCount);
            default:
                return new TgPublicChat(chat.Id, mapped.Title, mapped.Usernames, mapped.Kind, mapped.Kind == ChatKind.Bot ? "bot" : "private", 0);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TgDirectoryChat>> ScanGroupsAsync(int maxChats, CancellationToken ct)
    {
        var result = new List<TgDirectoryChat>();
        var seen = new HashSet<long>();
        foreach (var (list, archived) in new (ChatList List, bool Archived)[] { (new ChatList.ChatListMain(), false), (new ChatList.ChatListArchive(), true) })
        {
            // Each list gets the whole budget: private chats in the main list must not use up the archive's share.
            var left = maxChats;
            for (var i = 0; i < 200; i++)
            {
                try
                {
                    await S.CallAsync(new LoadChats { ChatList = list, Limit = Math.Min(100, left) }, ct).ConfigureAwait(false);
                }
                catch (TelegramCallException e) when (e.Code == 404)
                {
                    break; // fully loaded
                }
                var loaded = await S.CallAsync(new GetChats { ChatList = list, Limit = left }, ct).ConfigureAwait(false);
                if ((loaded.ChatIds?.Length ?? 0) >= left) break;
            }
            var ids = await S.CallAsync(new GetChats { ChatList = list, Limit = left }, ct).ConfigureAwait(false);
            foreach (var id in ids.ChatIds ?? [])
            {
                if (!seen.Add(id)) continue;
                try
                {
                    var chat = await S.CallAsync(new GetChat { ChatId = id }, ct).ConfigureAwait(false);
                    if (await DescribeGroupAsync(chat, archived, ct).ConfigureAwait(false) is { } entry) result.Add(entry);
                }
                catch (TelegramCallException e) when (e.Code is 400 or 404)
                {
                    // skip chats that cannot be described
                }
            }
        }
        return result;
    }

    private async Task<TgDirectoryChat?> DescribeGroupAsync(Chat chat, bool archived, CancellationToken ct)
    {
        var memberCan = chat.Permissions?.CanInviteUsers == true;
        switch (chat.Type)
        {
            case ChatType.ChatTypeSupergroup sg:
                var g = await S.CallAsync(new GetSupergroup { SupergroupId = sg.SupergroupId }, ct).ConfigureAwait(false);
                return new TgDirectoryChat(chat.Id, chat.Title ?? "", Usernames(g.Usernames), sg.IsChannel ? ChatKind.Channel : ChatKind.Group,
                    sg.IsChannel ? "channel" : "supergroup", g.MemberCount, archived, CanInvite(g.Status, memberCan && !sg.IsChannel), IsInviteAdmin(g.Status));
            case ChatType.ChatTypeBasicGroup bg:
                var b = await S.CallAsync(new GetBasicGroup { BasicGroupId = bg.BasicGroupId }, ct).ConfigureAwait(false);
                if (!b.IsActive) return null; // upgraded to a supergroup, which is listed itself
                return new TgDirectoryChat(chat.Id, chat.Title ?? "", [], ChatKind.Group, "group", b.MemberCount, archived, CanInvite(b.Status, memberCan), IsInviteAdmin(b.Status));
            default:
                return null;
        }
    }

    /// <summary>Creator, admin with can_invite_users, or a member when the chat's permissions let members invite.</summary>
    private static bool CanInvite(ChatMemberStatus? status, bool membersMayInvite) => status switch
    {
        ChatMemberStatus.ChatMemberStatusCreator c => c.IsMember,
        ChatMemberStatus.ChatMemberStatusAdministrator a => a.Rights?.CanInviteUsers == true,
        ChatMemberStatus.ChatMemberStatusMember => membersMayInvite,
        ChatMemberStatus.ChatMemberStatusRestricted r => r.IsMember && membersMayInvite && r.Permissions?.CanInviteUsers == true,
        _ => false,
    };

    /// <summary>Creator or an admin with can_invite_users: may create invite links.</summary>
    private static bool IsInviteAdmin(ChatMemberStatus? status) => status switch
    {
        ChatMemberStatus.ChatMemberStatusCreator c => c.IsMember,
        ChatMemberStatus.ChatMemberStatusAdministrator a => a.Rights?.CanInviteUsers == true,
        _ => false,
    };

    /// <inheritdoc />
    public async Task<int> CreateChatFolderAsync(string name, IReadOnlyList<long> chatIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(chatIds);
        var info = await S.CallAsync(new CreateChatFolder
        {
            Folder = new ChatFolder
            {
                Name = new ChatFolderName { Text = new FormattedText { Text = name, Entities = [] }, AnimateCustomEmoji = false },
                IncludedChatIds = [.. chatIds],
                PinnedChatIds = [],
                ExcludedChatIds = [],
                IsShareable = false,
                ColorId = -1,
            },
        }, ct).ConfigureAwait(false);
        return info.Id;
    }

    /// <inheritdoc />
    public async Task<(int FolderId, int Added)> AddToLocalFolderAsync(string name, IReadOnlyList<long> chatIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(chatIds);
        var folders = S.Folders ?? throw new TelegramUnavailableException("chat folder list not received from Telegram yet");
        var existing = folders.FirstOrDefault(f => string.Equals(f.Name?.Text?.Text, name, StringComparison.Ordinal));
        if (existing is null) return (await CreateChatFolderAsync(name, chatIds, ct).ConfigureAwait(false), chatIds.Count);
        var folder = await S.CallAsync(new GetChatFolder { ChatFolderId = existing.Id }, ct).ConfigureAwait(false);
        var included = (folder.IncludedChatIds ?? []).ToList();
        var known = included.Concat(folder.PinnedChatIds ?? []).ToHashSet();
        var fresh = chatIds.Where(known.Add).ToList();
        if (fresh.Count == 0) return (existing.Id, 0);
        folder.IncludedChatIds = [.. included, .. fresh];
        folder.ExcludedChatIds = [.. (folder.ExcludedChatIds ?? []).Where(x => !fresh.Contains(x))];
        await S.CallAsync(new EditChatFolder { ChatFolderId = existing.Id, Folder = folder }, ct).ConfigureAwait(false);
        return (existing.Id, fresh.Count);
    }

    /// <inheritdoc />
    public async Task<TgLocalFolder?> FindLocalFolderAsync(string name, CancellationToken ct)
    {
        var folders = S.Folders ?? throw new TelegramUnavailableException("chat folder list not received from Telegram yet");
        var existing = folders.FirstOrDefault(f => string.Equals(f.Name?.Text?.Text, name, StringComparison.Ordinal));
        if (existing is null) return null;
        var folder = await S.CallAsync(new GetChatFolder { ChatFolderId = existing.Id }, ct).ConfigureAwait(false);
        return new TgLocalFolder(existing.Id, folder.IncludedChatIds ?? [], folder.PinnedChatIds ?? []);
    }

    /// <inheritdoc />
    public async Task ArchiveChatAsync(long chatId, CancellationToken ct)
    {
        await S.CallAsync(new AddChatToList { ChatId = chatId, ChatList = new ChatList.ChatListArchive() }, ct).ConfigureAwait(false);
        await Task.Delay(BulkPause, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task MuteChatAsync(long chatId, CancellationToken ct)
    {
        var chat = await S.CallAsync(new GetChat { ChatId = chatId }, ct).ConfigureAwait(false);
        var settings = chat.NotificationSettings ?? throw new TelegramCallException(500, "chat has no notification settings");
        if (!settings.UseDefaultMuteFor && settings.MuteFor > MutedForGood / 2) return; // already muted for good
        settings.UseDefaultMuteFor = false;
        settings.MuteFor = MutedForGood;
        await S.CallAsync(new SetChatNotificationSettings { ChatId = chatId, NotificationSettings = settings }, ct).ConfigureAwait(false);
        await Task.Delay(BulkPause, ct).ConfigureAwait(false);
    }

    /// <summary>Pause after each per-chat call of a bulk action (archive, mute) so a list of chats does not hit flood limits.</summary>
    private static readonly TimeSpan BulkPause = TimeSpan.FromMilliseconds(300);

    /// <summary>mute_for value Telegram treats as "forever" (about 10 years, in seconds).</summary>
    private const int MutedForGood = 10 * 366 * 24 * 3600;

    /// <inheritdoc />
    public async Task<IReadOnlyList<long>> GetChatsForFolderLinkAsync(int folderId, CancellationToken ct) =>
        (await S.CallAsync(new GetChatsForChatFolderInviteLink { ChatFolderId = folderId }, ct).ConfigureAwait(false)).ChatIds ?? [];

    /// <inheritdoc />
    public async Task<string> CreateFolderLinkAsync(int folderId, IReadOnlyList<long> chatIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(chatIds);
        // A folder made by createChatFolder reaches the server asynchronously; until then the link call fails with
        // FILTER_ID_INVALID. Retry for about 15 seconds before giving up.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var link = await S.CallAsync(new CreateChatFolderInviteLink { ChatFolderId = folderId, Name = "", ChatIds = [.. chatIds] }, ct).ConfigureAwait(false);
                return link.InviteLink ?? "";
            }
            catch (TelegramCallException e) when (attempt < 6 && e.Message.Contains("FILTER_ID_INVALID", StringComparison.Ordinal))
            {
                await Task.Delay(TimeSpan.FromSeconds(1 + attempt), ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public Task DeleteChatFolderAsync(int folderId, CancellationToken ct) =>
        S.CallAsync(new DeleteChatFolder { ChatFolderId = folderId, LeaveChatIds = [] }, ct);

    /// <inheritdoc />
    public async Task<TgFolderPreview> CheckFolderLinkAsync(FolderLink link, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(link);
        var info = await S.CallAsync(new CheckChatFolderInviteLink { InviteLink = link.Canonical }, ct).ConfigureAwait(false);
        return new TgFolderPreview(info.ChatFolderInfo?.Name?.Text?.Text ?? "", info.ChatFolderInfo?.Id is int id && id != 0,
            info.MissingChatIds ?? [], info.AddedChatIds ?? []);
    }

    /// <inheritdoc />
    public Task AddFolderByLinkAsync(FolderLink link, IReadOnlyList<long> chatIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(link);
        ArgumentNullException.ThrowIfNull(chatIds);
        return S.CallAsync(new AddChatFolderByInviteLink { InviteLink = link.Canonical, ChatIds = [.. chatIds] }, ct);
    }

    /// <inheritdoc />
    public async Task<TgUser?> GetUserAsync(long userId, CancellationToken ct)
    {
        try
        {
            return MapUser(await S.CallAsync(new GetUser { UserId = userId }, ct).ConfigureAwait(false));
        }
        catch (TelegramCallException e) when (e.Code is 400 or 404)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<TgUser?> FindUserAsync(string username, CancellationToken ct)
    {
        Chat chat;
        try
        {
            chat = await S.CallAsync(new SearchPublicChat { Username = username }, ct).ConfigureAwait(false);
        }
        catch (TelegramCallException e) when (e.Code == 400)
        {
            return null;
        }
        return chat.Type is ChatType.ChatTypePrivate p ? await GetUserAsync(p.UserId, ct).ConfigureAwait(false) : null;
    }

    private static TgUser MapUser(User user)
    {
        var name = $"{user.FirstName} {user.LastName}".Trim();
        return new TgUser(user.Id, name.Length > 0 ? name : $"user {user.Id}", user.Usernames?.ActiveUsernames is [var first, ..] ? first : null,
            user.Type is UserType.UserTypeBot);
    }

    /// <inheritdoc />
    public async Task AddChatMemberAsync(long chatId, long userId, CancellationToken ct)
    {
        var failed = await S.CallAsync(new AddChatMember { ChatId = chatId, UserId = userId, ForwardLimit = 0 }, ct).ConfigureAwait(false);
        if (failed.FailedToAddMembers_ is [var f, ..])
        {
            throw new TelegramCallException(403, f.PremiumRequiredToSendMessages
                ? "USER_PRIVACY_RESTRICTED: the user accepts invitations only from Telegram Premium users"
                : "USER_PRIVACY_RESTRICTED: the user's privacy settings do not allow adding them; send them an invite link instead");
        }
    }

    private async Task<bool> IsMemberAsync(Chat chat, CancellationToken ct)
    {
        switch (chat.Type)
        {
            case ChatType.ChatTypeSupergroup sg:
                return IsMember((await S.CallAsync(new GetSupergroup { SupergroupId = sg.SupergroupId }, ct).ConfigureAwait(false)).Status);
            case ChatType.ChatTypeBasicGroup bg:
                return IsMember((await S.CallAsync(new GetBasicGroup { BasicGroupId = bg.BasicGroupId }, ct).ConfigureAwait(false)).Status);
            default:
                return false;
        }
    }

    private static bool IsMember(ChatMemberStatus? status) => status is ChatMemberStatus.ChatMemberStatusMember
        or ChatMemberStatus.ChatMemberStatusAdministrator or ChatMemberStatus.ChatMemberStatusCreator
        or ChatMemberStatus.ChatMemberStatusRestricted { IsMember: true };

    /// <inheritdoc />
    public async Task<TgSent> SendMessageAsync(OutgoingMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        var request = new SendMessage
        {
            ChatId = message.ChatId,
            TopicId = message.TopicId is int t ? new MessageTopic.MessageTopicForum { ForumTopicId = t } : null,
            ReplyTo = message.ReplyToMessageId > 0 ? new InputMessageReplyTo.InputMessageReplyToMessage { MessageId = message.ReplyToMessageId } : null,
            Options = new MessageSendOptions { DisableNotification = message.DisableNotification },
            InputMessageContent = new InputMessageContent.InputMessageText
            {
                Text = new FormattedText { Text = message.Text, Entities = [] },
                LinkPreviewOptions = new LinkPreviewOptions { IsDisabled = true },
                ClearDraft = false,
            },
        };
        var sent = await S.SendAndConfirmAsync(request, SendConfirmTimeout, ct).ConfigureAwait(false);
        return new TgSent(sent.ChatId, sent.Id, DateTimeOffset.FromUnixTimeSeconds(sent.Date));
    }

    /// <inheritdoc />
    public async Task<TgSent> SendMediaAsync(OutgoingMedia media, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(media);
        var source = await S.CallAsync(new GetMessage { ChatId = media.FromChatId, MessageId = media.FromMessageId }, ct).ConfigureAwait(false);
        var request = new SendMessage
        {
            ChatId = media.ChatId,
            TopicId = media.TopicId is int t ? new MessageTopic.MessageTopicForum { ForumTopicId = t } : null,
            Options = new MessageSendOptions { DisableNotification = media.DisableNotification },
            InputMessageContent = ResendContent(source.Content, new FormattedText { Text = media.Caption, Entities = [] }),
        };
        var sent = await S.SendAndConfirmAsync(request, SendConfirmTimeout, ct).ConfigureAwait(false);
        return new TgSent(sent.ChatId, sent.Id, DateTimeOffset.FromUnixTimeSeconds(sent.Date));
    }

    /// <summary>The inputMessage* that sends the media of <paramref name="content"/> again by remote file id.</summary>
    public static InputMessageContent ResendContent(MessageContent? content, FormattedText caption) => content switch
    {
        MessageContent.MessageVideo { Video: { } v } => new InputMessageContent.InputMessageVideo
        {
            Video = new InputVideo
            {
                Video = Remote(v.Video_),
                Duration = v.Duration,
                Width = v.Width,
                Height = v.Height,
                SupportsStreaming = v.SupportsStreaming,
                AddedStickerFileIds = [],
            },
            Caption = caption,
        },
        MessageContent.MessagePhoto { Photo.Sizes: [_, ..] sizes } => Photo(sizes.OrderByDescending(s => (long)s.Width * s.Height).First(), caption),
        MessageContent.MessageDocument { Document: { } d } => new InputMessageContent.InputMessageDocument
        {
            Document = new InputDocument { Document = Remote(d.Document_), DisableContentTypeDetection = true },
            Caption = caption,
        },
        MessageContent.MessageAnimation { Animation: { } a } => new InputMessageContent.InputMessageAnimation
        {
            Animation = new InputAnimation
            {
                Animation = Remote(a.Animation_),
                Duration = a.Duration,
                Width = a.Width,
                Height = a.Height,
                AddedStickerFileIds = [],
            },
            Caption = caption,
        },
        MessageContent.MessageAudio { Audio: { } au } => new InputMessageContent.InputMessageAudio
        {
            Audio = new InputAudio { Audio = Remote(au.Audio_), Duration = au.Duration, Title = au.Title ?? "", Performer = au.Performer ?? "" },
            Caption = caption,
        },
        _ => throw new TelegramCallException(400, "the source message has no video, photo, document, animation or audio to send"),
    };

    private static InputMessageContent.InputMessagePhoto Photo(PhotoSize size, FormattedText caption) => new()
    {
        Photo = new InputPhoto { Photo = Remote(size.Photo), Width = size.Width, Height = size.Height, AddedStickerFileIds = [] },
        Caption = caption,
    };

    private static InputFile.InputFileRemote Remote(TdLib.TdApi.File? file) =>
        file?.Remote?.Id is { Length: > 0 } id
            ? new InputFile.InputFileRemote { Id = id }
            : throw new TelegramCallException(400, "the source file has no remote id (not uploaded to Telegram yet)");

    /// <inheritdoc />
    public Task PinMessageAsync(long chatId, long messageId, bool disableNotification, CancellationToken ct) =>
        S.CallAsync(new PinChatMessage { ChatId = chatId, MessageId = messageId, DisableNotification = disableNotification, OnlyForSelf = false }, ct);

    /// <inheritdoc />
    public async Task<TgMe> GetMeAsync(CancellationToken ct)
    {
        var me = await S.CallAsync(new GetMe(), ct).ConfigureAwait(false);
        return new TgMe(me.Id, me.FirstName ?? "", me.LastName ?? "", me.Usernames?.ActiveUsernames is [var first, ..] ? first : null);
    }

    private async Task<TgChat> MapChat(Chat chat, CancellationToken ct)
    {
        switch (chat.Type)
        {
            case ChatType.ChatTypePrivate p:
                {
                    var user = await S.CallAsync(new GetUser { UserId = p.UserId }, ct).ConfigureAwait(false);
                    var kind = user.Type is UserType.UserTypeBot ? ChatKind.Bot : ChatKind.Private;
                    return new TgChat(chat.Id, chat.Title ?? "", Usernames(user.Usernames), kind);
                }
            case ChatType.ChatTypeSecret s:
                {
                    var user = await S.CallAsync(new GetUser { UserId = s.UserId }, ct).ConfigureAwait(false);
                    var kind = user.Type is UserType.UserTypeBot ? ChatKind.Bot : ChatKind.Private;
                    return new TgChat(chat.Id, chat.Title ?? "", Usernames(user.Usernames), kind, IsSecret: true);
                }
            case ChatType.ChatTypeSupergroup sg:
                {
                    var g = await S.CallAsync(new GetSupergroup { SupergroupId = sg.SupergroupId }, ct).ConfigureAwait(false);
                    return new TgChat(chat.Id, chat.Title ?? "", Usernames(g.Usernames), sg.IsChannel ? ChatKind.Channel : ChatKind.Group, g.IsForum);
                }
            default:
                return new TgChat(chat.Id, chat.Title ?? "", [], ChatKind.Group);
        }
    }

    private static string[] Usernames(Usernames? u) => u?.ActiveUsernames ?? [];

    private async Task<IReadOnlyList<TgMessage>> MapAll(Message[]? messages, CancellationToken ct)
    {
        var list = new List<TgMessage>(messages?.Length ?? 0);
        foreach (var m in messages ?? []) list.Add(await MapMessage(m, ct).ConfigureAwait(false));
        return list;
    }

    private async Task<TgMessage> MapMessage(Message m, CancellationToken ct)
    {
        var (text, media) = MessageContentMapper.Map(m.Content);
        var topic = m.TopicId is MessageTopic.MessageTopicForum f ? f.ForumTopicId : (int?)null;
        var (name, username, isBot, senderId) = await Sender(m.SenderId, ct).ConfigureAwait(false);
        var replyTo = m.ReplyTo is MessageReplyTo.MessageReplyToMessage r && (r.ChatId == 0 || r.ChatId == m.ChatId) ? r.MessageId : (long?)null;
        var display = username is null ? name : $"{name} (@{username})";
        return new TgMessage(m.ChatId, m.Id, DateTimeOffset.FromUnixTimeSeconds(m.Date), display,
            m.IsOutgoing || (m.SenderId is MessageSender.MessageSenderUser u && u.UserId == _myId), text, media, topic,
            senderId, username, isBot, replyTo, MessageContentMapper.Kind(m.Content));
    }

    private async Task<(string Name, string? Username, bool IsBot, long? Id)> Sender(MessageSender? sender, CancellationToken ct)
    {
        switch (sender)
        {
            case MessageSender.MessageSenderUser u:
                if (_users.TryGetValue(u.UserId, out var cached)) return (cached.Name, cached.Username, cached.IsBot, u.UserId);
                try
                {
                    var user = await S.CallAsync(new GetUser { UserId = u.UserId }, ct).ConfigureAwait(false);
                    var name = $"{user.FirstName} {user.LastName}".Trim();
                    var entry = (name.Length > 0 ? name : $"user {u.UserId}", user.Usernames?.ActiveUsernames is [var first, ..] ? first : null,
                        user.Type is UserType.UserTypeBot);
                    if (_users.Count >= MaxCachedUsers) _users.Clear();
                    _users[u.UserId] = entry;
                    return (entry.Item1, entry.Item2, entry.Item3, u.UserId);
                }
                catch (TelegramCallException)
                {
                    return ($"user {u.UserId}", null, false, u.UserId);
                }
            case MessageSender.MessageSenderChat c:
                try
                {
                    var chat = await GetChatAsync(c.ChatId, ct).ConfigureAwait(false);
                    return (chat.Title, chat.Usernames is [var first, ..] ? first : null, false, c.ChatId);
                }
                catch (TelegramCallException)
                {
                    return ($"chat {c.ChatId}", null, false, c.ChatId);
                }
            default:
                return ("unknown", null, false, null);
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<TgMessage> ReadInboundAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        // A recycled session completes its channel; carry on with the next one.
        while (!ct.IsCancellationRequested)
        {
            await foreach (var m in S.NewMessages.ReadAllAsync(ct).ConfigureAwait(false))
            {
                TgMessage? mapped;
                try
                {
                    mapped = await MapMessage(m, ct).ConfigureAwait(false);
                }
                catch (TelegramCallException)
                {
                    mapped = null; // skip messages that cannot be mapped
                }
                if (mapped is not null) yield return mapped;
            }
            await EnsureReadyAsync(ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_session is not null) await _session.DisposeAsync().ConfigureAwait(false);
        _startGate.Dispose();
    }
}
