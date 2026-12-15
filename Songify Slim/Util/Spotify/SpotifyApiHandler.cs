using FuzzySharp;
using Songify_Slim.Util.General;
using MessageDialogResult = Songify_Slim.Util.General.AppDialogResult;
using MessageDialogStyle = Songify_Slim.Util.General.AppDialogStyle;
using MetroDialogSettings = Songify_Slim.Util.General.AppDialogSettings;
using Songify_Slim.Models.Spotify;
using Songify_Slim.Util.Configuration;
using Songify_Slim.Util.Songify;
using Songify_Slim.Util.General;
using SpotifyAPI.Web;
using SpotifyAPI.Web.Auth;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using static Songify_Slim.Util.General.Enums;
using static Songify_Slim.Util.General.Enums.PlaybackAction;
using Application = System.Windows.Application;
using Timer = System.Timers.Timer;

namespace Songify_Slim.Util.Spotify
{
    public static class SpotifyApiHandler
    {
        private static EmbedIOAuthServer _server;
        public static SpotifyClient Client;

        private const int SoftLimitPerminute = 60;

        private static readonly Timer AuthTimer = new()
        {
            Interval = 1000 * 60 * 10,
        };

        private static string _cachedPlaylistId;
        private static PlaylistInfo _cachedPlaylistInfo;
        private static DateTime _cachedPlaylistFetchedAt = DateTime.MinValue;
        private static readonly TimeSpan PlaylistCacheTtl = TimeSpan.FromMinutes(10);

        private static readonly SpotifyOEmbedClient OEmbedClient = new();

        private static string _state;
        private static string _codeVerifier;

        // Raised on relink and disconnect, so a token or profile request that is still running
        // can't save the old account again.
        private static int _authGeneration;

        private static CancellationTokenSource _pkceLoginWatchdogCts;
        private static volatile bool _pkceLoginPending;

        private static readonly List<string> SpotifyScopes =
        [
            Scopes.UserReadPlaybackState,
            Scopes.UserReadPrivate,
            Scopes.UserModifyPlaybackState,
            Scopes.PlaylistModifyPublic,
            Scopes.PlaylistModifyPrivate,
            Scopes.PlaylistReadPrivate,
            Scopes.UserLibraryModify,
            Scopes.UserLibraryRead
        ];

        public static void ResetSpotifyAuthState()
        {
            Interlocked.Increment(ref _authGeneration);

            Settings.SpotifyAccessToken = "";
            Settings.SpotifyRefreshToken = "";
            Settings.SpotifyTokenExpiresAt = 0;
            Settings.SpotifyProfile = null;

            GlobalObjects.SpotifyProfile = null;
            Client = null;

            if (AuthTimer.Enabled)
                AuthTimer.Stop();
        }

        /// <summary>
        /// Spotify Web API is only used while Spotify is the selected player.
        /// Other players (Pear, foobar2000, VLC, and so on) must not refresh tokens or open a client.
        /// </summary>
        public static bool IsSelectedPlayer => Settings.Player == PlayerType.Spotify;

        /// <summary>
        /// Drops the live Spotify client and token-refresh timer without clearing saved credentials.
        /// Also removes Spotify API banners that only apply while Spotify is the selected player.
        /// </summary>
        public static void ReleaseInactivePlayerSession()
        {
            Client = null;

            try
            {
                if (AuthTimer.Enabled)
                    AuthTimer.Stop();
            }
            catch (Exception ex)
            {
                Logger.Debug(LogSource.Spotify, "Stopping Spotify auth timer failed", ex);
            }

            RefreshShellSpotifyIndicator();

            try
            {
                SpotifyUserNotifier.ClearPersistentIssuesByKind(
                    "app_owner_premium",
                    "api_error",
                    "unauthorized",
                    "unexpected",
                    "rate_limit",
                    "quota");
            }
            catch (Exception ex)
            {
                Logger.Debug(LogSource.Spotify, "Clearing Spotify issues for inactive player failed", ex);
            }
        }

        public static Task Auth() => AuthenticateAsync(requireSelectedPlayer: true);

        /// <summary>
        /// Settings and setup-wizard Link button. Saves the Spotify account even when another
        /// player is selected, but does not call the Web API until Spotify is the selected player.
        /// </summary>
        public static Task LinkAccountAsync() => AuthenticateAsync(requireSelectedPlayer: false);

        private static async Task AuthenticateAsync(bool requireSelectedPlayer)
        {
            if (requireSelectedPlayer && !IsSelectedPlayer)
            {
                Logger.Info(LogSource.Spotify,
                    $"Skipping Spotify API connect because the selected player is {Settings.Player}.");
                ReleaseInactivePlayerSession();
                return;
            }

            try
            {
                AuthTimer.Elapsed -= AuthTimer_Elapsed;
                AuthTimer.Elapsed += AuthTimer_Elapsed;

                if (!string.IsNullOrWhiteSpace(Settings.SpotifyRefreshToken))
                {
                    Logger.Info(LogSource.Spotify, "Refreshing tokens");
                    await RefreshTokens();
                    return;
                }
                if (string.IsNullOrEmpty(Settings.ClientId)) return;
                Logger.Info(LogSource.Spotify, "Getting new tokens");
                await StartPkceLogin();
            }
            catch (Exception ex)
            {
                Logger.LogExc(ex);
                Settings.SpotifyRefreshToken = string.Empty;
            }
        }

        private static void CancelPkceLoginWatchdog()
        {
            _pkceLoginPending = false;
            try
            {
                _pkceLoginWatchdogCts?.Cancel();
            }
            catch (Exception ex)
            {
                Logger.Debug(LogSource.Spotify, "Cancel PKCE watchdog failed", ex);
            }
        }

