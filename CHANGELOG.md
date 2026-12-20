# Changelog

All notable changes are documented here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/)
and the project uses [Semantic Versioning](https://semver.org/).

## [Unreleased]

### Added
- `serve-http` serves **several Telegram accounts** from one daemon at `/mcp/<account>`: one TDLib client and data dir
  (`/data/accounts/<name>/`) per account in one process, a manifest `/data/accounts.json`, `account
  list|add|remove|disable|enable|import` and `login --account`. `account import` copies an existing single-account data
  dir (read-only source, no new login) and turns its policy file into the permission preset `imported`.
- Tokens are bound to accounts and carry an optional expiry (`--expires 2027-01-31` = valid through that UTC day), a
  note, the last use (`http-token-usage.json`) and **their own permissions per account** in the policy schema (strictly
  validated; a new token denies everything). Every call is checked against the calling token's permissions; its limits are
  a lower cap on the account's shared budget; changes, revocation and expiry apply on the next request. `token add|list|show|revoke|expire|bind|grant`
  with presets `none`, `readonly`, `imported`.
- Admin UI at `/admin` on a separate listener (`TGMCP_AdminUrl`, default `http://127.0.0.1:8081`, `off` to disable):
  accounts with status and a TDLib login flow (phone, code, 2FA; inputs never logged or stored), disable and remove
  (typed confirmation, data moved aside), tokens (create with accounts, expiry and preset; token shown once; expiry,
  accounts, revoke, last use), per-token permissions (presets, chat picker, rule removal, JSON editor) and the audit
  log. Server-rendered, no scripts or external resources, phone-width layout. `admin set-password` (PBKDF2-SHA256) or
  `admin bootstrap-token` (one-time, 1 h); `__Host-` session cookie (HttpOnly, Secure, SameSite=Strict), CSRF tokens
  on every POST, login rate limit (5 per 15 min per client, 30 overall), strict CSP.
- **Account limits**: every Telegram-side budget (`ratePerMinute`, `sendsPerMinute` per chat, `newChatsPerDay`,
  `joinsPerHour`/`joinsPerDay`, `addsPerHour`/`addsPerDay`, `publicSearchesPerHour`) is counted per account and shared
  by all its tokens, so two tokens no longer get twice the account's budget; a token's own limits are a lower cap
  (both must have room, taken atomically). Settings in `accounts/<name>/limits.json` (import: the policy's limits;
  add: defaults), counters in `limits-state.json` survive restarts. Edit in the admin (account → Limits, CSRF, audited
  before/after) or `tgmcp account limits <name> [--set key=value,...]`.
- Admin behind a TLS reverse proxy: `X-Forwarded-Proto`/`X-Forwarded-For` honoured only from `TGMCP_TrustedProxies`
  (login limit per real client; plain http from a trusted proxy refused). README has an nginx example (`/mcp/`
  unbuffered with long timeouts, `/admin` to the admin listener, everything else 404).
- `organize_chats` `include_private` (default `false`, so existing calls behave as before): also puts private chats with
  people and bots that have a `read: true` rule into the local folder, **without** muting or archiving them (groups and
  channels in the same call still follow `archive`/`mute`). Secret chats and Saved Messages are never added. Chats
  already in the folder are skipped, existing chats are kept, and a folder that would exceed 100 chats (included +
  pinned) is refused as a whole with nothing changed instead of being split. The result lists `added` and `skipped`
  chats with a reason code; the audit record counts the private chats added. The folder-name error now says the length.
- Admin audit log `/data/admin-audit.jsonl`: admin and CLI actions, permission changes with a before/after diff, HTTP
  authentication failures; no token values, passwords, login inputs or client addresses. Tool audit records in HTTP
  mode carry the token name and the sha256 prefix of its effective policy.

### Changed
- `serve-http` (unreleased) no longer serves `/mcp` with the policy file: it is multi-account only, ignores
  `TGMCP_ConfigFile` and the `TGMCP_<Section>__<Key>` overrides, and starts without accounts or tokens (add them in the
  admin or the CLI). Import a single-account setup with `account import`.
- `serve-http`: MCP Streamable HTTP at `/mcp` (stateless) for many clients sharing one TDLib client. Named bearer
  tokens (`token add|list|revoke`; 32 random bytes shown once, SHA-256 stored in `/data/http-tokens.json`, 0600,
  re-read on change), fixed-time comparison, bare 401 + `WWW-Authenticate: Bearer`, 10 failures/min per client then
  429, `X-Forwarded-For` only from `TGMCP_TrustedProxies`, open `/healthz`. Channel events are off in this mode.
  The runtime image is now `mcr.microsoft.com/dotnet/aspnet:11.0.0-rc.3`.
- `send_media` (`features.sendMedia` + chat feature `send_media`, target `"write": "on"`): sends the video, photo,
  document, animation or audio of a readable message as a NEW message (sendMessage + inputFileRemote, new plain-text
  caption up to 1024, no "forwarded from" header). Waits for the final server id; returns a `t.me` link where there is
  one. No draft mode. Source: read, `sinceDays`/`topics`, not protected.
- `pin_message` (`features.pin` + chat feature `pin`, `"write": "on"`): pinChatMessage, silent by default. The `pin`
  feature, reserved until now, is in use. No draft mode.
- `get_me` (global `features.read`): the logged-in account's id, first name and `@username`.
- `organize_chats` (`features.folders`, `folders.mode: "on"`): puts groups/channels that have a read rule into a
  local folder (no invite link; created or extended) and by default mutes and archives them, so busy groups leave
  the main chat list. No draft mode; nothing is left, deleted or shared.
- `read_new` (read, per chat): polls 1–50 chats in one call. Per chat the messages after `after_id`, oldest
  first, capped by `limit_per_chat` with `more`/`last_id` for the next window; `after_id: 0` bootstraps with the
  newest page. Sequential, at most 5 history pages per chat (`gap` when `after_id` is further back). Denied or
  unknown chats get a per-chat `denied`/`error` entry. Compact output (truncated text, `kind` for non-text, `t.me`
  links), no media. `export: true` writes the result to `/data/exports` (0600, kept 2 days) and returns a summary.
- `search_public` (`features.searchPublic`): searches public chats, channels and people by text (`searchPublicChats`),
  exact `@username` matches first (`searchPublicChat`). Directory data only (id, title, `@username`, type, member
  count); deny-rule hits are dropped. `limits.publicSearchesPerHour` (default 20).
- `find_chats` (`features.findChats`): the owner's own groups and channels from the main **and** archive chat lists,
  optionally filtered by title/username keywords and kind, paged with `offset`/`limit` (scan capped at 2000 chats).
  Returns id, title, type, `@username`, member count, `archived`, `can_add_members` and
  `can_include_in_folder_link`, never messages. Deliberately not limited by per-chat read rules; deny rules still win.
- `add_member` (`features.addMember` + `addMember.mode` off/draft/on, `addMember.chats` allow list for `"on"`):
  adds one user (`@username` or user id) to a group or channel. Add-member drafts for `tgmcp approve` /
  `reject`; deny rules on the chat or the user win; friendly messages for `USER_PRIVACY_RESTRICTED`,
  `CHAT_ADMIN_REQUIRED`, `USER_ALREADY_PARTICIPANT` (treated as success), `PEER_FLOOD` and others.
  `limits.addsPerHour` (default 5) and `limits.addsPerDay` (default 20).
- `share_chats_as_folder` and `join_chat_folder` (`features.folders` + `folders.mode` off/draft/on): create chat
  folders of at most 100 chats with a shareable invite link each (larger inputs are split; included and excluded
  chats are reported with reasons; Telegram's folder limits are explained), and preview or join a shared folder
  (`checkChatFolderInviteLink` / `addChatFolderByInviteLink`). Folder links are never audited (hash prefix only).
- `limits.joinsPerDay` (default 20) on top of `limits.joinsPerHour`; `join_chat_folder` counts as one join.
- `tgmcp config check` shows all new keys; the CI smoke test expects 23 tools.

## [0.1.0] - 2026-10-31

First public release: a policy-gated MCP server (stdio) for a Telegram **user** account, built on TDLib and
.NET 11, shipped as a hardened Docker image.

### Policy and configuration
- JSON policy file (`TGMCP_ConfigFile`, default `/config/tgmcp.json`) with comments and trailing commas,
  camelCase keys, optional `name`/`note` labels; `TGMCP_*` environment variables override it
  (defaults < file < env). Commented template `tgmcp.example.jsonc`.
- Deny by default: master switch `enabled`, global `features.*` switches **and** per-chat grants
  (`read`, `write` off/draft/on, `features`, `sinceDays`, `topics`, `notify`); first matching chat rule
  wins, otherwise `defaults`; `deny` rules by id, username, type or chat folder always win and are opaque.
- Fail closed: unknown keys (reported by JSON path), bad types or values, ambiguous selectors, secrets or
  runtime settings in the file, a missing explicit file, unresolvable folder denies or an unwritable audit
  log deny everything. Empty arrays are valid.
- Secrets (`ApiId`, `ApiHash`, `DatabaseKey`) and `TGMCP_ContactsAllow` are environment-only.
- `tgmcp config check [file]`: effective policy, the source of every value, rule names, redacted
  sensitive values; never contacts Telegram.
- Actionable denials with ready-to-paste JSON rule snippets.
- Limits: `maxMessagesPerCall`, `ratePerMinute` (token bucket), `maxMediaMb`, `mediaRetentionDays`,
  `sendsPerMinute` (per chat), `joinsPerHour`, `newChatsPerDay`, `listChats` modes.

### Tools (17 MCP tools)
- Read: `list_chats`, `read_messages`, `read_topic`, `get_message`, `search_chat`, `search_all`
  (results from non-allowed chats dropped), `download_media` (size cap, retention, optional host path),
  `summarize_message` / `translate_message` (Telegram's AI features, usually Premium), `preview_chat`.
- Write, as the owner, with a `"draft"` mode for owner approval (except `mark_read`, which acts at once):
  `send_message` (also to allow-listed phone numbers via `contacts.mode`), `react` (offered non-Premium
  emoji only; effective mode = stricter of the chat's `write` and `react.mode`, default `"draft"`), `forward_message` (source needs read + forward, destination a write mode),
  `edit_message` / `delete_message` (only messages TgMcp sent, tracked in a sent-log; deletions are drafts
  unless `delete.mode` is `"on"`), `join_chat` (`join.mode` off/draft/on with an allow list),
  `mark_read`.
- Owner CLI: `login` (interactive, session shown as "TgMcp"), `drafts`, `approve <id>`, `reject <id>`
  for message, reaction, forward, edit, delete, join and phone-message drafts; clear error when another
  process holds the TDLib database.

### Inbound events
- With `events.enabled`, new messages from chats with `"notify": true` (requires `read`) are pushed to
  Claude Code as `notifications/claude/channel` (experimental `claude/channel` capability): untrusted-data
  marker, truncation, media descriptions, string meta incl. `write_mode`, rate limit with drop summaries,
  optional catch-up, final ids for outgoing messages. Server instructions describe the untrusted-data rules.

### Security and operations
- JSONL audit log without message text, titles, queries, invite hashes or phone numbers (hash prefixes
  only); config sha256 at start; fails closed.
- Bounded FLOOD_WAIT retry honoring Telegram's wait, per-request timeouts.
- Non-root image (uid 1654) that works with `--read-only --cap-drop ALL --security-opt no-new-privileges`.
- Release workflow: signed (cosign keyless) multi-arch images (linux/amd64, linux/arm64) on GHCR with SBOM
  and provenance.
- Opt-in integration tests against Telegram's test DC (`tests/TgMcp.IntegrationTests`, manual workflow).
- CI, Dependabot, issue forms, PR template, code of conduct, contributing guide, wiki.

[Unreleased]: https://github.com/Abdukhalil-zoda/tg-mcp/compare/v0.1.0...HEAD
[0.1.0]: https://github.com/Abdukhalil-zoda/tg-mcp/releases/tag/v0.1.0
