# Settings reference

Settings are organized in tabs. Names may differ slightly when the UI is translated.

---

## System

- **Language** — UI language. Help translate via [Weblate](https://translate.songify.rocks/projects/songify/songify/).
- **Behavior** — Autostart, minimize to tray, open queue on startup, **Chrome / Browser Companion fetch rate** (lower = more CPU use; only relevant for Browser Companion).
- **Privacy** — Show or hide account names and avatars in Songify.
- **Songify token** — Used for [Songify Premium](Songify-Premium) and cloud sync (if enabled).

---

## Appearance

- **Theme** — Light or dark.
- **Window backdrop** — Mica, Acrylic, Tabbed, Auto, or None.
- **Accent color** — App accent (wheel, System / Windows accent, recent colors, or hex). The last 7 custom colors are remembered.
- **Interface scale** — Extra zoom on top of Windows DPI.
- **Overrule minimum size** — Allow resizing the main window below 900×500.
- **Side menu** — Main navigation layout (expanded, top, or bottom). The expanded/collapsed state of the left menu is restored on launch.

---

## Output

- **Output directory** — Where `Songify.txt`, `Artist.txt`, `Title.txt`, cover image, etc. are written.
- **Output format (text file & widget)** — Placeholders such as `{artist}`, `{title}`, `{extra}`, `{url}`, `{{requested by {req}}}` (block only shown for requests).
- **Output format (Twitch chat)** — Format when posting current song to chat via command.
- **Append spaces** — Pads text files for smoother scrolling in some setups.
- **Pause text** — Text shown when playback is paused (if enabled).
- **Upload song info** — Uploads track data for hosted [widgets](Widget-and-OBS) and the queue website. Getting started and **Tools → Widget** turn this on when you open a widget.
- **Split artist and title** — Writes separate `Artist.txt` / `Title.txt` files.
- **Download album cover** — Saves cover art (works when metadata comes from APIs that provide it, e.g. Spotify).

---

## Twitch: Accounts

- **Login with Twitch** — OAuth for API features (rewards, stream state, etc.).
- **Account name, OAuth token, channel** — Bot identity and channel to join.
- **Autoconnect** — Connect bot when Songify starts.
- **Limit to live stream** — Bot/features only when you are live (requires Twitch API).

---

## Twitch: Rewards

- Select **channel point rewards**, refresh list, create rewards via Songify (needed for refund integration).
- **Refund conditions** — When to refund channel points automatically.

---

## Twitch: Polls

Configure Twitch polls integration (when available in your build).

---

## Twitch: Song requests

- Enable **channel point** requests and/or **command** requests.
- **Queue** — Clear on startup, user level, max requests per user, cooldown, max song length.
- Refund and moderation options as shown in the UI.

---

## Chat: Commands

- Enable/disable commands, change triggers (no spaces in triggers).
- **Reply in chat when a disabled command is used** — The text is the "Command disabled" response.

---

## Chat: Responses

Templates with placeholders like `{user}`, `{artist}`, `{title}` (varies per response), grouped by what they belong to:

- **Song requests** — Song added, no song given, nothing found.
- **Rejected songs** — Already in queue, queue limit reached, too long, blocked, explicit.
- **Commands** — User level too low, command disabled, cooldowns.
- **Channel points** — User level too low for the reward, refund.

---

## Chat: Announcements

- **Announce song to chat** — Post track info when the song changes.
- **Chat reminder** — Regularly post your own message (e.g. how to use `!ssr`). By default only while you are live; turn off **Only while the stream is live** to post offline too. Placeholders for the current song, such as `{song}`, work here. Set the interval in minutes and, optionally, how many chat messages must be written between two reminders (`0` = no minimum). Messages from the chat bot account and ignored users do not count.

---

## Chat: Filtering

- **Ignored chat users** — Commands from these names are skipped.
- **Listen to chat commands from shared chat** — Also accept commands from the other channels in a shared chat.

---

## Spotify

- **Link** — Connect your Spotify account.
- **Use Songify App ID / own App ID** — **Own App ID** is recommended; create an app on the [Spotify Dashboard](https://developer.spotify.com/dashboard/applications). See [Spotify setup](Spotify-setup).
- **Client ID / Client Secret** — From your Spotify application settings.
- **Spotify fetch rate** — How often Songify polls now-playing (seconds).
- **Enable live gate / test mode** — Off by default (fetch even while offline). When **on**, Spotify is polled only while you are live on Twitch or **Test Mode** is on. Test Mode appears on **Home** and in the status bar and turns itself off after 2 minutes. See [Spotify fetching, Test Mode, and live gating](Spotify-fetching-Test-Mode-and-live-gating).

---

## YouTube (YTM Desktop / Pear)

Settings for linking **YTM Desktop** or related integrations. See [YTM Desktop](YTM-Desktop) and [Pear (YouTube Music)](Pear-YouTube-Music).

Optional: use [your own YouTube Data API key](YouTube-Data-API-Key) for more reliable YouTube metadata.

---

## Web server

- **Port** — Local HTTP + WebSocket (use a port above 1024; avoid conflicts).
- **Start / auto-start** — Run the built-in server for JSON and WebSocket control. See [Web server and API](Web-server-and-API).

---

## Config

- Release channel (Stable / Beta / Dev), export/import configuration.

---

## Windows in the app (outside Settings)

- **Queue** — Request queue (app queue is not always identical to Spotify’s queue; deleting here may not remove from Spotify).
- **Blocklist** — Block artists, songs, or users from requesting.
- **History** — Listening history (optional upload/share).
- **Help** — Getting started, support links, folders, and the live log / API metrics (detach to a separate window from Tools).
