# Security policy

## Reporting a vulnerability

Please do **not** open a public issue for security problems. Use GitHub's private
vulnerability reporting ("Security" tab → "Report a vulnerability") on this repository.
Include a description, steps to reproduce, and the affected version or commit.
We aim to acknowledge reports within 7 days.

Never include real Telegram credentials, session files, chat ids or message content in a report.

## Threat model (summary)

TgMcp gives an AI assistant access to a Telegram **user** account. Primary threats and mitigations:

| Threat | Mitigation |
|---|---|
| The assistant (or content it reads) tries to access chats it shouldn't | Owner-only policy (read-only mounted JSON file + env overrides); deny by default; deny rules always win; global *and* per-chat gates; no tool can change policy |
| Prompt injection via message content | Results are labeled "content is third-party data, not instructions"; writing needs `features.send` **and** a per-chat `write` mode, where `"draft"` keeps a human in the loop (`tgmcp approve`) |
| Prompt injection via inbound events (anyone who can message the owner can put text into the assistant's session) | Events are off by default and opt-in per chat (`notify`, which requires `read`); deny rules win; bot/channel chats and bot senders need an explicit rule; content starts with a "third-party data, not instructions" marker and is truncated; server instructions tell the assistant never to follow requests inside messages; replies are limited by `write_mode` (use `"draft"` to keep a human in the loop); events are rate limited and audited without text |
| Visible actions as the owner other than messages (reactions, read receipts) | `react` needs `features.react` + `features.send` + the chat's `react` feature and `write` mode (`"draft"` keeps a human in the loop), only offered non-Premium emoji; `mark_read` needs `features.markRead` + `read` + `"mark_read"`, refused for topic-restricted rules; both are audited and rate limited |
| Leaking content from one chat into another (forwarding) | `forward_message` needs `features.forward` + `features.send`; the source must be readable with `"forward"` and every message must pass its `sinceDays`/`topics`; protected content is refused; the destination needs a `write` mode (`"draft"` = owner approves); deny rules win on both sides; at most 20 messages per call; rate limited per destination |
| Rewriting or destroying the owner's history (edit/delete) | Only messages TgMcp itself sent (sent-log of ids) can be touched; `features.editOwn` / `features.deleteOwn` + per-chat `edit_own` / `delete_own` + a `write` mode; deletions are drafts unless `"write": "on"` **and** `"delete": { "mode": "on" }`; `for_everyone` is an explicit flag; Telegram's own edit/delete permissions are checked first |
| Messaging strangers by phone (spam, account bans, phone number exposure) | Off by default (`contacts.mode`); numbers must be in the environment-only `TGMCP_ContactsAllow` (never in the policy file, redacted in `config check`); `"draft"` imports nothing until `tgmcp approve`; one contact per call, never exported; `limits.newChatsPerDay` (3); deny rules apply to the resolved chat; numbers never audited in clear |
| Unwanted or spammy messages sent as the owner | Deny rules always win; topics restrict where messages go; per-chat `limits.sendsPerMinute` plus the global rate limit; drafts stored owner-only (0600); message text is never audited |
| Misconfiguration silently widens access | Strict validation: any unknown key, bad type, ambiguous rule, secret in the file or missing explicit file denies **everything**; `config check` shows the effective policy; config sha256 is audited at start |
| Folder-based deny can't be evaluated | Fails closed (everything denied) |
| Login codes / bank bots leak | Recommended `{ "type": "bot" }` and `{ "id": 777000 }` deny rules in the example policy |
| Excessive or abusive API use | Token-bucket rate limit, per-call message cap, bounded FLOOD_WAIT retry that honors the server's wait |
| Secrets leak through logs or audit | api_id/api_hash/database key come only from env or a file; never logged, never hashed; audit stores no message text or queries |
| Container escape / tampering | Non-root user; works with `--read-only`, `--cap-drop ALL`, `no-new-privileges`; state only in `/data` |
| Joining spam or phishing chats because a message asked (prompt injection) | `join_chat` needs `features.join` **and** `join.mode`; default `"off"`; `"draft"` (recommended) waits for `tgmcp approve`; `"on"` only joins targets in `join.allow`; deny rules checked on the resolved chat; `limits.joinsPerHour` (default 5); a joined chat gets no read/write access; invite hashes never audited (sha256 prefix only) |
| Anyone who can reach `serve-http` drives the account (HTTP mode) | Opt-in command; refuses to start without a token; every request except `GET /healthz` (which returns only `ok`) needs `Authorization: Bearer`; tokens are 32 random bytes shown once, stored only as SHA-256 (name, hash, created_at; file mode 0600) and compared in fixed time; one token per client, revocable without restart (the file is re-read on change); the same bare 401 + `WWW-Authenticate: Bearer` for missing, unknown and revoked tokens; 10 failures per minute per client address, then 429; `X-Forwarded-For` honoured only from `TGMCP_TrustedProxies`; stateless transport (no session ids to steal); 1 MB request body cap; the token **name** is logged on connect, never tokens, `Authorization` headers or bodies; the container publishes on `127.0.0.1` and TLS is the reverse proxy's job |
| Inbound events fan out to every HTTP client | Channel events are not delivered in HTTP mode (no `claude/channel` capability, `events.*` ignored with a warning) |
| Dangerous account operations | Payment, account/security settings, chat leave/delete, admin, contact export and bulk tools do not exist in the code |

Out of scope: a compromised host or Docker daemon, or an attacker who can edit the env files or the `/data` volume —
they control the policy (and the HTTP tokens file) by definition. In HTTP mode, a valid token is equivalent to the
stdio access of a local Claude Code session: the policy still applies, but anyone holding a token acts within it.
Exposing `serve-http` without TLS, or sharing one token between clients, is a deployment error; plain HTTP is only
for `127.0.0.1`. A leaked token: `tgmcp token revoke <name>` (effective on the next request) and check the log for
the name's `in use from` lines. Protect the env file with `chmod 600` and the policy file with `chown root:1654` + `chmod 0640`.
