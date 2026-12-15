using Songify_Slim.Util.General;
using MessageDialogResult = Songify_Slim.Util.General.AppDialogResult;
using MessageDialogStyle = Songify_Slim.Util.General.AppDialogStyle;
using MetroDialogSettings = Songify_Slim.Util.General.AppDialogSettings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Songify_Slim.Models;
using Songify_Slim.Models.Blocklist;
using Songify_Slim.Models.Pear;
using Songify_Slim.Models.Placeholders;
using Songify_Slim.Models.Spotify;
using Songify_Slim.Models.Twitch;
using Songify_Slim.Models.WebSocket;
using Songify_Slim.Properties;
using Songify_Slim.Util.Configuration;
using Songify_Slim.Util.Songify;
using Songify_Slim.Util.Songify.APIs;
using Songify_Slim.Util.Songify.Pear;
using Songify_Slim.Util.Songify.TwitchOAuth;
using Songify_Slim.Util.Spotify;
using Songify_Slim.Util.Youtube.YTMYHCH.YtmDesktopApi;
using SpotifyAPI.Web;
using Swan;
using Swan.Formatters;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Timers;
using System.Web;
using System.Windows;
using System.Windows.Threading;
using Songify_Slim.Util.Youtube.Youtube;
using TwitchLib.Api;
using TwitchLib.Api.Auth;
using TwitchLib.Api.Core.Enums;
using TwitchLib.Api.Helix.Models.ChannelPoints.GetCustomReward;
using TwitchLib.Api.Helix.Models.ChannelPoints.UpdateCustomReward;
using TwitchLib.Api.Helix.Models.ChannelPoints.UpdateCustomRewardRedemptionStatus;
using TwitchLib.Api.Helix.Models.ChannelPoints.UpdateRedemptionStatus;
using TwitchLib.Api.Helix.Models.Channels.GetChannelFollowers;
using TwitchLib.Api.Helix.Models.Channels.GetChannelVIPs;
using TwitchLib.Api.Helix.Models.Channels.SendChatMessage;
using TwitchLib.Api.Helix.Models.Chat;
using TwitchLib.Api.Helix.Models.Chat.GetChatters;
using TwitchLib.Api.Helix.Models.Chat.GetUserChatColor;
using TwitchLib.Api.Helix.Models.Moderation.GetModerators;
using TwitchLib.Api.Helix.Models.Polls.CreatePoll;
using TwitchLib.Api.Helix.Models.Polls.EndPoll;
using TwitchLib.Api.Helix.Models.Streams.GetStreams;
using TwitchLib.Api.Helix.Models.Subscriptions;
using TwitchLib.Api.Helix.Models.Users.GetUsers;
using TwitchLib.EventSub.Core.SubscriptionTypes.Channel;
using TwitchLib.EventSub.Websockets.Extensions;
using Scopes = Songify_Slim.Util.Songify.TwitchOAuth.Scopes;
using Song = Songify_Slim.Util.Youtube.YTMYHCH.Song;
using Timer = System.Timers.Timer;

namespace Songify_Slim.Util.Songify.Twitch;

// This class handles everything regarding twitch.tv
public static class TwitchHandler
{
    private static bool _onCooldown;
    private static bool _skipCooldown;
    private static readonly Stopwatch SkipCooldownStopwatch = new();
    private static bool _syncTimerHooked;
    private static CancellationTokenSource _cts;
    private static IHost _host;
    private static int _syncRunning;
    private static readonly DispatcherTimer TwitchUserSyncTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private static readonly List<string> SkipVotes = [];
    private static readonly SemaphoreSlim Lock = new(1, 1);

    // Twitch Helix SendChatMessage rate limit: ~3 req/s per channel.
    // Enforce a minimum 400 ms gap between sends to stay well clear of the limit.
    private static readonly SemaphoreSlim _chatSendLock = new(1, 1);

    private static DateTime _lastChatSentAt = DateTime.MinValue;
    private const int ChatSendMinGapMs = 400;
    private static readonly Stopwatch CooldownStopwatch = new();
    private static readonly Timer CooldownTimer = new() { Interval = TimeSpan.FromSeconds(Settings.TwSrCooldown < 1 ? 0 : Settings.TwSrCooldown).TotalMilliseconds };
    private static readonly Timer SkipCooldownTimer = new() { Interval = TimeSpan.FromSeconds(5).TotalMilliseconds };
    private static string _currentState;
    private static string _userId;
    private static TwitchAPI _twitchApiBot;
    public const string ClientId = "sgiysnqpffpcla6zk69yn8wmqnx56o";
    public static bool ForceDisconnect;
    public static TwitchAPI TwitchApi;
    public static ValidateAccessTokenResponse BotTokenCheck;
    public static ValidateAccessTokenResponse TokenCheck;
    private static ImplicitOAuth _activeOAuth;
    private static string _pendingOAuthState;
    private static Enums.TwitchAccount? _pendingOAuthAccount;

    /// <summary>
    /// Restores the normal Spotify fetch interval when chat/rewards indicate activity.
    /// No-op unless Spotify is the connected player.
    /// </summary>
    private static void NotifySpotifyRelatedActivity()
    {
        Application app = Application.Current;
        if (app == null)
            return;

        void Apply()
        {
            AppFetchService.NotifySpotifyRelatedActivity();
        }

        if (app.Dispatcher.CheckAccess())
            Apply();
        else
            _ = app.Dispatcher.BeginInvoke(Apply);
    }

    /// <returns>True when the song was added to the player queue (or playlist in playlist-only mode).</returns>
    public static async Task<bool> AddSong(string trackId, TwitchRequestUser e, Enums.SongRequestSource source, TwitchUser user, RewardInfo reward = null)
    {
        Stopwatch sw = new();
        bool queued = false;

        try
        {
            sw.Start();

            if (!await EnsureRequestOwnershipOrRespondAsync(e, Enums.RequestPlayerType.Spotify, source))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(trackId))
            {
                await SendChatMessage("No song found.");
                await CheckAndRefund(source, reward, Enums.RefundCondition.NoSongFound, e);
                return false;
            }

            switch (trackId)
            {
                case "shortened":
                case "episode":
                case "artist":
                case "album":
                case "playlist":
                case "audiobook":
                    string message = trackId switch
                    {
                        "shortened" => "Spotify short links are not supported. Please type in the full title or get the Spotify URI (starts with \"spotify:track:\")",
                        "episode" => "Episodes are not supported. Please specify a track!",
                        "artist" => "Artist links are not supported. Please specify a track!",
                        "album" => "Album links are not supported. Please specify a track!",
                        "playlist" => "Playlist links are not supported. Please specify a track!",
                        "audiobook" => "Audiobook links are not supported. Please specify a track!",
                        _ => "Unsupported track type."
                    };

                    await SendChatMessage(message);
                    await CheckAndRefund(source, reward, Enums.RefundCondition.NoSongFound, e);
                    return false;
            }

            FullTrack track = await SpotifyApiHandler.GetTrack(trackId);

            Logger.Log(LogLevel.Debug, LogSource.Debug, $"Found track ID after {TimeSpan.FromMilliseconds(sw.ElapsedMilliseconds).TotalSeconds}s");

            (bool isBlacklisted, string response) = await IsSongBlacklisted(trackId);
            if (isBlacklisted)
            {
                response = ReplaceParameters(response, new Dictionary<string, string>
                {
                    { "user", e.DisplayName },
                    { "req", "" },
                    { "artist}", string.Join(", ", track.Artists.Select(a => a.Name).ToList()) },
                    { "single_artist", track.Artists.First().Name },
                    { "errormsg", "" },
                    { "maxlength", Settings.MaxSongLength.ToString() },
                    { "maxreq", "" },
                    { "song", $"{string.Join(", ", track.Artists.Select(a => a.Name).ToList())} - {track.Name}" },
                    { "playlist_name", "" },
                    { "playlist_url", "" },
                    { "votes", "" },
                    { "cd", "" },
                    { "url", "" },
                    { "queue", "" },
                    { "commands", "" },
                    { "userlevel", "" },
                    { "ttp", "" },
                });
                await SendChatMessage(response);
                await CheckAndRefund(source, reward, Enums.RefundCondition.SongBlocked, e);
                return false;
            }

            if (track == null)
            {
                await SendChatMessage(CreateNoTrackFoundResponse(e));
                await CheckAndRefund(source, reward, Enums.RefundCondition.NoSongFound, e);
                return false;
            }

            if (IsTrackExplicit(track, e, user?.UserLevels, out response))
            {
                await SendChatMessage(response);
                await CheckAndRefund(source, reward, Enums.RefundCondition.TrackIsExplicit, e);
                return false;
            }
            Logger.Log(LogLevel.Debug, LogSource.Debug, $"Explicit Check after {TimeSpan.FromMilliseconds(sw.ElapsedMilliseconds).TotalSeconds}s");

            if (IsTrackUnavailable(track, e, out response))
            {
                await SendChatMessage(response);
                await CheckAndRefund(source, reward, Enums.RefundCondition.SongUnavailable, e);
                return false;
            }
            Logger.Log(LogLevel.Debug, LogSource.Debug, $"Region lock Check after {TimeSpan.FromMilliseconds(sw.ElapsedMilliseconds).TotalSeconds}s");

            if (IsArtistBlacklisted(track, e, out response))
            {
                await SendChatMessage(response);
                await CheckAndRefund(source, reward, Enums.RefundCondition.ArtistBlocked, e);
                return false;
            }
            Logger.Log(LogLevel.Debug, LogSource.Debug, $"Artist Block Check after {TimeSpan.FromMilliseconds(sw.ElapsedMilliseconds).TotalSeconds}s");

            if (IsTrackTooLong(track, e, out response))
            {
                await SendChatMessage(response);
                await CheckAndRefund(source, reward, Enums.RefundCondition.SongTooLong, e);
                return false;
            }
            Logger.Log(LogLevel.Debug, LogSource.Debug, $"Track too long Check after {TimeSpan.FromMilliseconds(sw.ElapsedMilliseconds).TotalSeconds}s");

            if (IsTrackAlreadyInQueue(track, e, out response))
            {
                await SendChatMessage(response);
                await CheckAndRefund(source, reward, Enums.RefundCondition.SongAlreadyInQueue, e);
                return false;
            }
            Logger.Log(LogLevel.Debug, LogSource.Debug, $"Already in Queue Check after {TimeSpan.FromMilliseconds(sw.ElapsedMilliseconds).TotalSeconds}s");

            bool unlimitedSr = false;
            if (user.UserLevels is { Count: > 0 } && user.UserLevels.All(i => i != 7))
            {
                switch (source)
                {
                    case Enums.SongRequestSource.Reward:
                        if (Settings.UnlimitedSrUserlevelsReward != null &&
                            Settings.UnlimitedSrUserlevelsReward.Count > 0)
                        {
                            unlimitedSr = Settings.UnlimitedSrUserlevelsReward.Intersect(user.UserLevels).Any();
                        }
                        break;

                    case Enums.SongRequestSource.Command:
                        if (Settings.UnlimitedSrUserlevelsCommand != null &&
                            Settings.UnlimitedSrUserlevelsCommand.Count > 0)
                        {
                            unlimitedSr = Settings.UnlimitedSrUserlevelsCommand.Intersect(user.UserLevels).Any();
                        }
                        break;

                    case Enums.SongRequestSource.Websocket:
                    default:
                        //ignored
                        break;
                }
            }

            if (!unlimitedSr && !e.IsBroadcaster)
                if (IsUserAtMaxRequests(e, user, out response))
                {
                    await SendChatMessage(response);
                    await CheckAndRefund(source, reward, Enums.RefundCondition.QueueLimitReached, e);
                    return false;
                }
            Logger.Log(LogLevel.Debug, LogSource.Debug, $"Max Songs Check after {TimeSpan.FromMilliseconds(sw.ElapsedMilliseconds).TotalSeconds}s");

            if (!Settings.AddSrtoPlaylistOnly)
            {
                if (!await SpotifyApiHandler.AddToQueue("spotify:track:" + track.Id))
                {
                    await SendChatMessage("Could not add the song to the Spotify queue.");
                    await CheckAndRefund(source, reward, Enums.RefundCondition.SongAddedButError, e);
                    return false;
                }
                Logger.Log(LogLevel.Debug, LogSource.Debug, $"Add to Queue after {TimeSpan.FromMilliseconds(sw.ElapsedMilliseconds).TotalSeconds}s");
            }

            if (Settings.AddSrToPlaylist)
            {
                await SpotifyApiHandler.AddToPlaylist(track.Id);
                Logger.Log(LogLevel.Debug, LogSource.Debug, $"Add to Paylist after {TimeSpan.FromMilliseconds(sw.ElapsedMilliseconds).TotalSeconds}s");
            }

            queued = true;

            // this will take the first 4 artists and join their names with ", "
            string artists = string.Join(", ", track.Artists
                .Take(4)
                .Select(a => a.Name));

            string length = FormattedTime(track.DurationMs);

            SimpleTwitchUser requestUser = await TryGetRequesterAsync(e.UserId);

            RequestObject o = new()
            {
                Trackid = track.Id,
                PlayerType = nameof(Enums.RequestPlayerType.Spotify),
                Artist = artists,
                Title = track.Name,
                Length = length,
                Requester = e.DisplayName,
                FullRequester = requestUser,
                Played = 0,
                Albumcover = track.Album.Images[0].Url,
            };

            await UploadToQueue(o);

            string successResponse = Settings.Commands.First(cmd => cmd.Name == "Song Request").Response;
            TwitchCommand cmd = Settings.Commands.First(cmd => cmd.Name == "Song Request");
            int userReqCount = CountUserRequestsInQueue(e.UserId, e.DisplayName);
            response = CreateSuccessResponse(
                track: track,
                displayName: e.DisplayName,
                response: successResponse,
                userRequestCount: userReqCount,
                userLevels: user.UserLevels
                );
            //GlobalObjects.QueueUpdateQueueWindow();

            if (Settings.Commands.First(command => command.Name == "Song Request").Response.Contains("{ttp}"))
            {
                try
                {
                    string timeToPlay = await GetEstimatedTimeToPlay(track.Id, refreshIfMissing: true);
                    response = response.Replace("{ttp}", timeToPlay);
                }
                catch (Exception exception)
                {
                    Console.WriteLine(exception);
                }
            }

            response = response.Replace("{ttp}", "");
            SendOrAnnounceMessage(response, cmd);
            Logger.Log(LogLevel.Debug, LogSource.Debug, $"Send Chat after {TimeSpan.FromMilliseconds(sw.ElapsedMilliseconds).TotalSeconds}s");

            await CheckAndRefund(source, reward, Enums.RefundCondition.OnSuccess, e);
        }
        catch (Exception ex)
        {
            Logger.LogExc(ex);
        }
        finally
        {
            sw.Stop();
            Logger.Log(LogLevel.Debug, LogSource.Debug, $"AddSong execution time: {sw.ElapsedMilliseconds} ms");
        }

