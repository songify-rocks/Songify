using Newtonsoft.Json;
using Songify_Slim.Models;
using Songify_Slim.Models.WebSocket;
using Songify_Slim.Util.General;
using Songify_Slim.Util.Songify;
using Songify_Slim.Util.Songify.Twitch;
using Songify_Slim.Util.Spotify;

// for Enums
using Songify_Slim.Views;
using SpotifyAPI.Web;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Songify_Slim.Models.Blocklist;
using Songify_Slim.Models.Pear;
using Songify_Slim.Util.Configuration;
using Songify_Slim.Util.Songify.APIs;
using Songify_Slim.Util.Songify.Pear;
using Songify_Slim.Util.Youtube.YTMYHCH.YtmDesktopApi;
using TwitchLib.Api.Helix.Models.ChannelPoints.UpdateCustomReward;
using TwitchLib.Client.Models;
using Application = System.Windows.Application;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace Songify_Slim.Util.General
{
    public class WebServer
    {
        public bool Run;
        private HttpListener _listener = new();
        private static readonly ConcurrentDictionary<Guid, WebSocket> ConnectedClients = new();
        private static readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, WebSocket>> ChannelClients = new();

        // ---- Command routing (no giant switch) ----
        private delegate Task<string> CommandHandler(WebSocketCommand command);

        private static readonly Dictionary<string, CommandHandler> CommandMap = new(StringComparer.OrdinalIgnoreCase)
        {
            ["youtube"] = HandleYoutubeAsync,
            ["queue_add"] = HandleQueueAddAsync,
            ["vol_set"] = HandleVolSetAsync,
            ["vol_up"] = c => HandleVolumeStepAsync(+5),
            ["vol_down"] = c => HandleVolumeStepAsync(-5),
            ["send_to_chat"] = HandleSendToChatAsync,
            ["block_artist"] = c => { BlockArtist(); return Task.FromResult("Artist blocked."); },
            ["block_all_artists"] = c => { BlockAllArtists(); return Task.FromResult("All artists blocked."); },
            ["block_song"] = async c => { BlockSong(); return await Task.FromResult("Song blocked."); },
            ["block_user"] = c =>
            {
                string user = BlockUser();
                return Task.FromResult(!string.IsNullOrWhiteSpace(user) ? $"User {user} blocked" : "No user to block.");
            },
            ["skip"] = HandleSkipAsync,
            ["next"] = HandleSkipAsync,
            ["previous"] = HandlePreviousAsync,
            ["prev"] = HandlePreviousAsync,
            ["play_pause"] = HandlePlayPauseAsync,
            ["pause"] = HandlePlayPauseAsync,
            ["play"] = HandlePlayPauseAsync,
            ["stop_sr_reward"] = HandleStopSrRewardAsync,
            ["play_playlist"] = PlayPlaylist,
            ["queue_clear"] = HandleQueueClearAsync,
            ["sr_enable"] = HandleSrEnableAsync,
            ["sr_disable"] = HandleSrDisableAsync,
            ["sr_open"] = HandleSrEnableAsync,
            ["sr_close"] = HandleSrDisableAsync
        };

        private static readonly Lazy<byte[]> WebSocketDocsHtmlBytes = new Lazy<byte[]>(LoadWebSocketDocsHtmlBytes);

        static WebServer()
        {
            WebSocketCommandCatalog.AssertCoversCommandMap(CommandMap.Keys);
        }

        private static byte[] LoadWebSocketDocsHtmlBytes()
        {
            const string resourceName = "Songify_Slim.Resources.WebSocketDocs.html";
            using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName);
            if (stream == null)
            {
                return Encoding.UTF8.GetBytes(
                    "<!DOCTYPE html><html><body><p>Missing embedded resource " + resourceName + ".</p></body></html>");
            }

            using MemoryStream ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }

        private static bool TryParseSongRequestToggleScope(WebSocketCommand command,
            out Enums.SongRequestToggleScope scope, out string parseError)
        {
            scope = Enums.SongRequestToggleScope.Both;
            parseError = null;
            if (command.Data == null)
                return true;

            SrScopeData data;
            try
            {
                data = command.Data.ToObject<SrScopeData>();
            }
            catch (JsonException)
            {
                parseError = "Invalid data for song request command.";
                return false;
            }

            if (data == null || string.IsNullOrWhiteSpace(data.Scope))
                return true;

            switch (data.Scope.Trim().ToLowerInvariant())
            {
                case "both":
                    scope = Enums.SongRequestToggleScope.Both;
                    return true;
                case "reward":
                    scope = Enums.SongRequestToggleScope.Reward;
                    return true;
                case "command":
                    scope = Enums.SongRequestToggleScope.Command;
                    return true;
                default:
                    parseError = $"Unknown scope \"{data.Scope}\". Use both, reward, or command.";
                    return false;
            }
        }

        private static async Task<string> HandleSrEnableAsync(WebSocketCommand command)
        {
            if (!TryParseSongRequestToggleScope(command, out Enums.SongRequestToggleScope scope, out string parseError))
                return parseError;
            return await TwitchHandler.SetSongRequestStateAsync(true, scope);
        }

        private static async Task<string> HandleSrDisableAsync(WebSocketCommand command)
        {
            if (!TryParseSongRequestToggleScope(command, out Enums.SongRequestToggleScope scope, out string parseError))
                return parseError;
            return await TwitchHandler.SetSongRequestStateAsync(false, scope);
        }

        // Abstraction for player-specific ops
        private interface IPlayerOps
        {
            Task<WebSocketRequestResult> QueueAddAsync(QueueAddData data);

            Task<string> SetVolumeAsync(int value);

            Task<string> VolumeStepAsync(int change);

            Task<string> SkipAsync();

            Task<string> PreviousAsync();

            Task<string> TogglePlayPauseAsync(string action); // "play", "pause", "play_pause"

            Task<string> SendToChatAsync();
        }

        private sealed class SpotifyOps : IPlayerOps
        {
            public async Task<WebSocketRequestResult> QueueAddAsync(QueueAddData data)
            {
                string trackId = await TwitchHandler.GetTrackIdFromInput(data.Track, notifyChat: false);
                return await TwitchHandler.AddSongFromWebsocket(trackId, data.Requester ?? "");
            }

            public async Task<string> SetVolumeAsync(int value)
            {
                int volume = MathUtils.Clamp(value, 0, 100);
                await SpotifyApiHandler.SetVolume(volume);
                return $"Volume set to {volume}%";
            }

            public async Task<string> VolumeStepAsync(int change)
            {
                CurrentlyPlayingContext playback = await SpotifyApiHandler.GetPlayback();
                int current = playback?.Device?.VolumePercent ?? 0;
                int newVolume = MathUtils.Clamp(current + change, 0, 100);
                await SpotifyApiHandler.SetVolume(newVolume);
                return $"Volume set to {newVolume}%";
            }

            public async Task<string> SkipAsync()
            {
                await SpotifyApiHandler.SkipSong();
                return "Song skipped.";
            }

            public async Task<string> PreviousAsync()
            {
                await SpotifyApiHandler.SkipPrevious();
                return "Playing previous song.";
            }

            public async Task<string> TogglePlayPauseAsync(string action)
            {
                CurrentlyPlayingContext playbackContext = await SpotifyApiHandler.GetPlayback();
                bool isPlaying = playbackContext?.IsPlaying ?? false;

                if (string.Equals(action, "pause", StringComparison.OrdinalIgnoreCase) || (string.Equals(action, "play_pause", StringComparison.OrdinalIgnoreCase) && isPlaying))
                {
                    await SpotifyApiHandler.PlayPause(Enums.PlaybackAction.Pause);
                    return "Playback paused.";
                }

                await SpotifyApiHandler.PlayPause(Enums.PlaybackAction.Play);
                return "Playback resumed.";
            }

            public Task<string> SendToChatAsync()
            {
                TwitchHandler.SendCurrSong();
                return Task.FromResult("Current song sent to chat.");
            }

            public async Task<string> PlayPlaylist(string playlistId, bool shuffle = false)
            {
                await SpotifyApiHandler.SetShuffle(true);
                await SpotifyApiHandler.PlayFromPlaylist(playlistId);
                return "Playing playlist.";
            }
        }

        private sealed class PearOps : IPlayerOps
        {
            public async Task<WebSocketRequestResult> QueueAddAsync(QueueAddData data)
            {
                if (data == null || string.IsNullOrWhiteSpace(data.Track))
                    return WebSocketRequestResult.Failed("No track provided.");

                string input = data.Track.Trim();
                string videoId = TwitchHandler.ExtractYouTubeVideoIdFromText(input);

                if (string.IsNullOrEmpty(videoId))
                {
                    PearSearch sr = await PearApi.SearchAsync(input);
                    if (sr != null)
                        videoId = sr.VideoId;
                }

                if (string.IsNullOrEmpty(videoId))
                    return WebSocketRequestResult.Failed("No valid YouTube video ID found.");

                return await TwitchHandler.AddSongFromWebsocket(videoId, data.Requester ?? string.Empty);
            }

            public async Task<string> SetVolumeAsync(int value)
            {
                int volume = MathUtils.Clamp(value, 0, 100);
                await YtmDesktopApi.SetVolumeAsync(volume);
                return $"Volume set to {volume}%";
            }

            public async Task<string> VolumeStepAsync(int change)
            {
                VolumeState vol = await YtmDesktopApi.GetVolume();
                int current = vol.State;
                int newVolume = MathUtils.Clamp(current + change, 0, 100);
                await YtmDesktopApi.SetVolumeAsync(newVolume);
                return $"Volume set to {newVolume}%";
            }

            public async Task<string> SkipAsync()
            {
                await YtmDesktopApi.NextAsync();
                return "Song skipped.";
            }

            public async Task<string> PreviousAsync()
            {
                await YtmDesktopApi.PreviousAsync();
                return "Playing previous song.";
            }

            public async Task<string> TogglePlayPauseAsync(string action)
            {
                SongResponse playback = await YtmDesktopApi.GetCurrentSongAsync();
                bool isPlaying = !playback?.IsPaused ?? false;
                if (string.Equals(action, "pause", StringComparison.OrdinalIgnoreCase) || (string.Equals(action, "play_pause", StringComparison.OrdinalIgnoreCase) && isPlaying))
                {
                    await YtmDesktopApi.PlayPauseAsync();
                    return "Playback paused.";
                }
                await YtmDesktopApi.PlayPauseAsync();
                return "Playback resumed.";
            }

            public Task<string> SendToChatAsync()
            {
                TwitchHandler.SendCurrSong();
                return Task.FromResult("Current song sent to chat.");
            }
        }

        private static readonly IPlayerOps Spotify = new SpotifyOps();
        private static readonly IPlayerOps Ytm = new PearOps();

        private static IPlayerOps GetPlayerOps()
        {
            switch (Settings.Player)
            {
                case Enums.PlayerType.Spotify:
                    return Spotify;

                case Enums.PlayerType.Pear:
                    return Ytm;

                default:
                    return Spotify; // default to Spotify behavior
            }
        }

        public void StartWebServer(int port)
        {
            _listener = new HttpListener();
            if (port is < 1025 or > 65535)
            {
                Logger.Error(LogSource.Core, $"Webserver: Invalid port number {port}.");
                return;
            }

            if (!PortIsFree(port))
            {
                Logger.Error(LogSource.Core, $"Webserver: The Port {port} is blocked. Can't start webserver.");
                return;
            }

            // Setup listener for localhost only
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            // Optionally, support IPv6 localhost
            _listener.Prefixes.Add($"http://[::1]:{port}/");

            if (IsRunningAsAdministrator())
            {
                string localIp = GetLocalIpAddress();
                if (!string.IsNullOrWhiteSpace(localIp))
                {
                    _listener.Prefixes.Add($"http://{localIp}:{port}/");
                }
            }

            try
            {
                _listener.Start();
            }
            catch (Exception ex)
            {
                Logger.Error(LogSource.Core, $"WebServer: Failed to start on port {port}.", ex);
                return;
            }

            Run = true;
            Task.Run(() =>
            {
                Application.Current.Dispatcher.Invoke(() =>
                {
                    if (Application.Current.MainWindow == null) return;
                    AppShellBridge.Current?.SetWebServerRunning(true);
                });

                Logger.Info(LogSource.Core, $"WebServer: Started on port {port}");
                Logger.Info(LogSource.Core, $"WebSocket: Started on ws://127.0.0.1:{port}");
                if (Settings.WebServerPasswordEnabled && string.IsNullOrEmpty(Settings.WebServerPassword))
                    Logger.Warning(LogSource.Core,
                        "WebServer: Password protection is enabled but no password is set; connections are not authenticated.");
                if (IsRunningAsAdministrator())
                {
                    string localIp = GetLocalIpAddress();
                    if (!string.IsNullOrWhiteSpace(localIp))
                    {
                        Logger.Info(LogSource.Core,
                            $"WebServer: Also listening on LAN http://{localIp}:{port}/ (running as Administrator). Use a WebSocket password if this network is not fully trusted.");
                        RegisterFirewall.EnsureWebServerPortRule(port);
                    }
                }

                while (Run)
                {
                    try
                    {
                        HttpListenerContext context = _listener.GetContext();
                        // Here you could inspect the request to determine if it's a WebSocket request
                        // and call a different method to handle it.
                        if (IsWebSocketRequest(context.Request))
                        {
                            ProcessWebSocketRequest(context);
                        }
                        else
                        {
                            ProcessHttpRequest(context);
                        }
                    }
                    catch (Exception e)
                    {
                        Logger.Error(LogSource.Core, "Error processing websocket request", e);
                    }
                }
            });
        }

        private async void ProcessWebSocketRequest(HttpListenerContext context)
        {
            if (IsWebSocketAuthRequired() && !RequestPasswordMatches(context.Request))
            {
                WriteUnauthorized(context);
                return;
            }

            WebSocketContext webSocketContext = null;
            Guid clientId = Guid.NewGuid();
            string path = context.Request.Url.AbsolutePath;
            WsClientAuthState authState = new() { Authenticated = true };

            try
            {
                webSocketContext = await context.AcceptWebSocketAsync(null);
                WebSocket socket = webSocketContext.WebSocket;

                // Add client to the appropriate channel
                ConcurrentDictionary<Guid, WebSocket> clients = ChannelClients.GetOrAdd(path, _ => new ConcurrentDictionary<Guid, WebSocket>());
                clients.TryAdd(clientId, socket);
                try
                {
                    while (socket.State == WebSocketState.Open)
                    {
                        ArraySegment<byte> buffer = new(new byte[4096]);
                        WebSocketReceiveResult result;

                        try
                        {
                            result = await socket.ReceiveAsync(buffer, CancellationToken.None);
                        }
                        catch (WebSocketException ex)
                        {
                            Logger.Error(LogSource.Core, "Error processing WebSocket request", ex); // Log and break the loop
                            break;
                        }

                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None);
                            break;
                        }

                        if (buffer.Array == null) continue;
                        if (socket.State != WebSocketState.Open) break;
                        string message = Encoding.UTF8.GetString(buffer.Array, buffer.Offset, result.Count);
                        string response;
                        try
                        {
                            response = await ProcessMessage(message, authState);
                        }
                        catch (Exception ex)
                        {
                            WebSocketActivityLog.Add(message, $"Error: {ex.Message}");
                            throw;
                        }

                        WebSocketActivityLog.Add(message, response);

                        if (!string.IsNullOrEmpty(response))
                        {
                            byte[] responseBytes = Encoding.UTF8.GetBytes("Command executed: " + response);
                            await socket.SendAsync(new ArraySegment<byte>(responseBytes), WebSocketMessageType.Text, true, CancellationToken.None);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error(LogSource.Core, "Error processing websocket request", ex); // Fallback logging
                }
                finally
                {
                    if (socket.State != WebSocketState.Closed)
                    {
                        try
                        {
                            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Shutting down", CancellationToken.None);
                        }
                        catch
                        {
                            // Ignore, it might already be closed
                        }
                    }

                    socket.Dispose();
                }
            }
            catch (Exception e)
            {
                Logger.Error(LogSource.Core, "Error processing WebSocket request", e);
            }
            finally
            {
                if (ChannelClients.TryGetValue(path, out ConcurrentDictionary<Guid, WebSocket> clients))
                {
                    clients.TryRemove(clientId, out _);
                }

                webSocketContext?.WebSocket?.Dispose();
            }
        }

        private readonly ConcurrentDictionary<WebSocket, SemaphoreSlim> _sendLocks = new();

        private async Task SafeSendAsync(WebSocket socket, byte[] data, WebSocketMessageType type)
        {
            SemaphoreSlim sem = _sendLocks.GetOrAdd(socket, _ => new SemaphoreSlim(1, 1));
            await sem.WaitAsync();
            try
            {
                if (socket.State == WebSocketState.Open)
                    await socket.SendAsync(new ArraySegment<byte>(data), type, true, CancellationToken.None);
            }
            finally
            {
                sem.Release();
            }
        }

        public async Task BroadcastToChannelAsync(string path, string message)
        {
            if (!ChannelClients.TryGetValue(path, out ConcurrentDictionary<Guid, WebSocket> clients))
                return;

            byte[] messageBytes = Encoding.UTF8.GetBytes(message);

            foreach (KeyValuePair<Guid, WebSocket> pair in clients.ToArray())
            {
                Guid id = pair.Key;
                WebSocket socket = pair.Value;

                try
                {
                    if (socket.State == WebSocketState.Open)
                    {
                        await SafeSendAsync(socket, messageBytes, WebSocketMessageType.Text);
                    }
                    else
                    {
                        clients.TryRemove(id, out _);
                        socket.Dispose();
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error(LogSource.Core, "Error broadcasting websocket message.", ex);
                    clients.TryRemove(id, out _);
                    socket.Dispose();
                }
            }
        }

        // ---- New ProcessMessage using the router ----
        private sealed class WsClientAuthState
        {
            public bool Authenticated;
        }

        private static bool IsWebSocketAuthRequired() =>
            Settings.WebServerPasswordEnabled && !string.IsNullOrEmpty(Settings.WebServerPassword);

        private static bool PasswordMatches(string provided)
        {
            string expected = Settings.WebServerPassword ?? "";
            if (string.IsNullOrEmpty(expected) || provided == null)
                return false;

            byte[] a = Encoding.UTF8.GetBytes(provided);
            byte[] b = Encoding.UTF8.GetBytes(expected);
            if (a.Length != b.Length)
                return false;

            int diff = 0;
            for (int i = 0; i < a.Length; i++)
                diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private static string ExtractRequestPassword(HttpListenerRequest request)
        {
            if (request == null)
                return null;

            string query = request.QueryString["password"];
            if (!string.IsNullOrEmpty(query))
                return query;

            string header = request.Headers["X-Songify-Password"];
            if (!string.IsNullOrEmpty(header))
                return header;

            string authorization = request.Headers["Authorization"];
            if (!string.IsNullOrEmpty(authorization) &&
                authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                return authorization.Substring("Bearer ".Length).Trim();

            return null;
        }

        private static bool RequestPasswordMatches(HttpListenerRequest request) =>
            PasswordMatches(ExtractRequestPassword(request));

        private static string ExtractAuthPassword(WebSocketCommand command)
        {
            if (!string.IsNullOrEmpty(command.Password))
                return command.Password;

            if (command.Data == null)
                return null;

            try
            {
                return command.Data.Value<string>("password");
            }
            catch
            {
                return null;
            }
        }

        private static async Task<string> ProcessMessage(string message, WsClientAuthState authState)
        {
            if (string.IsNullOrWhiteSpace(message))
                return "";

            WebSocketCommand command;
            try
            {
                command = JsonConvert.DeserializeObject<WebSocketCommand>(message);
            }
            catch (JsonException)
            {
                return "Invalid JSON.";
            }

            if (command == null || string.IsNullOrWhiteSpace(command.Action))
                return "Invalid command format.";

            bool authRequired = IsWebSocketAuthRequired();

            if (string.Equals(command.Action, "auth", StringComparison.OrdinalIgnoreCase))
            {
                if (!authRequired)
                    return "Password protection is disabled; no auth needed.";

                if (string.IsNullOrEmpty(Settings.WebServerPassword))
                    return "Password protection is enabled but no password is set in Settings.";

                if (PasswordMatches(ExtractAuthPassword(command)))
                {
                    authState.Authenticated = true;
                    return "Authenticated.";
                }

                authState.Authenticated = false;
                return "Authentication failed.";
            }

            if (authRequired && !authState.Authenticated)
            {
                if (string.IsNullOrEmpty(Settings.WebServerPassword))
                    return "Unauthorized. Password protection is enabled but no password is set in Settings.";

                if (PasswordMatches(ExtractAuthPassword(command)))
                    authState.Authenticated = true;
                else
                    return "Unauthorized. Authenticate with {\"action\":\"auth\",\"data\":{\"password\":\"...\"}}, include \"password\" on the command, or connect with ?password=...";
            }

            if (CommandMap.TryGetValue(command.Action, out CommandHandler handler))
            {
                string response = await handler(command);
                if (ShouldReplyInChat(command.Action, response))
                    _ = TwitchHandler.SendWebSocketCommandReplyAsync(response);
                return response;
            }

            return $"Unknown action: {command.Action}";
        }

        /// <summary>
        /// Commands that already talk to chat themselves are left out, and so are replies
        /// that only tell the client its JSON was wrong.
        /// </summary>
        private static bool ShouldReplyInChat(string action, string response) =>
            !string.IsNullOrEmpty(response) &&
            !string.Equals(action, "queue_add", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(action, "send_to_chat", StringComparison.OrdinalIgnoreCase) &&
            !response.StartsWith("Missing data", StringComparison.Ordinal) &&
            !response.StartsWith("Invalid data", StringComparison.Ordinal) &&
            !response.StartsWith("Unknown scope", StringComparison.Ordinal);

        // ---- Command Handlers ----
        private static Task<string> HandleYoutubeAsync(WebSocketCommand command)
        {
            if (command.Data == null) return Task.FromResult("Missing data for youtube.");
            YoutubeData youtubeData = command.Data.ToObject<YoutubeData>();
            if (youtubeData == null) return Task.FromResult("Invalid data for youtube.");
            if (!Equals(GlobalObjects.YoutubeData, youtubeData))
                GlobalObjects.YoutubeData = youtubeData;
            return Task.FromResult(string.Empty);
        }

        private static async Task<string> HandleQueueAddAsync(WebSocketCommand command)
        {
            if (command.Data == null) return "Missing data for queue_add.";
            QueueAddData queueData = command.Data.ToObject<QueueAddData>();
            if (queueData == null) return "Invalid data for queue_add.";

            IPlayerOps ops = GetPlayerOps();
            WebSocketRequestResult result = await ops.QueueAddAsync(queueData);

            // Not awaited: the client shouldn't wait for Twitch. The method logs its own errors.
            _ = TwitchHandler.SendWebSocketRequestReplyAsync(result, queueData.Requester);
            return result.Message;
        }

        private static async Task<string> HandleVolSetAsync(WebSocketCommand command)
        {
            if (command.Data == null) return "Missing data for vol_set.";
            VolumeData volData = command.Data.ToObject<VolumeData>();
            if (volData == null) return "Invalid data for vol_set.";

            IPlayerOps ops = GetPlayerOps();
            return await ops.SetVolumeAsync(MathUtils.Clamp(volData.Value, 0, 100));
        }

        private static async Task<string> HandleVolumeStepAsync(int change)
        {
            IPlayerOps ops = GetPlayerOps();
            return await ops.VolumeStepAsync(change);
        }

        private static async Task<string> HandleSkipAsync(WebSocketCommand command)
        {
            IPlayerOps ops = GetPlayerOps();
            return await ops.SkipAsync();
        }

        private static async Task<string> HandlePreviousAsync(WebSocketCommand command)
        {
            IPlayerOps ops = GetPlayerOps();
            return await ops.PreviousAsync();
        }

        private static async Task<string> HandleQueueClearAsync(WebSocketCommand command)
        {
            await Application.Current.Dispatcher.InvokeAsync(() => GlobalObjects.ReqList.Clear());
            await SongifyApi.ClearQueueAsync(JsonConvert.SerializeObject(new { uuid = Settings.Uuid }));
            await GlobalObjects.QueueUpdateQueueWindow();
            await SongFetcher.RefreshWebServerPayloadAsync();
            return "Queue cleared.";
        }

        private static async Task<string> HandlePlayPauseAsync(WebSocketCommand command)
        {
            IPlayerOps ops = GetPlayerOps();
            return await ops.TogglePlayPauseAsync(command.Action);
        }

        private static async Task<string> HandleSendToChatAsync(WebSocketCommand command)
        {
            IPlayerOps ops = GetPlayerOps();
            return await ops.SendToChatAsync();
        }

        private static async Task<string> HandleStopSrRewardAsync(WebSocketCommand command)
        {
            if (TwitchHandler.TwitchApi == null)
                return "Twitch is not connected.";

            foreach (string rewardId in await TwitchManagedRewards.FilterManagedAsync(Settings.TwRewardId))
            {
                try
                {
                    await TwitchHandler.TwitchApi.Helix.ChannelPoints.UpdateCustomRewardAsync(
                        Settings.TwitchUser.Id, rewardId, new UpdateCustomRewardRequest
                        {
                            IsPaused = true
                        }, Settings.TwitchAccessToken);
                }
                catch (Exception ex)
                {
                    Logger.Error(LogSource.Twitch, $"Could not pause reward {rewardId}.", ex);
                }
            }
            return "Song request rewards stopped.";
        }

        private static async Task<string> PlayPlaylist(WebSocketCommand command)
        {
            if (command.Data == null) return "Missing data for play_playlist.";
            PlayPlaylistData playlistData = command.Data.ToObject<PlayPlaylistData>();
            if (playlistData == null) return "Invalid data for play_playlist.";
            await SpotifyApiHandler.SetShuffle(playlistData.Shuffle);
            await SpotifyApiHandler.PlayFromPlaylist(playlistData.playlist);
            return "Playing playlist.";
        }

        private static string BlockUser()
        {
            if (GlobalObjects.ReqList.All(o => o.Trackid != GlobalObjects.CurrentSong.SongId)) return "";
            {
                RequestObject req =
                    GlobalObjects.ReqList.FirstOrDefault(o => o.Trackid == GlobalObjects.CurrentSong.SongId);
                if (req == null) return "";
                Settings.UserBlacklist.Add(new BlockedUser()
                {
                    Username = req.Requester
                });
                Settings.UserBlacklist = Settings.UserBlacklist;
                return req.Requester;
            }
        }

        private static async void BlockSong()
        {
            FullTrack result = await SpotifyApiHandler.GetTrack(GlobalObjects.CurrentSong.SongId);
            if (result != null)
                Settings.SongBlacklist.Add(new BlockedSong()
                {
                    Id = result.Id,
                    Artist = string.Join(", ", result.Artists.Select(o => o.Name).ToList()),
                    Title = result.Name
                });
            Settings.SongBlacklist = Settings.SongBlacklist;
            await SpotifyApiHandler.SkipSong();
            await BlocklistUi.RefreshArtistsAsync();
        }

        private static void BlockAllArtists()
        {
            foreach (SimpleArtist currentSongFullArtist in GlobalObjects.CurrentSong.FullArtists)
            {
                Settings.ArtistBlacklist.Add(new BlockedArtist()
                {
                    Id = currentSongFullArtist.Id,
                    Name = currentSongFullArtist.Name
                });
            }
            Settings.ArtistBlacklist = Settings.ArtistBlacklist;
        }

        private static void BlockArtist()
        {
            Settings.ArtistBlacklist.Add(new BlockedArtist()
            {
                Id = GlobalObjects.CurrentSong.FullArtists[0].Id,
                Name = GlobalObjects.CurrentSong.FullArtists[0].Name
            });
            Settings.ArtistBlacklist = Settings.ArtistBlacklist;
        }

        private static bool IsWebSocketRequest(HttpListenerRequest request)
        {
            return request.IsWebSocketRequest;
        }

        private static string GetLocalIpAddress()
        {
            IPHostEntry host = Dns.GetHostEntry(Dns.GetHostName());
            return (from ip in host.AddressList where ip.AddressFamily == AddressFamily.InterNetwork select ip.ToString()).FirstOrDefault();
        }

        public static bool IsRunningAsAdministrator()
        {
            try
            {
                WindowsIdentity identity = WindowsIdentity.GetCurrent();
                WindowsPrincipal principal = new(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch (Exception)
            {
                return false;
            }
        }

        public void StopWebServer()
        {
            Run = false;
            Logger.Info(LogSource.Core, "WebServer: Stopped");
            try
            {
                Application.Current.Dispatcher.Invoke(() =>
                {
                    if (Application.Current.MainWindow == null) return;
                    AppShellBridge.Current?.SetWebServerRunning(false);
                });
            }
            catch
            {
                // Shutdown may already be tearing down the dispatcher.
            }

            try
            {
                _listener.Stop();
            }
            catch
            {
                // Listener may already be stopped.
            }

            RegisterFirewall.RemoveWebServerPortRule();
        }

        /// <summary>
        /// Only looks for listeners. Connections left over from a previous run (e.g. browser overlays) stay listed
        /// for a while after a restart, but don't stop us from listening again.
        /// </summary>
        private static bool PortIsFree(int port) =>
            IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().All(l => l.Port != port);

        private void ProcessHttpRequest(HttpListenerContext context)
        {
            string rawPath = context.Request.Url.AbsolutePath ?? "/";
            string path = rawPath.TrimEnd('/');
            if (path.Length == 0)
                path = "/";

            if (string.Equals(path, "/ws-docs", StringComparison.OrdinalIgnoreCase))
            {
                WriteHttpResponse(context, WebSocketDocsHtmlBytes.Value, "text/html; charset=utf-8", 200);
                return;
            }

            if (string.Equals(path, "/ws-commands.json", StringComparison.OrdinalIgnoreCase))
            {
                byte[] json = Encoding.UTF8.GetBytes(WebSocketCommandCatalog.ToJson());
                WriteHttpResponse(context, json, "application/json; charset=utf-8", 200);
                return;
            }

            if (IsWebSocketAuthRequired() && !RequestPasswordMatches(context.Request))
            {
                WriteUnauthorized(context);
                return;
            }

            if (string.IsNullOrWhiteSpace(GlobalObjects.ApiResponse))
            {
                byte[] err = Encoding.UTF8.GetBytes("{\"error\":\"Payload not available yet.\"}");
                WriteHttpResponse(context, err, "application/json; charset=utf-8", 503);
                return;
            }

            byte[] responseBytes = Encoding.UTF8.GetBytes(GlobalObjects.ApiResponse);
            WriteHttpResponse(context, responseBytes, "application/json; charset=utf-8", 200);
        }

        private static void WriteUnauthorized(HttpListenerContext context)
        {
            byte[] body = Encoding.UTF8.GetBytes(
                "{\"error\":\"Unauthorized. Pass ?password= on the URL or send header X-Songify-Password.\"}");
            WriteHttpResponse(context, body, "application/json; charset=utf-8", 401);
        }

        private static void WriteHttpResponse(HttpListenerContext context, byte[] body, string contentType, int statusCode)
        {
            HttpListenerResponse response = context.Response;
            response.StatusCode = statusCode;
            response.ContentLength64 = body.Length;
            response.Headers.Add("Access-Control-Allow-Origin", "*");
            response.Headers.Add("Access-Control-Allow-Methods", "POST, GET, OPTIONS");
            response.ContentType = contentType;
            response.ContentEncoding = Encoding.UTF8;
            using Stream output = response.OutputStream;
            output.Write(body, 0, body.Length);
        }
    }
}