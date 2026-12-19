# Telegram control — setup and handover

Status: the bot and the group already exist (created 2026-11-21 through the owner's own Telegram
desktop session). Only the `/link` step is left, which the owner does from the app.

## What exists

- Bot name: **Computah Control**
- Bot username: **@computah_control_bot**
- Bot id (numeric): `9273944004`
- Group: **Computah Control** — members: the owner + the bot. Group identifier is *not* written
  down here; it is stored by the app itself when the group is linked (see below).
- Bot privacy mode: **DISABLED** (BotFather → `/setprivacy` → @computah_control_bot → Disable).
  With privacy ENABLED the bridge only sees commands (`/link`, `/status`, `/notifyAgent`), @mentions
  and replies to the bot's own messages; plain group chatter would never reach it. Disabled is the
  intended state for this feature, and `TelegramControl.OnMessage` plus the link check assume it.

An older bot, `@Xkfe24wwad1_bot`, still exists in the same BotFather chat from an earlier attempt.
It is unused; delete it or ignore it, but do not mix up its token with the one below.

## Where the token lives (never in this file, never in settings.json)

The token is kept in the **user environment variable `COMPUTAH_TELEGRAM_TOKEN`**
(`TelegramBridge.TokenEnv`, `src/Telegram.cs`). It is written by the tray menu:
**tray icon → Telegram → "Set bot token…"** (`App.TelegramMenu`, `src/App.cs`), and never stored
in `settings.json`.

The original copy is in the Telegram chat with **@BotFather** — the message
"Done! Congratulations on your new bot…" → "Use this token to access the HTTP API:".
The token format is `<bot id>:<secret>`; the bot id part must match `9273944004` above.
If the token is ever lost or leaked: BotFather → `/revoke` → @computah_control_bot, then paste the
new token in the tray menu again.

## Config fields

| Where | Field | Meaning |
| --- | --- | --- |
| user env var | `COMPUTAH_TELEGRAM_TOKEN` | the bot token (set via tray → Telegram → Set bot token…) |
| `settings.json` | `TelegramChatId` (long?) | the linked group's chat id — **written by `/link`**, do not set by hand |
| `settings.json` | `TelegramChatTitle` | display name of the linked group, for the tray status line |
| `settings.json` | `TelegramUsers` (list of long) | numeric Telegram user ids allowed to answer decisions |

`settings.json` sits next to `Computah.exe` (`Paths.Root` → `Paths.SettingsFile`), so in the built
layout that is `Computah\app\settings.json`; when running from source it is the project folder.

## Linking the group (the remaining step)

1. Tray icon → **Telegram** → **Set bot token…** → paste the token → OK. The status line in the
   same menu should switch to running (long polling starts; no webhook, no server needed).
2. In the **Computah Control** group send **`/link`** (as a member, not as the bot).
   This stores `TelegramChatId`/`TelegramChatTitle`, adds your user id to `TelegramUsers` and the bot
   replies "Linked to Computah…".
3. `/link` only works for the first group: a second chat gets "already linked to another chat".
   To move the link, use tray → Telegram → **Unlink the group**, then `/link` in the new group.

## Using it

- During a shift, Responsible's decisions are posted to the group one message each; reply to one
  message with `ok` / `keep` / 👍 to accept it, or with any other text to replace the answer.
- `/notifyAgent` (or `/notify`) starts the agents that have changed decisions waiting.
- `/status` lists what is still waiting per session; the Telegram reply box and the on-screen review
  card are the same decision, answered once.
- Only the linked group and the user ids in `TelegramUsers` are honoured; everyone else is ignored.

## Troubleshooting

- **`401 Unauthorized` from the Bot API / nothing arrives at all**: wrong or truncated token.
  Re-copy it from the BotFather "Done!" message (do not retype it by hand) and paste it again;
  check the bot id part is `9273944004`. `getMe` should return
  `username: computah_control_bot`.
- **Bot silent in the group, works in a private chat**: privacy mode is ENABLED, or the bot is not
  a member of the group. Fix with BotFather `/setprivacy` → Disable, and check the member list.
- **"This bot is already linked to another chat"**: tray → Telegram → Unlink the group, then `/link`.
- **Replies to decisions do nothing**: the reply must be *to the decision message* (reply-to id is
  matched against `Decision.TelegramMessageId`), and only `TelegramUsers` may answer.
- **Nothing is posted to the group**: `TelegramChatId` is still null — `/link` was never run in
  that group, or the token was set but the app was not restarted (`StartTelegram`).
- **`409 Conflict` in the log**: something else is polling the same bot token with `getUpdates`
  (another instance of the app, or a debugging script). Only one long-poll consumer per token.
- **`assist.log`** (next to `settings.json`) logs the bridge's failures — check it first.