        return queued;
    }

    /// <summary>
    /// The requester's Twitch profile for the queue entry. Returns null when the lookup fails:
    /// by then the song is already in the player's queue, so a failed lookup must not stop
    /// the queue upload and the chat reply.
    /// </summary>
    private static async Task<SimpleTwitchUser> TryGetRequesterAsync(string userId)
    {
        try
        {
            GetUsersResponse x = await TwitchApi.Helix.Users.GetUsersAsync([userId], null, Settings.TwitchAccessToken);
            return x?.Users is { Length: > 0 } ? x.Users[0].ToSimpleUser() : null;
        }
        catch (Exception ex)
        {
            Logger.Warning(LogSource.Twitch, $"Requester lookup for user {userId} failed: {ex.Message}");
            return null;
        }
    }

    public static async Task<WebSocketRequestResult> AddSongFromWebsocket(string trackId, string requester = "")
    {
        switch (Settings.Player)
        {
            case Enums.PlayerType.Spotify:
                {
                    string validationError = ValidateTrackId(trackId);
                    if (validationError != null)
                        return WebSocketRequestResult.Failed(validationError);

                    (bool valid, FullTrack track, string message) = await TryGetValidTrack(trackId, requester);
                    if (!valid)
                        return WebSocketRequestResult.Failed(message);

                    if (!Settings.AddSrtoPlaylistOnly &&
                        !await SpotifyApiHandler.AddToQueue("spotify:track:" + track.Id))
                        return WebSocketRequestResult.Failed("Could not add the song to the Spotify queue. Make sure Spotify is open and playing on a device.");

                    if (Settings.AddSrToPlaylist)
                        await SpotifyApiHandler.AddToPlaylist(track.Id);

                    RequestObject o = BuildRequestObject(track, requester);
                    await UploadToQueue(o);

                    return WebSocketRequestResult.Added(
                        $"{string.Join(", ", track.Artists.Take(2).Select(a => a.Name))} - {track.Name} has been added to the queue.",
                        o,
                        track.Artists.FirstOrDefault()?.Name);
                }

            case Enums.PlayerType.Pear:
                {
                    //string videoId = ExtractYouTubeVideoIdFromText(trackId);
                    string videoId = trackId;

                    if (GlobalObjects.ReqList.Any(r => r.Trackid == videoId))
                    {
                        return WebSocketRequestResult.Failed("That song is already in the queue ");
                    }

                    string title = await WebTitleFetcher.GetWebsiteTitleAsync($"https://www.youtube.com/watch?v={videoId}");
                    string thumbnail = $"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg";

                    RequestObject req = new()
                    {
                        Uuid = Settings.Uuid,
                        Trackid = videoId,
                        PlayerType = nameof(Enums.RequestPlayerType.YouTube),
                        Artist = "",
                        Title = title,
                        Length = "",
                        Requester = requester,
                        Played = 0,
                        Albumcover = thumbnail
                    };

                    bool ok = await PearApi.EnqueueAsync(req.Trackid, Enums.InsertPosition.InsertAfterCurrentVideo);
                    if (ok)
                    {
                        await WaitForSongInQueueAsync(videoId, TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(150));
                        await EnsureOrderAsync();
                        GlobalObjects.ReqList.Add(req);
                    }
                    else
                        return WebSocketRequestResult.Failed("That song is already in the queue ");

                    return WebSocketRequestResult.Added("Song queued successfully.", req);
                }
            case Enums.PlayerType.FooBar2000:
            case Enums.PlayerType.Vlc:
            case Enums.PlayerType.Qobuz:
            case Enums.PlayerType.BrowserCompanion:
                return WebSocketRequestResult.Failed("This player type does not support song requests via the API. Please use Spotify Web or YTM Desktop.");

            default:
                return WebSocketRequestResult.Failed("No player selected. Please select a player on the main window.");
        }
    }

    /// <summary>
    /// Tells Twitch chat what happened to a WebSocket song request, if the matching option is on.
    /// Added songs use the response of the Song Request command, so chat reads the same for every request source.
    /// </summary>
    public static async Task SendWebSocketRequestReplyAsync(WebSocketRequestResult result, string requester)
    {
        try
        {
            if (!(result.Success ? Settings.WebSocketChatRequestAdded : Settings.WebSocketChatRequestFailed))
                return;
            if (!CanSendWebSocketReply())
                return;

            requester = GetWebSocketChatName(requester);

            if (!result.Success)
            {
                // Without a requester, "@{user} ..." templates leave a lone "@" behind.
                string error = CleanFormatString(Regex.Replace(result.Message ?? "", @"@(?=\s|$)", ""));
                bool namesRequester = Regex.IsMatch(error, $@"(?<!\w){Regex.Escape(requester)}(?!\w)", RegexOptions.IgnoreCase);
                if (requester.Length > 0 && !namesRequester)
                    error = $"@{requester} {error}";
                if (error.Length > 0)
                    await SendChatMessage(error);
                return;
            }

            TwitchCommand cmd = Settings.Commands.FirstOrDefault(c => c.CommandType == Enums.CommandType.SongRequest);
            string response = await CreateWebSocketSuccessResponseAsync(result, requester, cmd?.Response);
            if (cmd != null)
                SendOrAnnounceMessage(response, cmd);
            else
                await SendChatMessage(response);
        }
        catch (Exception ex)
        {
            Logger.Error(LogSource.Twitch, "Could not send the WebSocket request reply to chat.", ex);
        }
    }

    /// <summary>Posts the result of a WebSocket command other than a song request, if that option is on.</summary>
    public static async Task SendWebSocketCommandReplyAsync(string message)
    {
        try
        {
            if (Settings.WebSocketChatCommands && CanSendWebSocketReply())
                await SendChatMessage(message);
        }
        catch (Exception ex)
        {
            Logger.Error(LogSource.Twitch, "Could not send the WebSocket command reply to chat.", ex);
        }
    }

    /// <summary>Requester name for chat templates, which add their own "@". Empty when the client didn't send one.</summary>
    private static string GetWebSocketChatName(string requester) =>
        string.IsNullOrWhiteSpace(requester) || requester == QueueAddData.DefaultRequester
            ? ""
            : requester.Trim().TrimStart('@');

    private static bool CanSendWebSocketReply()
    {
        if (TwitchApi != null && Settings.TwitchUser != null && Settings.TwitchChatAccount != null)
            return CheckLiveStatus();

        Logger.Warning(LogSource.Twitch, "WebSocket reply not sent to chat: Twitch is not connected.");
        return false;
    }

    private static async Task<string> CreateWebSocketSuccessResponseAsync(WebSocketRequestResult result, string requester, string template)
    {
        RequestObject request = result.Request;
        string artist = request.Artist ?? "";
        string song = artist.Length > 0 ? $"{artist} - {request.Title}" : request.Title;

        // The template is written for a known requester ("requested by @{user}").
        if (requester.Length == 0 || string.IsNullOrWhiteSpace(template))
            return $"{song} has been added to the queue.";

        // YouTube requests only have a title: drop "{artist} - " instead of leaving a lone dash.
        if (artist.Length == 0)
            template = Regex.Replace(template, @"\{(single_)?artist\}(\s+-)?\s*", "");

        int position = Settings.Player == Enums.PlayerType.Spotify
            ? GetSpotifyRequestPosition(request.Trackid)
            : GetPendingRequestPosition(request.Trackid);
        string timeToPlay = template.Contains("{ttp}")
            ? await GetEstimatedTimeToPlay(request.Trackid, refreshIfMissing: true)
            : "";

        return CleanFormatString(ReplaceParameters(template, new Dictionary<string, string>
        {
            { "user", requester },
            { "song", song },
            { "artist", artist },
            { "single_artist", result.SingleArtist ?? artist },
            { "title", request.Title ?? "" },
            { "maxreq", "" },
            { "userreq", $"{CountUserRequestsInQueue(null, requester)}" },
            { "position", $"{position}" },
            { "pos", $"{position}" },
            { "ttp", timeToPlay },
            { "errormsg", "" }
        }));
    }

    private static string GetAccessToken(Enums.TwitchAccount account)
    {
        return account == Enums.TwitchAccount.Main
            ? Settings.TwitchAccessToken
            : Settings.TwitchBotToken;
    }

    private static void SetAccessToken(Enums.TwitchAccount account, string token)
    {
        if (account == Enums.TwitchAccount.Main)
            Settings.TwitchAccessToken = token;
        else
            Settings.TwitchBotToken = token;
    }

    private static User GetLinkedUser(Enums.TwitchAccount account)
    {
        return account == Enums.TwitchAccount.Main
            ? Settings.TwitchUser
            : Settings.TwitchBotUser;
    }

    private static void SetLinkedUser(Enums.TwitchAccount account, User user)
    {
        if (account == Enums.TwitchAccount.Main)
            Settings.TwitchUser = user;
        else
            Settings.TwitchBotUser = user;
    }

    private static TwitchAPI GetApiInstance(Enums.TwitchAccount account)
    {
        return account == Enums.TwitchAccount.Main
            ? TwitchApi
            : _twitchApiBot;
    }

    private static void SetApiInstance(Enums.TwitchAccount account, TwitchAPI api)
    {
        if (account == Enums.TwitchAccount.Main)
            TwitchApi = api;
        else
            _twitchApiBot = api;
    }

    private static ValidateAccessTokenResponse GetTokenCheck(Enums.TwitchAccount account)
    {
        return account == Enums.TwitchAccount.Main
            ? TokenCheck
            : BotTokenCheck;
    }

    private static void SetTokenCheck(Enums.TwitchAccount account, ValidateAccessTokenResponse tokenCheck)
    {
        if (account == Enums.TwitchAccount.Main)
            TokenCheck = tokenCheck;
        else
            BotTokenCheck = tokenCheck;
    }

    private static void SetTokenExpiredFlag(Enums.TwitchAccount account, bool expired)
    {
        if (account == Enums.TwitchAccount.Main)
            GlobalObjects.TwitchUserTokenExpired = expired;
        else
            GlobalObjects.TwitchBotTokenExpired = expired;
    }

    private static string GetLoginButtonText(Enums.TwitchAccount account)
    {
        return account == Enums.TwitchAccount.Main ? "Login (Main)" : "Login (Bot)";
    }

    private static string GetExpiredTokenMessage(Enums.TwitchAccount account)
    {
        return account == Enums.TwitchAccount.Main
            ? "Your Twitch Account token has expired. Please login again with Twitch"
            : "Your Twitch Bot Account token has expired. Please login again with Twitch";
    }

    private static List<string> GetMissingScopes(IEnumerable<string> requiredScopes, IEnumerable<string> grantedScopes)
    {
        HashSet<string> granted = new HashSet<string>(
            grantedScopes ?? Enumerable.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);

        return (requiredScopes ?? Enumerable.Empty<string>())
            .Where(scope => !string.IsNullOrWhiteSpace(scope) && !granted.Contains(scope))
            .ToList();
    }

    private static async Task<bool> ShowExpiredTokenDialogAndReconnectAsync(Enums.TwitchAccount account)
    {
        bool reconnectRequested = false;

        await Application.Current.Dispatcher.Invoke(async () =>
        {
            if (account == Enums.TwitchAccount.Main)
                AppShellBridge.Current?.SetTwitchApiState(ConnectionIndicatorState.Error);

            IAppShell shell = AppShellBridge.Current;
            if (shell != null)
            {
                MessageDialogResult msgResult = await shell.ShowMessageAsync(
                    "Twitch Account Issues",
                    GetExpiredTokenMessage(account),
                    MessageDialogStyle.AffirmativeAndNegative,
                    new MetroDialogSettings
                    {
                        AffirmativeButtonText = GetLoginButtonText(account),
                        NegativeButtonText = "Cancel"
                    });

                if (msgResult == MessageDialogResult.Affirmative)
                {
                    reconnectRequested = true;
                    ApiConnect(account);
                }
            }
        });

        return reconnectRequested;
    }

    private static async Task<bool> HandleMissingScopesAsync(Enums.TwitchAccount account, List<string> missingItems)
    {
        if (missingItems == null || !missingItems.Any())
            return false;

        MessageDialogResult msgResult = await AppDialog.ShowAsync(
            "Missing Twitch Scopes",
            $"You are missing the following scopes: {string.Join(", ", missingItems)}.\nThis can be resolved by logging out of Twitch and re-login.\n\nWould you like to logout now?",
            MessageDialogStyle.AffirmativeAndNegative,
            new MetroDialogSettings
            {
                AffirmativeButtonText = GetLoginButtonText(account),
                NegativeButtonText = "Cancel"
            });

        if (msgResult != MessageDialogResult.Affirmative)
            return false;

        if (account == Enums.TwitchAccount.Main)
        {
            Settings.TwitchUser = null;
            Settings.TwitchAccessToken = "";
            TwitchApi = null;
        }
        else
        {
            Settings.TwitchBotUser = null;
            Settings.TwitchBotToken = "";
            _twitchApiBot = null;
        }

        RefreshSelectedChatAccount();
        ApiConnect(account);
        return true;
    }

    private static async Task UpdateShellTwitchApiStateAsync(User user)
    {
        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            AppShellBridge.Current?.SetTwitchApiState(ConnectionIndicatorState.Connected);
            Logger.Info(LogSource.Twitch, $"Logged into Twitch API ({user.DisplayName})");
        });
    }

    /// <summary>
    /// Logs diagnostic information about Twitch account initialization state.
    /// Used for troubleshooting timing-dependent initialization issues.
    /// </summary>
    private static void LogTwitchAccountDiagnostics(string context)
    {
        try
        {
            string twAccEmpty = string.IsNullOrEmpty(Settings.TwAcc) ? "TRUE" : $"false ('{Settings.TwAcc}')";
            string mainUserPresent = Settings.TwitchUser != null ? $"TRUE ('{Settings.TwitchUser.Login}')" : "FALSE";
            string botUserPresent = Settings.TwitchBotUser != null ? $"TRUE ('{Settings.TwitchBotUser.Login}')" : "FALSE";
            string mainTokenPresent = !string.IsNullOrWhiteSpace(Settings.TwitchAccessToken) ? $"TRUE ({Settings.TwitchAccessToken.Length} chars)" : "FALSE";
            string botTokenPresent = !string.IsNullOrWhiteSpace(Settings.TwitchBotToken) ? $"TRUE ({Settings.TwitchBotToken.Length} chars)" : "FALSE";

            Logger.Debug(LogSource.Twitch,
                $"[{context}] Twitch Account Diagnostics: " +
                $"TwAccEmpty={twAccEmpty}, " +
                $"MainUserPresent={mainUserPresent}, " +
                $"BotUserPresent={botUserPresent}, " +
                $"MainTokenPresent={mainTokenPresent}, " +
                $"BotTokenPresent={botTokenPresent}");
        }
        catch (Exception ex)
        {
            Logger.Warning(LogSource.Twitch, $"[{context}] Failed to log diagnostics: {ex.Message}");
        }
    }

    public static bool RefreshSelectedChatAccount()
    {
        // Log startup diagnostics for troubleshooting initialization order issues
        LogTwitchAccountDiagnostics("RefreshSelectedChatAccount");

        // Scenario 1: TwAcc matches main user (or is empty and main exists)
        if (Settings.TwitchUser != null &&
            (string.Equals(Settings.TwAcc, Settings.TwitchUser.Login, StringComparison.OrdinalIgnoreCase) ||
             string.IsNullOrEmpty(Settings.TwAcc)))
        {
            Settings.TwOAuth = $"oauth:{Settings.TwitchAccessToken}";
            Settings.TwitchChatAccount = new TwitchChatAccount
            {
                Id = Settings.TwitchUser.Id,
                Name = Settings.TwitchUser.Login,
                Token = Settings.TwOAuth
            };
            if (string.IsNullOrEmpty(Settings.TwAcc))
            {
                Settings.TwAcc = Settings.TwitchUser.Login;
                Logger.Info(LogSource.Twitch, $"RefreshSelectedChatAccount: TwAcc was empty, auto-populated with main user '{Settings.TwitchUser.Login}'");
            }
            Logger.Info(LogSource.Twitch, $"RefreshSelectedChatAccount: Selected main user '{Settings.TwitchUser.Login}' for chat");
            return true;
        }

        // Scenario 2: TwAcc matches bot user explicitly
        if (Settings.TwitchBotUser != null &&
            string.Equals(Settings.TwAcc, Settings.TwitchBotUser.Login, StringComparison.OrdinalIgnoreCase))
        {
            Settings.TwOAuth = $"oauth:{Settings.TwitchBotToken}";
            Settings.TwitchChatAccount = new TwitchChatAccount
            {
                Id = Settings.TwitchBotUser.Id,
                Name = Settings.TwitchBotUser.Login,
                Token = Settings.TwOAuth
            };
            Logger.Info(LogSource.Twitch, $"RefreshSelectedChatAccount: Selected bot user '{Settings.TwitchBotUser.Login}' for chat");
            return true;
        }

        // Fallback 1: TwAcc is empty and no explicit match, but bot user exists -> use bot as fallback
        if (string.IsNullOrEmpty(Settings.TwAcc) && Settings.TwitchBotUser != null)
        {
            Settings.TwOAuth = $"oauth:{Settings.TwitchBotToken}";
            Settings.TwitchChatAccount = new TwitchChatAccount
            {
                Id = Settings.TwitchBotUser.Id,
                Name = Settings.TwitchBotUser.Login,
                Token = Settings.TwOAuth
            };
            Settings.TwAcc = Settings.TwitchBotUser.Login;
            Logger.Info(LogSource.Twitch, $"RefreshSelectedChatAccount: TwAcc empty, fell back to bot user '{Settings.TwitchBotUser.Login}' for chat");
            return true;
        }

        // No valid chat account available
        Settings.TwitchChatAccount = null;
        Logger.Warning(LogSource.Twitch, $"RefreshSelectedChatAccount: No matching Twitch chat account. TwAcc='{Settings.TwAcc}', MainUser={Settings.TwitchUser?.Login ?? "null"}, BotUser={Settings.TwitchBotUser?.Login ?? "null"}");
        return false;
    }

    public static void ApiConnect(Enums.TwitchAccount account)
    {
        try
        {
            Random random = new Random();
            int salt = random.Next(1, 1000);

            // Release any previous listeners so retries don't hit "prefix already registered".
            _activeOAuth?.Dispose();
            ImplicitOAuth oAuth = new(salt);
            _activeOAuth = oAuth;
            _pendingOAuthAccount = account;

            oAuth.OnRevcievedValues += async (state, token) =>
            {
                try
                {
                    Logger.Info(
                        LogSource.Twitch,
                        $"Twitch OAuth callback received. Account={account}, StateMatch={string.Equals(state, _pendingOAuthState, StringComparison.Ordinal)}, TokenEmpty={string.IsNullOrWhiteSpace(token)}");

                    if (!string.Equals(state, _pendingOAuthState, StringComparison.Ordinal))
                    {
                        Logger.Warning(
                            LogSource.Twitch,
                            $"Twitch OAuth state mismatch. Expected='{_pendingOAuthState}', Received='{state}'");
                        return;
                    }

                    if (string.IsNullOrWhiteSpace(token))
                    {
                        Logger.Warning(LogSource.Twitch, $"Twitch OAuth returned an empty token for {account}.");
                        return;
                    }

                    SetAccessToken(account, token);

                    Logger.Info(
                        LogSource.Twitch,
                        $"Stored Twitch token for {account}. TokenLength={token.Length}");

                    ConfigHandler.WriteAllConfig(Settings.Export());

                    await InitializeApi(account);

                    if (string.IsNullOrWhiteSpace(Settings.TwChannel) && Settings.TwitchUser != null)
                        Settings.TwChannel = Settings.TwitchUser.Login;

                    RefreshSelectedChatAccount();

                    ForceDisconnect = true;
                    ConnectTwitchChatClient();

                    dynamic telemetryPayload = new
                    {
                        uuid = Settings.Uuid,
                        tst = DateTime.UtcNow.ToUnixEpochDate(),
                        twitch_id = Settings.TwitchUser?.Id ?? "",
                        twitch_name = Settings.TwitchUser?.DisplayName ?? "",
                        vs = GlobalObjects.AppVersion,
                        playertype = GlobalObjects.GetReadablePlayer(),
                    };

                    string json = Json.Serialize(telemetryPayload);
                    await SongifyApi.PostTelemetryAsync(json);
                }
                catch (Exception ex)
                {
                    Logger.LogExc(ex);
                }
                finally
                {
                    // Only release our own listeners: a newer ApiConnect may have replaced _activeOAuth
                    // while this handler was awaiting, and its listeners/state must stay intact.
                    oAuth.Dispose();
                    if (ReferenceEquals(_activeOAuth, oAuth))
                    {
                        _activeOAuth = null;
                        _pendingOAuthState = null;
                        _pendingOAuthAccount = null;
                    }
                    await RefreshSettingsWindowAsync();
                }
            };

            _pendingOAuthState = oAuth.RequestClientAuthorization();
            _currentState = _pendingOAuthState;

            Logger.Info(
                LogSource.Twitch,
                $"Started Twitch OAuth for {account}. State={_pendingOAuthState}");
        }
        catch (Exception ex)
        {
            Logger.LogExc(ex);
        }
    }

    private static Task RefreshSettingsWindowAsync() =>
        SettingsUi.RefreshAsync(resetTwitch: true);

    public static async Task InitializeApi(Enums.TwitchAccount twitchAccount)
    {
        TwitchAPI api = new TwitchAPI
        {
            Settings =
        {
            ClientId = ClientId,
            AccessToken = GetAccessToken(twitchAccount)
        }
        };

        SetApiInstance(twitchAccount, api);

        ValidateAccessTokenResponse validatedToken = null;
        Stopwatch sw = Stopwatch.StartNew();

        try
        {
            validatedToken = await api.Auth.ValidateAccessTokenAsync(GetAccessToken(twitchAccount));
            SetTokenCheck(twitchAccount, validatedToken);
            Logger.Info(LogSource.Twitch, $"Twitch token validation ({twitchAccount}) took {sw.ElapsedMilliseconds} ms.");
        }
        catch (HttpRequestException ex)
        {
            Logger.Warning(
                LogSource.Twitch,
                "HTTP error occurred during Twitch token validation.",
                ex
            );
        }
        catch (Exception ex)
        {
            Logger.Error(
                LogSource.Twitch,
                "Unexpected exception during Twitch token validation.",
                ex
            );
        }

        if (validatedToken == null)
        {
            // Without this the expired-token dialog below is invisible in the log while it waits for the user.
            Logger.Warning(LogSource.Twitch, $"Twitch token for {twitchAccount} is invalid or expired; asking the user to log in again.");
            SetTokenExpiredFlag(twitchAccount, true);
            await ShowExpiredTokenDialogAndReconnectAsync(twitchAccount);
            return;
        }

        List<string> missingItems = GetMissingScopes(Scopes.GetScopes(), validatedToken.Scopes);
        if (await HandleMissingScopesAsync(twitchAccount, missingItems))
            return;

        DateTime tokenExpiryDate = DateTime.UtcNow.AddSeconds(validatedToken.ExpiresIn);

        if (twitchAccount == Enums.TwitchAccount.Main)
            Settings.TwitchAccessTokenExpiryDate = tokenExpiryDate;
        else
            Settings.BotAccessTokenExpiryDate = tokenExpiryDate;

        SetTokenExpiredFlag(twitchAccount, false);

        _userId = validatedToken.UserId;

        GetUsersResponse users = await api.Helix.Users.GetUsersAsync(
            new List<string> { _userId },
            null,
            GetAccessToken(twitchAccount));

        User user = users?.Users?.FirstOrDefault();
        if (user == null)
            return;

        SetLinkedUser(twitchAccount, user);

        if (twitchAccount == Enums.TwitchAccount.Main)
        {
            Settings.TwitchChannelId = user.Id;
            Settings.TwChannel = user.Login;

            await UpdateShellTwitchApiStateAsync(user);

            GetUserChatColorResponse chatColorResponse =
                await api.Helix.Chat.GetUserChatColorAsync(
                    new List<string> { user.Id },
                    Settings.TwitchAccessToken);

            Settings.TwitchUserColor = chatColorResponse?.Data != null && chatColorResponse.Data.Any()
                ? chatColorResponse.Data[0].Color
                : "#f8953c";

            ConfigHandler.WriteAllConfig(Settings.Export());

            InitTwitchUserSyncTimer();
            long beforeSyncMs = sw.ElapsedMilliseconds;
            await RunTwitchUserSync();
            Logger.Info(LogSource.Twitch, $"Twitch user sync took {sw.ElapsedMilliseconds - beforeSyncMs} ms.");
        }

        RefreshSelectedChatAccount();

        if (twitchAccount == Enums.TwitchAccount.Main)
            _ = TwitchApi != null ? StartOrRestartAsync() : StopAsync();
    }

    public static void ConnectTwitchChatClient()
    {
        try
        {
            if (!RefreshSelectedChatAccount())
            {
                Logger.Warning(LogSource.Twitch, "No valid chat account (user/bot) available.");
                return;
            }

            if (Settings.TwitchChatAccount == null)
            {
                Logger.Warning(LogSource.Twitch, "TwitchChatAccount is null.");
                return;
            }

            if (string.IsNullOrWhiteSpace(Settings.TwAcc) ||
                string.IsNullOrWhiteSpace(Settings.TwOAuth) ||
                string.IsNullOrWhiteSpace(Settings.TwChannel))
            {
                Application.Current?.Dispatcher?.Invoke(() =>
                {
                    AppShellBridge.Current?.SetStatusText("Please fill in Twitch credentials.");
                });
                return;
            }

            if (CooldownTimer != null) CooldownTimer.Elapsed += CooldownTimer_Elapsed;
            if (SkipCooldownTimer != null) SkipCooldownTimer.Elapsed += SkipCooldownTimer_Elapsed;

            InitializeCommands(Settings.Commands);

            // your existing connect logic continues here
            // and should use Settings.TwitchChatAccount
        }
        catch (Exception ex)
        {
            Logger.Error(LogSource.Twitch, "Couldn't connect to Twitch.", ex);
        }
    }

    public static async Task<bool> CheckStreamIsUp()
    {
        try
        {
            if (TokenCheck == null) return false;
            if (TwitchApi == null) return false;
            if (Settings.TwitchUser == null) return false;
            if (string.IsNullOrEmpty(Settings.TwitchAccessToken)) return false;
            GetStreamsResponse x = await TwitchApi.Helix.Streams.GetStreamsAsync(null, 20, null, null,
                [Settings.TwitchUser.Id], null, Settings.TwitchAccessToken);
            if (x.Streams.Length != 0 && x.Streams[0].Type == "live")
            {
                Settings.StreamId = x.Streams[0].Id;
                return true;
            }

            Settings.StreamId = null;
            return false;
        }
        catch (Exception e)
        {
            Logger.LogExc(e);
            return false;
        }
    }

    public static void DisposeTwitchUserSyncTimer()
    {
        if (!_syncTimerHooked) return;
        TwitchUserSyncTimer.Stop();
        TwitchUserSyncTimer.Tick -= TwitchUserSyncTimer_Tick; // <-- unsubscribe
        _syncTimerHooked = false;
    }

    public static async Task EnsureOrderAsync()
    {
        await Task.Delay(250); // tiny settle delay

        // queue snapshot (once!)
        List<Song> queue = await PearApi.GetQueueAsync();
        if (queue == null || queue.Count == 0) return;

        PearResponse nowPlaying = await PearApi.GetNowPlayingAsync();
        Song playhead = PearApi.ResolvePlayhead(queue, nowPlaying?.VideoId);
        int currentIdx = playhead == null ? -1 : queue.FindIndex(q => q.Pos == playhead.Pos);
        if (currentIdx < 0) currentIdx = 0;
        string currentId = queue[currentIdx].Id;

        // pending snapshot (distinct, exclude what's playing)
        List<RequestObject> pending = GlobalObjects.ReqList
            .Where(r => r.Played == 0 && r.Trackid != currentId && r.Requester != "YouTube")
            .GroupBy(r => r.Trackid)
            .Select(g => g.First())
            .ToList();

        // also make sure each pending item is still in the queue
        pending = pending.Where(p => queue.Any(q => q.Id == p.Trackid)).ToList();
        if (pending.Count == 0) return;

        // reorder using one local list; search only after current
        for (int i = 0; i < pending.Count; i++)
        {
            string id = pending[i].Trackid;
            int desired = currentIdx + 1 + i;

            int current = FindIndexAfter(queue, id, currentIdx);
            if (current == -1 || current == desired) continue;

            await PearApi.MoveQueueItemAsync(current, desired);

            MoveLocal(queue, current, desired);
        }

        await GlobalObjects.QueueUpdateQueueWindow();
    }

    public static async void ExecuteChatCommand(ChannelChatMessage msg)
    {
        try
        {
            if (GlobalObjects.TwitchUsers.Count == 0)
            {
                await RunTwitchUserSync();
            }

            TwitchUser existingUser = GlobalObjects.TwitchUsers.FirstOrDefault(o => o.UserId == msg.ChatterUserId);
            List<int> userLevels = await GetUserLevels(msg.ChatterUserId, msg.BroadcasterUserId, msg.IsModerator, msg.IsVip, msg.IsSubscriber, msg.IsBroadcaster);
            int subtier = int.Parse(GlobalObjects.Subscribers.Where(s => s.UserId == msg.ChatterUserId)
                // Helix tier is a string like "1000"/"2000"/"3000"
                .OrderByDescending(s => int.Parse(s.Tier))
                .FirstOrDefault()?.Tier ?? "0") / 1000;

            if (existingUser == null)
            {
                Tuple<bool?, ChannelFollower> isUserFollowing = await GetIsUserFollowing(msg.ChatterUserId, Settings.TwitchUser.Id);
                existingUser = new TwitchUser
                {
                    DisplayName = msg.ChatterUserName,
                    FollowInformation = isUserFollowing.Item1 == true ? isUserFollowing.Item2 : null,
                    IsFollowing = isUserFollowing.Item1,
                    IsSrBlocked = IsUserBlocked(msg.ChatterUserName),
                    LastCommandTime = null,
                    SubTier = int.Parse(GlobalObjects.Subscribers.Where(s => s.UserId == msg.ChatterUserId)
                        // Helix tier is a string like "1000"/"2000"/"3000"
                        .OrderByDescending(s => int.Parse(s.Tier))
                        .FirstOrDefault()?.Tier ?? "0") / 1000,
                    UserId = msg.ChatterUserId,
                    UserLevels = userLevels,
                    UserName = msg.ChatterUserLogin
                };
                Logger.Warning(LogSource.Twitch, $"User {msg.ChatterUserName} ({msg.ChatterUserId}) not found. Adding manually.");
                existingUser = await GlobalObjects.AddTwitchUserAsync(existingUser);
            }
            else
            {
                existingUser.Update(msg.ChatterUserLogin, msg.ChatterUserName, userLevels, existingUser.IsFollowing != null && (bool)existingUser.IsFollowing, subtier);
            }

            string commandToken = msg.Message.Text.Split([' '], 2, StringSplitOptions.RemoveEmptyEntries)[0];
            TwitchCommandParams cmdParams = new()
            {
                Subtier = subtier,
                ExistingUser = existingUser,
                UserLevels = userLevels
            };
            (bool dispatched, bool knownButDisabled) = await TwitchCommandHandler.TryExecuteCommand(msg, cmdParams);

            if (knownButDisabled)
            {
                Logger.Warning(LogSource.Twitch,
                    $"Command \"{commandToken}\" by {msg.ChatterUserName}: Not executed (registered but disabled).");
                if (!Settings.ReplyWhenCommandDisabled)
                    return;
                string disabledTemplate = Settings.BotRespCommandDisabled;
                if (!string.IsNullOrWhiteSpace(disabledTemplate))
                {
                    Dictionary<string, string> disabledParams = new()
                    {
                        { "user", msg.ChatterUserName },
                        { "cmd", commandToken },
                        { "req", "" },
                        { "artist", "" },
                        { "single_artist", "" },
                        { "title", "" },
                        { "errormsg", "" },
                        { "maxlength", Settings.MaxSongLength.ToString() },
                        { "maxreq", Settings.TwSrMaxReq.ToString() },
                        { "userreq", "" },
                        { "song", "" },
                        { "playlist_name", "" },
                        { "playlist_url", "" },
                        { "votes", "" },
                        { "cd", "" },
                        { "url", "" },
                        { "queue", "" },
                        { "commands", "" },
                        { "userlevel", "" },
                        { "ttp", "" },
                        { "reason", "" },
                        { "pos", "" },
                        { "songs", "" },
                    };
                    string response = ReplaceParameters(disabledTemplate, disabledParams);
                    await SendChatMessage(response);
                }
            }
            else if (!dispatched)
            {
                Logger.Warning(LogSource.Twitch,
                    $"Command \"{commandToken}\" by {msg.ChatterUserName}: Not executed (not a Songify command).");
            }
            else if (!string.IsNullOrEmpty(cmdParams.SkipReason))
            {
                Logger.Warning(LogSource.Twitch,
                    $"Command \"{commandToken}\" by {msg.ChatterUserName}: Not executed ({cmdParams.SkipReason}).");
            }
            else
            {
                NotifySpotifyRelatedActivity();
                Logger.Info(LogSource.Twitch,
                    $"Command \"{commandToken}\" by {msg.ChatterUserName}: Executed successfully.");
            }
        }
        catch (Exception ex)
        {
            Logger.LogExc(ex);
        }
    }

    /// <summary>
    /// Splits the input on whitespace and tries to extract a YouTube Video ID
    /// from each token. Returns the first found ID, or null if none found.
    /// </summary>
    /// <param name="input">A string that may contain a YouTube URL among other text.</param>
    /// <returns>YouTube video ID, or null if not found.</returns>
    public static string ExtractYouTubeVideoIdFromText(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return null;

        // Split on whitespace
        string[] tokens = input.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);

        return tokens.Select(ExtractYouTubeVideoId).FirstOrDefault(videoId => !string.IsNullOrEmpty(videoId));
    }

    /// <param name="notifyChat">Tell chat when the search fails. Off for callers that report errors themselves.</param>
    public static async Task<string> GetTrackIdFromInput(string input, bool notifyChat = true)
    {
        if (string.IsNullOrEmpty(input))
        {
            return "";
        }

        if (input.StartsWith("https://spotify.link/") || input.StartsWith("https://open.spotify.com/s/"))
        {
            input = await GetFullSpotifyUrl(input);
            //return "shortened";
        }

        if (input.StartsWith("spotify:track:"))
        {
            // search for a track with the id
            return input.Replace("spotify:track:", "");
        }

        // If the input is a Spotify episode, return an empty string
        if (input.StartsWith("https://open.spotify.com/episode/") || input.Contains("/episode/"))
        {
            return "episode";
        }

        // If the input is a Spotify episode, return an empty string
        if (input.StartsWith("https://open.spotify.com/artist/") || input.Contains("/artist/"))
        {
            return "artist";
        }

        // If the input is a Spotify episode, return an empty string
        if (input.StartsWith("https://open.spotify.com/album/") || input.Contains("/album/"))
        {
            return "album";
        }

        // If the input is a Spotify episode, return an empty string
        if (input.StartsWith("https://open.spotify.com/playlist/") || input.Contains("/playlist/"))
        {
            return "playlist";
        }

        // If the input is a Spotify episode, return an empty string
        if (input.StartsWith("https://open.spotify.com/audiobook/") || input.Contains("/audiobook/"))
        {
            return "audiobook";
        }

        if (input.StartsWith("https://open.spotify.com/"))
        {
            // Extract the ID using regular expressions
            Match match = Regex.Match(input, @"/track/([A-Za-z0-9]{22})(?![A-Za-z0-9])");

            if (match.Success)
            {
                string trackId = match.Groups[1].Value;
                return trackId;
            }
            //return input.Replace("https://open.spotify.com/track/", "").Split('?')[0];
        }

        // search for a track with a search string from chat
        //SearchItem searchItem = SpotifyApiHandler.FindTrack(HttpUtility.UrlEncode(input));
        FullTrack searchItem = await SpotifyApiHandler.FindTrack(input);
        if (searchItem == null)
        {
            if (notifyChat)
                await SendChatMessage("An error occurred while searching for the track.");
            return "";
        }

        if (searchItem.Restrictions is { Count: > 0 })
        {
            Logger.Info(LogSource.Songrequest,
                $"Search result has restrictions: {string.Join(", ", searchItem.Restrictions.Select(kv => $"{kv.Key}={kv.Value}"))}");
        }

        return searchItem.Id;

        // if a track was found convert the object to FullTrack (easier use than searchItem)
    }

    public static async Task HandleBitsSongRequest(string userId, string userName,
        string userInput, string channel)
    {
        NotifySpotifyRelatedActivity();
        userInput = NormalizeRequestInput(userInput);

        TwitchUser existingUser = GlobalObjects.TwitchUsers.FirstOrDefault(o => o.UserId == userId);

        int subtier = int.Parse(GlobalObjects.Subscribers.Where(s => s.UserId == userId)
              // Helix tier is a string like "1000"/"2000"/"3000"
              .OrderByDescending(s => int.Parse(s.Tier))
              .FirstOrDefault()?.Tier ?? "0") / 1000;

        if (existingUser == null)
        {
            Tuple<bool?, ChannelFollower> isUserFollowing = await GetIsUserFollowing(userId, Settings.TwitchUser.Id);
            existingUser = new TwitchUser
            {
                DisplayName = userName,
                FollowInformation = isUserFollowing.Item1 == true ? isUserFollowing.Item2 : null,
                IsFollowing = isUserFollowing.Item1,
                IsSrBlocked = IsUserBlocked(userName),
                LastCommandTime = null,
                SubTier = subtier,
                UserId = userId,
                UserLevels = null,
                UserName = userName
            };
            Logger.Warning(LogSource.Twitch, $"User {userName} ({userId}) not found. Added manually");
            existingUser = await GlobalObjects.AddTwitchUserAsync(existingUser);
        }

        // Do nothing if the user is blocked, don't even reply
        if (IsUserBlocked(userName))
        {
            return;
        }

        TwitchRequestUser user = new()
        {
            Channel = channel,
            DisplayName = userName,
            UserId = userId,
            Message = userInput,
            IsBroadcaster = false
        };

        if (string.IsNullOrWhiteSpace(userInput))
        {
            await SendChatMessage("No query provided.");
            return;
        }

        RequestInputClassification bitsClassification = ClassifyRequestInput(userInput);
        Logger.Info(LogSource.Songrequest,
            $"[Bits] Intake classified as '{bitsClassification.Label}' (confidence={bitsClassification.Confidence}, requestedPlayer={(bitsClassification.RequestedPlayerType?.ToString() ?? "none")}, activePlayer={Settings.Player}, user={userName})");

        if (ShouldEnforceOwnership(bitsClassification) &&
            !await EnsureRequestOwnershipOrRespondAsync(user, bitsClassification.RequestedPlayerType.Value,
                Enums.SongRequestSource.Reward))
        {
            return;
        }

        switch (Settings.Player)
        {
            case Enums.PlayerType.Spotify:
                Logger.Info(LogSource.Songrequest,
                    $"[Bits] Dispatching request to Spotify handler (user={userName})");

                if (SpotifyApiHandler.Client == null)
                {
                    await SendChatMessage("It seems that Spotify is not connected right now.");
                    return;
                }

                await AddSong(await GetTrackIdFromInput(userInput), user, Enums.SongRequestSource.Reward, existingUser);
                break;

            case Enums.PlayerType.Pear:
                Logger.Info(LogSource.Songrequest,
                    $"[Bits] Dispatching request to Pear/YouTube handler (user={userName})");

                await AddYtSong(userInput, user, Enums.SongRequestSource.Reward, existingUser);
                break;

            case Enums.PlayerType.WindowsPlayback:
            case Enums.PlayerType.FooBar2000:
            case Enums.PlayerType.Vlc:
            case Enums.PlayerType.Qobuz:
            case Enums.PlayerType.BrowserCompanion:
            default:
                await SendChatMessage("No player selected. Go to Settings -> Player and select a player.");
                return;
        }
    }

    public static async Task HandleChannelPointSongRequest(bool isBroadcaster, string userId, string userName,
        string userInput, string channel, string rewardId, string redemptionId)
    {
        try
        {
            await HandleChannelPointSongRequestCore(isBroadcaster, userId, userName, userInput, channel, rewardId,
                redemptionId);
        }
        catch (Exception ex)
        {
            // Without this the exception ends up in the EventSub client and the viewer
            // gets no reply and no refund.
            Logger.Error(LogSource.Songrequest, $"[Reward] Song request by {userName} failed.", ex);
            try
            {
                TwitchRequestUser user = new(channel, userName, userId, userInput, isBroadcaster);
                await SendChatMessage($"@{userName} Something went wrong with your song request. Please try again.");
                await CheckAndRefund(Enums.SongRequestSource.Reward, new RewardInfo
                {
                    Channel = channel,
                    RedemptionId = redemptionId,
                    RewardId = rewardId
                }, Enums.RefundCondition.SongAddedButError, user);
            }
            catch (Exception inner)
            {
                Logger.Error(LogSource.Songrequest, "[Reward] Could not report the failed song request.", inner);
            }
        }
    }

    private static async Task HandleChannelPointSongRequestCore(bool isBroadcaster, string userId, string userName,
        string userInput, string channel, string rewardId, string redemptionId)
    {
        NotifySpotifyRelatedActivity();
        userInput = NormalizeRequestInput(userInput);

        TwitchUser existingUser = GlobalObjects.TwitchUsers.FirstOrDefault(o => o.UserId == userId);

        // The background sync has not seen this user yet: fetch their roles directly
        // instead of syncing the whole chat.
        if (existingUser == null)
            await RefreshRolesForUserAsync(userId);

        List<int> userLevels = await GetUserLevels(userId, Settings.TwitchUser.Id);
        int subtier = GetSubTier(userId);

        if (existingUser == null)
        {
            Tuple<bool?, ChannelFollower> isUserFollowing = await GetIsUserFollowing(userId, Settings.TwitchUser.Id);
            existingUser = new TwitchUser
            {
                DisplayName = userName,
                FollowInformation = isUserFollowing.Item1 == true ? isUserFollowing.Item2 : null,
                IsFollowing = isUserFollowing.Item1,
                IsSrBlocked = IsUserBlocked(userName),
                LastCommandTime = null,
                SubTier = subtier,
                UserId = userId,
                UserLevels = userLevels,
                UserName = userName
            };
            Logger.Warning(LogSource.Twitch, $"User {userName} ({userId}) not found. Adding manually.");
            existingUser = await GlobalObjects.AddTwitchUserAsync(existingUser);
        }
        // Check if the user level is lower than broadcaster or not allowed to request songs

        if (!IsUserAllowed(Settings.UserLevelsReward, new TwitchCommandParams
        {
            ExistingUser = existingUser,
            UserLevels = userLevels
        }, isBroadcaster, null, userId))
        {
            // Send a message to the user that their user level is too low to request songs
            string response = Settings.BotRespUserlevelTooLowCommand;
            response = response.Replace("{user}", userName);

            string userLevelNames = Settings.UserLevelsReward.Any()
                ? string.Join(", ", Settings.UserLevelsReward
                    .Select(level => Enum.GetName(typeof(Enums.TwitchUserLevels), level)))
                : "None";

            response = response.Replace("{userlevel}", userLevelNames);

            // Send a message to the user that their user level is too low to request songs
            await SendChatMessage(response);

            if (Settings.RefundConditons.Any(c => c == Enums.RefundCondition.UserLevelTooLow))
            {
                await RefundChannelPoints(rewardId, redemptionId, new TwitchRequestUser(channel, userName, userId, userInput, isBroadcaster), Enums.RefundCondition.UserLevelTooLow);
            }
            return;
        }

        // Do nothing if the user is blocked, don't even reply
        if (IsUserBlocked(userName))
        {
            if (Settings.RefundConditons.Any(c => c == Enums.RefundCondition.UserBlocked))
            {
                await RefundChannelPoints(rewardId, redemptionId, new TwitchRequestUser(channel, userName, userId, userInput, isBroadcaster), Enums.RefundCondition.UserBlocked);
            }
            return;
        }

        TwitchRequestUser user = new()
        {
            Channel = channel,
            DisplayName = userName,
            UserId = userId,
            Message = userInput,
            IsBroadcaster = isBroadcaster
        };

        if (string.IsNullOrWhiteSpace(userInput))
        {
            await SendChatMessage("No query provided.");
            if (Settings.RefundConditons.Any(c => c == Enums.RefundCondition.NoSongFound))
            {
                await RefundChannelPoints(rewardId, redemptionId, new TwitchRequestUser(channel, userName, userId, userInput, isBroadcaster), Enums.RefundCondition.NoSongFound);
            }
            return;
        }

        RequestInputClassification rewardClassification = ClassifyRequestInput(userInput);
        Logger.Info(LogSource.Songrequest,
            $"[Reward] Intake classified as '{rewardClassification.Label}' (confidence={rewardClassification.Confidence}, requestedPlayer={(rewardClassification.RequestedPlayerType?.ToString() ?? "none")}, activePlayer={Settings.Player}, user={userName})");

        if (ShouldEnforceOwnership(rewardClassification) &&
            !await EnsureRequestOwnershipOrRespondAsync(user, rewardClassification.RequestedPlayerType.Value,
                Enums.SongRequestSource.Reward))
        {
            if (Settings.RefundConditons.Any(c => c == Enums.RefundCondition.WrongPlayerRequested))
            {
                await RefundChannelPoints(rewardId, redemptionId, user, Enums.RefundCondition.WrongPlayerRequested);
            }

            return;
        }

        switch (Settings.Player)
        {
            case Enums.PlayerType.Spotify:
                Logger.Info(LogSource.Songrequest,
                    $"[Reward] Dispatching request to Spotify handler (user={userName})");

                if (SpotifyApiHandler.Client == null)
                {
                    await SendChatMessage("It seems that Spotify is not connected right now.");
                    if (Settings.RefundConditons.Any(c => c == Enums.RefundCondition.SpotifyNotConnected))
                    {
                        await RefundChannelPoints(rewardId, redemptionId, user, Enums.RefundCondition.SpotifyNotConnected);
                    }
                    return;
                }

                await AddSong(await GetTrackIdFromInput(userInput), user, Enums.SongRequestSource.Reward, existingUser, new RewardInfo
                {
                    Channel = channel,
                    RedemptionId = redemptionId,
                    RewardId = rewardId
                });
                break;

            case Enums.PlayerType.Pear:
                Logger.Info(LogSource.Songrequest,
                    $"[Reward] Dispatching request to Pear/YouTube handler (user={userName})");

                await AddYtSong(userInput, user, Enums.SongRequestSource.Reward, existingUser, new RewardInfo
                {
                    Channel = channel,
                    RedemptionId = redemptionId,
                    RewardId = rewardId
                });
                break;

            case Enums.PlayerType.WindowsPlayback:
            case Enums.PlayerType.FooBar2000:
            case Enums.PlayerType.Vlc:
            case Enums.PlayerType.Qobuz:
            case Enums.PlayerType.BrowserCompanion:
            default:
                await SendChatMessage("No player selected. Please select a player on the main window.");
                if (Settings.RefundConditons.Any(c => c == Enums.RefundCondition.SpotifyNotConnected))
                {
                    await RefundChannelPoints(rewardId, redemptionId, user, Enums.RefundCondition.SpotifyNotConnected);
                }
                return;
        }
    }

    /// <returns>True when the song was added to the Pear queue.</returns>
    private static async Task<bool> AddYtSong(string userInput, TwitchRequestUser e, Enums.SongRequestSource source, TwitchUser user, RewardInfo reward = null)
    {
        bool queued = false;
        try
        {
            if (!await EnsureRequestOwnershipOrRespondAsync(e, Enums.RequestPlayerType.YouTube, source))
            {
                return false;
            }

            PearSearch sr;
            string videoId = ExtractYouTubeVideoIdFromText(userInput);
            if (string.IsNullOrEmpty(videoId))
            {
                sr = await PearApi.SearchAsync(userInput);
            }
            else
            {
                if (string.IsNullOrEmpty(Settings.YoutubeApiKey))
                {
                    sr = await LookupYouTubeViaSongifyAsync(videoId, e, source, reward);
                    if (sr == null)
                        return false;
                }
                else
                {
                    sr = await YouTubeDataApiClient.GetMetaAsync(Settings.YoutubeApiKey, videoId);
                }
            }

            if (!TryNormalizePearSearchResult(sr, out PearSearch normalizedSearch, out string invalidReason))
            {
                Logger.Log(LogLevel.Warning, LogSource.Pear,
                    $"Pear search returned an unusable result for input '{userInput}'. Reason: {invalidReason}");
                await SendChatMessage(CreateNoTrackFoundResponse(e));
                await CheckAndRefund(source, reward, Enums.RefundCondition.NoSongFound, e);
                return false;
            }

            sr = normalizedSearch;

            if (IsTrackTooLong(sr, e, out string response))
            {
                await SendChatMessage(response);
                await CheckAndRefund(source, reward, Enums.RefundCondition.SongTooLong, e);
                return false;
            }

            if (IsTrackAlreadyInQueue(sr, e, out response))
            {
                await SendChatMessage(response);
                await CheckAndRefund(source, reward, Enums.RefundCondition.SongAlreadyInQueue, e);
                return false;
            }

            bool unlimitedSr = false;
            if (user.UserLevels is { Count: > 0 } && user.UserLevels.All(i => i != 7))
            {
                switch (source)
                {
                    case Enums.SongRequestSource.Reward:
                        if (Settings.UnlimitedSrUserlevelsReward != null &&
                            Settings.UnlimitedSrUserlevelsReward.Count > 0)
                        {
                            unlimitedSr = Settings.UnlimitedSrUserlevelsReward.Intersect(user.UserLevels).Any();
                        }
                        break;

                    case Enums.SongRequestSource.Command:
                        if (Settings.UnlimitedSrUserlevelsCommand != null &&
                            Settings.UnlimitedSrUserlevelsCommand.Count > 0)
                        {
                            unlimitedSr = Settings.UnlimitedSrUserlevelsCommand.Intersect(user.UserLevels).Any();
                        }
                        break;

                    case Enums.SongRequestSource.Websocket:
                    default:
                        //ignored
                        break;
                }
            }

            if (!unlimitedSr && !e.IsBroadcaster)
                if (IsUserAtMaxRequests(e, user, out response))
                {
                    await SendChatMessage(response);
                    await CheckAndRefund(source, reward, Enums.RefundCondition.QueueLimitReached, e);
                    return false;
                }

            // this will take the first 4 artists and join their names with ", "
            string artists = string.Join(", ", sr.Artists
                .Take(1));

            string length = sr.Duration;

            SimpleTwitchUser requestUser = await TryGetRequesterAsync(e.UserId);

            RequestObject req = new()
            {
                Trackid = sr.VideoId,
                PlayerType = nameof(Enums.RequestPlayerType.YouTube),
                Artist = artists,
                Title = sr.Title,
                Length = length,
                Requester = e.DisplayName,
                FullRequester = requestUser,
                Played = 0,
                Albumcover = sr.ThumbnailUrl,
            };
            TwitchCommand cmd = Settings.Commands.FirstOrDefault(c => c.Name == "Song Request");
            if (cmd == null)
            {
                Logger.Log(LogLevel.Error, LogSource.Pear, "Command 'Song Request' not found.");
                await CheckAndRefund(source, reward, Enums.RefundCondition.SongAddedButError, e);
                return false;
            }

            bool ok = await PearApi.EnqueueAsync(req.Trackid, Enums.InsertPosition.InsertAfterCurrentVideo);
            if (!ok)
            {
                Logger.Log(LogLevel.Error, LogSource.Pear, "Error adding the song to the Pear queue.");
                SendOrAnnounceMessage("Error adding the song to the Pear queue.", cmd);
                await CheckAndRefund(source, reward, Enums.RefundCondition.SongAddedButError, e);
                return false;
            }

            queued = true;
            await UploadToQueue(req);

            string successResponse = cmd.Response;
            int userReqCount = CountUserRequestsInQueue(e.UserId, e.DisplayName);
            response = CreateSuccessResponse(sr, e.DisplayName, successResponse, userReqCount, user.UserLevels);

            if (cmd.Response.Contains("{ttp}"))
            {
                try
                {
                    string timeToPlay = await GetEstimatedTimeToPlay(sr.VideoId, refreshIfMissing: true);
                    response = response.Replace("{ttp}", timeToPlay);
                }
                catch (Exception exception)
                {
                    Console.WriteLine(exception);
                }
            }

            response = response.Replace("{ttp}", "");
            SendOrAnnounceMessage(response, cmd);
            await CheckAndRefund(source, reward, Enums.RefundCondition.OnSuccess, e);
            await EnsureOrderAsync();
        }
        catch (Exception ex)
        {
            Logger.LogExc(ex);
        }

        return queued;
    }

    /// <summary>
    /// Songify API metadata for a video id. On maintenance or a failed call, tell chat
    /// and refund a channel-point reward. Title search does not use this path.
    /// </summary>
    private static async Task<PearSearch> LookupYouTubeViaSongifyAsync(
        string videoId, TwitchRequestUser requester, Enums.SongRequestSource source, RewardInfo reward)
    {
        if (MaintenanceStatusService.IsInMaintenance)
        {
            await NotifyYouTubeLookupUnavailableAsync(requester, source, reward, maintenance: true);
            return null;
        }

        try
        {
            return await SongifyApi.GetYoutubeData(videoId);
        }
        catch (Exception ex)
        {
            Logger.Error(LogSource.Songrequest, "YouTube metadata lookup failed.", ex);
            await NotifyYouTubeLookupUnavailableAsync(
                requester, source, reward, MaintenanceStatusService.IsInMaintenance);
            return null;
        }
    }

    private static async Task NotifyYouTubeLookupUnavailableAsync(
        TwitchRequestUser requester, Enums.SongRequestSource source, RewardInfo reward, bool maintenance)
    {
        string name = requester?.DisplayName ?? "";
        string text = maintenance
            ? $"@{name} Songify is in maintenance, so that YouTube link can't be looked up. Please request the song by title."
            : $"@{name} That YouTube link couldn't be looked up right now. Please request the song by title.";
        await SendChatMessage(text);

        if (source == Enums.SongRequestSource.Reward && reward != null)
        {
            await RefundChannelPoints(
                reward.RewardId, reward.RedemptionId, requester, Enums.RefundCondition.SongUnavailable);
        }
    }

    private static bool TryNormalizePearSearchResult(PearSearch track, out PearSearch normalized, out string reason)
    {
        normalized = null;
        reason = string.Empty;

        if (track == null)
        {
            reason = "Result was null.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(track.VideoId))
        {
            reason = "VideoId was missing.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(track.Title))
        {
            reason = "Title was missing.";
            return false;
        }

        if (track.Artists == null)
        {
            track.Artists = [];
        }

        track.Artists = track.Artists
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (track.Artists.Count == 0)
        {
            reason = "No artist metadata was available.";
            return false;
        }

        normalized = track;
        return true;
    }

    public static async Task<bool> HandleSkipReward(string redemptionId = null, string rewardId = null, string userName = null)
    {
        if (GlobalObjects.CurrentSong.IsSongrequest() && Settings.SkipOnlyNonSrSongs)
        {
            await CancelSkipRedemption(rewardId, redemptionId);
            Logger.Log(LogLevel.Info, LogSource.Twitch, "Skip Reward blocked due to \"Disabled Skip Reward for Song Requests\" setting.");
            return true;
        }

        // Shared global skip cooldown (reward + command + vote-skip).
        if (_skipCooldown)
        {
            await CancelSkipRedemption(rewardId, redemptionId);
            await RespondSkipCooldownAsync(userName);
            return true;
        }

        bool skipSucceeded;
        NotifySpotifyRelatedActivity();

        switch (Settings.Player)
        {
            case Enums.PlayerType.Spotify:
                skipSucceeded = await SpotifyApiHandler.SkipSong();
                break;

            case Enums.PlayerType.Pear:
                skipSucceeded = await AppFetchService.SkipPearAsync();
                break;

            case Enums.PlayerType.FooBar2000:
            case Enums.PlayerType.Vlc:
            case Enums.PlayerType.Qobuz:
            case Enums.PlayerType.BrowserCompanion:
            case Enums.PlayerType.WindowsPlayback:
                skipSucceeded = false;
                break;

            default:
                throw new ArgumentOutOfRangeException();
        }

        if (!skipSucceeded)
        {
            Logger.Warning(LogSource.Twitch, $"Skip reward: {Settings.Player} skip failed — cancelling redemption.");
            await CancelSkipRedemption(rewardId, redemptionId);
            return true;
        }

        await SendChatMessage("Skipping current song...");
        StartSkipCooldown();
        return false;
    }

    private static async Task CancelSkipRedemption(string rewardId, string redemptionId)
    {
        if (string.IsNullOrEmpty(rewardId) || string.IsNullOrEmpty(redemptionId) || TwitchApi == null)
            return;
        if (TwitchPowerUpClient.IsKnown(rewardId))
        {
            Logger.Info(LogSource.Twitch, "Skip Power-up cannot be refunded. Twitch does not let apps return Bits.");
            return;
        }
        try
        {
            if (!await TwitchManagedRewards.IsManagedAsync(rewardId))
            {
                Logger.Warning(LogSource.Twitch, "Skip reward: cannot cancel — reward not managed by Songify.");
                return;
            }

            await TwitchApi.Helix.ChannelPoints.UpdateRedemptionStatusAsync(
                Settings.TwitchUser.Id, rewardId,
                [redemptionId],
                new UpdateCustomRewardRedemptionStatusRequest { Status = CustomRewardRedemptionStatus.CANCELED });
        }
        catch (Exception ex)
        {
            Logger.Error(LogSource.Twitch, "Skip reward: failed to cancel redemption", ex);
        }
    }

    public static void InitializeCommands(List<TwitchCommand> commands)
    {
        // Unregister all commands first.
        TwitchCommandHandler.ClearCommands();

        foreach (TwitchCommand command in commands)
        {
            // Determine the appropriate handler based on the command's trigger or name.
            CommandHandlerDelegate handler = command.CommandType switch
            {
                Enums.CommandType.SongRequest => HandleSongRequestCommand,
                Enums.CommandType.Next => HandleNextCommand,
                Enums.CommandType.Play => HandlePlayCommand,
                Enums.CommandType.Pause => HandlePauseCommand,
                Enums.CommandType.Position => HandlePositionCommand,
                Enums.CommandType.Queue => HandleQueueCommand,
                Enums.CommandType.Remove => HandleRemoveCommand,
                Enums.CommandType.Skip => HandleSkipCommand,
                Enums.CommandType.Voteskip => HandleVoteSkipCommand,
                Enums.CommandType.Song => HandleSongCommand,
                Enums.CommandType.Songlike => HandleSongLikeCommand,
                Enums.CommandType.Volume => HandleVolumeCommand,
                Enums.CommandType.Commands => HandleCommandsCommand,
                Enums.CommandType.BanSong => HandleBanSongCommand,
                Enums.CommandType.ToggleSr => HandleToggleSrCommand,
                Enums.CommandType.SkipPoll => HandleSkipPollCommand,
                Enums.CommandType.Playlist => HandlePlaylistCommand,
                _ => null
            };

            if (handler == null) continue;
            // Register Custom CommandProperties
            // Add Custom Property to the command

            switch (command.CommandType)
            {
                case Enums.CommandType.SongRequest:
                case Enums.CommandType.Next:
                case Enums.CommandType.Play:
                case Enums.CommandType.Pause:
                case Enums.CommandType.Position:
                case Enums.CommandType.Queue:
                case Enums.CommandType.Remove:
                case Enums.CommandType.Skip:
                case Enums.CommandType.Song:
                case Enums.CommandType.Songlike:
                case Enums.CommandType.Commands:
                case Enums.CommandType.BanSong:
                case Enums.CommandType.ToggleSr:
                case Enums.CommandType.SkipPoll:
                case Enums.CommandType.Playlist:
                    break;

                case Enums.CommandType.Voteskip:
                    if (command.CustomProperties?.ContainsKey("SkipCount") == false)
                    {
                        command.CustomProperties["SkipCount"] = Settings.BotCmdSkipVoteCount;
                    }
                    break;

                case Enums.CommandType.Volume:
                    if (command.CustomProperties?.ContainsKey("VolumeSetResponse") == false)
                    {
                        command.CustomProperties["VolumeSetResponse"] = "Volume set to {vol}%";
                    }
                    break;

                default:
                    throw new ArgumentOutOfRangeException();
            }

            TwitchCommandHandler.RegisterCommand(command, handler);
        }
    }

    #region CommandHandlers

    private static async Task HandleBanSongCommand(ChannelChatMessage message, TwitchCommand cmd, TwitchCommandParams cmdParams)
    {
        if (!await PreCheckCommandAsync(cmd, cmdParams, message))
            return;
        try
        {
            TrackInfo currentSong = GlobalObjects.CurrentSong;
            if (currentSong == null ||
                Settings.SongBlacklist.Any(track => track.Id == currentSong.SongId))
                return;

            List<BlockedSong> blacklist = Settings.SongBlacklist;
            blacklist.Add(new BlockedSong
            {
                Id = currentSong.SongId,
                Artist = currentSong.Artists,
                Title = currentSong.Title
            });
            Settings.SongBlacklist = Settings.SongBlacklist;

            string response = cmd.Response;
            response = response.Replace("{song}", $"{GlobalObjects.CurrentSong.Artists} - {GlobalObjects.CurrentSong.Title}");

            SendOrAnnounceMessage(response, cmd);

            await SpotifyApiHandler.SkipSong();
        }
        catch (Exception ex)
        {
            Logger.Error(LogSource.Twitch, "Error while banning song", ex);
        }
    }

    private static async Task HandleCommandsCommand(ChannelChatMessage message, TwitchCommand cmd,
        TwitchCommandParams cmdParams)
    {
        if (!await PreCheckCommandAsync(cmd, cmdParams, message))
            return;
        List<TwitchCommand> x = Settings.Commands.Where(c => c.IsEnabled).ToList();

        List<string> cmds =
            x.Select(twitchCommand =>
                twitchCommand.Trigger.StartsWith("!")
                    ? twitchCommand.Trigger
                    : "!" + twitchCommand.Trigger).ToList();

        string response = cmd.Response;
        response = response.Replace("{user}", message.ChatterUserName);
        response = response.Replace("{commands}", string.Join(", ", cmds));

        if (cmd.IsAnnouncement)
            await AnnounceChatMessage(response, cmd.AnnouncementColor);
        else
            await SendChatMessage(response);
    }

    private static async Task HandleNextCommand(ChannelChatMessage message, TwitchCommand cmd, TwitchCommandParams cmdParams)
    {
        if (!await PreCheckCommandAsync(cmd, cmdParams, message))
            return;

        string response = cmd.Response;
        response = response.Replace("{user}", message.ChatterUserName);

        //if (GlobalObjects.ReqList.Count == 0)
        //    return;
        response = response.Replace("{song}", GetNextSong());
        SendOrAnnounceMessage(response, cmd);
    }

    private static async Task HandlePauseCommand(ChannelChatMessage message, TwitchCommand cmd, TwitchCommandParams cmdParams)
    {
        if (!await PreCheckCommandAsync(cmd, cmdParams, message))
            return;
        try
        {
            switch (Settings.Player)
            {
                case Enums.PlayerType.Spotify:
                    await SpotifyApiHandler.PlayPause(Enums.PlaybackAction.Pause);

                    break;

                case Enums.PlayerType.Pear:
                    await YtmDesktopApi.PauseAsync();
                    break;

                case Enums.PlayerType.WindowsPlayback:
                case Enums.PlayerType.FooBar2000:
                case Enums.PlayerType.Vlc:
                case Enums.PlayerType.Qobuz:
                case Enums.PlayerType.BrowserCompanion:
                    break;

                default:
                    throw new ArgumentOutOfRangeException();
            }
            SendOrAnnounceMessage(cmd.Response, cmd);
        }
        catch
        {
            // ignored
        }
    }

    private static async Task HandlePlayCommand(ChannelChatMessage message, TwitchCommand cmd, TwitchCommandParams cmdParams)
    {
        if (!await PreCheckCommandAsync(cmd, cmdParams, message))
            return;
        try
        {
            switch (Settings.Player)
            {
                case Enums.PlayerType.Spotify:
                    await SpotifyApiHandler.PlayPause(Enums.PlaybackAction.Play);
                    break;

                case Enums.PlayerType.Pear:
                    await YtmDesktopApi.PlayAsync();
                    break;

                case Enums.PlayerType.WindowsPlayback:
                case Enums.PlayerType.FooBar2000:
                case Enums.PlayerType.Vlc:
                case Enums.PlayerType.Qobuz:
                case Enums.PlayerType.BrowserCompanion:
                    break;

                default:
                    throw new ArgumentOutOfRangeException();
            }
            SendOrAnnounceMessage(cmd.Response, cmd);
        }
        catch
        {
            // ignored
        }
    }

    private static async Task HandlePositionCommand(ChannelChatMessage message, TwitchCommand cmd, TwitchCommandParams cmdParams)
    {
        if (!await PreCheckCommandAsync(cmd, cmdParams, message))
            return;

        List<QueueItem> queueItems = GetQueueItems(message.ChatterUserName);
        if (queueItems == null || queueItems.Count == 0)
        {
            await SendChatMessage($"@{message.ChatterUserName} you have no songs in the current queue.");
            return;
        }

        if (cmd.Response == null || !cmd.Response.Contains("{songs}") || !cmd.Response.Contains("{/songs}"))
            return;

        string response = cmd.Response;
        bool showTimeToPlay = response.Contains("{ttp}");
        string[] split = response.Split(["{songs}", "{/songs}"], StringSplitOptions.None);

        string before = split[0].Replace("{user}", message.ChatterUserName);
        string betweenTemplate = split[1].Replace("{user}", message.ChatterUserName);
        string after = split[2].Replace("{user}", message.ChatterUserName);

        List<string> songDetails = [];

        // One queue snapshot and one playback lookup for all of the user's songs.
        List<RequestObject> queue = GlobalObjects.QueueTracks.ToList();
        TimeSpan?[] startsIn = showTimeToPlay ? await GetQueueStartTimesAsync(queue) : null;

        foreach (QueueItem item in queueItems)
        {
            // Number songs like !queue does (#1 = next up). The player's queue snapshot is limited in
            // length, so songs missing from it keep their position among the pending requests.
            int position = item.Position;
            string timeToPlay = "";
            int index = FindUpcomingIndex(queue, item.Id);
            if (index >= 0)
            {
                position = ToUpcomingPosition(queue, index);
                if (startsIn != null)
                    timeToPlay = FormatTimeToPlay(startsIn[index]);
            }

            string entry = ReplaceRequester(betweenTemplate, item.Requester ?? "")
                .Replace("{pos}", $"#{position}")
                .Replace("{song}", item.Title)
                .Replace("{ttp}", timeToPlay);

            songDetails.Add(entry);
        }

        string between = string.Join(" | ", songDetails);
        string finalResponse = before + between + after;

        SendOrAnnounceMessage(finalResponse, cmd);
    }

    private static async Task HandleQueueCommand(ChannelChatMessage message, TwitchCommand cmd, TwitchCommandParams cmdParams)
    {
        if (!await PreCheckCommandAsync(cmd, cmdParams, message))
            return;
        // Snapshot including the playing entry (TTP needs its remaining time), but only list what's up next.
        List<RequestObject> snapshot = GlobalObjects.QueueTracks.Take(6).ToList();
        int skip = snapshot.Count > 0 && snapshot[0].Played == -1 ? 1 : 0;
        List<RequestObject> queue = snapshot.Skip(skip).Take(5).ToList();
        string response = cmd.Response ?? "";

        if (response.Contains("{songs}") && response.Contains("{/songs}"))
        {
            // Custom per-song template, same syntax as !pos: {songs}{pos} {song} (@{req}) in {ttp}{/songs}
            string[] split = response.Split(["{songs}", "{/songs}"], StringSplitOptions.None);
            string template = split[1];
            TimeSpan?[] startsIn = template.Contains("{ttp}") ? await GetQueueStartTimesAsync(snapshot) : null;

            List<string> entries = [];
            for (int i = 0; i < queue.Count; i++)
            {
                entries.Add(ReplaceRequester(template, GetChatRequester(queue[i]))
                    .Replace("{pos}", $"#{i + 1}")
                    .Replace("{song}", $"{queue[i].Artist} - {queue[i].Title}")
                    .Replace("{ttp}", startsIn != null ? FormatTimeToPlay(startsIn[i + skip]) : ""));
            }

            response = split[0] + string.Join(" | ", entries) + split[2];
        }
        else
        {
            List<string> entries = [];
            for (int i = 0; i < queue.Count; i++)
            {
                string entry = $"#{i + 1} {queue[i].Artist} - {queue[i].Title}";
                string requester = GetChatRequester(queue[i]);
                if (requester != "") entry += $" (@{requester})";
                entries.Add(entry);
            }

            response = response.Replace("{queue}", string.Join(" | ", entries));
        }

        response = response.Replace("{user}", message.ChatterUserName);
        SendOrAnnounceMessage(response, cmd);
    }

    private static async Task HandleRemoveCommand(ChannelChatMessage message, TwitchCommand cmd, TwitchCommandParams cmdParams)
    {
        if (!await PreCheckCommandAsync(cmd, cmdParams, message))
            return;
        bool modAction = false;
        RequestObject reqObj;
        List<RequestObject> ownedRequests = GlobalObjects.ReqList.Where(IsRequestOwnedByActivePlayer).ToList();

        string[] words = message.Message.Text.Split(' ');
        if (GlobalObjects.Moderators.Any(o => o.UserId == message.ChatterUserId) || message.IsBroadcaster)
        {
            if (words.Length > 1)
            {
                string arg = words[1];

                // Check if the argument is an ID (number)
                if (int.TryParse(arg, out int queueId))
                {
                    modAction = true;
                    reqObj = ownedRequests.FirstOrDefault(o => o.Queueid == queueId);
                }
                else
                {
                    // Remove '@' if present
                    if (arg.StartsWith("@"))
                    {
                        arg = arg.Substring(1);
                    }

                    // Treat the argument as a username
                    string usernameToRemove = arg;

                    modAction = true;
                    reqObj = ownedRequests.LastOrDefault(o => o.Requester.Equals(usernameToRemove, StringComparison.InvariantCultureIgnoreCase));
                }
            }
            else
            {
                // No argument provided, remove the moderator's own last request
                reqObj = ownedRequests.LastOrDefault(o => o.Requester.Equals(message.ChatterUserName, StringComparison.InvariantCultureIgnoreCase));
            }
        }
        else
        {
            // Remove the user's own last request
            reqObj = ownedRequests.LastOrDefault(o => o.Requester.Equals(message.ChatterUserName, StringComparison.InvariantCultureIgnoreCase));
        }

        if (reqObj == null)
        {
            Logger.Warning(LogSource.Twitch,
                $"!remove: no ReqList row for '{(words.Length > 1 ? words[1] : message.ChatterUserName)}' (already dropped after next/back, or unknown queueid).");
            return;
        }

        switch (Settings.Player)
        {
            case Enums.PlayerType.Spotify:
                GlobalObjects.SkipList.Add(reqObj);

                break;

            case Enums.PlayerType.Pear:
                {
                    List<Song> queue = await PearApi.GetQueueAsync();
                    PearResponse nowPlaying = await PearApi.GetNowPlayingAsync();
                    Song playhead = PearApi.ResolvePlayhead(queue, nowPlaying?.VideoId);
                    int pendingIndex = PearApi.FindPendingQueueIndex(queue, reqObj.Trackid, nowPlaying?.VideoId);

                    if (pendingIndex >= 0)
                    {
                        Logger.Info(LogSource.Pear,
                            $"!remove queueid={reqObj.Queueid} track={reqObj.Trackid} pendingPos={pendingIndex} playhead={playhead?.Id}@{playhead?.Pos} action=delete");
                        ApiOk result = await PearApi.RemoveQueueItem(pendingIndex);
                        if (!result.Ok)
                        {
                            return;
                        }

                        break;
                    }

                    bool playheadIsThisTrack = playhead != null
                        && string.Equals(playhead.Id, reqObj.Trackid, StringComparison.Ordinal);

                    if (playheadIsThisTrack)
                    {
                        Logger.Info(LogSource.Pear,
                            $"!remove queueid={reqObj.Queueid} track={reqObj.Trackid} playhead={playhead.Id}@{playhead.Pos} action=skip-current");
                        if (!await AppFetchService.SkipPearAsync())
                        {
                            Logger.Warning(LogSource.Pear,
                                $"!remove: failed to skip currently playing Pear track {reqObj.Trackid}");
                            return;
                        }

                        break;
                    }

                    Logger.Warning(LogSource.Pear,
                        $"!remove: Pear pending index not found for {reqObj.Trackid} ({reqObj.Artist} - {reqObj.Title}) playhead={playhead?.Id}@{playhead?.Pos}; dropping Songify queue entry.");
                    break;
                }

            case Enums.PlayerType.WindowsPlayback:
            case Enums.PlayerType.FooBar2000:
            case Enums.PlayerType.Vlc:
            case Enums.PlayerType.Qobuz:
            case Enums.PlayerType.BrowserCompanion:
                await SendChatMessage("This player type does not support queue removal via API song requests.");
                return;

            default:
                throw new ArgumentOutOfRangeException();
        }

        string tmp = $"{reqObj.Artist} - {reqObj.Title}";

        dynamic payload = new { uuid = Settings.Uuid, queueid = reqObj.Queueid, };

        await SongifyApi.PatchQueueAsync(Json.Serialize(payload));

        await Application.Current.Dispatcher.BeginInvoke(new Action(() => { GlobalObjects.ReqList.Remove(reqObj); }));

        switch (modAction)
        {
            case true:
                GlobalObjects.TwitchUsers.FirstOrDefault(o => o.DisplayName.Equals(reqObj.Requester, StringComparison.CurrentCultureIgnoreCase))
                    ?.UpdateCommandTime(true);
                break;

            case false:
                GlobalObjects.TwitchUsers.FirstOrDefault(o => o.UserId == message.ChatterUserId)
                    ?.UpdateCommandTime(true);
                break;
        }

        await GlobalObjects.QueueUpdateQueueWindow();

        string response = modAction
            ? $"The request {tmp} requested by @{reqObj.Requester} has been removed."
            : cmd.Response;

        response = CreateResponse(new PlaceholderContext()
        {
            User = message.ChatterUserName,
            Artist = reqObj.Artist,
            SingleArtist = reqObj.Artist.Split(',').First(),
            Title = reqObj.Title,
            MaxReq = null,
            ErrorMsg = null,
            MaxLength = null,
            Votes = null,
            Song = $"{reqObj.Artist} - {reqObj.Title}",
            Req = reqObj.Requester,
            Url = null,
            PlaylistName = null,
            PlaylistUrl = null,
            Cd = null
        }, response);

        response = response.Replace("{song}", tmp)
            .Replace("{user}", message.ChatterUserName);

        SendOrAnnounceMessage(response, cmd);
    }

    private static async Task HandleSkipCommand(ChannelChatMessage message, TwitchCommand cmd, TwitchCommandParams cmdParams)
    {
        int count = 0;
        string name = "";

        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            count = GlobalObjects.ReqList.Count;
            if (count <= 0) return;
            RequestObject firstRequest = GlobalObjects.ReqList.FirstOrDefault();
            if (firstRequest == null || firstRequest.Trackid != GlobalObjects.CurrentSong.SongId) return;
            name = firstRequest.Requester;
        });

        if (count > 0 && name.Equals(message.ChatterUserName, StringComparison.CurrentCultureIgnoreCase))
        {
            if (cmdParams.UserLevels.All(ul => ul != -1))
            {
                cmdParams.UserLevels.Add(-1);
            }
        }

        if (!await PreCheckCommandAsync(cmd, cmdParams, message))
            return;

        if (_skipCooldown)
        {
            await RespondSkipCooldownAsync(message.ChatterUserName);
            return;
        }

        Application.Current.Dispatcher.Invoke(() =>
        {
            count = GlobalObjects.ReqList.Count;
            if (count <= 0) return;
            RequestObject firstRequest = GlobalObjects.ReqList.FirstOrDefault();
            if (firstRequest == null || firstRequest.Trackid != GlobalObjects.CurrentSong.SongId) return;
            name = firstRequest.Requester;
            GlobalObjects.TwitchUsers.FirstOrDefault(o => o.DisplayName == name)
                ?.UpdateCommandTime(true);
        });

        string response = CreateResponse(new PlaceholderContext(GlobalObjects.CurrentSong)
        {
            User = message.ChatterUserName,
            Artist = null,
            SingleArtist = null,
            Title = null,
            MaxReq = $"{Settings.TwSrMaxReq}",
            ErrorMsg = null,
            MaxLength = $"{Settings.MaxSongLength}",
            Votes = $"{SkipVotes.Count}/{Settings.BotCmdSkipVoteCount}",
            Song = null,
            Req = GlobalObjects.Requester,
            Url = null,
            PlaylistName = null,
            PlaylistUrl = null,
            Cd = Settings.TwSrCooldown.ToString(),
        }, cmd.Response);

        switch (Settings.Player)
        {
            case Enums.PlayerType.Spotify:
                await SpotifyApiHandler.SkipSong();
                break;

            case Enums.PlayerType.Pear:
                if (!await AppFetchService.SkipPearAsync())
                {
                    cmdParams.SkipReason = "Pear skip failed";
                    return;
                }

                break;

            case Enums.PlayerType.WindowsPlayback:
            case Enums.PlayerType.FooBar2000:
            case Enums.PlayerType.Vlc:
            case Enums.PlayerType.Qobuz:
            case Enums.PlayerType.BrowserCompanion:
                //case PlayerType.YtmDesktop:
                break;

            default:
                throw new ArgumentOutOfRangeException();
        }

        SendOrAnnounceMessage(response, cmd);

        StartSkipCooldown();
    }

    private static async Task HandleSkipPollCommand(ChannelChatMessage message, TwitchCommand cmd, TwitchCommandParams cmdParams)
    {
        if (!await PreCheckCommandAsync(cmd, cmdParams, message))
            return;

        try
        {
            if (GlobalObjects.CurrentSkipPoll is { IsActive: true })
            {
                await SendChatMessage($"@{message.ChatterUserName} a skip poll is already running.");
                return;
            }

            bool started = await StartSkipPoll();
            if (!started)
            {
                await SendChatMessage($"@{message.ChatterUserName} could not start a skip poll.");
                return;
            }

            string response = cmd.Response.Replace("{user}", message.ChatterUserName);
            SendOrAnnounceMessage(response, cmd);
        }
        catch (Exception ex)
        {
            Logger.Error(LogSource.Twitch, "Error while starting skip poll from command", ex);
        }
    }

    private static async Task HandlePlaylistCommand(ChannelChatMessage message, TwitchCommand cmd, TwitchCommandParams cmdParams)
    {
        try
        {
            if (!await PreCheckCommandAsync(cmd, cmdParams, message))
                return;

            PlaylistInfo playlist = GlobalObjects.CurrentSong?.Playlist;
            if (Settings.Player == Enums.PlayerType.Spotify)
            {
                PlaylistInfo livePlaylist = await SpotifyApiHandler.GetPlaybackPlaylist();
                if (livePlaylist != null)
                    playlist = livePlaylist;
            }

            if (!HasPlaylistInfo(playlist))
            {
                SendOrAnnounceMessage("No playlist information available", cmd);
                return;
            }

            string response = CreateResponse(new PlaceholderContext
            {
                User = message.ChatterUserName,
                PlaylistName = playlist.Name,
                PlaylistUrl = ResolvePlaylistUrl(playlist)
            }, cmd.Response);

            SendOrAnnounceMessage(response, cmd);
        }
        catch (Exception e)
        {
            Logger.Error(LogSource.Twitch, "Error in Playlist command.", e);
        }
    }

    private static bool HasPlaylistInfo(PlaylistInfo playlist)
    {
        if (playlist == null)
            return false;

        bool hasName = !string.IsNullOrWhiteSpace(playlist.Name) &&
                       !string.Equals(playlist.Name, "unknown", StringComparison.OrdinalIgnoreCase);
        return hasName ||
               !string.IsNullOrWhiteSpace(playlist.Url) ||
               !string.IsNullOrWhiteSpace(playlist.Id);
    }

    private static string ResolvePlaylistUrl(PlaylistInfo playlist)
    {
        if (playlist == null)
            return "";

        if (!string.IsNullOrWhiteSpace(playlist.Url) &&
            (playlist.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
             playlist.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
        {
            return playlist.Url;
        }

        string id = !string.IsNullOrWhiteSpace(playlist.Id) ? playlist.Id : playlist.Url;
        if (string.IsNullOrWhiteSpace(id))
            return playlist.Url ?? "";

        return Settings.Player switch
        {
            Enums.PlayerType.Spotify => $"https://open.spotify.com/playlist/{id}",
            Enums.PlayerType.Pear => $"https://music.youtube.com/playlist?list={id}",
            _ => id
        };
    }

    private static async Task HandleSongCommand(ChannelChatMessage message, TwitchCommand cmd, TwitchCommandParams cmdParams)
    {
        try
        {
            Logger.Log(LogLevel.Debug, LogSource.Twitch, "Checking if user is allowed");
            if (!await PreCheckCommandAsync(cmd, cmdParams, message))
                return;

            Logger.Log(LogLevel.Debug, LogSource.Twitch, "User is allowed");
            Logger.Log(LogLevel.Debug, LogSource.Twitch, "Creating response");

            string response = CreateResponse(new PlaceholderContext(GlobalObjects.CurrentSong)
            {
                User = message.ChatterUserName,
                SingleArtist = GlobalObjects.CurrentSong.FullArtists != null
                    ? GlobalObjects.CurrentSong.FullArtists.First().Name
                    : GlobalObjects.CurrentSong.Artists,
                MaxReq = $"{Settings.TwSrMaxReq}",
                ErrorMsg = null,
                MaxLength = $"{Settings.MaxSongLength}",
                Votes = $"{SkipVotes.Count}/{Settings.BotCmdSkipVoteCount}",
                Req = GlobalObjects.Requester,
                Cd = Settings.TwSrCooldown.ToString()
            }, cmd.Response);

            if (response.Contains("{single_artist}"))
                response = response.Replace("{single_artist}", GlobalObjects.CurrentSong.FullArtists != null
                    ? GlobalObjects.CurrentSong.FullArtists.First().Name
                    : GlobalObjects.CurrentSong.Artists);
            Logger.Log(LogLevel.Debug, LogSource.Twitch, $"Response created ({response})");

            Logger.Log(LogLevel.Debug, LogSource.Twitch, "Trying to send chat message");
            SendOrAnnounceMessage(response, cmd);
        }
        catch (Exception e)
        {
            Logger.Error(LogSource.Twitch, "Error in Song command.", e);
        }
    }

    private static async Task HandleSongLikeCommand(ChannelChatMessage message, TwitchCommand cmd, TwitchCommandParams cmdParams)
    {
        if (!await PreCheckCommandAsync(cmd, cmdParams, message))
            return;
        int count = 0;
        string name = "";

        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            count = GlobalObjects.ReqList.Count;
            if (count <= 0) return;
            RequestObject firstRequest = GlobalObjects.ReqList.FirstOrDefault();
            if (firstRequest == null || firstRequest.Trackid != GlobalObjects.CurrentSong.SongId) return;
            name = firstRequest.Requester;
        });

        if (count > 0 && name.Equals(message.ChatterUserName, StringComparison.CurrentCultureIgnoreCase))
        {
            if (cmdParams.UserLevels.All(ul => ul != -1))
            {
                cmdParams.UserLevels.Add(-1);
            }
        }

        if (string.IsNullOrWhiteSpace(Settings.SpotifyPlaylistId.PlaylistId))
        {
            await SendChatMessage("No playlist has been specified. Go to Settings -> Spotify and select the playlist you want to use.");
            return;
        }

        try
        {
            if (await SpotifyApiHandler.AddToPlaylist(GlobalObjects.CurrentSong.SongId))
            {
                await SendChatMessage($"There was an error adding the song to the playlist.");
                return;
            }

            string response = cmd.Response;
            response = response.Replace("{song}", $"{GlobalObjects.CurrentSong.Artists} - {GlobalObjects.CurrentSong.Title}");
            if (Settings.SpotifyPlaylistId.PlaylistId == "-1")
                response = response.Replace("{playlist}", "Liked Songs");
            else
                response = response.Replace("{playlist}", Settings.SpotifyPlaylistCache.Find(o => o.Id == Settings.SpotifyPlaylistId.PlaylistId).Name);

            SendOrAnnounceMessage(response, cmd);
        }
        catch (Exception exception)
        {
            Logger.Error(LogSource.Spotify, "Error while adding song to playlist");
            Logger.LogExc(exception);
        }
    }

    private static async Task HandleSongRequestCommand(ChannelChatMessage message, TwitchCommand cmd, TwitchCommandParams cmdParams)
    {
        //PrintObjectProperties(cmdParams.ExistingUser);

        if (!IsUserAllowed(cmd.AllowedUserLevels, cmdParams, message.IsBroadcaster, cmd, message.ChatterUserId))
        {
            string response = Settings.BotRespUserlevelTooLowCommand;
            response = response.Replace("{user}", message.ChatterUserName);

            List<string> allowedUserLevels = Settings.Commands
                .First(c => c.CommandType == Enums.CommandType.SongRequest)
                .AllowedUserLevels
                .Where(level => Enum.IsDefined(typeof(Enums.TwitchUserLevels), level)) // Ensure valid enums
                .Select(level => ((Enums.TwitchUserLevels)level).ToString()) // Convert to name
                .ToList();

            // Join the list into a single string
            string allowedUserLevelsString = allowedUserLevels.Any()
                ? string.Join(", ", allowedUserLevels)
                : "None";

            response = response.Replace("{userlevel}", allowedUserLevelsString);

            await SendChatMessage(response);
            cmdParams.SkipReason = "user level too low";
            return;
        }

        try
        {
            if (!CheckLiveStatus())
            {
                cmdParams.SkipReason = "stream offline (live-only Twitch activity is on)";
                if (Settings.ChatLiveStatus) await SendChatMessage("The stream is not live right now.");
                return;
            }
        }
        catch (Exception)
        {
            Logger.Error(LogSource.Twitch, "Error sending chat message \"The stream is not live right now.\"");
            cmdParams.SkipReason ??= "stream offline (live-only Twitch activity is on)";
            return;
        }

        string requestInput = message.Message.Text.Contains(' ')
            ? NormalizeRequestInput(message.Message.Text.Substring(message.Message.Text.IndexOf(' ') + 1))
            : string.Empty;

        if (string.IsNullOrWhiteSpace(requestInput))
        {
            await SendChatMessage("No query provided.");
            return;
        }

        // Do nothing if the user is blocked, don't even reply
        if (IsUserBlocked(message.ChatterUserName))
        {
            return;
        }

        TimeSpan cooldown = TimeSpan.FromSeconds(Settings.TwSrPerUserCooldown);
        if (!IsSrCooldownExempt(cmdParams.ExistingUser, cmdParams.UserLevels, message.IsBroadcaster) &&
            !cmdParams.ExistingUser.IsCooldownExpired(cooldown))
        {
            if (cmdParams.ExistingUser.LastCommandTime == null)
                return;

            TimeSpan remaining = cooldown - (DateTime.UtcNow - cmdParams.ExistingUser.LastCommandTime.Value);

            if (remaining < TimeSpan.Zero)
                remaining = TimeSpan.Zero;

            int totalSeconds = (int)Math.Ceiling(remaining.TotalSeconds);

            Logger.Info(
                LogSource.Twitch,
                $"{cmdParams.ExistingUser.DisplayName} is on cooldown. ({totalSeconds} more seconds)");

            string time = totalSeconds >= 60
                ? $"{totalSeconds / 60} minute{(totalSeconds / 60 != 1 ? "s" : "")} {totalSeconds % 60} seconds"
                : $"{totalSeconds} seconds";

            string response = CreateResponse(new PlaceholderContext(GlobalObjects.CurrentSong)
            {
                User = message.ChatterUserName,
                MaxReq = $"{Settings.TwSrMaxReq}",
                ErrorMsg = null,
                MaxLength = $"{Settings.MaxSongLength}",
                Votes = $"{SkipVotes.Count}/{Settings.BotCmdSkipVoteCount}",
                Req = GlobalObjects.Requester,
                Cd = time
            }, Settings.BotRespUserCooldown);

            await SendChatMessage(response);
            return;
        }

        // if onCooldown skips
        if (_onCooldown)
        {
            await SendChatMessage(CreateCooldownResponse(message));
            return;
        }

        RequestInputClassification commandClassification = ClassifyRequestInput(requestInput);
        Logger.Info(LogSource.Songrequest,
            $"[Command] Intake classified as '{commandClassification.Label}' (confidence={commandClassification.Confidence}, requestedPlayer={(commandClassification.RequestedPlayerType?.ToString() ?? "none")}, activePlayer={Settings.Player}, user={message.ChatterUserName})");

        if (ShouldEnforceOwnership(commandClassification) &&
            !await EnsureRequestOwnershipOrRespondAsync(TwitchRequestUser.FromChatmessage(message), commandClassification.RequestedPlayerType.Value,
                Enums.SongRequestSource.Command))
        {
            return;
        }

        bool queued;
        switch (Settings.Player)
        {
            case Enums.PlayerType.Spotify:
                Logger.Info(LogSource.Songrequest,
                    $"[Command] Dispatching request to Spotify handler (user={message.ChatterUserName})");
                queued = await HandleSpotifyRequest(message, requestInput, cmdParams, cmd);
                break;
            //case PlayerType.YtmDesktop:
            case Enums.PlayerType.Pear:
                Logger.Info(LogSource.Songrequest,
                    $"[Command] Dispatching request to Pear/YouTube handler (user={message.ChatterUserName})");
                queued = await HandleYtmRequest(message, requestInput, cmdParams, cmd);
                break;

            case Enums.PlayerType.WindowsPlayback:
            case Enums.PlayerType.FooBar2000:
            case Enums.PlayerType.Vlc:
            case Enums.PlayerType.Qobuz:
            case Enums.PlayerType.BrowserCompanion:
            default:
                // This should ideally never happen...
                await SendChatMessage("No player selected. Please select a player on the main window.");
                return;
        }

        // start the command cooldown
        StartCooldown();
        // per-user cooldown only counts requests that actually made it into the queue
        if (queued)
            cmdParams.ExistingUser.UpdateCommandTime();
    }

    private static async Task HandleVolumeCommand(ChannelChatMessage message, TwitchCommand cmd, TwitchCommandParams cmdParams)
    {
        if (!await PreCheckCommandAsync(cmd, cmdParams, message))
            return;

        if (message.Message.Text.Split(' ').Length > 1)
        {
            // Volume Set
            cmd.CustomProperties.TryGetValue("VolumeSetResponse", out object volSetResponse);
            string response = (string)volSetResponse ?? "";

            if (!IsUserAllowed(cmd.AllowedUserLevels, cmdParams, message.IsBroadcaster, cmd, message.ChatterUserId)) return;
            int? vol = Settings.Player switch
            {
                Enums.PlayerType.Spotify => await SetSpotifyVolume(message.Message.Text),
                Enums.PlayerType.Pear => await SetPearVolume(message.Message.Text),
                _ => 0
            };

            if (vol == null)
            {
                await SendChatMessage("Error setting volume.");
                return;
            }
            response = response.Replace("{vol}", vol.ToString());
            response = response.Replace("{user}", message.ChatterUserName);

            SendOrAnnounceMessage(response, cmd);
        }
        else
        {
            string response = cmd.Response;
            // Volume Get
            if (!IsUserAllowed(cmd.AllowedUserLevels, cmdParams, message.IsBroadcaster, cmd, message.ChatterUserId)) return;
            switch (Settings.Player)
            {
                case Enums.PlayerType.Spotify:
                    CurrentlyPlayingContext spotifyPlaybackAsync = await SpotifyApiHandler.GetPlayback();
                    response = response.Replace("{vol}", spotifyPlaybackAsync?.Device.VolumePercent.ToString());
                    break;

                case Enums.PlayerType.Pear:
                    int pearVolume = await PearApi.GetVolumeAsync();
                    response = response.Replace("{vol}", $"{pearVolume}");

                    break;

                case Enums.PlayerType.WindowsPlayback:
                case Enums.PlayerType.FooBar2000:
                case Enums.PlayerType.Vlc:
                case Enums.PlayerType.Qobuz:
                case Enums.PlayerType.BrowserCompanion:
                default:
                    throw new ArgumentOutOfRangeException();
            }

            response = response.Replace("{user}", message.ChatterUserName);

            SendOrAnnounceMessage(response, cmd);
        }
    }

    private static async Task HandleVoteSkipCommand(ChannelChatMessage message, TwitchCommand cmd, TwitchCommandParams cmdParams)
    {
        if (!await PreCheckCommandAsync(cmd, cmdParams, message))
            return;

        int skipCount = 5;

        if (cmd.CustomProperties != null)
        {
            cmd.CustomProperties.TryGetValue("SkipCount", out object value);
            if (value != null)
            {
                int configuredSkipCount = int.Parse(value.ToString());
                if (configuredSkipCount > 0)
                    skipCount = configuredSkipCount;
            }
        }

        if (_skipCooldown)
        {
            await RespondSkipCooldownAsync(message.ChatterUserName);
            return;
        }
        //Start a skip vote, add the user to SkipVotes, if at least 5 users voted, skip the song
        if (SkipVotes.Any(o => o == message.ChatterUserName)) return;
        SkipVotes.Add(message.ChatterUserName);

        string response = CreateResponse(new PlaceholderContext(GlobalObjects.CurrentSong)
        {
            User = message.ChatterUserName,
            MaxReq = $"{Settings.TwSrMaxReq}",
            ErrorMsg = null,
            MaxLength = $"{Settings.MaxSongLength}",
            Votes = $"{SkipVotes.Count}/{skipCount}",
            Req = GlobalObjects.Requester,
            Cd = Settings.TwSrCooldown.ToString()
        }, cmd.Response);

        SendOrAnnounceMessage(response, cmd);

        if (SkipVotes.Count < skipCount) return;
        switch (Settings.Player)
        {
            case Enums.PlayerType.Spotify:
                await SpotifyApiHandler.SkipSong();
                break;

            case Enums.PlayerType.Pear:
                if (!await AppFetchService.SkipPearAsync())
                    return;

                break;

            case Enums.PlayerType.FooBar2000:
            case Enums.PlayerType.Vlc:
            case Enums.PlayerType.Qobuz:
            case Enums.PlayerType.BrowserCompanion:
            case Enums.PlayerType.WindowsPlayback:
            default:
                throw new ArgumentOutOfRangeException();
        }

        await SendChatMessage("Skipping song by vote...");

        SkipVotes.Clear();
        StartSkipCooldown();
    }

    private static async Task HandleToggleSrCommand(ChannelChatMessage message, TwitchCommand cmd, TwitchCommandParams cmdParams)
    {
        if (!await PreCheckCommandAsync(cmd, cmdParams, message))
            return;
        try
        {
            bool enabled = !Settings.TwSrReward;
            string status = await SetSongRequestStateAsync(enabled, Enums.SongRequestToggleScope.Both);
            if (status.StartsWith("No SongRequest", StringComparison.Ordinal) ||
                status.StartsWith("Failed", StringComparison.Ordinal))
                return;

            string response = CreateResponse(new PlaceholderContext(GlobalObjects.CurrentSong)
            {
                User = message.ChatterUserName,
                Artist = null,
                SingleArtist = null,
                Title = null,
                MaxReq = $"{Settings.TwSrMaxReq}",
                ErrorMsg = null,
                MaxLength = $"{Settings.MaxSongLength}",
                Votes = $"{SkipVotes.Count}/{Settings.BotCmdSkipVoteCount}",
                Song = null,
                Req = GlobalObjects.Requester,
                Url = null,
                PlaylistName = null,
                PlaylistUrl = null,
                Cd = Settings.TwSrCooldown.ToString(),
                State = enabled ? "enabled" : "disabled"
            }, cmd.Response);
            SendOrAnnounceMessage(response, cmd);
        }
        catch
        {
            // ignored
        }
    }

    /// <summary>Sets song request availability for chat command, channel rewards, or both (same coupling as <c>!togglesr</c> for <see cref="Enums.SongRequestToggleScope.Both"/>).</summary>
    public static async Task<string> SetSongRequestStateAsync(bool enabled, Enums.SongRequestToggleScope scope)
    {
        try
        {
            TwitchCommand songRequestCmd =
                Settings.Commands.FirstOrDefault(c => c.CommandType == Enums.CommandType.SongRequest);
            if (songRequestCmd == null)
                return "No SongRequest command is configured.";

            switch (scope)
            {
                case Enums.SongRequestToggleScope.Both:
                    Settings.TwSrReward = enabled;
                    await TwitchApiHelper.EnableRewards(Settings.TwRewardId, enabled);
                    Settings.TwSrCommand = enabled;
                    songRequestCmd.IsEnabled = enabled;
                    Settings.UpdateCommand(songRequestCmd);
                    break;

                case Enums.SongRequestToggleScope.Reward:
                    Settings.TwSrReward = enabled;
                    await TwitchApiHelper.EnableRewards(Settings.TwRewardId, enabled);
                    break;

                case Enums.SongRequestToggleScope.Command:
                    Settings.TwSrCommand = enabled;
                    songRequestCmd.IsEnabled = enabled;
                    Settings.UpdateCommand(songRequestCmd);
                    break;

                default:
                    return "Unknown song request scope.";
            }

            await Application.Current.Dispatcher.Invoke(async () =>
            {
                await SettingsUi.RefreshAsync(fullReload: false, loadCommands: true);
            });
        }
        catch (Exception e)
        {
            Logger.LogExc(e);
            return "Failed to update song request state.";
        }

        await SongFetcher.RefreshWebServerPayloadAsync();
        return scope switch
        {
            Enums.SongRequestToggleScope.Both =>
                enabled ? "Song requests enabled (chat + reward)." : "Song requests disabled (chat + reward).",
            Enums.SongRequestToggleScope.Reward =>
                enabled ? "Song request rewards enabled." : "Song request rewards disabled.",
            Enums.SongRequestToggleScope.Command =>
                enabled ? "Song request chat command enabled." : "Song request chat command disabled.",
            _ => "Song request state updated."
        };
    }

    /// <summary>
    /// Handles chat-based Spotify song requests after command intake has already normalized
    /// and validated the request text.
    /// </summary>
    /// <param name="message">Original Twitch chat message that triggered the command.</param>
    /// <param name="requestInput">Normalized request text extracted at ingress.</param>
    /// <param name="cmdParams">Resolved user and command execution context.</param>
    /// <param name="cmd">The command definition that routed to this handler.</param>
    // ReSharper disable once UnusedParameter.Local
    private static async Task<bool> HandleSpotifyRequest(ChannelChatMessage message, string requestInput, TwitchCommandParams cmdParams, TwitchCommand cmd)
    {
        if (SpotifyApiHandler.Client == null)
        {
            await SendChatMessage("It seems that Spotify is not connected right now.");
            return false;
        }

        string trackId = await GetTrackIdFromInput(requestInput);

        return await AddSong(trackId, TwitchRequestUser.FromChatmessage(message), Enums.SongRequestSource.Command, cmdParams.ExistingUser);
    }

    /// <summary>
    /// Handles chat-based YouTube Music (Pear) song requests using the request text
    /// that was already normalized at command ingress.
    /// </summary>
    /// <param name="message">Original Twitch chat message that triggered the command.</param>
    /// <param name="requestInput">Normalized request text extracted at ingress.</param>
    /// <param name="cmdParams">Resolved user and command execution context.</param>
    /// <param name="cmd">The command definition that routed to this handler.</param>
    // ReSharper disable once UnusedParameter.Local
    private static async Task<bool> HandleYtmRequest(ChannelChatMessage message, string requestInput, TwitchCommandParams cmdParams, TwitchCommand cmd)
    {
        switch (Settings.Player)
        {
            case Enums.PlayerType.Pear:
                return await AddYtSong(requestInput, TwitchRequestUser.FromChatmessage(message), Enums.SongRequestSource.Command, cmdParams.ExistingUser);

            case Enums.PlayerType.Spotify:
            case Enums.PlayerType.WindowsPlayback:
            case Enums.PlayerType.FooBar2000:
            case Enums.PlayerType.Vlc:
            case Enums.PlayerType.Qobuz:
            case Enums.PlayerType.BrowserCompanion:
            default:
                return false;
        }
    }

    #endregion CommandHandlers

    /// <summary>
    /// Whether the per-user SR command cooldown is skipped for this user: always for the
    /// broadcaster, otherwise by exempt user level or by the individual exempt list.
    /// </summary>
    public static bool IsSrCooldownExempt(TwitchUser user, List<int> userLevels, bool isBroadcaster)
    {
        if (isBroadcaster)
            return true;

        userLevels ??= user?.UserLevels;
        if (userLevels != null)
        {
            if (userLevels.Contains((int)Enums.TwitchUserLevels.Broadcaster))
                return true;
            if (Settings.CooldownExemptUserlevels.Intersect(userLevels).Any())
                return true;
        }

        return IsCooldownExemptUser(user);
    }

    /// <summary>Whether the user is on the individual cooldown-exempt list (by id, name as fallback).</summary>
    public static bool IsCooldownExemptUser(TwitchUser user)
    {
        if (user == null)
            return false;

        return Settings.CooldownExemptUsers.Any(u =>
            !string.IsNullOrEmpty(u.Id)
                ? u.Id == user.UserId
                : string.Equals(u.Username, user.UserName, StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(u.Username, user.DisplayName, StringComparison.OrdinalIgnoreCase));
    }

    public static void InitTwitchUserSyncTimer()
    {
        if (_syncTimerHooked) return;               // <-- prevents duplicates
        TwitchUserSyncTimer.Tick += TwitchUserSyncTimer_Tick;
        _syncTimerHooked = true;
        TwitchUserSyncTimer.Start();
    }

    /// <summary>Parses "m:ss" (Spotify) or "hh:mm:ss" (Pear, TimeSpan.ToString()) into a TimeSpan.</summary>
    public static TimeSpan ParseLength(string length)
    {
        if (string.IsNullOrWhiteSpace(length))
            return TimeSpan.Zero;

        string[] parts = length.Trim().Split(':');
        if (parts.Length == 2 &&
            int.TryParse(parts[0], out int minutes) &&
            int.TryParse(parts[1], out int seconds))
        {
            return new TimeSpan(0, 0, minutes, seconds);
        }

        if (parts.Length == 3 &&
            int.TryParse(parts[0], out int h) &&
            int.TryParse(parts[1], out int m) &&
            int.TryParse(parts[2], out int s))
        {
            return new TimeSpan(h, m, s);
        }

        return TimeSpan.Zero;
    }

    public static string ReplaceParameters(string source, Dictionary<string, string> parameters)
    {
        if (string.IsNullOrEmpty(source) || parameters == null || parameters.Count == 0)
        {
            return source;
        }

        return parameters.Aggregate(source, (current, parameter) => current.Replace($"{{{parameter.Key}}}", parameter.Value));
    }

    private static string NormalizeRequestInput(string input)
    {
        return string.IsNullOrWhiteSpace(input) ? string.Empty : input.Trim();
    }

    public static void ResetTwitchSetting(Enums.TwitchAccount account)
    {
        try
        {
            switch (account)
            {
                case Enums.TwitchAccount.Main:
                    // Clear persisted main account credentials/state
                    Settings.TwitchAccessToken = "";
                    Settings.TwitchUser = null;
                    Settings.TwitchChannelId = "";
                    Settings.TwChannel = "";
                    Settings.TwitchAccessTokenExpiryDate = DateTime.MinValue;

                    // Clear runtime objects
                    TokenCheck = null;
                    TwitchApi = null;
                    break;

                case Enums.TwitchAccount.Bot:
                    // Clear persisted bot account credentials/state
                    Settings.TwitchBotToken = "";
                    Settings.TwitchBotUser = null;
                    Settings.BotAccessTokenExpiryDate = DateTime.MinValue;

                    // Safe TwAcc handling: fallback to main user if available instead of clearing
                    if (Settings.TwitchUser != null && !string.IsNullOrEmpty(Settings.TwitchUser.Login))
                    {
                        Settings.TwAcc = Settings.TwitchUser.Login;
                        Logger.Info(LogSource.Twitch, $"Bot account reset: TwAcc fell back to main user '{Settings.TwitchUser.Login}'");
                    }
                    else
                    {
                        Settings.TwAcc = "";
                        Logger.Info(LogSource.Twitch, "Bot account reset: TwAcc cleared (no main user available)");
                    }

                    // Clear OAuth token regardless
                    Settings.TwOAuth = "";

                    // Clear runtime objects
                    BotTokenCheck = null;
                    _twitchApiBot = null;
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(account), account, null);
            }

            // Clear joined channel and stop EventSub host (depends on main token)
            _ = StopAsync();
            DisposeTwitchUserSyncTimer();

            // Update UI hints
            Application.Current?.Dispatcher?.Invoke(() =>
            {
                if (account == Enums.TwitchAccount.Main)
                    AppShellBridge.Current?.SetTwitchApiState(ConnectionIndicatorState.Error);
                else
                    AppShellBridge.Current?.SetTwitchBotState(ConnectionIndicatorState.Error);
                AppShellBridge.Current?.SetStatusText("Twitch credentials cleared.");
            });

            Logger.Info(LogSource.Twitch, $"Cleared {(account == Enums.TwitchAccount.Main ? "main" : "bot")} account credentials.");
        }
        catch (Exception ex)
        {
            Logger.Error(LogSource.Twitch, "Error clearing Twitch settings", ex);
        }
    }

    private static async Task<bool> PreCheckCommandAsync(
        TwitchCommand cmd,
        TwitchCommandParams cmdParams,
        ChannelChatMessage message)
    {
        // 1. User permission check
        if (!IsUserAllowed(cmd.AllowedUserLevels, cmdParams, message.IsBroadcaster, cmd, message.ChatterUserId))
        {
            cmdParams.SkipReason = "user level too low";
            return false;
        }

        try
        {
            if (!CheckLiveStatus())
            {
                cmdParams.SkipReason = "stream offline (live-only Twitch activity is on)";
                if (Settings.ChatLiveStatus)
                    await SendChatMessage("The stream is not live right now.");

                return false;
            }
        }
        catch (Exception ex)
        {
            Logger.Error(LogSource.Twitch,
                "Error sending chat message \"The stream is not live right now.\"",
                ex);
            cmdParams.SkipReason ??= "stream offline (live-only Twitch activity is on)";
            return false;
        }

        return true; // All checks passed
    }

    public static void ResetVotes()
    {
        SkipVotes.Clear();
    }

    public static async Task RunTwitchUserSync()
    {
        TwitchUserSyncTimer.Stop();

        try
        {
            if (Settings.TwitchUser == null)
                return;

            if (string.IsNullOrEmpty(Settings.TwitchAccessToken))
                return;

            if (TwitchApi == null)
                return;

            // Fetch all chatters and subscribers
            GlobalObjects.Chatters = await TwitchApiHelper.GetAllChattersAsync();

            GlobalObjects.Subscribers = await TwitchApiHelper.GetAllSubscribersAsync();

            GlobalObjects.Moderators = await TwitchApiHelper.GetAllModeratorsAsync();

            GlobalObjects.Vips = await TwitchApiHelper.GetAllVipsAsync();

            if (GlobalObjects.Chatters == null || GlobalObjects.Subscribers == null)
                return;

            string broadcasterId = Settings.TwitchUser.Id;

            // --- Pre-index lists for O(1) lookups ---
            HashSet<string> modIds = new(
                (GlobalObjects.Moderators ?? Enumerable.Empty<Moderator>())
                .Select(m => m.UserId)
            );

            HashSet<string> vipIds = new(
                (GlobalObjects.Vips ?? Enumerable.Empty<ChannelVIPsResponseModel>())
                .Select(v => v.UserId)
            );

            // For each user, keep highest tier sub (if multiple exist)
            Dictionary<string, Subscription> subsByUser = (GlobalObjects.Subscribers ?? Enumerable.Empty<Subscription>())
                .GroupBy(s => s.UserId)
                .ToDictionary(
                    g => g.Key,
                    g => g.OrderByDescending(s => ParseTierSafe(s.Tier)).FirstOrDefault()
                );

            // Existing users indexed by userId
            Dictionary<string, TwitchUser> existingById = GlobalObjects.TwitchUsers
                .ToDictionary(u => u.UserId, u => u);

            // De-dupe chatters (DistinctBy alternative)
            HashSet<string> seenChatters = [];

            foreach (Chatter chatter in GlobalObjects.Chatters)
            {
                if (chatter == null || string.IsNullOrEmpty(chatter.UserId))
                    continue;

                // Skip duplicates
                if (!seenChatters.Add(chatter.UserId))
                    continue;

                List<int> userLevels = [(int)Enums.TwitchUserLevels.Viewer];

                if (modIds.Contains(chatter.UserId))
                    userLevels.Add((int)Enums.TwitchUserLevels.Moderator);

                if (vipIds.Contains(chatter.UserId))
                    userLevels.Add((int)Enums.TwitchUserLevels.Vip);

                int subtier = 0;

                if (subsByUser.TryGetValue(chatter.UserId, out Subscription subsc) && subsc != null)
                {
                    userLevels.Add((int)Enums.TwitchUserLevels.Subscriber);

                    int tierValue = ParseTierSafe(subsc.Tier);
                    subtier = tierValue / 1000;

                    switch (subsc.Tier)
                    {
                        case "2000":
                            userLevels.Add((int)Enums.TwitchUserLevels.SubscriberT2);
                            break;

                        case "3000":
                            userLevels.Add((int)Enums.TwitchUserLevels.SubscriberT3);
                            break;
                    }
                }

                if (chatter.UserId == broadcasterId)
                    userLevels.Add((int)Enums.TwitchUserLevels.Broadcaster);

                // Follow status (NOTE: this is still per-user; consider batching/caching)
                (bool? isFollowingNullable, ChannelFollower followInfo) =
                    await GetIsUserFollowing(chatter.UserId, broadcasterId);

                bool isFollowing = isFollowingNullable == true;

                if (isFollowing)
                    userLevels.Add((int)Enums.TwitchUserLevels.Follower);

                bool isBlocked = IsUserBlocked(chatter.UserName);

                // Update existing or add new
                if (existingById.TryGetValue(chatter.UserId, out TwitchUser existingUser))
                {
                    // Only replace levels if they actually changed (content compare)
                    List<int> levelsToApply =
                        existingUser.UserLevels != null &&
                        existingUser.UserLevels.SequenceEqual(userLevels)
                            ? existingUser.UserLevels
                            : userLevels;

                    existingUser.Update(
                        chatter.UserLogin,
                        chatter.UserName,
                        levelsToApply,
                        isFollowing,
                        subtier,
                        isBlocked,
                        followInfo
                    );
                }
                else
                {
                    TwitchUser newUser = new()
                    {
                        DisplayName = chatter.UserName,
                        UserId = chatter.UserId,
                        UserName = chatter.UserLogin,
                        SubTier = subtier,
                        IsFollowing = isFollowing,
                        FollowInformation = followInfo,
                        IsSrBlocked = isBlocked,
                        UserLevels = userLevels
                    };

                    existingById[chatter.UserId] = await GlobalObjects.AddTwitchUserAsync(newUser); // keep dict in sync
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine(@$"Error in TwitchUserSyncTimer_Tick: {ex.Message}");
        }
        finally
        {
            TwitchUserSyncTimer.Start();
        }
    }

    // Safe parse helper
    private static int ParseTierSafe(string tier)
    {
        if (string.IsNullOrEmpty(tier))
            return 0;

        return int.TryParse(tier, out int parsed) ? parsed : 0;
    }

    public static async void SendCurrSong()
    {
        try
        {
            try
            {
                if (!CheckLiveStatus())
                {
                    if (Settings.ChatLiveStatus)
                        await SendChatMessage("The stream is not live right now.");
                    return;
                }
            }
            catch (Exception ex)
            {
                Logger.Error(LogSource.Twitch,
                    "Error sending chat message \"The stream is not live right now.\"",
                    ex);
            }

            string msg = GetCurrentSong();
            msg = Regex.Replace(msg, @"(@)?\{user\}", "");
            msg = msg.Replace("{song}",
                $"{GlobalObjects.CurrentSong.Artists} {(GlobalObjects.CurrentSong.Title != "" ? " - " + GlobalObjects.CurrentSong.Title : "")}");
            msg = msg.Replace("{artist}", $"{GlobalObjects.CurrentSong.Artists}");
            msg = msg.Replace("{single_artist}", GlobalObjects.CurrentSong.FullArtists != null ? $"{GlobalObjects.CurrentSong.FullArtists.FirstOrDefault()?.Name}" : GlobalObjects.CurrentSong.Artists);
            msg = msg.Replace("{title}", $"{GlobalObjects.CurrentSong.Title}");
            msg = msg.Replace(@"\n", " - ").Replace("  ", " ");

            TwitchCommand cmd = Settings.Commands.Find(c => c.CommandType == Enums.CommandType.Song);
            if (cmd.IsAnnouncement)
                await AnnounceChatMessage(msg, cmd.AnnouncementColor);
            else
                await SendChatMessage(msg);
        }
        catch (Exception e)
        {
            Logger.LogExc(e);
        }
    }

    public static async Task SetTwitchSrRewardsEnabledState(bool isOn)
    {
        if (TwitchApi == null)
            return;
        try
        {
            foreach (string rewardId in await TwitchManagedRewards.FilterManagedAsync(Settings.TwRewardId))
            {
                try
                {
                    await TwitchApi.Helix.ChannelPoints.UpdateCustomRewardAsync(Settings.TwitchUser.Id, rewardId,
                        new UpdateCustomRewardRequest
                        {
                            IsPaused = !isOn,
                        }, Settings.TwitchAccessToken);
                }
                catch (Exception e)
                {
                    Logger.LogExc(e);
                }
            }
        }
        catch (Exception e)
        {
            Logger.LogExc(e);
        }
    }

    // Host build/start has synchronous parts (assembly loading, DI, hosted-service construction) that took
    // ~40s on a cold start on some machines. Always run it on the thread pool so it can never freeze the UI.
    public static Task StartOrRestartAsync() => Task.Run(StartOrRestartCoreAsync);

    public static Task StopAsync() => Task.Run(StopCoreAsync);

    private static async Task StartOrRestartCoreAsync()
    {
        Stopwatch total = Stopwatch.StartNew();
        await Lock.WaitAsync().ConfigureAwait(false);
        try
        {
            long lockWaitMs = total.ElapsedMilliseconds;

            // If there's an old host, stop & dispose it first
            if (_host is not null)
            {
                try
                {
                    _cts?.Cancel();
                    await _host.StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch { /* swallow or log */ }
                finally
                {
                    _host.Dispose();
                    _host = null;

                    _cts?.Dispose();
                    _cts = null;
                }
            }

            long stopMs = total.ElapsedMilliseconds;

            // Create and start a fresh host (non-blocking)
            _cts = new CancellationTokenSource();
            _host = CreateHostBuilder([]).Build();
            long buildMs = total.ElapsedMilliseconds;

            await _host.StartAsync(_cts.Token).ConfigureAwait(false); // runs hosted services in background

            Logger.Info(LogSource.Twitch,
                $"EventSub host started in {total.ElapsedMilliseconds} ms (lock {lockWaitMs} ms, stop old {stopMs - lockWaitMs} ms, build {buildMs - stopMs} ms, start {total.ElapsedMilliseconds - buildMs} ms).");
        }
        catch (Exception e)
        {
            Logger.Error(LogSource.Twitch, $"EventSub host failed to start after {total.ElapsedMilliseconds} ms.", e);
        }
        finally
        {
            Lock.Release();
        }
    }

    private static async Task StopCoreAsync()
    {
        await Lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_host is null) return;

            try
            {
                _cts?.Cancel();
                await _host.StopAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            finally
            {
                _host.Dispose();
                _host = null;

                _cts?.Dispose();
                _cts = null;
            }
        }
        catch (Exception e)
        {
            Logger.Error(LogSource.Twitch, "EventSub host failed to stop.", e);
        }
        finally
        {
            Lock.Release();
        }
    }

    public static async Task UpdateRewardCost(string rewardId, int result)
    {
        if (TwitchApi == null)
            return;
        try
        {
            if (!await TwitchManagedRewards.IsManagedAsync(rewardId))
                return;

            await TwitchApi.Helix.ChannelPoints.UpdateCustomRewardAsync(Settings.TwitchUser.Id, rewardId,
                new UpdateCustomRewardRequest
                {
                    Cost = result,
                }, Settings.TwitchAccessToken);
        }
        catch (Exception e)
        {
            Logger.LogExc(e);
        }
    }

    private static async Task AnnounceChatMessage(string msg, Enums.AnnouncementColor color)
    {
        AnnouncementColors announcementColors = color switch
        {
            Enums.AnnouncementColor.Blue => AnnouncementColors.Blue,
            Enums.AnnouncementColor.Green => AnnouncementColors.Green,
            Enums.AnnouncementColor.Orange => AnnouncementColors.Orange,
            Enums.AnnouncementColor.Purple => AnnouncementColors.Purple,
            Enums.AnnouncementColor.Primary => AnnouncementColors.Primary,
            _ => throw new ArgumentOutOfRangeException(nameof(color), color, null)
        };

        await _chatSendLock.WaitAsync();
        try
        {
            // Enforce minimum gap to avoid Twitch "Too Many Requests" on rapid sends.
            // Do not cast TotalMilliseconds to int first — with DateTime.MinValue that overflows
            // and produces a negative Task.Delay argument.
            double elapsedMs = (DateTime.UtcNow - _lastChatSentAt).TotalMilliseconds;
            if (elapsedMs >= 0 && elapsedMs < ChatSendMinGapMs)
                await Task.Delay(ChatSendMinGapMs - (int)elapsedMs);

            for (int attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    if (BotTokenCheck != null)
                    {
                        await _twitchApiBot.Helix.Chat.SendChatAnnouncementAsync(Settings.TwitchUser.Id,
                            Settings.TwitchBotUser.Id, msg, announcementColors,
                            Settings.TwitchBotToken);
                        _lastChatSentAt = DateTime.UtcNow;
                        Logger.Info(LogSource.Twitch, $"Twitch Chat: Announcement sent: {msg}");
                        return;
                    }

                    if (TokenCheck != null)
                    {
                        await TwitchApi.Helix.Chat.SendChatAnnouncementAsync(Settings.TwitchUser.Id,
                            Settings.TwitchUser.Id, msg, announcementColors,
                            Settings.TwitchAccessToken);
                        _lastChatSentAt = DateTime.UtcNow;
                        Logger.Info(LogSource.Twitch, $"Twitch Chat: Announcement sent: {msg}");
                        return;
                    }

                    Logger.Warning(LogSource.Twitch, "No valid token available for announcement.");
                    return;
                }
                catch (TwitchLib.Api.Core.Exceptions.TooManyRequestsException) when (attempt == 1)
                {
                    _lastChatSentAt = DateTime.UtcNow;
                    Logger.Log(LogLevel.Warning, LogSource.Twitch,
                        $"Twitch chat rate limited — waiting 1s before retry: {msg}");
                    await Task.Delay(1000);
                    // fall through to attempt 2
                }
                catch (TwitchLib.Api.Core.Exceptions.TooManyRequestsException)
                {
                    _lastChatSentAt = DateTime.UtcNow;
                    Logger.Log(LogLevel.Warning, LogSource.Twitch,
                        $"Twitch chat rate limited after retry — announcement dropped: {msg}");
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Error(LogSource.Twitch, "Could not send announcement. Has the bot been created through the app?", ex);
        }
        finally
        {
            _chatSendLock.Release();
        }

        await SendChatMessage($"{msg}");
    }

    private static RequestObject BuildRequestObject(FullTrack track, string requester = "")
    {
        string artists = string.Join(", ", track.Artists.Take(4).Select(a => a.Name));
        string length = FormattedTime(track.DurationMs);

        return new RequestObject
        {
            Trackid = track.Id,
            PlayerType = nameof(Enums.RequestPlayerType.Spotify),
            Artist = artists,
            Title = track.Name,
            Length = length,
            Requester = requester,
            FullRequester = null,
            Played = 0,
            Albumcover = track.Album.Images.FirstOrDefault()?.Url
        };
    }

    private static async Task CheckAndRefund(Enums.SongRequestSource source, RewardInfo reward,
        Enums.RefundCondition condition, TwitchRequestUser twitchRequestUser)
    {
        if (source != Enums.SongRequestSource.Reward || reward == null) return;
        if (Settings.RefundConditons.Any(c => c == condition))
        {
            await RefundChannelPoints(reward.RewardId, reward.RedemptionId, twitchRequestUser, condition);
        }
    }

    private static bool CheckLiveStatus()
    {
        if (Settings.IsLive)
        {
            Logger.Info(LogSource.Twitch, "Stream is live.");
            AppShellBridge.Current?.ClearTwitchCommandsPausedOffline();
            return true;
        }
        if (!Settings.BotOnlyWorkWhenLive)
            return true;

        Logger.Info(LogSource.Twitch, "Stream is down.");
        AppShellBridge.Current?.NotifyTwitchCommandsPausedOffline();
        return false;
    }

    private static string CleanFormatString(string currSong)
    {
        const RegexOptions options = RegexOptions.None;
        Regex regex = new("[ ]{2,}", options);
        currSong = regex.Replace(currSong, " ");
        currSong = currSong.Trim();
        // Add trailing spaces for better scroll
        return currSong;
    }

    private static void CooldownTimer_Elapsed(object sender, ElapsedEventArgs e)
    {
        // Resets the cooldown for the !ssr command
        _onCooldown = false;
        CooldownStopwatch.Stop();
        CooldownStopwatch.Reset();
        CooldownTimer.Stop();
    }

    private static string CreateCooldownResponse(ChannelChatMessage e)
    {
        string response = Settings.BotRespCooldown;
        response = response.Replace("{user}", e.ChatterUserName);
        response = response.Replace("{artist}", "");
        response = response.Replace("{title}", "");
        response = response.Replace("{maxreq}", "");
        response = response.Replace("{errormsg}", "");
        int time = (int)((CooldownTimer.Interval / 1000) - CooldownStopwatch.Elapsed.TotalSeconds);
        response = response.Replace("{cd}", time.ToString());
        return response;
    }

    private static IHostBuilder CreateHostBuilder(string[] args) =>
        Host.CreateDefaultBuilder(args)
            .ConfigureServices((_, services) =>
            {
                services.AddTwitchLibEventSubWebsockets();
                services.AddHostedService<WebsocketHostedService>();
            });

    private static string CreateNoTrackFoundResponse(TwitchRequestUser e)
    {
        string response = Settings.BotRespNoTrackFound;
        response = response.Replace("{user}", e.DisplayName);
        response = response.Replace("{artist}", "");
        response = response.Replace("{title}", "");
        response = response.Replace("{maxreq}", "");
        response = response.Replace("{position}", $"{GlobalObjects.ReqList.Count}");
        response = response.Replace("{errormsg}", "");
        return response;
    }

    private static string CreateResponse(PlaceholderContext context, string template)
    {
        // Use reflection to get all properties of PlaceholderContext
        PropertyInfo[] properties = typeof(PlaceholderContext).GetProperties();

        foreach (PropertyInfo property in properties)
        {
            string placeholder = $"{{{property.Name.ToLower()}}}"; // Placeholder format, e.g., "{user}"

            if (placeholder == "{singleartist}")
                placeholder = "{single_artist}";
            else if (placeholder == "{playlistname}")
                placeholder = "{playlist_name}";
            else if (placeholder == "{playlisturl}")
                placeholder = "{playlist_url}";

            string value = property.GetValue(context)?.ToString() ?? string.Empty; // Get property value or empty string if null
            template = template.Replace(placeholder, value); // Replace placeholder in the template with value
        }

        if (template.Contains("{{") && template.Contains("}}"))
        {
            if (string.IsNullOrEmpty(context.Req))
            {
                int start = template.IndexOf("{{", StringComparison.Ordinal);
                int end = template.IndexOf("}}", start, StringComparison.Ordinal) + 2;

                if (start >= 0 && end >= start)
                {
                    template = template.Remove(start, end - start);
                }
            }
            else
            {
                template = template.Replace("{{", "").Replace("}}", "");
            }
        }

        template = CleanFormatString(template);
        return template;
    }

    private static string CreateSuccessResponse(FullTrack track, string displayName, string response, int userRequestCount,
        List<int> userLevels)
    {
        string artists = "";
        string singleArtist = "";

        //Fix for russia where Spotify is not available
        if (track.Restrictions is { Count: > 0 })
            return Resources.common_track_added;

        try
        {
            artists = string.Join(", ", track.Artists.Select(o => o.Name).ToList());
            singleArtist = track.Artists.FirstOrDefault()?.Name;
        }
        catch (Exception e)
        {
            Logger.LogExc(e);
            IoManager.WriteOutput($"{GlobalObjects.RootDirectory}/dev_log.txt", Json.Serialize(track));
        }

        response = response.Replace("{user}", displayName);
        response = response.Replace("{artist}", artists);
        response = response.Replace("{single_artist}", singleArtist);
        response = response.Replace("{title}", track.Name);
        response = response.Replace("{maxreq}", GetMaxRequestsDisplayString(userLevels));
        response = response.Replace("{userreq}", $"{userRequestCount}");
        int position = GetSpotifyRequestPosition(track.Id);
        response = response.Replace("{position}", $"{position}");
        response = response.Replace("{pos}", $"{position}");
        response = response.Replace("{errormsg}", "");
        response = CleanFormatString(response);

        return response;
    }

    private static string CreateSuccessResponse(PearSearch track, string displayName, string response, int userRequestCount,
        List<int> userLevels)
    {
        string artists = "";
        string singleArtist = "";

        try
        {
            artists = string.Join(", ", track.Artists);
            singleArtist = track.Artists.FirstOrDefault();
        }
        catch (Exception e)
        {
            Logger.LogExc(e);
            IoManager.WriteOutput($"{GlobalObjects.RootDirectory}/dev_log.txt", Json.Serialize(track));
        }

        response = response.Replace("{user}", displayName);
        response = response.Replace("{artist}", artists);
        response = response.Replace("{single_artist}", singleArtist);
        response = response.Replace("{title}", track.Title);
        response = response.Replace("{maxreq}", GetMaxRequestsDisplayString(userLevels));
        response = response.Replace("{userreq}", $"{userRequestCount}");
        // Not looked up in the player queue: the song was just inserted right after the playing one and is
        // only moved behind the older requests (EnsureOrderAsync) once this reply has been sent.
        int position = GetPendingRequestPosition(track.VideoId);
        response = response.Replace("{position}", $"{position}");
        response = response.Replace("{pos}", $"{position}");
        response = response.Replace("{errormsg}", "");
        response = CleanFormatString(response);

        return response;
    }

    /// <summary>
    /// Extracts a YouTube video ID from a single token (URL string).
    /// For example:
    ///   - https://youtu.be/VIDEOID
    ///   - https://www.youtube.com/watch?v=VIDEOID
    ///   - https://youtube.com/embed/VIDEOID
    ///   - https://youtube.com/shorts/VIDEOID
    /// Returns null if no valid YouTube ID is found.
    /// </summary>
    private static string ExtractYouTubeVideoId(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return null;

        // Attempt to parse as a Uri. If it fails, try prefixing with "https://"
        // in case the user provided a URL without scheme.
        if (!Uri.TryCreate(input, UriKind.Absolute, out Uri uri))
        {
            if (!Uri.TryCreate("https://" + input, UriKind.Absolute, out uri))
            {
                return null;
            }
        }

        // Normalize host by removing "www." prefix for easier comparison
        string host = uri.Host.ToLower();
        if (host.StartsWith("www."))
        {
            host = host.Substring(4);
        }

        // Check for common YouTube hosts
        if (host is "youtube.com" or "youtu.be" or "youtube-nocookie.com" or "m.youtube.com" or "music.youtube.com")
        {
            // 1) If link is in the form "youtu.be/VIDEOID"
            //    The video ID is in the first path segment
            if (host == "youtu.be")
            {
                // Path looks like "/VIDEOID", so strip the leading slash
                return uri.AbsolutePath.TrimStart('/');
            }

            // 2) For youtube.com-like domains, we look for:
            //    - watch?v=VIDEOID
            //    - embed/VIDEOID
            //    - shorts/VIDEOID
            string[] pathSegments = uri.AbsolutePath.Trim('/').Split('/');

            // Check for query param ?v=VIDEOID
            NameValueCollection query = HttpUtility.ParseQueryString(uri.Query);
            if (query["v"] != null)
            {
                return query["v"];
            }

            switch (pathSegments.Length)
            {
                // Check for "/embed/VIDEOID"
                // PathSegments: [ "embed", "VIDEOID", ... ]
                case >= 2 when
                    pathSegments[0].Equals("embed", StringComparison.OrdinalIgnoreCase):
                case >= 2 when
                    pathSegments[0].Equals("shorts", StringComparison.OrdinalIgnoreCase):
                    return pathSegments[1];
                    // Check for "/shorts/VIDEOID"
                    // PathSegments: [ "shorts", "VIDEOID", ... ]
            }
        }

        // No recognized pattern -> return null
        return null;
    }

    /// <summary>Return first index of id strictly after startPos.</summary>
    private static int FindIndexAfter(List<Song> q, string id, int startPos)
    {
        for (int i = startPos + 1; i < q.Count; i++)
            if (q[i].Id == id) return i;
        return -1;
    }

    private static string FormattedTime(int duration)
    {
        // duration in milliseconds gets converted to mm:ss
        string seconds;

        TimeSpan t = TimeSpan.FromMilliseconds(duration);
        string minutes = t.Minutes.ToString();

        if (t.Seconds < 10)
            seconds = "0" + t.Seconds;
        else
            seconds = t.Seconds.ToString();

        return minutes + ":" + seconds;
    }

    private static string GetCurrentSong()
    {
        string currentSong = Settings.Commands.First(c => c.CommandType == Enums.CommandType.Song).Response;

        currentSong = currentSong.Format(
            singleArtist => GlobalObjects.CurrentSong.FullArtists != null ? GlobalObjects.CurrentSong.FullArtists.FirstOrDefault().Name : GlobalObjects.CurrentSong.Artists,
            artist => GlobalObjects.CurrentSong.Artists,
            title => GlobalObjects.CurrentSong.Title,
            extra => "",
            uri => GlobalObjects.CurrentSong.SongId,
            url => GlobalObjects.CurrentSong.Url
        ).Format();
        currentSong = Regex.Replace(currentSong, @"@?\{user\}", "");

        currentSong = currentSong.Trim();

        RequestObject rq = GlobalObjects.ReqList.FirstOrDefault(x => x.Trackid == GlobalObjects.CurrentSong.SongId);
        if (rq != null)
        {
            currentSong = currentSong.Replace("{{", "");
            currentSong = currentSong.Replace("}}", "");
            currentSong = currentSong.Replace("{req}", rq.Requester);
        }
        else
        {
            int start = currentSong.IndexOf("{{", StringComparison.Ordinal);
            int end = currentSong.LastIndexOf("}}", StringComparison.Ordinal) + 2;
            if (start >= 0) currentSong = currentSong.Remove(start, end - start);
        }

        return currentSong;
    }

    private static string GetCurrentSongTitle()
    {
        string song = "";
        Application.Current.Dispatcher.Invoke(() =>
        {
            song = AppShellBridge.Current?.GetCurrentSongDisplayString() ?? "";
            if (!string.IsNullOrWhiteSpace(song))
                return;

            var s = GlobalObjects.CurrentSong;
            if (s != null)
                song = $"{s.Artists} - {s.Title}";
        });
        return song;
    }

    /// <summary>
    /// Estimated time until <paramref name="trackId"/> starts playing: the time left on the playing track
    /// plus the full length of every track queued before it (the track's own length is not counted).
    /// </summary>
    /// <param name="refreshIfMissing">
    /// Right after a request is queued the player's queue endpoint can lag behind; when set, a missing
    /// track triggers one delayed queue refresh before giving up.
    /// </param>
    private static async Task<string> GetEstimatedTimeToPlay(string trackId, bool refreshIfMissing = false)
    {
        try
        {
            if (string.IsNullOrEmpty(trackId))
                return "";

            // Snapshot: QueueTracks is cleared and refilled on the dispatcher while we await below.
            List<RequestObject> queue = GlobalObjects.QueueTracks.ToList();
            int index = FindUpcomingIndex(queue, trackId);

            if (index == -1 && refreshIfMissing)
            {
                await Task.Delay(1500);
                await GlobalObjects.QueueUpdateQueueWindow();
                queue = GlobalObjects.QueueTracks.ToList();
                index = FindUpcomingIndex(queue, trackId);
            }

            if (index == -1)
                return "";

            TimeSpan?[] startsIn = await GetQueueStartTimesAsync(queue);
            return FormatTimeToPlay(startsIn[index]);
        }
        catch (Exception ex)
        {
            Logger.Error(LogSource.Twitch, "Error calculating TTP", ex);
            return "";
        }
    }

    /// <summary>
    /// Time until each entry of <paramref name="queue"/> starts playing, using a single playback lookup.
    /// The playing entry gets <see cref="TimeSpan.Zero"/>; entries that already played (the snapshot is
    /// older than the current track) get null.
    /// </summary>
    private static async Task<TimeSpan?[]> GetQueueStartTimesAsync(List<RequestObject> queue)
    {
        TimeSpan?[] startsIn = new TimeSpan?[queue.Count];
        if (queue.Count == 0)
            return startsIn;

        bool firstIsPlaying = queue[0].Played == -1;
        int start;
        TimeSpan offset;

        (string PlayingId, TimeSpan Remaining)? playback = await GetPlaybackRemainingAsync();
        if (playback is { } p)
        {
            offset = p.Remaining;
            // Normally the playing track is queue[0]. If the track changed since the snapshot it sits a little
            // further down and everything before it has already played. Only look near the top so a queued
            // copy of the playing song isn't mistaken for it.
            int playingIndex = queue.FindIndex(0, Math.Min(3, queue.Count), t => t.Trackid == p.PlayingId);
            if (playingIndex >= 0)
            {
                startsIn[playingIndex] = TimeSpan.Zero;
                start = playingIndex + 1;
            }
            else if (firstIsPlaying)
            {
                startsIn[0] = TimeSpan.Zero;
                start = 1;
            }
            else
            {
                start = 0; // The playing track isn't listed; queue[0] is up next.
            }
        }
        else if (firstIsPlaying)
        {
            // No live progress: the playing track's full length is the best estimate.
            startsIn[0] = TimeSpan.Zero;
            offset = ParseLength(queue[0].Length);
            start = 1;
        }
        else
        {
            offset = TimeSpan.Zero;
            start = 0;
        }

        for (int i = start; i < queue.Count; i++)
        {
            startsIn[i] = offset;
            offset += ParseLength(queue[i].Length);
        }

        return startsIn;
    }

    private static string FormatTimeToPlay(TimeSpan? startsIn) =>
        startsIn is { } t ? $"{(int)t.TotalMinutes}m {t.Seconds}s" : "";

    // A requester placeholder ({req} or {requester}), optionally with "@" and wrapped in () or [].
    private static readonly Regex WrappedRequesterPlaceholder =
        new(@"\s*(?:\(\s*@?\{(?:req|requester)\}\s*\)|\[\s*@?\{(?:req|requester)\}\s*\])", RegexOptions.Compiled);

    private static readonly Regex BareRequesterPlaceholder =
        new(@"\s*@?\{(?:req|requester)\}", RegexOptions.Compiled);

    /// <summary>
    /// Fills {req} / {requester} in a per-song template. With no requester the placeholder is removed
    /// together with its "@" and surrounding brackets, so "(@{req})" doesn't leave "(@)" behind.
    /// </summary>
    private static string ReplaceRequester(string template, string requester)
    {
        if (!string.IsNullOrEmpty(requester))
            return template.Replace("{req}", requester).Replace("{requester}", requester);

        string result = WrappedRequesterPlaceholder.Replace(template, "");
        return BareRequesterPlaceholder.Replace(result, "");
    }

    /// <summary>Requester name for chat, or "" for tracks the player queued itself (playlist / autoplay).</summary>
    private static string GetChatRequester(RequestObject item) =>
        item.Requester is null or "Spotify" or "spotify" or "YouTube" or "youtube" or "Skipping..."
            ? ""
            : item.Requester;

    /// <summary>Index of the first upcoming (not currently playing) queue entry with this id, or -1.</summary>
    private static int FindUpcomingIndex(List<RequestObject> queue, string trackId)
    {
        if (queue.Count == 0)
            return -1;

        // Skip the playing entry so requesting the current song doesn't match it.
        int searchFrom = queue[0].Played == -1 ? 1 : 0;
        return searchFrom >= queue.Count ? -1 : queue.FindIndex(searchFrom, t => t.Trackid == trackId);
    }

    /// <summary>Chat position (#1 = next up) of the entry at <paramref name="index"/>; the playing entry doesn't count.</summary>
    private static int ToUpcomingPosition(List<RequestObject> queue, int index) =>
        queue[0].Played == -1 ? index : index + 1;

    /// <summary>
    /// Chat position of a just requested Spotify track, numbered like !queue. Falls back to its position among
    /// the pending requests when the queue snapshot doesn't contain it (API lag, length limit).
    /// </summary>
    private static int GetSpotifyRequestPosition(string trackId)
    {
        List<RequestObject> queue = GlobalObjects.QueueTracks.ToList();
        int index = FindUpcomingIndex(queue, trackId);
        return index >= 0 ? ToUpcomingPosition(queue, index) : GetPendingRequestPosition(trackId);
    }

    /// <summary>1-based position among the pending requests (the playing one doesn't count); unknown tracks go last.</summary>
    private static int GetPendingRequestPosition(string trackId)
    {
        string currentId = GlobalObjects.CurrentSong?.SongId;
        List<RequestObject> pending = GlobalObjects.ReqList.Where(r => r.Trackid != currentId).ToList();
        int index = pending.FindIndex(r => r.Trackid == trackId);
        return index >= 0 ? index + 1 : pending.Count + 1;
    }

    /// <summary>Id and remaining time of the track the active player is playing, or null if unknown.</summary>
    private static async Task<(string PlayingId, TimeSpan Remaining)?> GetPlaybackRemainingAsync()
    {
        switch (Settings.Player)
        {
            case Enums.PlayerType.Spotify:
                TrackInfo info = await SpotifyApiHandler.GetSongInfo();
                if (info == null || string.IsNullOrEmpty(info.SongId))
                    return null;
                return (info.SongId, TimeSpan.FromMilliseconds(Math.Max(0, info.DurationTotal - info.Progress)));

            case Enums.PlayerType.Pear:
                PearResponse now = await PearApi.GetNowPlayingAsync();
                if (now == null || string.IsNullOrEmpty(now.VideoId))
                    return null;
                return (now.VideoId, TimeSpan.FromSeconds(Math.Max(0, now.SongDuration - now.ElapsedSeconds)));

            default:
                return null;
        }
    }

    private static async Task<string> GetFullSpotifyUrl(string input)
    {
        // Short links resolve via Spotify, so honor the Spotify proxy setting.
        using HttpRequestMessage request = new(HttpMethod.Get, input);
        using HttpResponseMessage response = await SpotifyProxy.HttpClient.SendAsync(request);
        return response.RequestMessage.RequestUri != null ? response.RequestMessage.RequestUri.AbsoluteUri : "";
    }

    private static async Task<Tuple<bool?, ChannelFollower>> GetIsUserFollowing(string chatMessageUserId, string broadcasterUserId)
    {
        // Using the Twitch API to check if the user is following the channel
        try
        {
            GetChannelFollowersResponse resp = await TwitchApi.Helix.Channels.GetChannelFollowersAsync(
                broadcasterUserId,
                chatMessageUserId,
                20,
                null,
                Settings.TwitchAccessToken);
            return new Tuple<bool?, ChannelFollower>(resp.Data.Length > 0, resp.Data.FirstOrDefault());
        }
        catch (Exception)
        {
            return new Tuple<bool?, ChannelFollower>(null, new ChannelFollower());
        }
    }

    private static int GetMaxRequestsForUserLevels(List<int> userLevels)
    {
        if (userLevels == null || userLevels.Count == 0)
            return Settings.TwSrMaxReqEveryone;

        return userLevels
            .Select(level => (Enums.TwitchUserLevels)level)
            .Select(userLevel => userLevel switch
            {
                Enums.TwitchUserLevels.Viewer => Settings.TwSrMaxReqEveryone,
                Enums.TwitchUserLevels.Follower => Settings.TwSrMaxReqFollower,
                Enums.TwitchUserLevels.Subscriber => Settings.TwSrMaxReqSubscriber,
                Enums.TwitchUserLevels.SubscriberT2 => Settings.TwSrMaxReqSubscriberT2,
                Enums.TwitchUserLevels.SubscriberT3 => Settings.TwSrMaxReqSubscriberT3,
                Enums.TwitchUserLevels.Vip => Settings.TwSrMaxReqVip,
                Enums.TwitchUserLevels.Moderator => Settings.TwSrMaxReqModerator,
                Enums.TwitchUserLevels.Broadcaster => 999,
                _ => 0
            })
            .Max();
    }

    /// <summary>
    /// Text for {maxreq} in chat. Broadcaster uses a sentinel (999) internally for “no practical limit”;
    /// we show a symbol instead of that number.
    /// </summary>
    private static string GetMaxRequestsDisplayString(List<int> userLevels)
    {
        if (userLevels != null && userLevels.Contains((int)Enums.TwitchUserLevels.Broadcaster))
            return "∞";

        return $"{GetMaxRequestsForUserLevels(userLevels)}";
    }

    private static bool RequestItemMatchesUser(RequestObject r, string userId, string displayName)
    {
        if (!string.IsNullOrEmpty(r.FullRequester?.Id))
            return !string.IsNullOrEmpty(userId) && r.FullRequester.Id == userId;

        return !string.IsNullOrEmpty(displayName) &&
               r.Requester.Equals(displayName, StringComparison.OrdinalIgnoreCase);
    }

    private static int CountUserRequestsInQueue(string userId, string displayName)
    {
        return GlobalObjects.ReqList.Count(r => RequestItemMatchesUser(r, userId, displayName));
    }

    private static Enums.RequestPlayerType? GetActiveRequestPlayerType()
    {
        return Settings.Player switch
        {
            Enums.PlayerType.Spotify => Enums.RequestPlayerType.Spotify,
            Enums.PlayerType.Pear => Enums.RequestPlayerType.YouTube,
            _ => null
        };
    }

    private static HashSet<Enums.RequestPlayerType> GetEligibleRequestPlayerTypes()
    {
        HashSet<Enums.RequestPlayerType> eligible = new();
        Enums.RequestPlayerType? active = GetActiveRequestPlayerType();
        if (active.HasValue)
        {
            eligible.Add(active.Value);
        }

        return eligible;
    }

    private static bool IsRequestPlayerOwnedByActivePlayer(Enums.RequestPlayerType requestPlayerType)
    {
        return GetEligibleRequestPlayerTypes().Contains(requestPlayerType);
    }

    private static bool TryParseRequestPlayerType(string playerType, out Enums.RequestPlayerType parsed)
    {
        if (string.IsNullOrWhiteSpace(playerType))
        {
            parsed = Enums.RequestPlayerType.Other;
            return false;
        }

        if (Enum.TryParse(playerType, true, out parsed))
        {
            return true;
        }

        parsed = Enums.RequestPlayerType.Other;
        return false;
    }

    private static bool IsRequestOwnedByActivePlayer(RequestObject request)
    {
        if (request == null)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(request.PlayerType))
        {
            return GetActiveRequestPlayerType().HasValue;
        }

        return TryParseRequestPlayerType(request.PlayerType, out Enums.RequestPlayerType parsed)
               && IsRequestPlayerOwnedByActivePlayer(parsed);
    }

    private enum RequestInputConfidence
    {
        None,
        Candidate,
        Explicit
    }

    private sealed class RequestInputClassification
    {
        public RequestInputClassification(string label, Enums.RequestPlayerType? requestedPlayerType,
            RequestInputConfidence confidence)
        {
            Label = label;
            RequestedPlayerType = requestedPlayerType;
            Confidence = confidence;
        }

        public string Label { get; }

        public Enums.RequestPlayerType? RequestedPlayerType { get; }

        public RequestInputConfidence Confidence { get; }
    }

    private static RequestInputClassification ClassifyRequestInput(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return new RequestInputClassification("empty", null, RequestInputConfidence.None);
        }

        string trimmedInput = input.Trim();

        if (IsExplicitSpotifyRequest(trimmedInput))
        {
            return new RequestInputClassification("spotify_explicit", Enums.RequestPlayerType.Spotify,
                RequestInputConfidence.Explicit);
        }

        if (IsExplicitYoutubeRequest(trimmedInput))
        {
            return new RequestInputClassification("youtube_explicit", Enums.RequestPlayerType.YouTube,
                RequestInputConfidence.Explicit);
        }

        if (ContainsWhitespace(trimmedInput))
        {
            return new RequestInputClassification("free_form", null, RequestInputConfidence.None);
        }

        if (IsSpotifyBareTrackId(trimmedInput))
        {
            return new RequestInputClassification("spotify_bare_id", Enums.RequestPlayerType.Spotify,
                RequestInputConfidence.Candidate);
        }

        if (IsYoutubeBareVideoId(trimmedInput))
        {
            return new RequestInputClassification("youtube_bare_id", Enums.RequestPlayerType.YouTube,
                RequestInputConfidence.Candidate);
        }

        return new RequestInputClassification("free_form", null, RequestInputConfidence.None);
    }

    private static bool IsExplicitSpotifyRequest(string input)
    {
        return input.StartsWith("spotify:track:", StringComparison.OrdinalIgnoreCase)
               || input.IndexOf("open.spotify.com/", StringComparison.OrdinalIgnoreCase) >= 0
               || input.IndexOf("spotify.link/", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static bool IsExplicitYoutubeRequest(string input)
    {
        return !string.IsNullOrWhiteSpace(ExtractYouTubeVideoIdFromText(input));
    }

    private static bool ContainsWhitespace(string input)
    {
        return !string.IsNullOrEmpty(input) && input.Any(char.IsWhiteSpace);
    }

    private static bool ContainsUrlLikePunctuation(string input)
    {
        return !string.IsNullOrEmpty(input) && input.IndexOfAny(['/', '?', '=', '&', ':', '.']) >= 0;
    }

    private static bool IsSpotifyBareTrackId(string input)
    {
        if (ContainsWhitespace(input) || ContainsUrlLikePunctuation(input))
        {
            return false;
        }

        return Regex.IsMatch(input, "^[A-Za-z0-9]{22}$", RegexOptions.CultureInvariant);
    }

    private static bool IsYoutubeBareVideoId(string input)
    {
        if (ContainsWhitespace(input) || ContainsUrlLikePunctuation(input))
        {
            return false;
        }

        return Regex.IsMatch(input, "^[A-Za-z0-9_-]{11}$", RegexOptions.CultureInvariant);
    }

    private static bool ShouldEnforceOwnership(RequestInputClassification classification)
    {
        return classification?.RequestedPlayerType != null &&
               classification.Confidence == RequestInputConfidence.Explicit;
    }

    private static string GetReadableRequestPlayer(Enums.RequestPlayerType requestPlayerType)
    {
        return requestPlayerType switch
        {
            Enums.RequestPlayerType.Spotify => "Spotify",
            Enums.RequestPlayerType.YouTube => "YouTube Music",
            _ => "Unknown"
        };
    }

    private static string GetActivePlayerDisplayName()
    {
        Enums.RequestPlayerType? active = GetActiveRequestPlayerType();
        return active.HasValue ? GetReadableRequestPlayer(active.Value) : "None";
    }

    private static async Task<bool> EnsureRequestOwnershipOrRespondAsync(TwitchRequestUser requester,
        Enums.RequestPlayerType requestPlayerType, Enums.SongRequestSource source)
    {
        if (IsRequestPlayerOwnedByActivePlayer(requestPlayerType))
        {
            return true;
        }

        string template = Settings.BotRespPlayerOwnershipDenied;
        if (!string.IsNullOrWhiteSpace(template))
        {
            Dictionary<string, string> parameters = new()
            {
                { "user", requester?.DisplayName ?? "" },
                { "cmd", "" },
                { "req", "" },
                { "artist", "" },
                { "single_artist", "" },
                { "title", "" },
                { "errormsg", "" },
                { "maxlength", Settings.MaxSongLength.ToString() },
                { "maxreq", Settings.TwSrMaxReq.ToString() },
                { "userreq", "" },
                { "song", "" },
                { "playlist_name", "" },
                { "playlist_url", "" },
                { "votes", "" },
                { "cd", "" },
                { "url", "" },
                { "queue", "" },
                { "commands", "" },
                { "userlevel", "" },
                { "ttp", "" },
                { "reason", "" },
                { "pos", "" },
                { "songs", "" },
                { "active_player", GetActivePlayerDisplayName() },
                { "request_player", GetReadableRequestPlayer(requestPlayerType) },
                { "source", source.ToString() }
            };

            await SendChatMessage(ReplaceParameters(template, parameters));
        }

        Logger.Warning(LogSource.Songrequest,
            $"Rejected {source} request for {requestPlayerType} while active player is {Settings.Player}");
        return false;
    }

    public static async Task PurgeMismatchedRequestsForActivePlayerAsync()
    {
        List<RequestObject> toRemove = GlobalObjects.ReqList
            .Where(r => !IsRequestOwnedByActivePlayer(r))
            .ToList();

        if (toRemove.Count == 0)
        {
            return;
        }

        foreach (RequestObject req in toRemove)
        {
            if (req.Queueid > 0)
            {
                dynamic payload = new { uuid = Settings.Uuid, queueid = req.Queueid };
                await SongifyApi.PatchQueueAsync(Json.Serialize(payload));
            }

            await Application.Current.Dispatcher.BeginInvoke(new Action(() => { GlobalObjects.ReqList.Remove(req); }));
        }

        await GlobalObjects.QueueUpdateQueueWindow();
        Logger.Info(LogSource.Songrequest,
            $"Purged {toRemove.Count} queue entr{(toRemove.Count == 1 ? "y" : "ies")} not owned by active player ({Settings.Player}).");
    }

    private static string GetNextSong()
    {
        int index = 0;
        switch (GlobalObjects.ReqList.Count)
        {
            case 0:
                {
                    // Get the first song from the Spotify queue
                    RequestObject song = GlobalObjects.QueueTracks.First();
                    return song != null ? $"{song.Artist} - {song.Title}" : "There is no song next up.";
                }
            case > 0 when GlobalObjects.ReqList[0].Trackid == GlobalObjects.CurrentSong.SongId:
                {
                    if (GlobalObjects.ReqList.Count <= 1)
                    {
                        return "There is no song next up.";
                    }

                    index = 1;
                    break;
                }
        }

        return $"{GlobalObjects.ReqList[index].Artist} - {GlobalObjects.ReqList[index].Title} requested by @{GlobalObjects.ReqList[index].Requester}";
    }

    private static List<QueueItem> GetQueueItems(string requester = null)
    {
        // Copy the current queue
        List<RequestObject> requestList = new(GlobalObjects.ReqList);

        // Get currently playing song title
        string currentSong = GetCurrentSongTitle();

        // Filter by requester if specified
        if (!string.IsNullOrEmpty(requester))
        {
            // 1-based position among pending requests; the playing one doesn't count.
            string currentId = GlobalObjects.CurrentSong?.SongId;
            List<RequestObject> pending = requestList.Where(r => r.Trackid != currentId).ToList();

            return pending
                .Where(r => r.Requester == requester)
                .Select(r => new QueueItem
                {
                    Id = r.Trackid,
                    Position = pending.IndexOf(r) + 1,
                    Title = $"{r.Artist} - {r.Title}",
                    Requester = r.Requester
                })
                .ToList();
        }

        switch (requestList.Count)
        {
            // Return null if the queue is empty
            case 0:
                return null;
            // Special case: only one item in the list, but it's not the currently playing one
            case 1:
                {
                    RequestObject onlyRequest = requestList[0];
                    string onlySong = $"{onlyRequest.Artist} - {onlyRequest.Title}";

                    if (onlySong != currentSong)
                    {
                        return
                        [
                            new QueueItem
                        {
                            Id = onlyRequest.Trackid,
                            Title = onlySong,
                            Requester = onlyRequest.Requester
                        }
                        ];
                    }

                    return null;
                }
            default:
                {
                    // Default: return second item in queue (if any)
                    RequestObject nextRequest = requestList[1];

                    return
                    [
                        new QueueItem
                    {
                        Id = nextRequest.Trackid,
                        Title = $"{nextRequest.Artist} - {nextRequest.Title}",
                        Requester = nextRequest.Requester
                    }
                    ];
                }
        }
    }

    /// <summary>Sub tier (0–3) of a user from the cached subscriber list.</summary>
    private static int GetSubTier(string userId)
    {
        // Helix tier is a string like "1000"/"2000"/"3000"
        return (GlobalObjects.Subscribers ?? [])
            .Where(s => s.UserId == userId)
            .Select(s => ParseTierSafe(s.Tier))
            .DefaultIfEmpty(0)
            .Max() / 1000;
    }

    /// <summary>
    /// Fetches moderator, VIP and subscriber status for one user and merges it into the
    /// cached role lists. Used for a user the background sync has not seen yet, so they
    /// get current roles at the cost of three calls instead of a full chat sync.
    /// A failed call keeps the cached entry for that role.
    /// </summary>
    private static async Task RefreshRolesForUserAsync(string userId)
    {
        string broadcasterId = Settings.TwitchUser?.Id;
        if (TwitchApi == null || string.IsNullOrEmpty(broadcasterId) || string.IsNullOrEmpty(userId))
            return;

        if (userId == broadcasterId)
            return;

        List<string> ids = [userId];

        try
        {
            Moderator[] mods = (await TwitchApi.Helix.Moderation.GetModeratorsAsync(
                broadcasterId, ids, 1, null, Settings.TwitchAccessToken))?.Data ?? [];
            // Replace the list instead of mutating it: the sync and other handlers read it concurrently.
            GlobalObjects.Moderators = [.. (GlobalObjects.Moderators ?? []).Where(m => m.UserId != userId), .. mods];
        }
        catch (Exception ex)
        {
            Logger.Warning(LogSource.Twitch, $"Moderator lookup for user {userId} failed: {ex.Message}");
        }

        try
        {
            ChannelVIPsResponseModel[] vips = (await TwitchApi.Helix.Channels.GetVIPsAsync(
                broadcasterId, ids, 1, null, Settings.TwitchAccessToken))?.Data ?? [];
            GlobalObjects.Vips = [.. (GlobalObjects.Vips ?? []).Where(v => v.UserId != userId), .. vips];
        }
        catch (Exception ex)
        {
            Logger.Warning(LogSource.Twitch, $"VIP lookup for user {userId} failed: {ex.Message}");
        }

        try
        {
            Subscription[] subs = (await TwitchApi.Helix.Subscriptions.GetUserSubscriptionsAsync(
                broadcasterId, ids, Settings.TwitchAccessToken))?.Data ?? [];
            GlobalObjects.Subscribers = [.. (GlobalObjects.Subscribers ?? []).Where(s => s.UserId != userId), .. subs];
        }
        catch (Exception ex)
        {
            Logger.Warning(LogSource.Twitch, $"Subscriber lookup for user {userId} failed: {ex.Message}");
        }
    }

    private static async Task<List<int>> GetUserLevels(
        string userId,
        string broadcasterId,
        bool isModerator = false,
        bool isVip = false,
        bool isSubscriber = false,
        bool isBroadcaster = false)
    {
        List<int> userLevels = [(int)Enums.TwitchUserLevels.Viewer];

        // Mod
        if (isModerator || GlobalObjects.Moderators.Any(m => m.UserId == userId))
            userLevels.Add((int)Enums.TwitchUserLevels.Moderator);

        // VIP
        if (isVip || GlobalObjects.Vips.Any(m => m.UserId == userId))
            userLevels.Add((int)Enums.TwitchUserLevels.Vip);

        // Subscriber
        if (isSubscriber || GlobalObjects.Subscribers.Any(s => s.UserId == userId))
        {
            userLevels.Add((int)Enums.TwitchUserLevels.Subscriber);

            Subscription sub = GlobalObjects.Subscribers
                .Where(s => s.UserId == userId)
                .OrderByDescending(s => ParseTierSafe(s.Tier))
                .FirstOrDefault();

            if (sub?.Tier == "2000")
                userLevels.Add((int)Enums.TwitchUserLevels.SubscriberT2);
            else if (sub?.Tier == "3000")
                userLevels.Add((int)Enums.TwitchUserLevels.SubscriberT3);
        }

        // Broadcaster (you can still override with true if msg reports it)
        if (isBroadcaster || userId == broadcasterId)
            userLevels.Add((int)Enums.TwitchUserLevels.Broadcaster);

        // Follower check
        (bool? isFollowing, _) = await GetIsUserFollowing(userId, broadcasterId);
        if (isFollowing == true)
            userLevels.Add((int)Enums.TwitchUserLevels.Follower);

        return userLevels;
    }

    private static bool IsArtistBlacklisted(FullTrack track, TwitchRequestUser e, out string response)
    {
        response = string.Empty;
        if (track?.Artists == null || track.Artists.Count == 0)
        {
            Logger.Warning(LogSource.Songrequest, "No artist was found on the track object.");
            return false;
        }

        try
        {
            // Compact HashSet lookup — does not load the full ~thousands of BlockedArtist objects.
            if (!Settings.IsArtistBlocked(
                    track.Artists.Select(a => (a.Id, a.Name)),
                    out string artistName))
            {
                return false;
            }

            response = Settings.BotRespBlacklist;
            response = response.Replace("{user}", e?.DisplayName ?? "");
            response = response.Replace("{artist}", artistName ?? "");
            response = response.Replace("{title}", "");
            response = response.Replace("{maxreq}", "");
            response = response.Replace("{errormsg}", "");
            response = CleanFormatString(response);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Error(LogSource.Songrequest, "ERROR: Issue checking Artist Blacklist", ex);
        }

        return false;
    }

    private static bool IsInQueue(string id)
    {
        // Treat now-playing as in-queue so the same song cannot be requested while playing.
        if (GlobalObjects.CurrentSong != null && GlobalObjects.CurrentSong.SongId == id)
        {
            return true;
        }

        // Check if the song ID is already in the internal request queue.
        return GlobalObjects.ReqList.Any(x => x.Trackid == id);
    }

    private static Task<(bool IsBlacklisted, string Response)> IsSongBlacklisted(string trackId)
    {
        try
        {
            if (Settings.SongBlacklist != null &&
                Settings.SongBlacklist.Any(s => s.Id == trackId))
            {
                string response = Settings.BotRespBlacklistSong;
                return Task.FromResult((true, response));
            }
        }
        catch (Exception ex)
        {
            Logger.Error(LogSource.Songrequest, "ERROR: Issue checking Song Blacklist", ex);
        }

        return Task.FromResult((false, string.Empty));
    }

    private static bool IsTrackAlreadyInQueue(FullTrack track, TwitchRequestUser e, out string response)
    {
        response = string.Empty;
        try
        {
            if (IsInQueue(track.Id))
            {
                Dictionary<string, string> parameters = new()
                {
                    {"user", e.DisplayName},
                    {"song", $"{string.Join(", ", track.Artists.Select(a => a.Name).ToList())} - {track.Name}"},
                    {"artist", string.Join(", ", track.Artists.Select(a => a.Name).ToList())},
                    {"single_artist", track.Artists.First().Name},
                    {"title", track.Name},
                    {"maxreq", Settings.TwSrMaxReq.ToString()},
                    {"errormsg", ""}
                };

                response = ReplaceParameters(Settings.BotRespIsInQueue, parameters);
                return true;

                //response = Settings.Settings.BotRespIsInQueue;
                //response = response.Replace("{user}", e.DisplayName);
                //response = response.Replace("{song}",
                //    $"{string.Join(", ", track.Artists.Select(a => a.Name).ToList())} - {track.Name}");
                //response = response.Replace("{artist}", string.Join(", ", track.Artists.Select(a => a.Name).ToList()));
                //response = response.Replace("{single_artist}", track.Artists.First().Name);
                //response = response.Replace("{title}", track.Name);
                //response = response.Replace("{maxreq}", Settings.Settings.TwSrMaxReq.ToString());
                //response = response.Replace("{errormsg}", "");
                //response = CleanFormatString(response);
                //return true;
            }
        }
        catch (Exception ex)
        {
            Logger.Error(LogSource.Songrequest, "ERROR: Issue checking Track Already In Queue", ex);
        }

        return false;
    }

    private static bool IsTrackAlreadyInQueue(PearSearch track, TwitchRequestUser e, out string response)
    {
        response = string.Empty;
        try
        {
            if (IsInQueue(track.VideoId))
            {
                Dictionary<string, string> parameters = new()
                {
                    {"user", e.DisplayName},
                    {"song", $"{string.Join(", ", track.Artists)} - {track.Title}"},
                    {"artist", string.Join(", ", track.Artists)},
                    {"single_artist", track.Artists.First()},
                    {"title", track.Title},
                    {"maxreq", Settings.TwSrMaxReq.ToString()},
                    {"errormsg", ""}
                };

                response = ReplaceParameters(Settings.BotRespIsInQueue, parameters);
                return true;
            }
        }
        catch (Exception ex)
        {
            Logger.Error(LogSource.Songrequest, "ERROR: Issue checking Track Already In Queue", ex);
        }

        return false;
    }

    private static bool IsTrackUnavailable(FullTrack track, TwitchRequestUser e, out string response)
    {
        response = string.Empty;
        if (track == null)
            return false;

        try
        {
            // Spotify dropped available_markets / profile.country. GetTrack uses market=from_token
            // so is_playable and restrictions.reason=market are the region-lock signals.
            string restrictionReason = null;
            bool marketRestricted = track.Restrictions != null &&
                track.Restrictions.TryGetValue("reason", out restrictionReason) &&
                string.Equals(restrictionReason, "market", StringComparison.OrdinalIgnoreCase);

            if (track.IsPlayable && !marketRestricted)
                return false;

            Logger.Info(LogSource.Songrequest,
                $"Track unavailable in streamer market: {track.Name} ({track.Id}). " +
                $"IsPlayable={track.IsPlayable}, Restrictions={restrictionReason ?? "none"}");

            string song = track.Artists is { Count: > 0 }
                ? $"{string.Join(", ", track.Artists.Select(a => a.Name))} - {track.Name}"
                : track.Name ?? "";

            Dictionary<string, string> parameters = new()
            {
                { "user", e?.DisplayName ?? "" },
                { "song", song },
                { "artist", track.Artists != null ? string.Join(", ", track.Artists.Select(a => a.Name)) : "" },
                { "single_artist", track.Artists?.FirstOrDefault()?.Name ?? "" },
                { "title", track.Name ?? "" },
                { "errormsg", "" },
                { "maxreq", "" }
            };

            response = ReplaceParameters(Settings.BotRespUnavailable, parameters);
            response = CleanFormatString(response);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Error(LogSource.Songrequest, "ERROR: Issue checking Track Unavailable", ex);
            return false;
        }
    }

    private static bool IsTrackExplicit(FullTrack track, TwitchRequestUser e, IReadOnlyCollection<int> userLevels, out string response)
    {
        response = string.Empty;
        if (!Settings.BlockAllExplicitSongs)
            return false;
        try
        {
            if (!track.Explicit)
            {
                return false;
            }

            // Broadcaster can always request explicit songs, matching other SR allowlists.
            if (userLevels != null && userLevels.Contains((int)Enums.TwitchUserLevels.Broadcaster))
                return false;

            List<int> allowed = Settings.UserLevelsExplicitSongs;
            if (allowed is { Count: > 0 } && userLevels is { Count: > 0 } && allowed.Intersect(userLevels).Any())
                return false;

            response = Settings.BotRespTrackExplicit;
            response = response.Replace("{user}", e?.DisplayName ?? "");
            response = response.Replace("{artist}", "");
            response = response.Replace("{title}", "");
            response = response.Replace("{maxreq}", "");
            response = response.Replace("{errormsg}", "");
            response = CleanFormatString(response);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Error(LogSource.Songrequest, "ERROR: Issue checking Track Unavailable", ex);
        }

        return false;
    }

    private static bool IsTrackTooLong(FullTrack track, TwitchRequestUser e, out string response)
    {
        response = string.Empty;

        try
        {
            if (track.DurationMs >= TimeSpan.FromMinutes(Settings.MaxSongLength).TotalMilliseconds)
            {
                response = Settings.BotRespLength;
                response = response.Replace("{user}", e.DisplayName);
                response = response.Replace("{artist}", "");
                response = response.Replace("{title}", "");
                response = response.Replace("{maxreq}", "");
                response = response.Replace("{errormsg}", "");
                response = response.Replace("{maxlength}", Settings.MaxSongLength.ToString());
                response = CleanFormatString(response);

                return true;
            }
        }
        catch (Exception ex)
        {
            Logger.Error(LogSource.Songrequest, "ERROR: Issue checking Track Too Long", ex);
        }

        return false;
    }

    private static bool IsTrackTooLong(PearSearch track, TwitchRequestUser e, out string response)
    {
        response = string.Empty;

        try
        {
            TimeSpan? songDuration = DurationHelper.ParseDuration(track.Duration);
            if (songDuration == null)
            {
                Logger.Log(LogLevel.Warning, LogSource.Pear, $"Couldn't convert \"{track.Duration}\" to a valid duration. Allowing Song anyways.");
                return false;
            }

            if (songDuration >= TimeSpan.FromMinutes(Settings.MaxSongLength))
            {
                response = Settings.BotRespLength;
                response = response.Replace("{user}", e.DisplayName);
                response = response.Replace("{artist}", "");
                response = response.Replace("{title}", "");
                response = response.Replace("{maxreq}", "");
                response = response.Replace("{errormsg}", "");
                response = response.Replace("{maxlength}", Settings.MaxSongLength.ToString());
                response = CleanFormatString(response);

                return true;
            }
        }
        catch (Exception ex)
        {
            Logger.Error(LogSource.Songrequest, "ERROR: Issue checking Track Too Long", ex);
        }

        return false;
    }

    private static bool IsUserAllowed(List<int> allowedUserLevels, TwitchCommandParams cmdParams, bool messageIsBroadcaster, TwitchCommand cmd, string chatterId)
    {
        if (messageIsBroadcaster)
            return true;

        if (cmd != null && cmd.AllowedUsers.Any(u => u.Id == chatterId))
        {
            Logger.Info(LogSource.Twitch, $"User {cmd.AllowedUsers.First(u => u.Id == chatterId).DisplayName} is explicitly allowed to use !{cmd.Trigger}");
            return true;
        }

        return allowedUserLevels.Count != 0 && allowedUserLevels.Intersect(cmdParams.UserLevels).Any();
    }

    private static bool IsUserAtMaxRequests(TwitchRequestUser e, TwitchUser user, out string response)
    {
        response = string.Empty;
        try
        {
            // Check if the maximum queue items have been reached for the user level
            if (MaxQueueItems(e.DisplayName, e.UserId, user.UserLevels))
            {
                response = Settings.BotRespMaxReq;
                response = response.Replace("{user}", e.DisplayName);
                response = response.Replace("{artist}", "");
                response = response.Replace("{title}", "");
                response = response.Replace("{maxreq}", GetMaxRequestsDisplayString(user.UserLevels));
                response = response.Replace("{errormsg}", "");
                response = CleanFormatString(response);
                return true;
            }
        }
        catch (Exception ex)
        {
            Logger.Error(LogSource.Songrequest, "ERROR: Issue checking User At Max Requests", ex);
        }

        return false;
    }

    private static bool IsUserBlocked(string displayName)
    {
        // checks if one of the artist in the requested song is on the blacklist
        return Settings.UserBlacklist.Any(s =>
            s.Username.Equals(displayName, StringComparison.CurrentCultureIgnoreCase));
    }

    private static bool MaxQueueItems(string requester, string userId, List<int> userLevels)
    {
        int count = CountUserRequestsInQueue(userId, requester);
        int maxAllowed = GetMaxRequestsForUserLevels(userLevels);

        return count >= maxAllowed;
    }

    /// <summary>Apply the move to local list to keep positions in sync.</summary>
    private static void MoveLocal<T>(List<T> list, int from, int to)
    {
        if (from == to) return;
        T item = list[from];
        list.RemoveAt(from);
        if (to > list.Count) to = list.Count;
        list.Insert(to, item);
    }

    private static async Task RefundChannelPoints(string rewardId, string redemptionId,
        TwitchRequestUser twitchRequestUser, Enums.RefundCondition condition, bool silent = false)
    {
        try
        {
            if (TwitchPowerUpClient.IsKnown(rewardId))
            {
                Logger.Info(LogSource.Twitch,
                    "Custom Power-up cannot be refunded. Twitch does not let apps return Bits.");
                return;
            }

            if (TwitchApi != null)
            {
                if (!await TwitchManagedRewards.IsManagedAsync(rewardId))
                {
                    Logger.Warning(LogSource.Twitch,
                        $"TWITCH API: Cannot refund reward {rewardId} because it was not created through Songify. Create the song-request reward in Songify (Settings → Rewards) so failed requests can be refunded.");
                    return;
                }

                //refund redemption
                UpdateRedemptionStatusResponse updateRedemptionStatus = await TwitchApi.Helix.ChannelPoints.UpdateRedemptionStatusAsync(
                    Settings.TwitchUser.Id, rewardId,
                    [redemptionId],
                    new UpdateCustomRewardRedemptionStatusRequest
                    { Status = CustomRewardRedemptionStatus.CANCELED });

                if (silent)
                    return;

                if (updateRedemptionStatus.Data[0].Status == CustomRewardRedemptionStatus.CANCELED)
                {
                    if (string.IsNullOrEmpty(Settings.BotRespRefund))
                        return;
                    string response = CreateResponse(new PlaceholderContext(GlobalObjects.CurrentSong)
                    {
                        User = twitchRequestUser.DisplayName,
                        MaxReq = $"{Settings.TwSrMaxReq}",
                        ErrorMsg = null,
                        MaxLength = $"{Settings.MaxSongLength}",
                        Votes = $"{SkipVotes.Count}/{Settings.BotCmdSkipVoteCount}",
                        Req = GlobalObjects.Requester,
                        Reason = GlobalObjects.GetRefundConditionLabel(condition)
                    }, Settings.BotRespRefund);
                    //await SendChatMessage(BroadcasterUserLogin, "Refunded channel points :)");
                    await SendChatMessage(response);
                }
            }
        }
        catch (Exception e)
        {
            Logger.Error(LogSource.Twitch, "TWITCH: Failed to refund channel points", e);
        }
    }

    private static async Task SendChatMessage(string message)
    {
        await _chatSendLock.WaitAsync();
        try
        {
            // Enforce minimum gap to avoid Twitch "Too Many Requests" on rapid sends.
            // Do not cast TotalMilliseconds to int first — with DateTime.MinValue that overflows
            // and produces a negative Task.Delay argument.
            double elapsedMs = (DateTime.UtcNow - _lastChatSentAt).TotalMilliseconds;
            if (elapsedMs is >= 0 and < ChatSendMinGapMs)
                await Task.Delay(ChatSendMinGapMs - (int)elapsedMs);

            for (int attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    SendChatMessageResponse chatResponse = await TwitchApi.Helix.Chat.SendChatMessage(new
                            SendChatMessageRequest
                    {
                        BroadcasterId = Settings.TwitchUser.Id,
                        SenderId = Settings.TwitchChatAccount.Id,
                        Message = message,
                        ReplyParentMessageId = null,
                        ForSourceOnly = null
                    }, Settings.TwitchChatAccount.Token.Replace("oauth:", "")
                    );

                    _lastChatSentAt = DateTime.UtcNow;
                    ChatMessageInfo msgInfo = chatResponse.Data[0];
                    if (msgInfo.IsSent)
                        Logger.Info(LogSource.Twitch, $"Twitch Chat: Sent: {message}");
                    else
                        Logger.Error(LogSource.Twitch, $"Twitch Chat: Failed to send ({msgInfo.DropReason})");
                    return; // success — no retry needed
                }
                catch (TwitchLib.Api.Core.Exceptions.TooManyRequestsException) when (attempt == 1)
                {
                    _lastChatSentAt = DateTime.UtcNow;
                    Logger.Log(LogLevel.Warning, LogSource.Twitch,
                        $"Twitch chat rate limited — waiting 1s before retry: {message}");
                    await Task.Delay(1000);
                    // fall through to attempt 2
                }
                catch (TwitchLib.Api.Core.Exceptions.TooManyRequestsException)
                {
                    _lastChatSentAt = DateTime.UtcNow;
                    Logger.Log(LogLevel.Warning, LogSource.Twitch,
                        $"Twitch chat rate limited after retry — message dropped: {message}");
                    return;
                }
            }
        }
        catch (Exception e)
        {
            Logger.Error(LogSource.Twitch, "Error sending chat message", e);
        }
        finally
        {
            _chatSendLock.Release();
        }
    }

    private static async void SendOrAnnounceMessage(string message, TwitchCommand cmd)
    {
        try
        {
            if (cmd.IsAnnouncement)
                await AnnounceChatMessage(message, cmd.AnnouncementColor);
            else
                await SendChatMessage(message);
        }
        catch (Exception e)
        {
            Logger.Error(LogSource.Twitch, "Failed to send chat or announcement", e);
        }
    }

    private static async Task<int?> SetSpotifyVolume(string msg)
    {
        string[] split = msg.Split(' ');
        if (split.Length <= 1) return null;
        if (!int.TryParse(split[1], out int volume)) return null;
        int vol = MathUtils.Clamp(volume, 0, 100);
        bool response = await SpotifyApiHandler.SetVolume(vol);
        if (!response)
            return null;
        return vol;
    }

    private static async Task<int?> SetPearVolume(string msg)
    {
        string[] split = msg.Split(' ');
        if (split.Length <= 1) return null;
        if (!int.TryParse(split[1], out int volume)) return null;
        int vol = MathUtils.Clamp(volume, 0, 100);
        ApiOk response = await PearApi.SetVolumeAsync(vol);
        if (!response.Ok)
            return null;
        return vol;
    }

    private static void SkipCooldownTimer_Elapsed(object sender, ElapsedEventArgs e)
    {
        _skipCooldown = false;
        SkipCooldownStopwatch.Stop();
        SkipCooldownTimer.Stop();
    }

    private static void StartSkipCooldown()
    {
        _skipCooldown = true;
        SkipCooldownStopwatch.Restart();
        SkipCooldownTimer.Stop();
        SkipCooldownTimer.Start();
    }

    private static int GetSkipCooldownRemainingSeconds()
    {
        double remaining = (SkipCooldownTimer.Interval / 1000.0) - SkipCooldownStopwatch.Elapsed.TotalSeconds;
        return Math.Max(0, (int)Math.Ceiling(remaining));
    }

    private static async Task RespondSkipCooldownAsync(string userName)
    {
        int remaining = GetSkipCooldownRemainingSeconds();
        string response = CreateResponse(new PlaceholderContext(GlobalObjects.CurrentSong)
        {
            User = userName ?? "",
            Cd = remaining.ToString()
        }, Settings.BotRespCooldown);

        Logger.Info(LogSource.Twitch,
            $"Skip on global cooldown ({remaining}s left) — notifying {(string.IsNullOrEmpty(userName) ? "chat" : userName)}.");
        await SendChatMessage(response);
    }

    private static void StartCooldown()
    {
        // starts the cooldown on the command
        int interval = Settings.TwSrCooldown > 0 ? Settings.TwSrCooldown : 0;
        if (interval == 0)
        {
            _onCooldown = false;
            return;
        }

        _onCooldown = true;
        CooldownTimer.Interval = TimeSpan.FromSeconds(interval).TotalMilliseconds;
        CooldownTimer.Start();
        CooldownStopwatch.Reset();
        CooldownStopwatch.Start();
    }

    private static async Task<(bool valid, FullTrack track, string message)> TryGetValidTrack(string trackId, string requester)
    {
        // The checks below read the name for their reply and skip themselves when the user is null.
        TwitchRequestUser user = new() { DisplayName = GetWebSocketChatName(requester) };
        FullTrack track = await SpotifyApiHandler.GetTrack(trackId);
        if (track == null)
            return (false, null, "No song found.");

        (bool isBlacklisted, string response) = await IsSongBlacklisted(trackId);
        if (isBlacklisted)
        {
            response = ReplaceParameters(response, new Dictionary<string, string>
            {
                { "user", user.DisplayName },
                { "req", "" },
                { "title", track.Name },
                { "artist", string.Join(", ", track.Artists.Select(a => a.Name).ToList()) },
                { "single_artist", track.Artists.First().Name },
                { "errormsg", "" },
                { "maxlength", Settings.MaxSongLength.ToString() },
                { "maxreq", "" },
                { "song", $"{string.Join(", ", track.Artists.Select(a => a.Name).ToList())} - {track.Name}" },
                { "playlist_name", "" },
                { "playlist_url", "" },
                { "votes", "" },
                { "cd", "" },
                { "url", "" },
                { "queue", "" },
                { "commands", "" },
                { "userlevel", "" },
                { "ttp", "" },
            });
            return (false, null, response);
        }

        if (IsTrackExplicit(track, user, null, out string msg)) return (false, null, msg);
        if (IsTrackUnavailable(track, user, out msg)) return (false, null, msg);
        if (IsArtistBlacklisted(track, user, out msg)) return (false, null, msg);
        if (IsTrackTooLong(track, user, out msg)) return (false, null, msg);
        if (IsTrackAlreadyInQueue(track, user, out msg)) return (false, null, msg);

        return (true, track, null);
    }

    private static async void TwitchUserSyncTimer_Tick(object sender, EventArgs e)
    {
        try
        {
            if (Interlocked.Exchange(ref _syncRunning, 1) == 1) return; // already running
            try
            {
                TwitchUserSyncTimer.Stop(); // pause ticks during work
                await RunTwitchUserSync();
            }
            catch (Exception ex)
            {
                Console.WriteLine(@$"Error in Tick: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _syncRunning, 0);
                TwitchUserSyncTimer.Start();
            }
        }
        catch (Exception exc)
        {
            Logger.LogExc(exc);
        }
    }

    private static async Task UploadToQueue(RequestObject track)
    {
        try
        {
            // upload to the queue
            //WebHelper.UpdateWebQueue(track.Id, artists, track.Name, length, displayName, "0", "i");

            track.StreamId = Settings.StreamId;

            dynamic payload = new
            {
                uuid = Settings.Uuid,
                streamId = Settings.StreamId,
                queueItem = track
            };

            await QueueService.AddRequestAsync(Json.Serialize(payload));
        }
        catch (Exception ex)
        {
            Logger.LogExc(ex);
        }
    }

    private static string ValidateTrackId(string trackId)
    {
        if (string.IsNullOrWhiteSpace(trackId))
            return "No song found.";

        return trackId switch
        {
            "shortened" => "Spotify short links are not supported. Please type in the full title or use the Spotify URI (starts with \"spotify:track:\")",
            "episode" => "Episodes are not supported. Please specify a track!",
            "artist" => "Artist links are not supported. Please specify a track!",
            "album" => "Album links are not supported. Please specify a track!",
            "playlist" => "Playlist links are not supported. Please specify a track!",
            "audiobook" => "Audiobook links are not supported. Please specify a track!",
            _ => null
        };
    }

    private static async Task<int?> WaitForSongInQueueAsync(string videoId, TimeSpan timeout, TimeSpan pollInterval)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            List<Song> queue = await PearApi.GetQueueAsync(); // returns List<Song> with Pos
            Song hit = queue.Find(q => q.Id == videoId);
            if (hit != null) return hit.Pos;

            await Task.Delay(pollInterval);
        }
        return null; // timed out
    }

    public static async Task TerminatePoll(PollItem poll)
    {
        EndPollResponse response = await TwitchApi.Helix.Polls.EndPollAsync(Settings.TwitchUser.Id, poll.Id,
            PollStatusEnum.TERMINATED, Settings.TwitchAccessToken);
        if (response.Data != null && response.Data.Any())
        {
            Logger.Info(LogSource.Twitch, $"Terminated poll with ID: {poll.Id}");
        }

        if (GlobalObjects.CurrentSkipPoll != null)
            GlobalObjects.CurrentSkipPoll.IsActive = false;

        if (string.IsNullOrWhiteSpace(poll.RewardId) || string.IsNullOrWhiteSpace(poll.RedemptionId))
            return;

        if (!await TwitchManagedRewards.IsManagedAsync(poll.RewardId))
        {
            Logger.Warning(LogSource.Twitch, "TWITCH API: Cannot refund because the reward is not created through Songify.");
            return;
        }

        // Refund the user who did the Channel Point redemption (reward-started polls only).
        UpdateRedemptionStatusResponse updateRedemptionStatus = await TwitchApi.Helix.ChannelPoints.UpdateRedemptionStatusAsync(
            Settings.TwitchUser.Id, poll.RewardId,
            [poll.RedemptionId],
            new UpdateCustomRewardRedemptionStatusRequest
            { Status = CustomRewardRedemptionStatus.CANCELED });
        if (updateRedemptionStatus.Data == null || !updateRedemptionStatus.Data.Any())
        {
            Logger.Warning(LogSource.Twitch, "TWITCH API: Cannot refund because the reward is not created through Songify.");
        }
        else
        {
            Logger.Log(LogLevel.Info, LogSource.Twitch, $"Refunded Channel Points to {updateRedemptionStatus.Data[0].UserName}");
        }
    }

    public static async Task<bool> StartSkipPoll(string redemptionId = null, string rewardId = null)
    {
        try
        {
            if (GlobalObjects.CurrentSkipPoll is { IsActive: true })
            {
                Logger.Info(LogSource.Twitch, "Skip poll not started: a skip poll is already active.");
                return false;
            }

            CreatePollResponse response = await TwitchApi.Helix.Polls.CreatePollAsync(new CreatePollRequest
            {
                BroadcasterId = Settings.TwitchUser.Id,
                Title = Settings.TwitchPollSettings.Title,
                Choices =
                [
                    new Choice()
                    {
                        Title = Settings.TwitchPollSettings.Choices.First()
                    },
                    new Choice()
                    {
                        Title = Settings.TwitchPollSettings.Choices.Last()
                    }
                ],
                ChannelPointsVotingEnabled = Settings.TwitchPollSettings.AdditionalVotesEnabled,
                ChannelPointsPerVote = Settings.TwitchPollSettings.ChannelPointsPerVote,
                DurationSeconds = Settings.TwitchPollSettings.Duration
            });

            if (response.Data != null && response.Data.Any())
            {
                GlobalObjects.CurrentSkipPoll = new PollItem()
                {
                    Id = response.Data[0].Id,
                    IsActive = true,
                    RedemptionId = redemptionId,
                    RewardId = rewardId
                };
                Logger.Info(LogSource.Twitch, $"Started skip poll with ID: {GlobalObjects.CurrentSkipPoll.Id}");
                return true;
            }

            Logger.Warning(LogSource.Twitch, "Skip poll not started: empty API response.");
            return false;
        }
        catch (Exception ex)
        {
            Logger.Error(LogSource.Twitch, "Failed to start skip poll", ex);
            return false;
        }
    }

    public static async void ExecuteSkipPollChoice(string matchedChoice, int totalVotes, double winPercentage, double losePercentage)
    {
        try
        {
            await SendChatMessage($"{matchedChoice} won with {winPercentage}%! Skipping song...");
            switch (Settings.Player)
            {
                case Enums.PlayerType.Spotify:
                    NotifySpotifyRelatedActivity();
                    await SpotifyApiHandler.SkipSong();
                    break;

                case Enums.PlayerType.Pear:
                    await PearApi.Next();
                    break;

                case Enums.PlayerType.WindowsPlayback:
                case Enums.PlayerType.FooBar2000:
                case Enums.PlayerType.Vlc:
                case Enums.PlayerType.Qobuz:
                case Enums.PlayerType.BrowserCompanion:
                    break;

                default:
                    throw new ArgumentOutOfRangeException();
            }
            Logger.Info(LogSource.Twitch, "Skip poll passed, skipped song.");
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Error, LogSource.Spotify, "Unable to skip song...", ex);
        }
    }
}

