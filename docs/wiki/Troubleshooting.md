# Troubleshooting

### Updating from 1.8.x to 2.0

Hosted widgets, recap, and cloud sync need a **Songify API token**. History converts from `history.shr` to `history.yaml`. Full steps: [Migrating from 1.8](Migrating-from-1.8).

---

### Songify won’t start or behaves oddly after an update

- Install the [latest release](https://github.com/songify-rocks/Songify/releases/latest).
- Coming from 1.8: [Migrating from 1.8](Migrating-from-1.8).
- As a last resort, reset local data (this removes settings): delete the folder  
  `%LocalAppData%\Songify.Rocks`  
  **Warning:** Backup/export config first if you use **Settings → Config → Export**.

---

### No song info

- Confirm the correct **player** is selected (main window dropdown).
- For **Spotify**, ensure the account is **linked** (Settings → Spotify; status icons in the footer).
- If **Enable live gate / test mode** is on and you are offline, Home shows that fetching is paused until you go live or turn on **Test Mode**. See [Spotify fetching, Test Mode, and live gating](Spotify-fetching-Test-Mode-and-live-gating).
- For **Browser Companion**, try increasing the fetch interval under **Settings → System** to reduce missed updates / CPU load.

---

### No album cover

- Enable **Download album cover** under **Settings → Output**.
- Covers need a source that provides art (e.g. Spotify API). Some sources only provide title text.

---

### Song requests not working

- **Spotify Premium** is required for Spotify-based requests.
- Complete [Spotify setup](Spotify-setup) and [Twitch setup](Twitch-setup).
- Bot must be **connected**; reward/command toggles must be enabled under **Song requests**.
- See [Song requests](Song-requests).

---

### High CPU with Browser Companion / Chrome

Songify reads browser tab information on an interval. **Lower the polling rate** (increase seconds between fetches) under **Settings → System → Chrome fetch rate** (or similarly named option).

---

### `INVALID CLIENT: Failed to get client` (Spotify)

Usually wrong **Client ID** or **Client Secret**. Recreate them on the [Spotify Dashboard](https://developer.spotify.com/dashboard/applications) and paste again under **Settings → Spotify**.

---

### `INVALID_CLIENT: Invalid redirect URI` (Spotify)

Add the redirect URI to your Spotify app (**Edit settings → Redirect URIs → Save**):

`http://127.0.0.1:4002/auth`

If it still fails, also add:

`http://localhost:4002/auth`

See [Spotify setup](Spotify-setup).

---

### Songify asks to link accounts again after every restart

Songify encrypts saved tokens with Windows' key storage (DPAPI) for your Windows account. If Windows refuses, Songify shows a banner and saves them with a weaker fallback instead:

1. DPAPI for this PC: any user or program on this PC could decrypt the tokens.
2. A random key in `%LocalAppData%\Songify\secret.key`: anyone with both that file and the Songify folder could decrypt the tokens.

If even that fails, your accounts work until Songify closes, but have to be linked again after a restart. Songify never saves tokens as plain text.

Windows usually refuses because the key storage of your Windows account is damaged. Common causes and fixes:

- **Your password was reset** (by an admin, or with a reset disk / Microsoft account recovery) instead of changed. Windows can't open the old keys anymore. Sign out and in again; if your old password is known, change it back to that and then change it normally.
- **The key folder is missing or blocked.** Check that `%AppData%\Microsoft\Protect` exists and that antivirus or cleanup tools don't block or delete it.
- **Roaming or redirected profiles** (school, work, domain PCs): ask your admin. The profile keys may not sync.
- If nothing helps, creating a new Windows account fixes it for good.

Once Windows works again, Songify switches back to the normal encryption on its own at the next start. The log shows the result of the check at every start (`Credential encryption check: ...`).

---

### Web server won’t start

- Pick a different **port** (another app may be using it).
- For another device on the LAN: run Songify as administrator (it binds the LAN IP and adds a TCP firewall rule for the port). Localhost does not need a firewall rule.

---

### Logs

Logs: `%LocalAppData%\Songify.Rocks\Logs` — attach relevant logs when reporting issues on GitHub or Discord.