        private static void StartPkceLoginWatchdog()
        {
            try
            {
                _pkceLoginWatchdogCts?.Cancel();
            }
            catch (Exception ex)
            {
                Logger.Debug(LogSource.Spotify, "Cancel PKCE watchdog (restart) failed", ex);
            }

            try
            {
                _pkceLoginWatchdogCts?.Dispose();
            }
            catch (Exception ex)
            {
                Logger.Debug(LogSource.Spotify, "Dispose PKCE watchdog CTS failed", ex);
            }

            _pkceLoginWatchdogCts = new CancellationTokenSource();
            CancellationToken token = _pkceLoginWatchdogCts.Token;
            _pkceLoginPending = true;

            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(3), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (!_pkceLoginPending)
                    return;

                if (!string.IsNullOrWhiteSpace(Settings.SpotifyAccessToken))
                    return;

                SpotifyUserNotifier.Notify(
                    "Spotify login timed out",
                    "Songify did not receive the login callback. Ensure port 4002 is free, Windows Firewall allows Songify, and your Spotify app Redirect URI is exactly http://127.0.0.1:4002/auth",
                    "spotify:pkce:timeout",
                    TimeSpan.FromHours(2));
            }, token);
        }

        private static async Task StartPkceLogin()
        {
            try
            {
                if (_server != null)
                {
                    try
                    {
                        await _server.Stop();
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(LogSource.Spotify, "Unable to stop auth server", ex);
                    }

                    _server.AuthorizationCodeReceived -= OnAuthorizationCodeReceived;
                    _server.ErrorReceived -= OnAuthError;
                    _server = null;
                }

                _server = new EmbedIOAuthServer(
                    new Uri("http://127.0.0.1:4002/auth"),
                    4002,
                    Assembly.GetExecutingAssembly(),
                    "Songify_Slim.default_site");

                _server.AuthorizationCodeReceived += OnAuthorizationCodeReceived;
                _server.ErrorReceived += OnAuthError;

                try
                {
                    EnsureExclusiveLoopbackPortAvailable(4002);
                    await _server.Start();
                }
                catch (Exception ex)
                {
                    Logger.Error(LogSource.Spotify,
                        "OAuth callback server could not start on port 4002.", ex);

                    string ownerSummary = GetPortOwnerSummary(4002);
                    SpotifyUserNotifier.Notify(
                        "Spotify login server failed",
                        "Songify could not listen on port 4002. Another program may be using it, or access was denied. " +
                        ownerSummary + " Close other apps using that port or run Songify as administrator once to allow the firewall prompt.",
                        "spotify:pkce:port",
                        TimeSpan.FromMinutes(3));
                    throw;
                }

                (string verifier, string challenge) = PKCEUtil.GenerateCodes();
                _codeVerifier = verifier;
                _state = Guid.NewGuid().ToString("N");

                LoginRequest request = new(_server.BaseUri, Settings.ClientId, LoginRequest.ResponseType.Code)
                {
                    Scope = SpotifyScopes,
                    State = _state,
                    CodeChallengeMethod = "S256",
                    CodeChallenge = challenge
                };

                Uri uri = request.ToUri();

                Logger.Debug(LogSource.Spotify, $"OAuth state: {_state}");
                Logger.Debug(LogSource.Spotify, $"Auth URL: {uri}");

                try
                {
                    await Task.Delay(300);
                    BrowserUtil.Open(uri);
                    StartPkceLoginWatchdog();
                }
                catch (Exception ex)
                {
                    Logger.LogExc(ex);
                    Logger.Error(LogSource.Spotify, $"Unable to open browser automatically. Please open manually: {uri}");
                    CancelPkceLoginWatchdog();
                    SpotifyUserNotifier.Notify(
                        "Browser did not open",
                        $"Open this link manually to sign in to Spotify:\n{uri}",
                        "spotify:pkce:browser",
                        TimeSpan.FromMinutes(5));
                }
            }
            catch (Exception ex)
            {
                Logger.LogExc(ex);
                CancelPkceLoginWatchdog();
                throw;
            }
        }

        private static void EnsureExclusiveLoopbackPortAvailable(int port)
        {
            var existingListeners = IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .Where(ep => ep.Port == port)
                .ToList();

            if (existingListeners.Count > 0)
            {
                string endpoints = string.Join(", ", existingListeners.Select(ep => ep.Address + ":" + ep.Port));
                string owners = GetPortOwnerSummary(port);
                throw new InvalidOperationException(
                    $"Port {port} is already in use by active listener(s): {endpoints}. {owners}");
            }

            ProbeExclusiveBind(IPAddress.Loopback, port);

            if (Socket.OSSupportsIPv6)
            {
                try
                {
                    ProbeExclusiveBind(IPAddress.IPv6Loopback, port);
                }
                catch (InvalidOperationException ex)
                {
                    Logger.Debug(LogSource.Spotify,
                        $"IPv6 loopback probe failed for port {port}; continuing with IPv4-only OAuth callback.", ex);
                }
            }
        }

        private static void ProbeExclusiveBind(IPAddress address, int port)
        {
            TcpListener probe = null;

            try
            {
                probe = new TcpListener(address, port)
                {
                    ExclusiveAddressUse = true
                };

                probe.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, false);
                probe.Start(1);
            }
            catch (SocketException ex)
            {
                string owners = GetPortOwnerSummary(port);
                throw new InvalidOperationException(
                    $"Port {port} cannot be reserved exclusively on {address}. {owners}", ex);
            }
            finally
            {
                try
                {
                    probe?.Stop();
                }
                catch
                {
                    // Best-effort cleanup for the probe socket.
                }
            }
        }

        private static string GetPortOwnerSummary(int port)
        {
            try
            {
                var owners = GetPortOwnersFromSystemTables(port);
                if (owners.Count == 0)
                    return "No owning process could be resolved.";

                return "Likely owner(s): " + string.Join(", ", owners);
            }
            catch (Exception ex)
            {
                Logger.Debug(LogSource.Spotify, "Failed to resolve port owner information", ex);
                return "Owning process could not be resolved.";
            }
        }

        private static List<string> GetPortOwnersFromSystemTables(int port)
        {
            var ownerEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (int pid in GetListenerPidsForPort(port))
            {
                string procName;
                try
                {
                    procName = System.Diagnostics.Process.GetProcessById(pid).ProcessName;
                }
                catch
                {
                    procName = "unknown";
                }

                ownerEntries.Add($"{procName} (PID {pid})");
            }

            return ownerEntries.ToList();
        }

        private static IEnumerable<int> GetListenerPidsForPort(int port)
        {
            var pids = new HashSet<int>();

            foreach (MibTcpRowOwnerPid row in GetTcpListenerRowsV4())
            {
                if (ParsePort(row.LocalPort) == port)
                    pids.Add((int)row.OwningPid);
            }

            foreach (MibTcp6RowOwnerPid row in GetTcpListenerRowsV6())
            {
                if (ParsePort(row.LocalPort) == port)
                    pids.Add((int)row.OwningPid);
            }

            return pids;
        }

        private static List<MibTcpRowOwnerPid> GetTcpListenerRowsV4()
        {
            return ReadTcpTable<MibTcpRowOwnerPid>(AddressFamilyInterNetwork);
        }

        private static List<MibTcp6RowOwnerPid> GetTcpListenerRowsV6()
        {
            return ReadTcpTable<MibTcp6RowOwnerPid>(AddressFamilyInterNetworkV6);
        }

        private static List<T> ReadTcpTable<T>(int addressFamily) where T : struct
        {
            int size = 0;
            uint result = GetExtendedTcpTable(IntPtr.Zero, ref size, true, addressFamily,
                TcpTableClass.TcpTableOwnerPidListener, 0);

            if (result != 0 && result != ErrorInsufficientBuffer)
                return [];

            IntPtr tablePtr = IntPtr.Zero;
            try
            {
                tablePtr = Marshal.AllocHGlobal(size);
                result = GetExtendedTcpTable(tablePtr, ref size, true, addressFamily,
                    TcpTableClass.TcpTableOwnerPidListener, 0);

                if (result != 0)
                    return [];

                int rowCount = Marshal.ReadInt32(tablePtr);
                IntPtr rowPtr = tablePtr + sizeof(int);
                int rowSize = Marshal.SizeOf(typeof(T));

                var rows = new List<T>(rowCount);
                for (int i = 0; i < rowCount; i++)
                {
                    rows.Add((T)Marshal.PtrToStructure(rowPtr, typeof(T)));
                    rowPtr += rowSize;
                }

                return rows;
            }
            finally
            {
                if (tablePtr != IntPtr.Zero)
                    Marshal.FreeHGlobal(tablePtr);
            }
        }

        private static int ParsePort(byte[] localPortBytes)
        {
            if (localPortBytes == null || localPortBytes.Length < 2)
                return -1;

            // MIB local port bytes are stored in network order.
            return (localPortBytes[0] << 8) + localPortBytes[1];
        }

        private const int ErrorInsufficientBuffer = 122;
        private const int AddressFamilyInterNetwork = 2;
        private const int AddressFamilyInterNetworkV6 = 23;

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(
            IntPtr pTcpTable,
            ref int dwOutBufLen,
            bool sort,
            int ipVersion,
            TcpTableClass tblClass,
            uint reserved);

        private enum TcpTableClass
        {
            TcpTableOwnerPidListener = 3
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MibTcpRowOwnerPid
        {
            public uint State;
            public uint LocalAddr;

            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)]
            public byte[] LocalPort;

            public uint RemoteAddr;

            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)]
            public byte[] RemotePort;

            public uint OwningPid;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MibTcp6RowOwnerPid
        {
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public byte[] LocalAddr;

            public uint LocalScopeId;

            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)]
            public byte[] LocalPort;

            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public byte[] RemoteAddr;

            public uint RemoteScopeId;

            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)]
            public byte[] RemotePort;

            public uint State;
            public uint OwningPid;
        }

        private static Task OnAuthError(object sender, string error, string receivedState)
        {
            CancelPkceLoginWatchdog();

            try
            {
                Logger.Error(LogSource.Spotify, "Spotify authorization failed.");
                Logger.Error(LogSource.Spotify, $"OAuth Error: {error}");
                Logger.Error(LogSource.Spotify, $"Received State: {receivedState}");
                Logger.Error(LogSource.Spotify, $"Original State: {_state}");
                Logger.Error(LogSource.Spotify, $"ClientId: {Settings.ClientId}");
                Logger.Error(LogSource.Spotify, $"RedirectUri: {_server?.BaseUri}");
                Logger.Error(LogSource.Spotify, $"Requested scopes: {string.Join(", ", SpotifyScopes)}");

                string detail = string.IsNullOrWhiteSpace(error)
                    ? "Spotify declined authorization."
                    : error;
                SpotifyUserNotifier.Notify(
                    "Spotify authorization denied",
                    detail,
                    "spotify:oauth:error:" + (error ?? "unknown"),
                    TimeSpan.FromMinutes(3));
            }
            catch (Exception ex)
            {
                Logger.LogExc(ex);
            }

            return Task.CompletedTask;
        }

        private static async void AuthTimer_Elapsed(object sender, System.Timers.ElapsedEventArgs e)
        {
            try
            {
                if (!IsSelectedPlayer)
                {
                    ReleaseInactivePlayerSession();
                    return;
                }

                if (IsTokenExpiringSoon())
                    await RefreshTokens();
            }
            catch (Exception ex)
            {
                Logger.LogExc(ex);
            }
        }

        private static bool IsTokenExpiringSoon()
        {
            try
            {
                if (Settings.SpotifyTokenExpiresAt <= 0)
                    return true;

                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long headroom = (long)TimeSpan.FromMinutes(10).TotalMilliseconds;

                return now + headroom >= Settings.SpotifyTokenExpiresAt;
            }
            catch
            {
                return true;
            }
        }

        private static async Task RefreshTokens()
        {
            if (string.IsNullOrWhiteSpace(Settings.SpotifyRefreshToken))
                throw new InvalidOperationException("No Spotify refresh token available.");

            int generation = Volatile.Read(ref _authGeneration);
            OAuthClient oauth = SpotifyProxy.CreateOAuthClient();

            Logger.Info(LogSource.Spotify, "Requesting refreshed PKCE token");

            PKCETokenResponse refreshResponse;
            try
            {
                refreshResponse =
                    await oauth.RequestToken(new PKCETokenRefreshRequest(Settings.ClientId,
                        Settings.SpotifyRefreshToken));
            }
            catch (Exception) when (generation != Volatile.Read(ref _authGeneration))
            {
                return;
            }
            catch (APIException ex)
            {
                Logger.Error(LogSource.Spotify,
                    "Spotify token refresh failed (API). " + ApiCallMeter.FormatApiExceptionDetails(ex));
                SpotifyUserNotifier.Notify(
                    "Spotify session refresh failed",
                    SpotifyUserNotifier.FormatApiErrorBody(ex) + " Try signing in again from Songify.",
                    "spotify:refresh:api",
                    TimeSpan.FromMinutes(5));
                throw;
            }
            catch (Exception ex)
            {
                Logger.Error(LogSource.Spotify, "Spotify token refresh failed.", ex);
                string msg = ex.Message;
                if (msg.Length > 200)
                    msg = msg.Substring(0, 197) + "...";
                SpotifyUserNotifier.Notify(
                    "Spotify session refresh failed",
                    msg + " Check your network and try signing in again.",
                    "spotify:refresh:net",
                    TimeSpan.FromMinutes(5));
                throw;
            }

            if (string.IsNullOrWhiteSpace(refreshResponse.AccessToken))
                throw new Exception("Spotify returned an empty access token during refresh.");

            if (generation != Volatile.Read(ref _authGeneration))
            {
                Logger.Info(LogSource.Spotify, "Discarding refreshed tokens: the account was disconnected or relinked.");
                return;
            }

            Settings.SpotifyAccessToken = refreshResponse.AccessToken;

            if (!string.IsNullOrWhiteSpace(refreshResponse.RefreshToken))
                Settings.SpotifyRefreshToken = refreshResponse.RefreshToken;

            Settings.SpotifyTokenExpiresAt = DateTimeOffset.UtcNow
                .AddSeconds(refreshResponse.ExpiresIn)
                .ToUnixTimeMilliseconds();

            await ApplyAuthenticatedStateAsync(refreshResponse, generation);
        }

        private static async Task OnAuthorizationCodeReceived(object sender, AuthorizationCodeResponse response)
        {
            try
            {
                Logger.Debug(LogSource.Spotify, "Entered OnAuthorizationCodeReceived");

                if (response == null)
                    throw new Exception("AuthorizationCodeResponse was null.");

                if (string.IsNullOrWhiteSpace(response.Code))
                    throw new Exception("Spotify returned an empty authorization code.");

                if (!string.Equals(response.State, _state, StringComparison.Ordinal))
                    throw new Exception("Spotify OAuth state mismatch.");

                int generation = Volatile.Read(ref _authGeneration);
                OAuthClient oauth = SpotifyProxy.CreateOAuthClient();

                Logger.Debug(LogSource.Spotify, "Sending PKCE token request");

                PKCETokenResponse tokenResponse;
                try
                {
                    tokenResponse = await oauth.RequestToken(
                        new PKCETokenRequest(
                            Settings.ClientId,
                            response.Code,
                            new Uri(_server.BaseUri.ToString()),
                            _codeVerifier
                        )
                    );
                }
                catch (APIException ex)
                {
                    Logger.Error(LogSource.Spotify,
                        "PKCE token exchange failed. " + ApiCallMeter.FormatApiExceptionDetails(ex));
                    SpotifyUserNotifier.Notify(
                        "Spotify login incomplete",
                        SpotifyUserNotifier.FormatApiErrorBody(ex) +
                        " Check your Client ID and Redirect URI in the Spotify Developer Dashboard.",
                        "spotify:pkce:token:api",
                        TimeSpan.FromMinutes(5));
                    throw;
                }

                if (string.IsNullOrWhiteSpace(tokenResponse.AccessToken))
                    throw new Exception("Spotify returned an empty access token.");

                CancelPkceLoginWatchdog();

                if (generation != Volatile.Read(ref _authGeneration))
                {
                    Logger.Info(LogSource.Spotify, "Discarding the Spotify login: it was cancelled or restarted.");
                    return;
                }

                Settings.SpotifyAccessToken = tokenResponse.AccessToken;
                Settings.SpotifyRefreshToken = tokenResponse.RefreshToken;
                Settings.SpotifyTokenExpiresAt = DateTimeOffset.UtcNow
                    .AddSeconds(tokenResponse.ExpiresIn)
                    .ToUnixTimeMilliseconds();

                await ApplyAuthenticatedStateAsync(tokenResponse, generation);

                Logger.Info(LogSource.Spotify, "Spotify authentication completed successfully.");
            }
            catch (Exception ex)
            {
                Logger.LogExc(ex);
                CancelPkceLoginWatchdog();

                if (ex is not APIException)
                {
                    string msg = ex.Message;
                    if (msg.Length > 220)
                        msg = msg.Substring(0, 217) + "...";
                    SpotifyUserNotifier.Notify(
                        "Spotify login failed",
                        msg,
                        "spotify:pkce:generic:" + ex.GetType().Name,
                        TimeSpan.FromMinutes(4));
                }
            }
            finally
            {
                CancelPkceLoginWatchdog();

                try
                {
                    if (_server != null)
                    {
                        _server.AuthorizationCodeReceived -= OnAuthorizationCodeReceived;
                        _server.ErrorReceived -= OnAuthError;
                        await _server.Stop();
                        _server = null;
                    }
                }
                catch (Exception ex)
                {
                    Logger.LogExc(ex);
                }
            }
        }

        private static async Task ApplyAuthenticatedStateAsync(PKCETokenResponse tokenResponse, int generation)
        {
            // Token exchange can finish after the user switched away from Spotify
            // (or from an explicit Link click while another player is selected).
            // Keep the saved tokens, but do not open the Web API client.
            if (!IsSelectedPlayer)
            {
                Client = null;
                try
                {
                    if (AuthTimer.Enabled)
                        AuthTimer.Stop();
                }
                catch (Exception ex)
                {
                    Logger.Debug(LogSource.Spotify, "Stopping Spotify auth timer failed", ex);
                }

                Logger.Info(LogSource.Spotify,
                    $"Spotify tokens saved. API client was not started because the selected player is {Settings.Player}.");
                RefreshShellSpotifyIndicator();
                return;
            }

            SpotifyClientConfig config = SpotifyProxy.CreateClientConfig()
                .WithAuthenticator(new PKCEAuthenticator(Settings.ClientId, tokenResponse));

            Client = new SpotifyClient(config);

            if (!AuthTimer.Enabled)
                AuthTimer.Start();

            Application app = Application.Current;
            if (app == null)
                return;

            await app.Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    PrivateUser profile = await GetUser();
                    if (generation != Volatile.Read(ref _authGeneration))
                        return;

                    if (profile == null)
                    {
                        // UserProfile.Current can fail (for example 403 while the developer app has no access
                        // for this user). The tokens still work; keep the last known profile.
                        Logger.Warning(LogSource.Spotify,
                            "Spotify did not return the account profile. Keeping the last known profile.");
                        GlobalObjects.SpotifyProfile ??= Settings.SpotifyProfile;
                        ApiCallMeter.ReleaseRateLimit();
                        RefreshShellSpotifyIndicator();
                        await SettingsUi.RefreshAsync();
                        return;
                    }

                    GlobalObjects.SpotifyProfile = profile;
                    Settings.SpotifyProfile = GlobalObjects.SpotifyProfile;

                    Logger.Info(LogSource.Spotify, $"Connected Account: {GlobalObjects.SpotifyProfile.DisplayName}");
                    Logger.Info(LogSource.Spotify, $"Account Type: {(string.IsNullOrWhiteSpace(GlobalObjects.SpotifyProfile.Product) ? "not reported by Spotify" : GlobalObjects.SpotifyProfile.Product)}");

                    if (GetAccountState() == SpotifyIndicatorState.Free)
                    {
                        if (!Settings.HideSpotifyPremiumWarning)
                            await ShowPremiumRequiredDialogAsync();
                    }

                    ApiCallMeter.ReleaseRateLimit();
                    RefreshShellSpotifyIndicator();

                    await SettingsUi.RefreshAsync();
                }
                catch (Exception ex)
                {
                    Logger.LogExc(ex);
                }
            }, DispatcherPriority.Normal);
        }

        /// <summary>
        /// Unlinks the Spotify account and deletes what Songify stored about it: login, profile, playlists,
        /// device, backups of those, and (while Spotify is the selected player) the current song and queue,
        /// locally and on the Songify server. The Client ID and proxy settings stay. Call from the UI thread.
        /// </summary>
        public static async Task DisconnectAsync()
        {
            // The login first: everything after this is cleanup and must not keep the account linked.
            ResetSpotifyAuthState();
            _state = null;
            CancelPkceLoginWatchdog();

            Settings.CurrentConfig.SpotifyCredentials.ClearAccountData();
            ConfigHandler.WriteConfig(ConfigTypes.SpotifyCredentials, Settings.CurrentConfig.SpotifyCredentials);
            Settings.SpotifyPlaylistId = new PlaylistSnapshot();
            Settings.SpotifySongLimitPlaylist = "";
            ConfigHandler.RemoveSpotifyAccountFromBackups();

            _cachedPlaylistId = null;
            _cachedPlaylistInfo = null;
            _cachedPlaylistFetchedAt = DateTime.MinValue;
            GlobalObjects.LikedPlaylistTracks = [];

            // Also clears Spotify API banners, which no longer apply.
            ReleaseInactivePlayerSession();
            Logger.Info(LogSource.Spotify, "Spotify account disconnected.");

            if (!IsSelectedPlayer)
                return;

            GlobalObjects.CurrentSong = null;
            GlobalObjects.ReqList.Clear();
            GlobalObjects.SkipList.Clear();
            GlobalObjects.QueueTracks.Clear();

            try
            {
                string root = GlobalObjects.RootDirectory;
                IoManager.WriteOutput(System.IO.Path.Combine(root, "Songify.txt"), "");
                if (Settings.SplitOutput)
                    IoManager.WriteSplitOutput("", "", "");
                IoManager.DownloadCanvas(null, System.IO.Path.Combine(root, "canvas.mp4"));
                await IoManager.DownloadCover(null, System.IO.Path.Combine(root, "cover.png"));
            }
            catch (Exception ex)
            {
                Logger.Error(LogSource.Spotify, "Could not clear the song output files.", ex);
            }

            await SongifyService.ClearUploadedDataAsync();
        }

        /// <summary>Push Spotify connection/premium state to the WPF-UI shell status bar.</summary>
        public static void RefreshShellSpotifyIndicator()
        {
            if (Client == null)
            {
                AppShellBridge.Current?.SetSpotifyState(SpotifyIndicatorState.Disconnected);
                return;
            }

            AppShellBridge.Current?.SetSpotifyState(GetAccountState());
        }

        /// <summary>
        /// Account state for a connected client. Spotify removed "product" from GET /me (February 2026 API
        /// changes), so a missing value means the plan is unknown, not that the account is Free.
        /// </summary>
        public static SpotifyIndicatorState GetAccountState()
        {
            string product = Settings.SpotifyProfile?.Product ?? GlobalObjects.SpotifyProfile?.Product;
            if (string.IsNullOrWhiteSpace(product))
                return SpotifyIndicatorState.Connected;

            return string.Equals(product, "premium", StringComparison.OrdinalIgnoreCase)
                ? SpotifyIndicatorState.Premium
                : SpotifyIndicatorState.Free;
        }

        public static async Task ShowPremiumRequiredDialogAsync()
        {
            MetroDialogSettings dialogSettings = new()
            {
                AffirmativeButtonText = "OK",
                NegativeButtonText = "Don't Show Again",
                AnimateShow = true,
                AnimateHide = true,
            };

            if (Application.Current.MainWindow == null)
                return;

            MessageDialogResult result = await AppDialog.ShowAsync(
                "Spotify Premium required",
                "Spotify Premium is required to perform song requests. Songify was unable to verify your Spotify Premium status.",
                MessageDialogStyle.AffirmativeAndNegative,
                dialogSettings);

            if (result == MessageDialogResult.Negative)
            {
                Settings.HideSpotifyPremiumWarning = true;
            }
        }

        public static async Task<TrackInfo> GetSongInfo()
        {
            var client = Client;
            if (client?.Player == null)
            {
                Logger.Debug(LogSource.Spotify, "GetSongInfo checkpoint 0: client or client.Player is null");
                return null;
            }

            CurrentlyPlayingContext playback = null;
            FullTrack track = null;

            try
            {
                Logger.Debug(LogSource.Spotify, "GetSongInfo checkpoint 1: before API call");
                // One CTS: same token cancels ApiCallMeter waits and the SDK call (not nested sources).
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
                playback = await ApiCallMeter.RunAsync(
                    "Player.GetCurrentPlayback",
                    () => client.Player.GetCurrentPlayback(new PlayerCurrentPlaybackRequest
                    {
                        Market = "from_token"
                    }, cts.Token),
                    softLimitPerMinute: 60,
                    cts.Token
                );

                Logger.Debug(LogSource.Spotify, "GetSongInfo checkpoint 2: API call returned");

                if (playback == null)
                {
                    Logger.Debug(LogSource.Spotify, "GetSongInfo checkpoint 2a: playback is null");
                    return null;
                }

                if (playback.Item == null)
                {
                    Logger.Debug(LogSource.Spotify, "GetSongInfo checkpoint 2b: playback.Item is null");
                    return null;
                }

                track = playback.Item as FullTrack;

                if (track == null)
                {
                    Logger.Debug(LogSource.Spotify, "GetSongInfo checkpoint 2c: playback.Item is not FullTrack");
                    return null;
                }

                Logger.Debug(LogSource.Spotify, "GetSongInfo checkpoint 3: track obtained");

                string deviceId = playback.Device?.Id;

                Logger.Debug(LogSource.Spotify, "GetSongInfo checkpoint 4: before deviceId update");

                if (!string.IsNullOrWhiteSpace(deviceId) && Settings.SpotifyDeviceId != deviceId)
                    Settings.SpotifyDeviceId = deviceId;

                Logger.Debug(LogSource.Spotify, "GetSongInfo checkpoint 5: deviceId processed");

                string artists = track.Artists != null
                    ? string.Join(", ", track.Artists.Where(a => a != null).Select(a => a.Name).Where(n => !string.IsNullOrWhiteSpace(n)))
                    : string.Empty;

                Logger.Debug(LogSource.Spotify, "GetSongInfo checkpoint 6: artists parsed");

                List<Image> albums = track.Album?.Images?.ToList();

                Logger.Debug(LogSource.Spotify, "GetSongInfo checkpoint 7: album images processed");

                int durationMs = track.DurationMs;
                int progressMs = playback.ProgressMs;

                Logger.Debug(LogSource.Spotify, "GetSongInfo checkpoint 8: duration/progress read");

                if (progressMs < 0)
                    progressMs = 0;

                if (progressMs > durationMs && durationMs > 0)
                    progressMs = durationMs;

                double totalSeconds = durationMs / 1000.0;
                double currentSeconds = progressMs / 1000.0;

                int percentage = totalSeconds <= 0
                    ? 0
                    : (int)(100 * currentSeconds / totalSeconds);

                Logger.Debug(LogSource.Spotify, "GetSongInfo checkpoint 9: percentage calculated");

                string trackId = track.Id;

                string trackUrl = !string.IsNullOrWhiteSpace(trackId)
                    ? "https://open.spotify.com/track/" + trackId
                    : null;

                Logger.Debug(LogSource.Spotify, "GetSongInfo checkpoint 10: track URL created");

                PlaylistInfo playlistInfo = null;
                string contextUri = playback.Context?.Uri;

                Logger.Debug(LogSource.Spotify, "GetSongInfo checkpoint 11: context uri read");

                if (!string.IsNullOrWhiteSpace(contextUri) &&
                    contextUri.StartsWith("spotify:playlist:", StringComparison.OrdinalIgnoreCase))
                {
                    string[] parts = contextUri.Split(':');
                    string playlistId = parts.Length > 0 ? parts[parts.Length - 1] : null;

                    if (!string.IsNullOrWhiteSpace(playlistId))
                    {
                        playlistInfo = new PlaylistInfo
                        {
                            Id = playlistId,
                            Url = $"https://open.spotify.com/playlist/{playlistId}"
                        };
                    }
                }

                Logger.Debug(LogSource.Spotify, "GetSongInfo checkpoint 12: playlist info processed");

                Logger.Debug(LogSource.Spotify, "GetSongInfo checkpoint 13: creating TrackInfo");

                return new TrackInfo
                {
                    Artists = artists,
                    Title = track.Name,
                    Albums = albums,
                    SongId = trackId,
                    DurationMs = Math.Max(0, durationMs - progressMs),
                    IsPlaying = playback.IsPlaying,
                    Url = trackUrl,
                    DurationPercentage = percentage,
                    DurationTotal = durationMs,
                    Progress = progressMs,
                    Playlist = playlistInfo,
                    FullArtists = track.Artists?.Where(a => a != null).ToList() ?? new List<SimpleArtist>()
                };
            }
            catch (NullReferenceException ex)
            {
                Logger.Error(LogSource.Spotify, "NullReferenceException in GetSongInfo");
                Logger.Error(LogSource.Spotify, ex.ToString());

                Logger.Error(
                    LogSource.Spotify,
                    "State snapshot: " +
                    "ClientNull=" + (client == null) + ", " +
                    "ClientPlayerNull=" + (client?.Player == null) + ", " +
                    "PlaybackNull=" + (playback == null) + ", " +
                    "PlaybackItemNull=" + (playback?.Item == null) + ", " +
                    "PlaybackDeviceNull=" + (playback?.Device == null) + ", " +
                    "PlaybackContextNull=" + (playback?.Context == null) + ", " +
                    "TrackNull=" + (track == null) + ", " +
                    "TrackAlbumNull=" + (track?.Album == null) + ", " +
                    "TrackArtistsNull=" + (track?.Artists == null)
                );
            }
            catch (APIException apiEx)
            {
                Logger.Error(LogSource.Spotify, "Couldn't fetch song info");
                Logger.Error(LogSource.Spotify, ApiCallMeter.FormatApiExceptionDetails(apiEx));
            }
            catch (OperationCanceledException)
            {
                Logger.Error(LogSource.Spotify, "Couldn't fetch song info (spotify api timeout)");
            }
            catch (Exception ex)
            {
                Logger.Error(LogSource.Spotify, "Couldn't fetch song info (unexpected)");
                Logger.Error(LogSource.Spotify, ex.ToString());
            }

            return null;
        }

        public static async Task<bool> AddToQueue(string songUri)
        {
            if (Client == null)
                return false;
            try
            {
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
                string configuredDeviceId = Settings.SpotifyDeviceId;

                // Only query available devices when no device id has been stored yet.
                // GetSongInfo updates Settings.SpotifyDeviceId on every playback tick, so
                // the stored id is authoritative once any playback has been detected.
                string requestDeviceId = configuredDeviceId;
                if (string.IsNullOrWhiteSpace(configuredDeviceId))
                {
                    DeviceResponse devicesResponse = await ApiCallMeter.RunAsync(
                        "Player.GetAvailableDevices",
                        () => Client.Player.GetAvailableDevices(cts.Token),
                        SoftLimitPerminute,
                        cts.Token);

                    List<Device> devices = devicesResponse?.Devices?.Where(d => d != null).ToList() ?? new List<Device>();
                    Device activeDevice = devices.FirstOrDefault(d => d.IsActive);

                    Logger.Debug(
                        LogSource.Spotify,
                        $"Queue device detection (no stored id): deviceCount={devices.Count}, activeDeviceId='{activeDevice?.Id}'");

                    if (devices.Count > 0)
                        Logger.Debug(LogSource.Spotify, $"Queue device candidates: {FormatSpotifyDeviceList(devices)}");

                    if (activeDevice != null)
                    {
                        requestDeviceId = activeDevice.Id;
                        Settings.SpotifyDeviceId = activeDevice.Id;
                        Logger.Info(LogSource.Spotify,
                            $"No stored device id. Using active device '{activeDevice.Id}' ('{activeDevice.Name}').");
                    }
                    else
                    {
                        Logger.Warning(LogSource.Spotify,
                            "No stored device id and no active device detected. " +
                            "Player.AddToQueue will likely fail with 404 Device not found. " +
                            "Ensure Spotify is open and playing on a device.");
                    }
                }

                Logger.Info(
                    LogSource.Spotify,
                    $"Queue device selected for Player.AddToQueue: requestDeviceId='{requestDeviceId}', songUri='{songUri}'");

                // ApiCallMeter swallows API errors and returns default (false), so the result
                // must be checked and the error captured via onApiError to react to 404/503.
                APIException apiError = null;
                bool queued = await ApiCallMeter.RunAsync("Player.AddToQueue", () => Client.Player.AddToQueue(
                    new PlayerAddToQueueRequest(songUri)
                    {
                        DeviceId = requestDeviceId
                    }, cts.Token), softLimitPerMinute: SoftLimitPerminute, ct: cts.Token, onApiError: ex => apiError = ex);
                if (queued)
                    return true;

                int statusCode = apiError?.Response != null ? (int)apiError.Response.StatusCode : 0;

                // 404 = no active/found device. Clear the stale device id so next playback tick re-detects it.
                if (statusCode == 404)
                {
                    Logger.Warning(LogSource.Spotify,
                        $"Player.AddToQueue received 404 Device not found for deviceId='{requestDeviceId}'. " +
                        "Clearing stored device id so it will be re-detected on next playback update. " +
                        "Ensure Spotify is open and active on a device before requesting songs.");
                    Settings.SpotifyDeviceId = string.Empty;
                    return false;
                }

                if (statusCode != 503)
                    return false;

                for (int i = 0; i < 5; i++)
                {
                    await Task.Delay(1000);
                    Logger.Info(
                        LogSource.Spotify,
                        $"Retrying Player.AddToQueue after 503 (attempt {i + 1}/5) with deviceId='{requestDeviceId}' and songUri='{songUri}'");

                    apiError = null;
                    queued = await ApiCallMeter.RunAsync("Player.AddToQueue", () => Client.Player.AddToQueue(
                        new PlayerAddToQueueRequest(songUri)
                        {
                            DeviceId = requestDeviceId
                        }), softLimitPerMinute: SoftLimitPerminute, onApiError: ex => apiError = ex);
                    if (queued)
                        return true;

                    if (apiError?.Response == null || (int)apiError.Response.StatusCode != 503)
                        break;
                }
                return false;
            }
            catch (Exception ex)
            {
                Logger.LogExc(ex);
                return false;
            }
        }

        public static async Task<FullTrack> GetTrack(string id)
        {
            if (Client == null)
                return null;
            try
            {
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));

                // market=from_token enables track relinking and populates is_playable
                // instead of available_markets, which is what region-lock checks need.
                return await ApiCallMeter.RunAsync(
                    "Tracks.Get",
                    () => Client.Tracks.Get(id, new TrackRequest { Market = "from_token" }, cts.Token),
                    SoftLimitPerminute,
                    cts.Token);
            }
            catch (Exception ex)
            {
                Logger.LogExc(ex);
                return null;
            }
        }

        public static async Task<FullTrack> FindTrack(
            string query,
            int take = 10,
            int confidenceThreshold = 60)
        {
            if (Client == null)
                return null;

            if (string.IsNullOrWhiteSpace(query))
                return null;

            try
            {
                SearchRequest request = new(SearchRequest.Types.Track, query)
                {
                    Limit = take,
                    Market = "from_token"
                };
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));

                SearchResponse result = await ApiCallMeter.RunAsync(
                    "Search.Item",
                    () => Client.Search.Item(request, cts.Token),
                    SoftLimitPerminute, cts.Token);

                List<FullTrack> tracks = result.Tracks.Items?.Take(take).ToList();
                if (tracks == null || tracks.Count == 0)
                    return null;

                List<ParsedQuery> interpretations = GenerateInterpretations(query);

                var scored = tracks
                    .Select(t => new
                    {
                        Track = t,
                        Score = ScoreTrack(t, interpretations)
                    })
                    .OrderByDescending(x => x.Score)
                    .ToList();

                Logger.Trace(LogSource.Spotify, $"Search '{query}' - Found {scored.Count} track candidates:");
                var best = scored.First();

                if (best.Score >= confidenceThreshold) return best.Track;
                FullTrack fallback = tracks.First();
                return fallback;
            }
            catch (Exception ex)
            {
                Logger.LogExc(ex);
                return null;
            }
        }

        public static List<string> EnsureTrackUris(IEnumerable<string> ids)
        {
            List<string> result = [];

            foreach (string value in ids)
            {
                if (string.IsNullOrWhiteSpace(value))
                    continue;

                string v = value.Trim();

                // Already a Spotify URI
                if (v.StartsWith("spotify:track:", StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(v);
                    continue;
                }

                // Spotify URL
                if (v.Contains("open.spotify.com/track"))
                {
                    try
                    {
                        Uri uri = new(v);

                        string[] segments = uri.AbsolutePath
                            .Split(['/'], StringSplitOptions.RemoveEmptyEntries);

                        if (segments.Length >= 2 && segments[0].Equals("track", StringComparison.OrdinalIgnoreCase))
                        {
                            string id = segments[1];

                            int qIndex = id.IndexOf('?');
                            if (qIndex > 0)
                                id = id.Substring(0, qIndex);

                            result.Add("spotify:track:" + id);
                            continue;
                        }
                    }
                    catch
                    {
                        // ignore malformed URLs
                    }
                }

                // Assume raw ID
                result.Add("spotify:track:" + v);
            }

            return result;
        }

        public static async Task<bool> SaveItemsToLibraryRawAsync(
            IEnumerable<string> uris,
            string accessToken,
            CancellationToken ct = default)
        {
            List<string> cleanUris = uris
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .ToList();

            if (cleanUris.Count == 0)
                return false;

            string encodedUris = string.Join(",", cleanUris.Select(WebUtility.UrlEncode));

            HttpClient http = SpotifyProxy.HttpClient;

            using HttpRequestMessage request = new(
                HttpMethod.Put,
                $"https://api.spotify.com/v1/me/library?uris={encodedUris}");

            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using HttpResponseMessage response = await http.SendAsync(request, ct);

            string responseBody = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                Logger.Error(
                    LogSource.Spotify,
                    $"SaveItemsToLibraryRaw failed: Status={(int)response.StatusCode} {response.StatusCode}, Body={responseBody}");

                return false;
            }

            return true;
        }

        public static async Task<bool> AddToPlaylist(string trackId)
        {
            if (Client == null)
                return false;

            try
            {
                // No playlist configured -> save to library (new Spotify endpoint: PUT /me/library)
                if (string.IsNullOrEmpty(Settings.SpotifyPlaylistId.PlaylistId) ||
                    Settings.SpotifyPlaylistId.PlaylistId == "-1")
                {
                    using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));

                    List<string> uris = EnsureTrackUris([trackId]);

                    Logger.Info(LogSource.Spotify,
                        $"Library.SaveItems URIs: {string.Join(", ", uris)}");

                    //bool response = await ApiCallMeter.RunAsync(
                    //    "Library.SaveItems",
                    //    () => Client.Library.SaveItems(
                    //        new LibrarySaveItemsRequest(uris),
                    //        cts.Token),
                    //    softLimitPerMinute: SoftLimitPerminute,
                    //    ct: cts.Token);

                    bool response = await ApiCallMeter.RunAsync(
                        "Library.SaveItemsRaw",
                        () => SaveItemsToLibraryRawAsync(
                            uris,
                            Settings.SpotifyAccessToken,
                            cts.Token),
                        softLimitPerMinute: SoftLimitPerminute,
                        ct: cts.Token);

                    return !response;
                }
                // Make sure cache is filled once (try SpotifyAPI-NET first, fallback to raw if it breaks)
                try
                {
                    List<string> uris = EnsureTrackUris([trackId]);
                    SnapshotResponse response = await ApiCallMeter.RunAsync("Playlists.AddPlaylistItems",
                        () => Client.Playlists.AddPlaylistItems(Settings.SpotifyPlaylistId.PlaylistId,
                            new PlaylistAddItemsRequest(uris)), softLimitPerMinute: SoftLimitPerminute);
                    if (response.SnapshotId == Settings.SpotifyPlaylistId.Snapshot) return true;
                    Settings.SpotifyPlaylistId.Snapshot = response.SnapshotId;
                    Settings.SpotifyPlaylistId = Settings.SpotifyPlaylistId;
                    return false;
                }
                catch (Exception cacheEx)
                {
                    Logger.Warning(LogSource.Spotify,
                        "EnsurePlaylistCacheAsync failed, falling back to raw playlist fetch", cacheEx);
                }
            }
            catch (Exception ex)
            {
                Logger.Error(LogSource.Spotify, "Error adding song to playlist", ex);
                return true;
            }

            return true;
        }

        public static async Task<bool> SkipSong()
        {
            if (Client == null)
                return false;
            try
            {
                await LogPlaybackStateBeforeSkipAsync().ConfigureAwait(false);

                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));

                return await ApiCallMeter.RunAsync("Player.SkipNext", () => Client.Player.SkipNext(cts.Token), SoftLimitPerminute, cts.Token);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Captures playback context/disallows before SkipNext to diagnose 403 Restriction violated.
        /// Only invoked when <see cref="Settings.DebugLogging"/> is on.
        /// </summary>
        private static async Task LogPlaybackStateBeforeSkipAsync()
        {
            try
            {
                CurrentlyPlayingContext playback = await GetPlayback().ConfigureAwait(false);
                if (playback == null)
                {
                    Logger.Debug(LogSource.Spotify, "SkipSong preflight: GetCurrentPlayback returned null (no active device/session?)");
                    return;
                }

                string itemType = playback.Item switch
                {
                    FullTrack track => track.Type.ToString(),
                    FullEpisode episode => episode.Type.ToString(),
                    _ => playback.CurrentlyPlayingType
                };

                string disallows = FormatDisallows(playback.Actions?.Disallows);

                Logger.Debug(LogSource.Spotify,
                    "SkipSong preflight: " +
                    $"Context.Type={playback.Context?.Type}, " +
                    $"Context.Uri={playback.Context?.Uri}, " +
                    $"Item.Type={itemType}, " +
                    $"Device.Name={playback.Device?.Name}, " +
                    $"Device.Type={playback.Device?.Type}, " +
                    $"IsPlaying={playback.IsPlaying}, " +
                    $"Disallows={disallows}");
            }
            catch (Exception ex)
            {
                Logger.Trace(LogSource.Spotify, "SkipSong preflight: failed to read playback state", ex);
            }
        }

        private static string FormatDisallows(Dictionary<string, bool> disallows)
        {
            if (disallows == null)
                return "(null)";
            if (disallows.Count == 0)
                return "[]";

            // Prefer showing only actions that are actually disallowed; include full map if none are true.
            List<string> blocked = disallows.Where(kv => kv.Value).Select(kv => kv.Key).OrderBy(k => k).ToList();
            if (blocked.Count > 0)
                return "[" + string.Join(", ", blocked) + "]";

            return "[" + string.Join(", ", disallows.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}")) + "]";
        }

        public static async Task<QueueResponse> GetQueueInfo()
        {
            if (Client == null)
                return null;
            try
            {
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));

                return await ApiCallMeter.RunAsync("Player.GetQueue", () => Client.Player.GetQueue(cts.Token),
                    SoftLimitPerminute, cts.Token);
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static async Task SkipPrevious()
        {
            if (Client == null)
                return;
            try
            {
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));

                await ApiCallMeter.RunAsync("Player.SkipPrevious", () => Client.Player.SkipPrevious(cts.Token),
                    SoftLimitPerminute, cts.Token);
            }
            catch (Exception)
            {
                // ignored
            }
        }

        public static async Task PlayFromStart()
        {
            if (Client == null)
                return;
            try
            {
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));

                await ApiCallMeter.RunAsync("Player.SeekTo", () => Client.Player.SeekTo(new PlayerSeekToRequest(0)
                {
                    DeviceId = Settings.SpotifyDeviceId
                }, cts.Token), SoftLimitPerminute, cts.Token);
            }
            catch (Exception)
            {
                // ignored
            }
        }

        public static async Task<bool> PlayPause(PlaybackAction action = Toggle)
        {
            if (Client == null)
                return false;
            try
            {
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));

                CurrentlyPlayingContext playback = await ApiCallMeter.RunAsync("Player.GetCurrentPlayback",
                    () => Client.Player.GetCurrentPlayback(cts.Token), SoftLimitPerminute, cts.Token);

                bool isPlaying = playback is { IsPlaying: true };

                if (action == Toggle)
                {
                    action = isPlaying ? Pause : Play;
                }

                switch (action)
                {
                    case Pause when isPlaying:
                        await ApiCallMeter.RunAsync("Player.PausePlayback", () =>
                            Client.Player.PausePlayback(new PlayerPausePlaybackRequest
                            {
                                DeviceId = Settings.SpotifyDeviceId
                            }, cts.Token), SoftLimitPerminute, cts.Token);
                        return false;

                    case Play when !isPlaying:
                        await ApiCallMeter.RunAsync("Player.ResumePlayback", () =>
                            Client.Player.ResumePlayback(new PlayerResumePlaybackRequest
                            {
                                DeviceId = Settings.SpotifyDeviceId
                            }, cts.Token), SoftLimitPerminute, cts.Token);
                        return true;
                    // ReSharper disable once UnreachableSwitchCaseDueToIntegerAnalysis
                    case Toggle:
                        // Heuristically unreachable but included for completeness
                        break;

                    default:
                        return isPlaying;
                }
            }
            catch (Exception ex)
            {
                Logger.LogExc(ex);
                return false;
            }

            return false;
        }

        public static async Task<CurrentlyPlayingContext> GetPlayback()
        {
            if (Client == null)
                return null;
            try
            {
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));

                return await ApiCallMeter.RunAsync("Player.GetCurrentPlayback",
                    () => Client.Player.GetCurrentPlayback(cts.Token), SoftLimitPerminute, cts.Token);
            }
            catch (Exception ex)
            {
                Logger.LogExc(ex);
                return null;
            }
        }

        public static async Task<Paging<PlaylistTrack<IPlayableItem>>> GetPlaylistTracks(string playlistId)
        {
            if (Client == null)
                return null;
            try
            {
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));

                Paging<PlaylistTrack<IPlayableItem>> tracks = await ApiCallMeter.RunAsync("Playlists.GetItems",
                    () => Client.Playlists.GetPlaylistItems(playlistId, cts.Token), SoftLimitPerminute, cts.Token);
                return tracks;
            }
            catch (Exception ex)
            {
                Logger.LogExc(ex);
                return null;
            }
        }

        // Leaving this in for now, who knows maybe Spotify decides to be decent again

        //public static async Task<FullPlaylist> GetPlaylist(string spotifyPlaylistId)
        //{
        //    if (Client == null)
        //        return null;
        //    try
        //    {
        //        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));

        //        FullPlaylist playlist = await ApiCallMeter.RunAsync("Playlists.Get",
        //            () => Client.Playlists.Get(spotifyPlaylistId, cts.Token), SoftLimitPerminute, cts.Token);
        //        return playlist;
        //    }
        //    catch (Exception ex)
        //    {
        //        Logger.LogExc(ex);
        //        return null;
        //    }
        //}

        public static async Task<bool> SetVolume(int vol)
        {
            if (Client == null)
                return false;
            try
            {
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));

                return await ApiCallMeter.RunAsync("Player.SetVolume",
                    () => Client.Player.SetVolume(new PlayerVolumeRequest(vol), cts.Token), SoftLimitPerminute, cts.Token);
            }
            catch (Exception ex)
            {
                Logger.LogExc(ex);
                return false;
            }
        }

        public static async Task<List<FullArtist>> GetArtist(string search)
        {
            if (Client == null)
                return null;
            try
            {
                SearchRequest request = new(SearchRequest.Types.Artist, search) { Limit = 8 };
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));

                SearchResponse result = await ApiCallMeter.RunAsync("Search.Item", () => Client.Search.Item(request, cts.Token),
                    SoftLimitPerminute, cts.Token);
                return result.Artists.Items;
            }
            catch (Exception ex)
            {
                Logger.LogExc(ex);
                return null;
            }
        }

        public static async Task<List<FullTrack>> GetTracks(string search)
        {
            if (Client == null)
                return null;
            try
            {
                SearchRequest request = new(SearchRequest.Types.Track, search)
                {
                    Limit = 8,
                    Market = "from_token"
                };
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));

                SearchResponse result = await ApiCallMeter.RunAsync("Search.Item",
                    () => Client.Search.Item(request, cts.Token), SoftLimitPerminute, cts.Token);
                return result.Tracks?.Items?
                    .Where(t => t != null && !string.IsNullOrWhiteSpace(t.Id))
                    .ToList();
            }
            catch (Exception ex)
            {
                Logger.LogExc(ex);
                return null;
            }
        }

        /// <summary>Extracts a Spotify track ID from a URI, URL, or raw 22-character ID.</summary>
        public static string TryParseSpotifyTrackId(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
                return null;

            string value = input.Trim();

            if (value.StartsWith("spotify:track:", StringComparison.OrdinalIgnoreCase))
            {
                string id = value["spotify:track:".Length..].Split('?', '#')[0];
                return IsSpotifyBase62Id(id) ? id : null;
            }

            Match urlMatch = Regex.Match(
                value,
                @"open\.spotify\.com/(?:intl-[a-z]{2}/)?track/([A-Za-z0-9]{22})",
                RegexOptions.IgnoreCase);
            if (urlMatch.Success)
                return urlMatch.Groups[1].Value;

            return IsSpotifyBase62Id(value) ? value : null;
        }

        public static bool LooksLikeSpotifyTrackReference(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
                return false;

            string value = input.Trim();
            return value.Contains("open.spotify.com/", StringComparison.OrdinalIgnoreCase)
                   || value.StartsWith("spotify:track:", StringComparison.OrdinalIgnoreCase)
                   || value.Contains("spotify.link/", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSpotifyBase62Id(string value)
            => value is { Length: 22 } && value.All(char.IsLetterOrDigit);

        public static async Task<PrivateUser> GetUser(CancellationToken ct = default)
        {
            if (Client == null)
                return null;

            try
            {
                PrivateUser user = await ApiCallMeter.RunAsync(
                    "UserProfile.Current",
                    () => Client.UserProfile.Current(ct),
                    SoftLimitPerminute,
                    ct);

                return user;
            }
            catch (OperationCanceledException)
            {
                Logger.Warning(LogSource.Spotify, "Spotify GetUser was cancelled.");
                return null;
            }
            catch (Exception ex)
            {
                Logger.LogExc(ex);
                return null;
            }
        }

        public static async Task<Paging<FullPlaylist>> GetUserPlaylists()
        {
            if (Client == null)
                return null;

            try
            {
                const int limit = 50;
                int offset = 0;

                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));

                Paging<FullPlaylist> result = null;

                do
                {
                    Paging<FullPlaylist> page = await ApiCallMeter.RunAsync(
                        "Playlists.CurrentUsers",
                        () => Client.Playlists.CurrentUsers(
                            new PlaylistCurrentUsersRequest
                            {
                                Limit = limit,
                                Offset = offset
                            },
                            cts.Token),
                        SoftLimitPerminute,
                        cts.Token);

                    if (page == null)
                        break;

                    if (result == null)
                    {
                        result = page;
                    }
                    else
                    {
                        result.Items.AddRange(page.Items);
                        result.Next = page.Next;
                        result.Total = page.Total;
                        result.Limit = page.Limit;
                        result.Offset = page.Offset;
                    }

                    if (page.Items == null || page.Items.Count == 0)
                        break;

                    offset += limit;
                } while (result.Next != null && result.Items.Count < result.Total);

                return result;
            }
            catch (Exception ex)
            {
                Logger.LogExc(ex);
                return null;
            }
        }

        public static async Task<string> GetDeviceNameForId(string spotifyDeviceId)
        {
            if (Client == null)
                return null;
            try
            {
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));

                DeviceResponse x = await ApiCallMeter.RunAsync("Player.GetAvailableDevices",
                    () => Client.Player.GetAvailableDevices(cts.Token), SoftLimitPerminute, cts.Token);

                List<Device> devices = x?.Devices?.Where(d => d != null).ToList() ?? new List<Device>();
                Device matchedDevice = devices.FirstOrDefault(d => string.Equals(d.Id, spotifyDeviceId, StringComparison.Ordinal));
                Device activeDevice = devices.FirstOrDefault(d => d.IsActive);

                Logger.Info(
                    LogSource.Spotify,
                    $"Device lookup: requestedDeviceId='{spotifyDeviceId}', deviceCount={devices.Count}, matchedConfigured={(matchedDevice != null)}, activeDeviceId='{activeDevice?.Id}'");

                return matchedDevice?.Name ?? activeDevice?.Name;
            }
            catch (Exception e)
            {
                Logger.Error(LogSource.Spotify, "SPOTIFY API: Couldn't get device", e);
            }

            return "No device found";
        }

        public static async Task<PlaylistInfo> GetPlaybackPlaylist()
        {
            if (Client == null)
                return null;

            try
            {
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));

                CurrentlyPlayingContext playback = await ApiCallMeter.RunAsync(
                    "Player.GetCurrentPlayback",
                    () => Client.Player.GetCurrentPlayback(cts.Token),
                    SoftLimitPerminute, cts.Token);

                // No playlist context -> clear playlist cache and exit
                string contextUri = playback?.Context?.Uri;
                if (!string.IsNullOrEmpty(contextUri))
                {
                    if (!string.Equals(playback?.Context.Type, "playlist", StringComparison.OrdinalIgnoreCase) ||
    string.IsNullOrWhiteSpace(contextUri))
                    {
                        _cachedPlaylistId = null;
                        _cachedPlaylistInfo = null;
                        return null;
                    }

                    // Extract playlist id from spotify:playlist:<id>
                    string playlistId = ExtractLastSegment(contextUri, ':');
                    if (string.IsNullOrWhiteSpace(playlistId))
                    {
                        _cachedPlaylistId = null;
                        _cachedPlaylistInfo = null;
                        return null;
                    }

                    // Cache hit
                    if (playlistId == _cachedPlaylistId &&
                        _cachedPlaylistInfo != null &&
                        (DateTime.UtcNow - _cachedPlaylistFetchedAt) < PlaylistCacheTtl)
                    {
                        return _cachedPlaylistInfo;
                    }
                    string playlistUrl = $"https://open.spotify.com/playlist/{playlistId}";

                    PlaylistInfo info = null;

                    // First try: official API
                    try
                    {
                        FullPlaylist playlist = await ApiCallMeter.RunAsync(
                            "Playlists.Get",
                            () => Client.Playlists.Get(playlistId),
                            SoftLimitPerminute);

                        if (playlist != null)
                        {
                            info = new PlaylistInfo
                            {
                                Id = playlist.Id,
                                Name = playlist.Name,
                                Owner = playlist.Owner?.DisplayName ?? playlist.Owner?.Id ?? "unknown",
                                Url = playlist.ExternalUrls != null && playlist.ExternalUrls.TryGetValue("spotify", out string url)
                                    ? url
                                    : playlistUrl
                            };
                        }
                    }
                    catch (Exception ex)
                    {
                        // Only fallback if it's likely an access/scopes/404 case.
                        // If you have a specific SpotifyAPI exception type available, narrow this catch.
                        // Otherwise: keep it broad, but don't swallow without fallback.
                        _ = ex; // optionally log
                    }

                    // Fallback: oEmbed (title + thumbnail only)
                    if (info == null)
                    {
                        SpotifyOEmbedResponse o = await OEmbedClient.GetAsync(playlistUrl).ConfigureAwait(false);
                        info = new PlaylistInfo
                        {
                            Id = playlistId,
                            Name = o?.Title ?? "unknown",
                            Owner = "unknown",
                            Url = $"https://open.spotify.com/playlist/{playlistId}",
                            Image = o?.ThumbnailUrl
                        };
                    }

                    _cachedPlaylistId = playlistId;
                    _cachedPlaylistInfo = info;
                    _cachedPlaylistFetchedAt = DateTime.UtcNow;

                    return info;
                }
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                return null;
            }

            return null;
        }

        private static string ExtractLastSegment(string s, char separator)
        {
            if (string.IsNullOrEmpty(s))
                return null;

            int idx = s.LastIndexOf(separator);
            return (idx >= 0 && idx < s.Length - 1) ? s.Substring(idx + 1) : s;
        }

        private static string FormatSpotifyDeviceList(IEnumerable<Device> devices)
        {
            if (devices == null)
                return "[]";

            List<string> formatted = devices
                .Where(d => d != null)
                .Select(d =>
                    $"{{id='{d.Id}', name='{d.Name}', type='{d.Type}', active={d.IsActive}, restricted={d.IsRestricted}}}")
                .ToList();

            return formatted.Count == 0 ? "[]" : string.Join(", ", formatted);
        }

        public static async Task SetShuffle(bool b)
        {
            if (Client == null)
                return;
            try
            {
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));

                await ApiCallMeter.RunAsync("Player.SetShuffle", () => Client.Player.SetShuffle(
                    new PlayerShuffleRequest(b)
                    {
                        DeviceId = Settings.SpotifyDeviceId
                    }, cts.Token), SoftLimitPerminute, cts.Token);
            }
            catch (Exception ex)
            {
                Logger.LogExc(ex);
            }
        }

        public static async Task PlayFromPlaylist(string playlistId)
        {
            if (Client == null)
                return;
            try
            {
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));

                await ApiCallMeter.RunAsync("Player.ResumePlayback", () => Client.Player.ResumePlayback(
                    new PlayerResumePlaybackRequest
                    {
                        DeviceId = Settings.SpotifyDeviceId,
                        ContextUri = playlistId.Contains("spotify:playlist") ? playlistId : "spotify:playlist:" + playlistId,
                        PositionMs = 0
                    }, cts.Token), SoftLimitPerminute, cts.Token);
            }
            catch (Exception ex)
            {
                Logger.LogExc(ex);
            }
        }

        private class ParsedQuery
        {
            public string Raw { get; set; } = "";
            public string TitleCandidate { get; set; }
            public string ArtistCandidate { get; set; }
            public string SourceHint { get; set; } = "";
        }

        /// <summary>
        /// Unicode-aware normalization: lowercases, strips accents, removes punctuation.
        /// Keeps letters from all languages and digits.
        /// </summary>
        private static string Normalize(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
                return string.Empty;

            // Strip diacritics (é -> e, ö -> o, etc.)
            string formD = input.Normalize(NormalizationForm.FormD);
            StringBuilder sb = new();

            foreach (char ch in formD)
            {
                UnicodeCategory uc = CharUnicodeInfo.GetUnicodeCategory(ch);
                if (uc != UnicodeCategory.NonSpacingMark)
                {
                    sb.Append(ch);
                }
            }

            string noAccents = sb.ToString().Normalize(NormalizationForm.FormC);

            // Lowercase
            noAccents = noAccents.ToLowerInvariant();

            // Keep only letters (any language), digits, whitespace
            noAccents = Regex.Replace(noAccents, @"[^\p{L}\p{Nd}\s]", " ");

            // Collapse whitespace
            noAccents = Regex.Replace(noAccents, @"\s+", " ").Trim();

            return noAccents;
        }

        private static int Similarity(string a, string b)
        {
            a = Normalize(a);
            b = Normalize(b);

            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
                return 0;

            // 0–100
            return Fuzz.TokenSetRatio(a, b);
        }

        /// <summary>
        /// Generate multiple interpretations so "by" in titles doesn't break us.
        /// </summary>
        private static List<ParsedQuery> GenerateInterpretations(string query)
        {
            List<ParsedQuery> list = [];
            string raw = query.Trim();

            // 1) No structure assumption
            list.Add(new ParsedQuery
            {
                Raw = raw,
                TitleCandidate = null,
                ArtistCandidate = null,
                SourceHint = "none"
            });

            string qLower = raw.ToLowerInvariant();

            // 2) Artist - Title pattern
            if (qLower.Contains(" - "))
            {
                string[] parts = raw.Split([" - "], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    list.Add(new ParsedQuery
                    {
                        Raw = raw,
                        ArtistCandidate = parts[0],
                        TitleCandidate = string.Join(" - ", parts.Skip(1)),
                        SourceHint = "dash"
                    });
                }
            }

            // 3) Title by Artist pattern – only as a *candidate*
            int byIndex = qLower.LastIndexOf(" by ", StringComparison.Ordinal);
            if (byIndex > 0)
            {
                string title = raw.Substring(0, byIndex);
                string artist = raw.Substring(byIndex + 4);

                list.Add(new ParsedQuery
                {
                    Raw = raw,
                    TitleCandidate = title,
                    ArtistCandidate = artist,
                    SourceHint = "by"
                });
            }

            // 4) Heuristic: first word = artist, rest = title
            string[] tokens = raw.Split([' '], StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length >= 2)
            {
                // first word as artist
                string firstArtist = tokens[0];
                string firstTitle = string.Join(" ", tokens.Skip(1));

                list.Add(new ParsedQuery
                {
                    Raw = raw,
                    ArtistCandidate = firstArtist,
                    TitleCandidate = firstTitle,
                    SourceHint = "first-word-artist"
                });

                // last word as artist (handles "live forever headhunterz")
                string lastArtist = tokens[tokens.Length - 1];
                string lastTitle = string.Join(" ", tokens.Take(tokens.Length - 1));

                list.Add(new ParsedQuery
                {
                    Raw = raw,
                    ArtistCandidate = lastArtist,
                    TitleCandidate = lastTitle,
                    SourceHint = "last-word-artist"
                });
            }

            return list;
        }

        private static int ScoreTrackForInterpretation(FullTrack track, ParsedQuery pq)
        {
            string title = track.Name;
            string artists = string.Join(" ", track.Artists.Select(a => a.Name));
            string full = $"{title} {artists}";

            int titleScore = 0;
            int artistScore = 0;
            int fullScore = Similarity(pq.Raw, full);

            if (!string.IsNullOrWhiteSpace(pq.TitleCandidate))
                titleScore = Similarity(pq.TitleCandidate!, title);

            if (!string.IsNullOrWhiteSpace(pq.ArtistCandidate))
                artistScore = Similarity(pq.ArtistCandidate!, artists);

            double score;

            if (pq.TitleCandidate != null && pq.ArtistCandidate != null)
            {
                // We think we know both artist & title
                score = 0.5 * titleScore + 0.3 * artistScore + 0.2 * fullScore;
            }
            else
            {
                // No strong structure → rely more on full query
                score = 0.7 * fullScore + 0.3 * Math.Max(titleScore, artistScore);
            }

            return (int)Math.Round(score);
        }

        private static int ScoreTrack(FullTrack track, List<ParsedQuery> interpretations)
        {
            int best = 0;

            foreach (ParsedQuery pq in interpretations)
            {
                int s = ScoreTrackForInterpretation(track, pq);
                if (s > best)
                    best = s;
            }

            return best;
        }

        public static async Task<List<bool>> CheckSavedTracksAsync(List<string> ids)
        {
            List<string> uris = ids.Select(EnsureTrackUri).ToList();
            try
            {
                List<bool> x = await ApiCallMeter.RunAsync("Library.CheckItems", () => Client.Library.CheckItems(new LibraryCheckItemsRequest(uris)), SoftLimitPerminute);
                return x;
            }
            catch (Exception e)
            {
                Logger.Error(LogSource.Spotify, "Error checking if IDs are already in Library.", e);
                return null;
            }
        }

        public static string EnsureTrackUri(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return value;

            // Already a URI
            return value.StartsWith("spotify:track:", StringComparison.OrdinalIgnoreCase)
                ? value
                : $"spotify:track:{value}";
        }
    }
}