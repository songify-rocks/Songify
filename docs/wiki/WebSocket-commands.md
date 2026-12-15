# WebSocket commands

Connect to the local WebSocket URL (see [Web server and API](Web-server-and-API)):

`ws://127.0.0.1:<port>/`

If **Require WebSocket password** is on, use `ws://127.0.0.1:<port>/?password=...` (the handshake is rejected without it).

Send **raw JSON** with an `"action"` key and optional `"data"` object.

---

## Notes

- `queue_add` — `track` may be a full Spotify URI or URL, or a search string.
- `requester` is optional; the queue shows `WebSocket` if omitted.
- `play_playlist` — Starts playback from a playlist (Spotify); see below.
- **Settings → Web server** lists every command with an example and shows the commands Songify received.

---

## Replies in Twitch chat

By default only the WebSocket client gets an answer. To also post in Twitch chat, turn on the options under **Settings → Web server → Twitch chat replies**:

- **Post when a requested song was added** — Uses the response of the Song Request command. Send the Twitch name as `requester` so `{user}` can be filled in. Without a `requester`, a short text without a name is posted.
- **Post when a request failed, with the reason** — For example when the song is already in the queue or too long.
- **Post the result of other commands** — For example "Song skipped." or "Volume set to 80%".

Twitch has to be connected. If the bot is set to only work while you are live, nothing is posted while you are offline.

---

## `queue_add`

```json
{
  "action": "queue_add",
  "data": {
    "track": "https://open.spotify.com/track/4PTG3Z6ehGkBFwjybzWkR8",
    "requester": "Viewer42"
  }
}
```

---

## `vol_set`

```json
{
  "action": "vol_set",
  "data": {
    "value": 80
  }
}
```

---

## `skip` / `next`

```json
{ "action": "skip" }
```

```json
{ "action": "next" }
```

---

## `play_pause` / `pause` / `play`

```json
{ "action": "play_pause" }
```

```json
{ "action": "pause" }
```

```json
{ "action": "play" }
```

---

## `send_to_chat`

Sends current song info to Twitch chat.

```json
{ "action": "send_to_chat" }
```

---

## Blocklist actions

**Block current artist**

```json
{ "action": "block_artist" }
```

**Block all artists on current track**

```json
{ "action": "block_all_artists" }
```

**Block current song**

```json
{ "action": "block_song" }
```

**Block last requester**

```json
{ "action": "block_user" }
```

---

## `stop_sr_reward`

Pauses Twitch channel point song request rewards (only reliable for rewards created through Songify).

```json
{ "action": "stop_sr_reward" }
```

---

## `vol_up` / `vol_down`

Changes volume by 5%.

```json
{ "action": "vol_up" }
```

```json
{ "action": "vol_down" }
```

---

## `play_playlist`

Starts Spotify playback from a playlist URI or ID.

```json
{
  "action": "play_playlist",
  "data": {
    "playlist": "spotify:playlist:37i9dQZF1DXcBWIdG12345",
    "Shuffle": false
  }
}
```

---

## `youtube`

Updates YouTube-related overlay data when used by supported integrations. Format matches internal models—see application source if you use this action.