public class RewardInfo
{
    public string Channel { get; set; }
    public string RedemptionId { get; set; }
    public string RewardId { get; set; }
}

public class TwitchRequestUser
{
    public TwitchRequestUser()
    { }

    public TwitchRequestUser(string channel, string displayName, string userId, string message, bool isBroadcaster)
    {
        Channel = channel;
        DisplayName = displayName;
        UserId = userId;
        Message = message;
        IsBroadcaster = isBroadcaster;
    }

    public string Channel { get; set; }
    public string DisplayName { get; set; }
    public bool IsBroadcaster { get; set; }
    public string Message { get; set; }
    public string UserId { get; set; }

    public static TwitchRequestUser FromChatmessage(ChannelChatMessage msg)
    {
        return new TwitchRequestUser
        {
            Channel = msg.BroadcasterUserLogin,
            DisplayName = msg.ChatterUserName,
            UserId = msg.ChatterUserId,
            Message = msg.Message.Text,
            IsBroadcaster = msg.IsBroadcaster
        };
    }
}

public class TwitchUser : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler PropertyChanged;

    private string _displayName;

    public string DisplayName
    {
        get => _displayName;
        set
        {
            if (_displayName == value) return;
            _displayName = value;
            OnPropertyChanged(nameof(DisplayName));
        }
    }

    private ChannelFollower _followInformation;

    public ChannelFollower FollowInformation
    {
        get => _followInformation;
        set
        {
            if (_followInformation == value) return;
            _followInformation = value;
            OnPropertyChanged(nameof(FollowInformation));
        }
    }

    private bool? _isFollowing;

    public bool? IsFollowing
    {
        get => _isFollowing;
        set
        {
            if (_isFollowing == value) return;
            _isFollowing = value;
            OnPropertyChanged(nameof(IsFollowing));
        }
    }

    private bool _isSrBlocked;

    public bool IsSrBlocked
    {
        get => _isSrBlocked;
        set
        {
            if (_isSrBlocked == value) return;
            _isSrBlocked = value;
            OnPropertyChanged(nameof(IsSrBlocked));
        }
    }

    private DateTime? _lastCommandTime;

    public DateTime? LastCommandTime
    {
        get => _lastCommandTime;
        set
        {
            if (_lastCommandTime == value) return;
            _lastCommandTime = value;
            OnPropertyChanged(nameof(LastCommandTime));
            RefreshCooldown();
        }
    }

    private string _cooldownRemaining = "-";
    private bool _isOnCooldown;
    private bool _isCooldownExemptUser;

    /// <summary>Remaining per-user SR cooldown as mm:ss, "-" when not on cooldown, or the exempt label.</summary>
    public string CooldownRemaining => _cooldownRemaining;

    public bool IsOnCooldown => _isOnCooldown;

    /// <summary>Whether this user is on the individual cooldown-exempt list.</summary>
    public bool IsCooldownExemptUser => _isCooldownExemptUser;

    /// <summary>
    /// Recomputes <see cref="CooldownRemaining"/> and only raises PropertyChanged when the
    /// displayed value changed, so a periodic tick over all users stays cheap.
    /// </summary>
    public void RefreshCooldown()
    {
        bool exemptUser = TwitchHandler.IsCooldownExemptUser(this);
        bool exempt = exemptUser || TwitchHandler.IsSrCooldownExempt(this, UserLevels, false);
        bool onCooldown = false;
        string value = "-";

        if (exempt)
        {
            value = Properties.Resources.window_userlist_cooldown_exempt;
        }
        else if (LastCommandTime != null)
        {
            TimeSpan remaining = TimeSpan.FromSeconds(Settings.TwSrPerUserCooldown) - (DateTime.UtcNow - LastCommandTime.Value);
            if (remaining > TimeSpan.Zero)
            {
                int totalSeconds = (int)Math.Ceiling(remaining.TotalSeconds);
                value = $"{totalSeconds / 60:D2}:{totalSeconds % 60:D2}";
                onCooldown = true;
            }
        }

        if (value != _cooldownRemaining)
        {
            _cooldownRemaining = value;
            OnPropertyChanged(nameof(CooldownRemaining));
        }

        if (onCooldown != _isOnCooldown)
        {
            _isOnCooldown = onCooldown;
            OnPropertyChanged(nameof(IsOnCooldown));
        }

        if (exemptUser != _isCooldownExemptUser)
        {
            _isCooldownExemptUser = exemptUser;
            OnPropertyChanged(nameof(IsCooldownExemptUser));
        }
    }

    private int _subTier;

    public int SubTier
    {
        get => _subTier;
        set
        {
            if (_subTier == value) return;
            _subTier = value;
            OnPropertyChanged(nameof(SubTier));
        }
    }

    private string _userId;

    public string UserId
    {
        get => _userId;
        set
        {
            if (_userId == value) return;
            _userId = value;
            OnPropertyChanged(nameof(UserId));
        }
    }

    private List<int> _userLevels;

    public List<int> UserLevels
    {
        get => _userLevels;
        set
        {
            if (ReferenceEquals(_userLevels, value)) return;
            _userLevels = value;
            OnPropertyChanged(nameof(UserLevels));
            OnPropertyChanged(nameof(ReadableUserLevel));
            OnPropertyChanged(nameof(HighestUserLevel));
        }
    }

    private string _userName;

    public string UserName
    {
        get => _userName;
        set
        {
            if (_userName == value) return;
            _userName = value;
            OnPropertyChanged(nameof(UserName));
        }
    }

    public int HighestUserLevel => (UserLevels != null && UserLevels.Any()) ? UserLevels.Max() : 0;

    public string ReadableUserLevel =>
        UserLevels == null
            ? string.Empty
            : string.Join(", ", UserLevels.Select(level => ((Enums.TwitchUserLevels)level).ToString()));

    public bool IsCooldownExpired(TimeSpan cooldown)
    {
        if (LastCommandTime == null)
            return true;

        return DateTime.UtcNow - LastCommandTime.Value > cooldown;
    }

    public void Update(
        string username,
        string displayname,
        List<int> userlevel,
        bool isFollowing,
        int subTier = 0,
        bool isSrBlocked = false,
        ChannelFollower channelFollower = null)
    {
        UserName = username;
        DisplayName = displayname;
        UserLevels = userlevel;
        IsFollowing = isFollowing;
        SubTier = subTier;
        IsSrBlocked = isSrBlocked;
        FollowInformation = channelFollower;
    }

    public void UpdateCommandTime(bool reset = false)
    {
        LastCommandTime = reset ? (DateTime?)null : DateTime.UtcNow;
    }

    protected void OnPropertyChanged(string propertyName)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

internal class QueueItem
{
    public string Id { get; set; }
    public int Position { get; set; }
    public string Requester { get; set; }
    public string Title { get; set; }
}