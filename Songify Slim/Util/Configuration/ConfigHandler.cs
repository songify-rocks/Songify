using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using Songify_Slim.Models.Blocklist;
using Songify_Slim.Models.Spotify;
using Songify_Slim.Models.Twitch;
using Songify_Slim.Util.General;
using Songify_Slim.Util.Songify.APIs;
using Songify_Slim.Util.Songify;
using Songify_Slim.Util.Songify.Twitch;
using Songify_Slim.Views;
using SpotifyAPI.Web;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Songify_Slim.Views.WPFUI;
using TwitchLib.Api.Helix.Models.Users.GetUsers;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;
using static Songify_Slim.Util.Configuration.YamlTypeConverters;
using static Songify_Slim.Util.General.Enums;
using File = System.IO.File;
using FileMode = System.IO.FileMode;

namespace Songify_Slim.Util.Configuration
{
    /// <summary>
    ///     This class is for writing, exporting and importing the config file
    ///     The config file is XML and has a single config tag with attributes
    /// </summary>
    internal class ConfigHandler
    {
        /// <summary>
        /// Envelope version for cloud YAML payloads. Bump only for breaking Configuration YAML shape
        /// changes. Additive properties stay at 1 (deserializer uses IgnoreUnmatchedProperties).
        /// </summary>
        public const int CloudSettingsSchemaVersion = 1;

        private static readonly JsonSerializerSettings CloudJsonSettings = new()
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver(),
            DateTimeZoneHandling = DateTimeZoneHandling.Utc
        };

        public static List<TwitchCommand> DefaultCommands { get; set; } =
        [
            new()
            {
                CommandType = CommandType.SongRequest,
                Trigger = "ssr",
                Response = "{artist} - {title} requested by @{user} has been added to the queue.",
                IsEnabled = false,
                AllowedUserLevels = [0, 1, 2, 3, 4, 5, 6,],
                IsAnnouncement = false,
                AnnouncementColor = AnnouncementColor.Blue,
                CustomProperties = new Dictionary<string, object>()
            },

            new()
            {
                CommandType = CommandType.Next,
                Trigger = "next",
                Response = "@{user} {song}",
                IsEnabled = false,
                AllowedUserLevels = [0, 1, 2, 3, 4, 5, 6,],
                IsAnnouncement = false,
                AnnouncementColor = AnnouncementColor.Primary,
                CustomProperties = new Dictionary<string, object>()
            },

            new()
            {
                CommandType = CommandType.Play,
                Trigger = "play",
                Response = "Playback resumed.",
                IsEnabled = false,
                AllowedUserLevels = [6],
                IsAnnouncement = false,
                AnnouncementColor = AnnouncementColor.Blue,
                CustomProperties = new Dictionary<string, object>()
            },

            new()
            {
                CommandType = CommandType.Pause,
                Trigger = "pause",
                Response = "Playback stopped.",
                IsEnabled = false,
                AllowedUserLevels = [6],
                IsAnnouncement = false,
                AnnouncementColor = AnnouncementColor.Blue,
                CustomProperties = new Dictionary<string, object>()
            },

            new()
            {
                CommandType = CommandType.ToggleSr,
                Trigger = "togglesr",
                Response = "Song requests are now {state}",
                IsEnabled = false,
                AllowedUserLevels = [6],
                IsAnnouncement = false,
                AnnouncementColor = AnnouncementColor.Blue,
                CustomProperties = new Dictionary<string, object>()
            },

            new()
            {
                CommandType = CommandType.Position,
                Trigger = "pos",
                Response = "@{user} {songs}{pos} {song}{/songs}",
                IsEnabled = false,
                AllowedUserLevels = [0, 1, 2, 3, 4, 5, 6,],
                IsAnnouncement = false,
                AnnouncementColor = AnnouncementColor.Blue,
                CustomProperties = new Dictionary<string, object>()
            },

            new()
            {
                CommandType = CommandType.Queue,
                Trigger = "queue",
                Response = "{queue}",
                IsEnabled = false,
                AllowedUserLevels = [0, 1, 2, 3, 4, 5, 6,],
                IsAnnouncement = false,
                AnnouncementColor = AnnouncementColor.Blue,
                CustomProperties = new Dictionary<string, object>()
            },

            new()
            {
                CommandType = CommandType.Remove,
                Trigger = "remove",
                Response = "{user} your previous request ({song}) will be skipped.",
                IsEnabled = false,
                AllowedUserLevels = [0, 1, 2, 3, 4, 5, 6],
                IsAnnouncement = false,
                AnnouncementColor = AnnouncementColor.Blue,
                CustomProperties = new Dictionary<string, object>()
            },

            new()
            {
                CommandType = CommandType.Skip,
                Trigger = "skip",
                Response = "@{user} skipped the current song.",
                IsEnabled = false,
                AllowedUserLevels = [6],
                IsAnnouncement = false,
                AnnouncementColor = AnnouncementColor.Blue,
                CustomProperties = new Dictionary<string, object>()
            },

            new()
            {
                CommandType = CommandType.Voteskip,
                Trigger = "voteskip",
                Response = "@{user} voted to skip the current song. ({votes})",
                IsEnabled = false,
                AllowedUserLevels = [0, 1, 2, 3, 4, 5, 6,],
                IsAnnouncement = false,
                AnnouncementColor = AnnouncementColor.Blue,
                CustomProperties = new Dictionary<string, object>
                {
                    { "SkipCount", 5 }
                }
            },

            new()
            {
                CommandType = CommandType.Song,
                Trigger = "song",
                Response = "@{user} {single_artist} - {title} {{requested by @{req}}}",
                IsEnabled = false,
                AllowedUserLevels = [0, 1, 2, 3, 4, 5, 6,],
                IsAnnouncement = false,
                AnnouncementColor = AnnouncementColor.Blue,
                CustomProperties = new Dictionary<string, object>()
            },

            new()
            {
                CommandType = CommandType.Songlike,
                Trigger = "songlike",
                Response = "The Song {song} has been added to the playlist {playlist}.",
                IsEnabled = false,
                AllowedUserLevels = [6],
                IsAnnouncement = false,
                AnnouncementColor = AnnouncementColor.Blue,
                CustomProperties = new Dictionary<string, object>()
            },

            new()
            {
                CommandType = CommandType.Volume,
                Trigger = "vol",
                Response = "Spotify volume at {vol}%",
                IsEnabled = false,
                AllowedUserLevels = [6],
                IsAnnouncement = false,
                AnnouncementColor = AnnouncementColor.Blue,
                CustomProperties = new Dictionary<string, object>
                {
                    { "VolumeSetResponse", "Spotify volume set to {vol}%" }
                }
            },

            new()
            {
                CommandType = CommandType.Commands,
                Trigger = "cmds",
                Response = "Active Songify commands: {commands}",
                IsEnabled = false,
                AllowedUserLevels = [0, 1, 2, 3, 4, 5, 6,],
                IsAnnouncement = false,
                AnnouncementColor = AnnouncementColor.Blue,
                CustomProperties = new Dictionary<string, object>()
            },

            new()
            {
                CommandType = CommandType.BanSong,
                Trigger = "bansong",
                Response = "The song {song} has been added to the blocklist.",
                IsEnabled = false,
                AllowedUserLevels = [6],
                IsAnnouncement = false,
                AnnouncementColor = AnnouncementColor.Blue,
                CustomProperties = new Dictionary<string, object>()
            },

            new()
            {
                CommandType = CommandType.SkipPoll,
                Trigger = "skippoll",
                Response = "@{user} started a skip poll.",
                IsEnabled = false,
                AllowedUserLevels = [6],
                IsAnnouncement = false,
                AnnouncementColor = AnnouncementColor.Blue,
                CustomProperties = new Dictionary<string, object>()
            },

            new()
            {
                CommandType = CommandType.Playlist,
                Trigger = "playlist",
                Response = "@{user} {playlist_name} {playlist_url}",
                IsEnabled = false,
                AllowedUserLevels = [0, 1, 2, 3, 4, 5, 6,],
                IsAnnouncement = false,
                AnnouncementColor = AnnouncementColor.Blue,
                CustomProperties = new Dictionary<string, object>()
            }
        ];

        public static void WriteConfig(ConfigTypes configType, object o, string path = null, bool isBackup = false)
        {
            path ??= AppPaths.GetAppDirectory();
            Directory.CreateDirectory(path);

            ISerializer serializer = new SerializerBuilder()
                .WithNamingConvention(CamelCaseNamingConvention.Instance)
                .Build();

            string fileEnding = isBackup ? ".bak" : ".yaml";
            string fileName = configType switch
            {
                ConfigTypes.SpotifyCredentials => "SpotifyCredentials",
                ConfigTypes.TwitchCredentials => "TwitchCredentials",
                ConfigTypes.BotConfig => "BotConfig",
                ConfigTypes.AppConfig => "AppConfig",
                ConfigTypes.TwitchCommands => "TwitchCommands",
                ConfigTypes.BlockedSpotifyArtists => "BlockedSpotifyArtists",
                _ => throw new ArgumentOutOfRangeException(nameof(configType), configType, null)
            };

            object configObject = configType switch
            {
                ConfigTypes.SpotifyCredentials => (o as SpotifyCredentials ?? throw new InvalidOperationException()).ToStored(),
                ConfigTypes.TwitchCredentials => o as TwitchCredentials ?? throw new InvalidOperationException(),
                ConfigTypes.BotConfig => o as BotConfig ?? throw new InvalidOperationException(),
                ConfigTypes.AppConfig => o as AppConfig ?? throw new InvalidOperationException(),
                ConfigTypes.TwitchCommands => o as TwitchCommands ?? throw new InvalidOperationException(),
                ConfigTypes.BlockedSpotifyArtists => o as BlockedSpotifyArtists ?? throw new InvalidOperationException(),
                _ => throw new ArgumentOutOfRangeException(nameof(configType), configType, null)
            };

            string yaml = serializer.Serialize(configObject);

            string fullPath = Path.Combine(path, fileName + fileEnding);
            string tempPath = Path.Combine(path, Path.GetRandomFileName()); // same dir/volume

            try
            {
                // 1) Write temp file and flush to disk
                using (FileStream fs = new(
                           tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
                           FileOptions.WriteThrough | FileOptions.SequentialScan))
                using (StreamWriter writer = new(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                {
                    writer.Write(yaml);
                    writer.Flush();
                    fs.Flush(flushToDisk: true);
                }

                // 2) Ensure destination isn’t read-only
                if (File.Exists(fullPath))
                {
                    FileAttributes attrs = File.GetAttributes(fullPath);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(fullPath, attrs & ~FileAttributes.ReadOnly);
                }

                // 3) Replace/move with small retry loop (handles transient locks/AV)
                const int maxAttempts = 6;
                int delayMs = 50;

                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        if (File.Exists(fullPath))
                        {
                            File.Replace(tempPath, fullPath, destinationBackupFileName: null,
                                ignoreMetadataErrors: true);
                        }
                        else
                        {
                            File.Move(tempPath, fullPath);
                        }

                        break; // success
                    }
                    catch (IOException) when (attempt < maxAttempts)
                    {
                        Thread.Sleep(delayMs);
                        delayMs *= 2;
                    }
                    catch (UnauthorizedAccessException) when (attempt < maxAttempts)
                    {
                        Thread.Sleep(delayMs);
                        delayMs *= 2;
                    }
                }
            }
            catch (Exception ex)
            {
                // Clean up temp if anything failed
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch
                {
                    /* ignore */
                }

                Logger.Error(LogSource.Core, "Error writing config files.", ex);
            }
        }

        internal static readonly List<RefundCondition> DefaultFailureRefundConditions =
        [
            RefundCondition.UserLevelTooLow,
            RefundCondition.UserBlocked,
            RefundCondition.WrongPlayerRequested,
            RefundCondition.SpotifyNotConnected,
            RefundCondition.SongUnavailable,
            RefundCondition.ArtistBlocked,
            RefundCondition.SongTooLong,
            RefundCondition.SongAlreadyInQueue,
            RefundCondition.NoSongFound,
            RefundCondition.SongAddedButError,
            RefundCondition.TrackIsExplicit,
            RefundCondition.SongBlocked,
            RefundCondition.QueueLimitReached
        ];

        internal static void MigrateReleaseChannel(AppConfig appConfig)
        {
            if (appConfig.ReleaseChannel != null)
            {
                appConfig.BetaUpdates = appConfig.ReleaseChannel == ReleaseChannel.Beta;
                return;
            }

            appConfig.ReleaseChannel = appConfig.BetaUpdates ? ReleaseChannel.Beta : ReleaseChannel.Stable;
        }

        internal static void MigrateRefundConditions(AppConfig appConfig)
        {
            if (appConfig.RefundConditionsMigrated)
                return;

            if (appConfig.RefundConditons == null || appConfig.RefundConditons.Count == 0)
                appConfig.RefundConditons = [.. DefaultFailureRefundConditions];

            appConfig.RefundConditionsMigrated = true;
        }

        /// <summary>
        /// The Fluent shell never applied <see cref="AppConfig.BypassSpotifyFetchGate"/>, so installs
        /// have been fetching while offline. Keep that behavior and make live gating opt-in via
        /// <see cref="AppConfig.EnableSpotifyLiveGate"/>.
        /// </summary>
        internal static void MigrateSpotifyLiveGate(AppConfig appConfig)
        {
            if (appConfig == null || appConfig.SpotifyLiveGateMigrated)
                return;

            appConfig.EnableSpotifyLiveGate = false;
            appConfig.BypassSpotifyFetchGate = true;
            appConfig.SpotifyLiveGateMigrated = true;
        }

        /// <summary>
        /// <see cref="AppConfig.Upload"/> used to only mean "widget set up": songs were uploaded either way.
        /// Keep that meaning in <see cref="AppConfig.WidgetSetupDone"/> and make uploading opt-out.
        /// </summary>
        /// <param name="upload">
        /// Value for the real setting. Pass the local choice for imports, so an old save can't undo an opt-out.
        /// </param>
        internal static void MigrateUploadOptOut(AppConfig appConfig, bool upload = true)
        {
            if (appConfig == null || appConfig.UploadOptOutMigrated)
                return;

            appConfig.WidgetSetupDone = appConfig.Upload;
            appConfig.Upload = upload;
            appConfig.UploadOptOutMigrated = true;
        }

        /// <summary>
        /// Known bots used to be ignored automatically. Copy them onto the editable list once
        /// so existing installs keep the same behavior, then turn the toggle off permanently.
        /// </summary>
        internal static void MigrateIgnoreBotMessages(AppConfig appConfig)
        {
            if (appConfig == null || !appConfig.IgnoreBotMessages)
                return;

            appConfig.IgnoredChatUsers ??= [];
            TwitchChatIgnore.MergeKnownBots(appConfig.IgnoredChatUsers);
            appConfig.IgnoreBotMessages = false;
        }

        private static T LoadOrCreateConfig<T>(string path, string fileName, IDeserializer deserializer) where T : new()
        {
            string yamlPath = Path.Combine(path, fileName + ".yaml");
            string bakPath = Path.Combine(path, fileName + ".bak");

            static T TryRead<T>(string p, IDeserializer d)
            {
                if (!File.Exists(p)) return default;
                using FileStream fs = new(p, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using StreamReader sr = new(fs);
                string text = sr.ReadToEnd();
                return d.Deserialize<T>(text);
            }

            try
            {
                T fromYaml = TryRead<T>(yamlPath, deserializer);
                if (fromYaml != null) return fromYaml;
            }
            catch
            {
                /* corrupted yaml? fall through to bak */
            }

            try
            {
                T fromBak = TryRead<T>(bakPath, deserializer);
                if (fromBak != null) return fromBak;
            }
            catch
            {
                /* corrupted bak too */
            }

            return new T(); // defaults
        }

        public static void ReadConfig(string path = null)
        {
            path ??= AppPaths.GetAppDirectory();
            IDeserializer deserializer = new DeserializerBuilder()
                .WithNamingConvention(CamelCaseNamingConvention.Instance)
                //.WithTypeConverter(new SingleStringToListConverter())
                .WithTypeConverter(new PlaylistSnapshotYamlConverter())
                .WithTypeConverter(new PlayerTypeYamlConverter())
                .WithTypeConverter(new ListStringOrObjectConverter<BlockedArtist>(s => new BlockedArtist { Name = s }))
                .WithTypeConverter(new ListStringOrObjectConverter<BlockedUser>(s => new BlockedUser { Username = s }))
                .WithTypeConverter(new SongBlacklistConverter())
                .IgnoreUnmatchedProperties()
                .Build();

            Configuration config = new();
            SpotifyCredentials storedSpotify = null;

            foreach (ConfigTypes configType in (ConfigTypes[])Enum.GetValues(typeof(ConfigTypes)))
            {
                switch (configType)
                {
                    case ConfigTypes.SpotifyCredentials:
                        storedSpotify = LoadOrCreateConfig<SpotifyCredentials>(path, "SpotifyCredentials", deserializer);
                        config.SpotifyCredentials = storedSpotify.FromStored();
                        break;

                    case ConfigTypes.TwitchCredentials:
                        config.TwitchCredentials =
                            LoadOrCreateConfig<TwitchCredentials>(path, "TwitchCredentials", deserializer);
                        break;

                    case ConfigTypes.BotConfig:
                        config.BotConfig = LoadOrCreateConfig<BotConfig>(path, "BotConfig", deserializer);
                        break;

                    case ConfigTypes.AppConfig:
                        config.AppConfig = LoadOrCreateConfig<AppConfig>(path, "AppConfig", deserializer);
                        config.AppConfig.DownloadCover = true;
                        MigrateReleaseChannel(config.AppConfig);
                        MigrateRefundConditions(config.AppConfig);
                        MigrateIgnoreBotMessages(config.AppConfig);
                        MigrateSpotifyLiveGate(config.AppConfig);
                        MigrateUploadOptOut(config.AppConfig);
                        WriteConfig(ConfigTypes.AppConfig, config.AppConfig, path, false);
                        break;

                    case ConfigTypes.BlockedSpotifyArtists:
                        config.BlockedSpotifyArtists = LoadOrCreateConfig<BlockedSpotifyArtists>(path, "BlockedSpotifyArtists", deserializer);
                        WriteConfig(ConfigTypes.BlockedSpotifyArtists, config.BlockedSpotifyArtists, path, false);
                        break;

                    case ConfigTypes.TwitchCommands:
                        config.TwitchCommands =
                            LoadOrCreateConfig<TwitchCommands>(path, "TwitchCommands", deserializer);

                        if (config.TwitchCommands.Commands.Count == 0)
                        {
                            config.TwitchCommands.Commands = DefaultCommands;
                        }

                        // Check for any missing command types and add them from defaults
                        foreach (CommandType cmdType in Enum.GetValues(typeof(CommandType)))
                        {
                            if (config.TwitchCommands.Commands.All(c => c.CommandType != cmdType))
                            {
                                // Add the default command for this type
                                TwitchCommand defaultCmd = DefaultCommands.First(c => c.CommandType == cmdType);
                                config.TwitchCommands.Commands.Add(defaultCmd);
                            }
                            else
                            {
                                // Command exists but ensure CustomProperties contains expected keys for the command type
                                TwitchCommand existingCommand =
                                    config.TwitchCommands.Commands.First(c => c.CommandType == cmdType);
                                TwitchCommand defaultCommand = DefaultCommands.First(c => c.CommandType == cmdType);

                                // Ensure command has CustomProperties dictionary
                                existingCommand.CustomProperties ??= new Dictionary<string, object>();
                                existingCommand.Aliases ??= [];

                                // For specific command types with expected custom properties, ensure they exist
                                if (cmdType == CommandType.Voteskip)
                                {
                                    // Only add SkipCount if it doesn't exist in the existing command
                                    if (!existingCommand.CustomProperties.ContainsKey("SkipCount"))
                                    {
                                        existingCommand.CustomProperties["SkipCount"] =
                                            defaultCommand.CustomProperties.TryGetValue("SkipCount",
                                                out object customProperty)
                                                ? customProperty
                                                : 5;
                                    }
                                }
                                else if (cmdType == CommandType.Volume)
                                {
                                    // Only add VolumeSetResponse if it doesn't exist in the existing command
                                    if (!existingCommand.CustomProperties.ContainsKey("VolumeSetResponse"))
                                    {
                                        existingCommand.CustomProperties["VolumeSetResponse"] =
                                            defaultCommand.CustomProperties.TryGetValue("VolumeSetResponse",
                                                out object customProperty)
                                                ? customProperty
                                                : "Volume set to {vol}%.";
                                    }
                                }
                            }
                        }

                        break;

                    default:
                        throw new ArgumentOutOfRangeException();
                }
            }

            Settings.Import(config);
            // Keep only compact ID/name indexes in RAM; full artist objects stay on disk until edited.
            ArtistBlocklistStore.InitializeFromConfigAndUnload();
            UpgradeStoredSecrets(path, storedSpotify, config.SpotifyCredentials);
            ProtectSpotifyBackups();
        }

        /// <summary>
        /// Writes secrets again that are stored as legacy plaintext / unprefixed DPAPI, or with a fallback
        /// encryption while Windows DPAPI for this user works again. Only rewrites a file when every secret in it
        /// was decrypted and encrypted, so a failure here never wipes a value from disk.
        /// </summary>
        private static void UpgradeStoredSecrets(string path, SpotifyCredentials storedSpotify, SpotifyCredentials spotify)
        {
            try
            {
                if (storedSpotify != null && spotify != null && storedSpotify.NeedsSecretRewrite
                    && SpotifyCredentials.AllSecretsDecrypted(storedSpotify, spotify)
                    && SpotifyCredentials.AllSecretsDecrypted(spotify, spotify.ToStored()))
                {
                    WriteConfig(ConfigTypes.SpotifyCredentials, spotify, path);
                    Logger.Info(LogSource.Core, "Re-encrypted the saved Spotify credentials.");
                }

                AppConfig appConfig = Settings.CurrentConfig?.AppConfig;
                string storedKey = appConfig?.SongifyApiKey;
                if (SecretProtector.NeedsRewrite(storedKey))
                {
                    string key = Settings.SongifyApiKey;
                    string encrypted = string.IsNullOrEmpty(key)
                        ? ""
                        : SecretProtector.Protect(key, Settings.SongifyApiKeyField);
                    if (!string.IsNullOrEmpty(encrypted))
                    {
                        Settings.StoreSongifyApiKey(key, encrypted);
                        WriteConfig(ConfigTypes.AppConfig, appConfig, path);
                        Logger.Info(LogSource.Core, "Re-encrypted the saved Songify API key.");
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error(LogSource.Core, "Could not re-encrypt saved credentials.", ex);
            }
        }

        /// <summary>Live settings plus blocked artists from disk, for import diffs.</summary>
        public static Configuration SnapshotLocalForCompare()
        {
            Configuration local = DeepCloneYaml(Settings.CurrentConfig) ?? new Configuration();
            local.BlockedSpotifyArtists = new BlockedSpotifyArtists
            {
                Artists = ArtistBlocklistStore.LoadCopy()
            };
            if (local.AppConfig != null)
                local.AppConfig.ArtistBlacklist = [];
            return local;
        }

        /// <summary>
        /// Loads YAML from a backup folder without writing or replacing live settings.
        /// Missing files stay null so they are not treated as empty defaults.
        /// </summary>
        public static Configuration LoadForImport(string path)
        {
            IDeserializer deserializer = CreateConfigDeserializer();
            Configuration config = new();

            if (ConfigFileExists(path, "AppConfig"))
            {
                config.AppConfig = LoadOrCreateConfig<AppConfig>(path, "AppConfig", deserializer);
                if (config.AppConfig != null)
                {
                    config.AppConfig.DownloadCover = true;
                    MigrateReleaseChannel(config.AppConfig);
                    MigrateRefundConditions(config.AppConfig);
                    MigrateIgnoreBotMessages(config.AppConfig);
                    MigrateSpotifyLiveGate(config.AppConfig);
                    MigrateUploadOptOut(config.AppConfig, Settings.Upload);
                }
            }

            if (ConfigFileExists(path, "BotConfig"))
                config.BotConfig = LoadOrCreateConfig<BotConfig>(path, "BotConfig", deserializer);

            if (ConfigFileExists(path, "TwitchCommands"))
            {
                config.TwitchCommands = LoadOrCreateConfig<TwitchCommands>(path, "TwitchCommands", deserializer);
                EnsureTwitchCommands(config.TwitchCommands);
            }

            if (ConfigFileExists(path, "BlockedSpotifyArtists"))
                config.BlockedSpotifyArtists = LoadOrCreateConfig<BlockedSpotifyArtists>(path, "BlockedSpotifyArtists", deserializer);

            if (ConfigFileExists(path, "SpotifyCredentials"))
                config.SpotifyCredentials =
                    LoadOrCreateConfig<SpotifyCredentials>(path, "SpotifyCredentials", deserializer).FromStored();

            if (ConfigFileExists(path, "TwitchCredentials"))
                config.TwitchCredentials = LoadOrCreateConfig<TwitchCredentials>(path, "TwitchCredentials", deserializer);

            if (config.BlockedSpotifyArtists != null || config.AppConfig?.ArtistBlacklist is { Count: > 0 })
                NormalizeBlockedArtistsForCompare(config);

            return config;
        }

        /// <summary>
        /// Encrypts Spotify secrets that older versions left as plaintext in Songify's own backups, and moves
        /// backups saved with a fallback encryption back to DPAPI for this user once that works again.
        /// </summary>
        public static void ProtectSpotifyBackups() =>
            RewriteSpotifyBackups(stored => stored.NeedsSecretRewrite, credentials => credentials);

        /// <summary>Removes the Spotify login and account data from Songify's own backups.</summary>
        public static void RemoveSpotifyAccountFromBackups() =>
            RewriteSpotifyBackups(_ => true, credentials =>
            {
                credentials.ClearAccountData();
                return credentials;
            });

        private static void RewriteSpotifyBackups(
            Func<SpotifyCredentials, bool> shouldRewrite,
            Func<SpotifyCredentials, SpotifyCredentials> transform)
        {
            List<string> files = [Path.Combine(AppPaths.GetAppDirectory(), "SpotifyCredentials.bak")];
            try
            {
                foreach (string root in new[] { AppPaths.GetAppDirectory(), GlobalObjects.RootDirectory }.Distinct())
                {
                    string backupRoot = Path.Combine(root, "Backup");
                    if (Directory.Exists(backupRoot))
                        files.AddRange(Directory.GetFiles(backupRoot, "SpotifyCredentials.bak", SearchOption.AllDirectories));
                }
            }
            catch (Exception ex)
            {
                Logger.Error(LogSource.Core, "Could not list Spotify credential backups.", ex);
            }

            IDeserializer deserializer = CreateConfigDeserializer();
            foreach (string file in files.Where(File.Exists))
            {
                SpotifyCredentials stored;
                try
                {
                    stored = deserializer.Deserialize<SpotifyCredentials>(File.ReadAllText(file));
                }
                catch (YamlException ex)
                {
                    QuarantineBackup(file, ex);
                    continue;
                }
                catch (Exception ex)
                {
                    Logger.Warning(LogSource.Core, $"Could not read the Spotify credential backup {file}: {ex.Message}");
                    continue;
                }

                try
                {
                    if (stored == null || !shouldRewrite(stored))
                        continue;

                    WriteConfig(ConfigTypes.SpotifyCredentials, transform(stored.FromStored()),
                        Path.GetDirectoryName(file), isBackup: true);
                }
                catch (Exception ex)
                {
                    Logger.Error(LogSource.Core, $"Could not update the Spotify credential backup {file}.", ex);
                }
            }
        }

        /// <summary>
        /// Renames a backup that is not valid YAML to <c>.corrupt</c>, so it is reported once instead of on every start.
        /// </summary>
        private static void QuarantineBackup(string file, YamlException ex)
        {
            string target = file + ".corrupt";
            try
            {
                if (File.Exists(target))
                    File.Delete(target);
                File.Move(file, target);
                Logger.Warning(LogSource.Core,
                    $"The Spotify credential backup {file} is damaged ({ex.Message}). It was renamed to {Path.GetFileName(target)} and is no longer used.");
            }
            catch (Exception moveEx)
            {
                Logger.Warning(LogSource.Core,
                    $"The Spotify credential backup {file} is damaged ({ex.Message}) and could not be renamed: {moveEx.Message}");
            }
        }

        public static bool HasImportableFiles(string path)
            => ConfigFileExists(path, "AppConfig")
               || ConfigFileExists(path, "BotConfig")
               || ConfigFileExists(path, "TwitchCommands")
               || ConfigFileExists(path, "BlockedSpotifyArtists")
               || ConfigFileExists(path, "SpotifyCredentials")
               || ConfigFileExists(path, "TwitchCredentials");

        private static bool ConfigFileExists(string path, string fileName)
            => File.Exists(Path.Combine(path, fileName + ".yaml"))
               || File.Exists(Path.Combine(path, fileName + ".bak"));

        private static IDeserializer CreateConfigDeserializer()
            => new DeserializerBuilder()
                .WithNamingConvention(CamelCaseNamingConvention.Instance)
                .WithTypeConverter(new PlaylistSnapshotYamlConverter())
                .WithTypeConverter(new PlayerTypeYamlConverter())
                .WithTypeConverter(new ListStringOrObjectConverter<BlockedArtist>(s => new BlockedArtist { Name = s }))
                .WithTypeConverter(new ListStringOrObjectConverter<BlockedUser>(s => new BlockedUser { Username = s }))
                .WithTypeConverter(new SongBlacklistConverter())
                .IgnoreUnmatchedProperties()
                .Build();

        private static void EnsureTwitchCommands(TwitchCommands twitchCommands)
        {
            if (twitchCommands == null)
                return;

            twitchCommands.Commands ??= [];
            if (twitchCommands.Commands.Count == 0)
                twitchCommands.Commands = [.. DefaultCommands];

            foreach (CommandType cmdType in Enum.GetValues(typeof(CommandType)))
            {
                if (twitchCommands.Commands.All(c => c.CommandType != cmdType))
                {
                    twitchCommands.Commands.Add(DefaultCommands.First(c => c.CommandType == cmdType));
                    continue;
                }

                TwitchCommand existingCommand = twitchCommands.Commands.First(c => c.CommandType == cmdType);
                TwitchCommand defaultCommand = DefaultCommands.First(c => c.CommandType == cmdType);
                existingCommand.CustomProperties ??= new Dictionary<string, object>();
                existingCommand.Aliases ??= [];

                if (cmdType == CommandType.Voteskip && !existingCommand.CustomProperties.ContainsKey("SkipCount"))
                {
                    existingCommand.CustomProperties["SkipCount"] =
                        defaultCommand.CustomProperties.TryGetValue("SkipCount", out object skip)
                            ? skip
                            : 5;
                }
                else if (cmdType == CommandType.Volume && !existingCommand.CustomProperties.ContainsKey("VolumeSetResponse"))
                {
                    existingCommand.CustomProperties["VolumeSetResponse"] =
                        defaultCommand.CustomProperties.TryGetValue("VolumeSetResponse", out object vol)
                            ? vol
                            : "Volume set to {vol}%.";
                }
            }
        }

        /// <summary>Load blocked artists from YAML without keeping them on <see cref="Settings.CurrentConfig"/>.</summary>
        public static BlockedSpotifyArtists LoadBlockedSpotifyArtists(string path = null)
        {
            path ??= AppPaths.GetAppDirectory();
            IDeserializer deserializer = new DeserializerBuilder()
                .WithNamingConvention(CamelCaseNamingConvention.Instance)
                .WithTypeConverter(new ListStringOrObjectConverter<BlockedArtist>(s => new BlockedArtist { Name = s }))
                .IgnoreUnmatchedProperties()
                .Build();

            return LoadOrCreateConfig<BlockedSpotifyArtists>(path, "BlockedSpotifyArtists", deserializer);
        }

        public static void WriteAllConfig(Configuration config, string path = null, bool isBackup = false)
        {
            (ConfigTypes type, object obj)[] configsToWrite =
            [
                (ConfigTypes.AppConfig, config.AppConfig),
                (ConfigTypes.BotConfig, config.BotConfig),
                (ConfigTypes.SpotifyCredentials, config.SpotifyCredentials),
                (ConfigTypes.TwitchCredentials, config.TwitchCredentials),
                (ConfigTypes.TwitchCommands, config.TwitchCommands),
                (ConfigTypes.BlockedSpotifyArtists, config.BlockedSpotifyArtists)
            ];

            foreach ((ConfigTypes type, object obj) in configsToWrite)
            {
                // When the full artist list was unloaded from memory, CurrentConfig holds an empty list.
                // Disk is the source of truth — do not overwrite BlockedSpotifyArtists.yaml with [].
                if (type == ConfigTypes.BlockedSpotifyArtists &&
                    ReferenceEquals(config, Settings.CurrentConfig) &&
                    ArtistBlocklistStore.ShouldSkipConfigWrite())
                {
                    continue;
                }

                WriteConfig(type, obj, path, isBackup);
            }
        }

        public static async Task<Tuple<bool, HttpStatusCode>> CloudSaveSettings(string userId,
            Configuration config)
        {
            try
            {
                // Deep clone entire Configuration object
                Configuration clonedConfig = DeepCloneYaml(config);

                // Guard: never mutate the live config if YAML clone somehow shared AppConfig.
                if (ReferenceEquals(clonedConfig.AppConfig, config.AppConfig))
                {
                    Logger.Error(LogSource.Core,
                        "Cloud save aborted: deep clone shared AppConfig with live settings.");
                    return new Tuple<bool, HttpStatusCode>(false, HttpStatusCode.InternalServerError);
                }

                // Blocked artists may be unloaded from CurrentConfig — attach a fresh disk snapshot for cloud backup.
                clonedConfig.BlockedSpotifyArtists = new BlockedSpotifyArtists
                {
                    Artists = ArtistBlocklistStore.LoadCopy()
                };

                // Exclude tokens and sensitive data (clone only — live Settings must stay intact)
                clonedConfig.AppConfig.YoutubeApiKey = null;
                clonedConfig.AppConfig.SongifyApiKey = null;
                clonedConfig.AppConfig.WebServerPassword = null;

                // Strip sensitive information
                clonedConfig.SpotifyCredentials = null;
                clonedConfig.TwitchCredentials = null;

                // Serialize to YAML and then base64
                ISerializer serializer = new SerializerBuilder()
                    .WithNamingConvention(CamelCaseNamingConvention.Instance)
                    .Build();

                string yaml = serializer.Serialize(clonedConfig);
                string base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(yaml));

                CloudSettingsSaveRequest payload = new()
                {
                    UserId = userId,
                    Settings = base64,
                    SchemaVersion = CloudSettingsSchemaVersion
                };
                string requestJson = JsonConvert.SerializeObject(payload, CloudJsonSettings);

                using HttpResponseMessage response = await SongifyApi.PostUserSettingsAsync(requestJson);
                string responseBody = await response.Content.ReadAsStringAsync();
                SongifyPremiumService.ApplyFromCloudStatus(response.StatusCode);
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    LogCloudHttpFailure("save", response.StatusCode, responseBody);
                    return new Tuple<bool, HttpStatusCode>(false, response.StatusCode);
                }

                await RefreshOpenCloudImportPreviewAsync().ConfigureAwait(true);
                return new Tuple<bool, HttpStatusCode>(true, HttpStatusCode.OK);
            }
            catch (Exception ex)
            {
                Logger.Error(LogSource.Core, "Error during cloud save.", ex);
                return new Tuple<bool, HttpStatusCode>(false, HttpStatusCode.ServiceUnavailable);
            }
        }

        private static T DeepCloneYaml<T>(T obj)
        {
            if (obj == null)
                return default;

            ISerializer serializer = new SerializerBuilder()
                .WithNamingConvention(CamelCaseNamingConvention.Instance)
                .Build();

            IDeserializer deserializer = new DeserializerBuilder()
                .WithNamingConvention(CamelCaseNamingConvention.Instance)
                .IgnoreUnmatchedProperties()
                .Build();

            string yaml = serializer.Serialize(obj);
            return deserializer.Deserialize<T>(yaml);
        }

        internal static T CloneYaml<T>(T obj) => DeepCloneYaml(obj);

        internal static string CloneToYaml(object obj)
        {
            if (obj == null)
                return "";

            ISerializer serializer = new SerializerBuilder()
                .WithNamingConvention(CamelCaseNamingConvention.Instance)
                .Build();
            return serializer.Serialize(obj);
        }

        internal static object CloneYamlObject(object value)
        {
            if (value == null)
                return null;

            return typeof(ConfigHandler)
                .GetMethod(nameof(CloneYaml), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(value.GetType())
                .Invoke(null, [value]);
        }

        /// <summary>
        /// Migrates legacy <see cref="AppConfig.ArtistBlacklist"/> into
        /// <see cref="BlockedSpotifyArtists"/> for fair restore diffs (does not write disk).
        /// </summary>
        private static void NormalizeBlockedArtistsForCompare(Configuration config)
        {
            if (config == null)
                return;

            config.BlockedSpotifyArtists ??= new BlockedSpotifyArtists();
            config.BlockedSpotifyArtists.Artists ??= [];

            List<BlockedArtist> legacy = config.AppConfig?.ArtistBlacklist;
            if (legacy is not { Count: > 0 })
            {
                if (config.AppConfig != null)
                    config.AppConfig.ArtistBlacklist = [];
                return;
            }

            HashSet<string> existingKeys = config.BlockedSpotifyArtists.Artists
                .Select(x => x.Key)
                .Where(k => !string.IsNullOrEmpty(k))
                .ToHashSet();

            config.BlockedSpotifyArtists.Artists.AddRange(
                legacy.Where(x => !string.IsNullOrEmpty(x.Key) && existingKeys.Add(x.Key)));

            config.AppConfig.ArtistBlacklist = [];
        }

        public static async Task<Tuple<bool, HttpStatusCode>> CloudRestoreSettings(string userId)
        {
            List<CloudSettingsRevision> revisions = null;
            Window_CloudImportPreview preview = null;
            try
            {
                (HttpStatusCode statusCode, List<CloudSettingsRevision> fetched) =
                    await GetCloudSettingsRevisionsAsync().ConfigureAwait(true);
                if (statusCode != HttpStatusCode.OK)
                    return new Tuple<bool, HttpStatusCode>(false, statusCode);

                revisions = fetched;
                if (revisions == null || revisions.Count == 0)
                    return new Tuple<bool, HttpStatusCode>(false, HttpStatusCode.NoContent);

                CloudSettingsRevision selectedRevision = revisions[0];
                if (IsCloudRevisionTooNew(selectedRevision) && revisions.Count == 1)
                {
                    Logger.Warning(LogSource.Api,
                        $"Cloud restore skipped: schema version {selectedRevision.SchemaVersion} is newer than {CloudSettingsSchemaVersion}. Update Songify.");
                    return new Tuple<bool, HttpStatusCode>(false, HttpStatusCode.UpgradeRequired);
                }

                Configuration restoredConfig = null;
                if (!IsCloudRevisionTooNew(selectedRevision))
                {
                    restoredConfig = await Task.Run(() => DecodeCloudRevisionSettings(selectedRevision))
                        .ConfigureAwait(true);
                    if (restoredConfig == null)
                    {
                        Logger.Warning(LogSource.Api, "Cloud restore failed: could not decode the latest revision.");
                        return new Tuple<bool, HttpStatusCode>(false, HttpStatusCode.ServiceUnavailable);
                    }
                }

                Configuration localForCompare = SnapshotLocalForCompare();
                if (localForCompare.AppConfig != null)
                    localForCompare.AppConfig.ArtistBlacklist = [];

                Window sW = new();
                foreach (Window win in Application.Current.Windows)
                {
                    if (win is ShellWindow)
                        sW = win;
                }

                preview = new Window_CloudImportPreview(
                    localForCompare, restoredConfig, ImportPreviewKind.Cloud, revisions)
                {
                    Owner = sW,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner
                };

                if (preview.DiffCount == 0 && revisions.Count == 1 && restoredConfig != null)
                {
                    return new Tuple<bool, HttpStatusCode>(false, HttpStatusCode.NotModified);
                }

                preview.ShowDialog();

                if (!preview.IsConfirmed)
                {
                    return new Tuple<bool, HttpStatusCode>(false, HttpStatusCode.NotAcceptable);
                }

                Configuration selectedConfig = preview.SelectedConfiguration;
                IReadOnlyList<string> selectedPaths = preview.SelectedPaths;
                if (selectedConfig == null)
                {
                    Logger.Warning(LogSource.Api,
                        "Cloud restore cancelled: selected revision could not be imported.");
                    return new Tuple<bool, HttpStatusCode>(false, HttpStatusCode.UpgradeRequired);
                }

                await Settings.ApplySelectedImport(selectedConfig, selectedPaths, preserveSecrets: true);

                // Restore can put an older UUID from the cloud snapshot back into settings.
                // Re-auth after that so the account's canonical widget UUID wins.
                SongifyAuthService.Invalidate();
                await SongifyAuthService.EnsureAuthenticatedAsync().ConfigureAwait(true);

                return new Tuple<bool, HttpStatusCode>(true, HttpStatusCode.OK);
            }
            catch (Exception ex)
            {
                Logger.Error(LogSource.Core, "Error restoring cloud save.", ex);
                return new Tuple<bool, HttpStatusCode>(false, HttpStatusCode.ServiceUnavailable);
            }
            finally
            {
                revisions?.Clear();
                preview?.ReleaseCloudRevisions();
            }
        }

        private static async Task<(HttpStatusCode Status, List<CloudSettingsRevision> Revisions)>
            GetCloudSettingsRevisionsAsync()
        {
            using HttpResponseMessage response = await SongifyApi.GetUserSettingsAsync();
            string body = await response.Content.ReadAsStringAsync();
            SongifyPremiumService.ApplyFromCloudStatus(response.StatusCode);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                LogCloudHttpFailure("restore", response.StatusCode, body);
                return (response.StatusCode, null);
            }

            if (!TryParseCloudSettingsList(body, response.StatusCode, out List<CloudSettingsRevision> revisions))
                return (HttpStatusCode.UnprocessableEntity, null);

            return (HttpStatusCode.OK, revisions);
        }

        private static async Task RefreshOpenCloudImportPreviewAsync()
        {
            Window_CloudImportPreview open = Application.Current?.Windows
                .OfType<Window_CloudImportPreview>()
                .FirstOrDefault(w => w.IsLoaded);
            if (open == null)
                return;

            (HttpStatusCode status, List<CloudSettingsRevision> revisions) =
                await GetCloudSettingsRevisionsAsync().ConfigureAwait(true);
            if (status != HttpStatusCode.OK || revisions == null)
                return;

            if (open.Dispatcher.CheckAccess())
            {
                await open.ReloadCloudRevisionsAsync(revisions).ConfigureAwait(true);
                return;
            }

            Task reload = await open.Dispatcher.InvokeAsync(() => open.ReloadCloudRevisionsAsync(revisions));
            await reload.ConfigureAwait(true);
        }

        private static void LogCloudHttpFailure(string operation, HttpStatusCode statusCode, string body)
        {
            Logger.Warning(LogSource.Api,
                $"Cloud {operation} failed: {(int)statusCode} {statusCode}. {TrimCloudBody(body)}");
        }

        private static string TrimCloudBody(string body)
        {
            if (string.IsNullOrWhiteSpace(body))
                return "";
            body = body.Trim();
            return body.Length <= 400 ? body : body[..400];
        }

        /// <summary>
        /// GET /v3/user_settings is either a revisions object (new) or a JSON string of the latest
        /// base64 blob (current production). Detect with JToken before any preview UI.
        /// </summary>
        internal static bool TryParseCloudSettingsList(
            string body,
            HttpStatusCode statusCode,
            out List<CloudSettingsRevision> revisions)
        {
            revisions = [];
            if (string.IsNullOrWhiteSpace(body))
                return true;

            JToken token;
            try
            {
                token = JToken.Parse(body);
            }
            catch (JsonException ex)
            {
                LogCloudHttpFailure("restore", statusCode, body);
                Logger.Error(LogSource.Api, "Cloud restore failed: GET /user_settings was not valid JSON.", ex);
                return false;
            }

            switch (token.Type)
            {
                case JTokenType.String:
                {
                    string base64 = token.Value<string>() ?? JsonConvert.DeserializeObject<string>(body);
                    revisions =
                    [
                        new CloudSettingsRevision
                        {
                            Id = 0,
                            SchemaVersion = 0,
                            CreatedAt = DateTime.UtcNow,
                            Settings = base64 ?? ""
                        }
                    ];
                    return true;
                }
                case JTokenType.Object:
                {
                    try
                    {
                        CloudSettingsList parsed =
                            token.ToObject<CloudSettingsList>(JsonSerializer.Create(CloudJsonSettings));
                        revisions = parsed?.Revisions ?? [];
                        return true;
                    }
                    catch (JsonException ex)
                    {
                        LogCloudHttpFailure("restore", statusCode, body);
                        Logger.Error(LogSource.Api,
                            "Cloud restore failed: GET /user_settings JSON object could not be read.", ex);
                        return false;
                    }
                }
                default:
                    LogCloudHttpFailure("restore", statusCode, body);
                    Logger.Warning(LogSource.Api,
                        $"Cloud restore failed: GET /user_settings unexpected JSON type {token.Type}.");
                    return false;
            }
        }

        internal static bool IsCloudRevisionTooNew(CloudSettingsRevision revision)
            => revision != null && revision.SchemaVersion > CloudSettingsSchemaVersion;

        /// <summary>
        /// Decodes one revision's base64 YAML. Call off the UI thread; does not decode other revisions.
        /// </summary>
        internal static Configuration DecodeCloudRevisionSettings(CloudSettingsRevision revision)
        {
            if (revision == null || string.IsNullOrWhiteSpace(revision.Settings))
                return null;

            try
            {
                string yaml = Encoding.UTF8.GetString(Convert.FromBase64String(revision.Settings));
                IDeserializer deserializer = new DeserializerBuilder()
                    .WithNamingConvention(CamelCaseNamingConvention.Instance)
                    .IgnoreUnmatchedProperties()
                    .Build();

                Configuration restoredConfig = deserializer.Deserialize<Configuration>(yaml);
                MigrateUploadOptOut(restoredConfig?.AppConfig, Settings.Upload);
                NormalizeBlockedArtistsForCompare(restoredConfig);
                return restoredConfig;
            }
            catch (Exception ex)
            {
                Logger.Error(LogSource.Core, "Error decoding cloud settings revision.", ex);
                return null;
            }
        }
    }

    internal sealed class CloudSettingsSaveRequest
    {
        [JsonProperty("userId")]
        public string UserId { get; set; }

        [JsonProperty("settings")]
        public string Settings { get; set; }

        [JsonProperty("schemaVersion")]
        public int SchemaVersion { get; set; }
    }

    internal sealed class CloudSettingsRevision
    {
        [JsonProperty("id")]
        public long Id { get; set; }

        [JsonProperty("schemaVersion")]
        public int SchemaVersion { get; set; }

        [JsonProperty("createdAt")]
        public DateTime CreatedAt { get; set; }

        [JsonProperty("settings")]
        public string Settings { get; set; }
    }

    internal sealed class CloudSettingsList
    {
        [JsonProperty("revisions")]
        public List<CloudSettingsRevision> Revisions { get; set; }
    }

    public class Configuration
    {
        public AppConfig AppConfig { get; set; }
        public SpotifyCredentials SpotifyCredentials { get; set; }
        public TwitchCredentials TwitchCredentials { get; set; }
        public BotConfig BotConfig { get; set; }
        public TwitchCommands TwitchCommands { get; set; }
        public BlockedSpotifyArtists BlockedSpotifyArtists { get; set; }
    }

    public class SpotifyCredentials
    {
        public string AccessToken { get; set; } = "";
        public string RefreshToken { get; set; } = "";
        public string DeviceId { get; set; } = "";
        public string ClientId { get; set; } = "";
        public string ClientSecret { get; set; } = "";
        public PrivateUser Profile { get; set; } = new();
        public List<SpotifyPlaylistCache> PlaylistCache { get; set; } = new();
        public string RedirectUri { get; set; } = "localhost";
        public long SpotifyTokenExpiresAt { get; set; }
        public bool ProxyEnabled { get; set; }
        public string ProxyAddress { get; set; } = "";
        public string ProxyUsername { get; set; } = "";
        public string ProxyPassword { get; set; } = "";

        /// <summary>Copy for writing to disk, with the secrets encrypted. This object keeps the usable values.</summary>
        internal SpotifyCredentials ToStored() => WithSecrets(SecretProtector.Protect);

        /// <summary>Copy of a deserialized file with the secrets decrypted. Plaintext from older versions is accepted.</summary>
        internal SpotifyCredentials FromStored() => WithSecrets(SecretProtector.Unprotect);

        /// <summary>
        /// True for a deserialized file whose secrets should be written again: plaintext from older versions,
        /// or a fallback encryption while Windows DPAPI for this user works again.
        /// </summary>
        internal bool NeedsSecretRewrite =>
            new[] { AccessToken, RefreshToken, ClientSecret, ProxyPassword }.Any(SecretProtector.NeedsRewrite);

        /// <summary>True when every secret of a decrypted copy survived decryption (none was set and came back empty).</summary>
        internal static bool AllSecretsDecrypted(SpotifyCredentials stored, SpotifyCredentials decrypted) =>
            Same(stored.AccessToken, decrypted.AccessToken)
            && Same(stored.RefreshToken, decrypted.RefreshToken)
            && Same(stored.ClientSecret, decrypted.ClientSecret)
            && Same(stored.ProxyPassword, decrypted.ProxyPassword);

        private static bool Same(string stored, string decrypted) =>
            string.IsNullOrEmpty(stored) || !string.IsNullOrEmpty(decrypted);

        /// <summary>Removes everything tied to the linked account. The developer app and proxy settings stay.</summary>
        internal void ClearAccountData()
        {
            AccessToken = "";
            RefreshToken = "";
            SpotifyTokenExpiresAt = 0;
            DeviceId = "";
            Profile = null;
            PlaylistCache = [];
        }

        private SpotifyCredentials WithSecrets(Func<string, string, string> convert)
        {
            SpotifyCredentials copy = (SpotifyCredentials)MemberwiseClone();
            copy.AccessToken = convert(AccessToken, "Spotify.AccessToken");
            copy.RefreshToken = convert(RefreshToken, "Spotify.RefreshToken");
            copy.ClientSecret = convert(ClientSecret, "Spotify.ClientSecret");
            copy.ProxyPassword = convert(ProxyPassword, "Spotify.ProxyPassword");
            return copy;
        }
    }

    public class TwitchCredentials
    {
        public string AccessToken { get; set; } = "";
        public string ChannelName { get; set; } = "";
        public string ChannelId { get; set; } = "";
        public string BotAccountName { get; set; } = "";
        public string BotOAuthToken { get; set; } = "";
        public User TwitchUser { get; set; }
        public string TwitchBotToken { get; set; } = "";
        public User BotUser { get; set; }
        public string TwitchUserColor { get; set; }
        public DateTime AccessTokenExpiryDate { get; set; }
        public DateTime BotTokenExpiryDate { get; set; }
        public TwitchChatAccount TwitchChatAccount { get; set; }
    }

    public class BotConfig
    {
        public bool BotCmdNext { get; set; }
        public bool BotCmdPlayPause { get; set; }
        public bool BotCmdPos { get; set; }
        public bool BotCmdQueue { get; set; }
        public bool BotCmdRemove { get; set; }
        public bool BotCmdSkip { get; set; }
        public bool BotCmdSkipVote { get; set; }
        public bool BotCmdSong { get; set; }
        public bool BotCmdSonglike { get; set; }
        public bool BotCmdVol { get; set; }
        public bool BotCmdVolIgnoreMod { get; set; }
        public bool BotCmdCommands { get; set; }
        public bool ChatLiveStatus { get; set; }
        public bool OnlyWorkWhenLive { get; set; }
        /// <summary>When false, using a disabled Songify command is ignored with no chat reply.</summary>
        public bool ReplyWhenCommandDisabled { get; set; } = true;
        public int BotCmdSkipVoteCount { get; set; } = 5;
        public string BotCmdPlayPauseTrigger { get; set; } = "!play, !pause";
        public string BotCmdSkipVoteTrigger { get; set; } = "!voteskip";
        public string BotCmdVolTrigger { get; set; } = "!vol";
        public string BotCmdCommandsTrigger { get; set; } = "!songcommands";
        public string BotCmdNextTrigger { get; set; } = "next";
        public string BotCmdPosTrigger { get; set; } = "pos";
        public string BotCmdQueueTrigger { get; set; } = "queue";
        public string BotCmdRemoveTrigger { get; set; } = "remove";
        public string BotCmdSkipTrigger { get; set; } = "skip";
        public string BotCmdSonglikeTrigger { get; set; } = "songlike";
        public string BotCmdSongTrigger { get; set; } = "song";
        public string BotCmdSsrTrigger { get; set; } = "ssr";
        public string BotCmdVoteskipTrigger { get; set; } = "voteskip";

        public string BotRespBlacklist { get; set; } =
            "@{user} the Artist: {artist} has been blocked by the broadcaster.";

        public string BotRespBlacklistSong { get; set; } =
            "@{user} the song: {song} has been blocked by the broadcaster.";

        public string BotRespCooldown { get; set; } = "The command is on cooldown. Try again in {cd} seconds.";

        public string BotRespError { get; set; } =
            "@{user} there was an error adding your Song to the queue. Error message: {errormsg}";

        public string BotRespExplicitSong { get; set; } = "This Song containts explicit content and is not allowed.";
        public string BotRespIsInQueue { get; set; } = "@{user} this song is already in the queue.";

        public string BotRespLength { get; set; } =
            "@{user} the song you requested exceeded the maximum song length ({maxlength}).";

        public string BotRespMaxReq { get; set; } = "@{user} maximum number of songs in queue reached ({maxreq}).";
        public string BotRespModSkip { get; set; } = "@{user} skipped the current song.";
        public string BotRespNext { get; set; } = "@{user} {song}";
        public string BotRespNoSong { get; set; } = "@{user} please specify a song to add to the queue.";
        public string BotRespNoTrackFound { get; set; } = "No track found.";

        public string BotRespPlaylist { get; set; } =
            "This song was not found in the allowed playlist.({playlist_name} {playlist_url})";

        public string BotRespPos { get; set; } = "@{user} {songs}{pos} {song}{/songs}";
        public string BotRespRefund { get; set; } = "Your points have been refunded.";
        public string BotRespRemove { get; set; } = "{user} your previous request ({song}) will be skipped.";
        public string BotRespSong { get; set; } = "@{user} {song}";
        public string BotRespSongLike { get; set; } = "The Song {song} has been added to the playlist.";

        public string BotRespSuccess { get; set; } =
            "{artist} - {title} requested by @{user} has been added to the queue.";

        public string BotRespUnavailable { get; set; } = "The Song {song} is not available in the streamers country.";
        public string BotRespVoteSkip { get; set; } = "@{user} voted to skip the current song. ({votes})";

        public string BotRespUserCooldown { get; set; } =
            "@{user} you have to wait {cd} before you can request a song again.";

        public string BotRespCommandDisabled { get; set; } = "@{user} the command {cmd} is not enabled.";

        public string BotRespPlayerOwnershipDenied { get; set; } =
            "@{user} song requests are currently handled by {active_player}.";

        public string BotRespUserLevelTooLowCommand { get; set; } =
            "Sorry, only {userlevel} or higher can request songs using the command.";

        public string BotRespUserLevelTooLowReward { get; set; } =
            "Sorry, only {userlevel} or higher can request songs using the reward.";
    }

    public class TwitchCommands
    {
        public List<TwitchCommand> Commands { get; set; } = ConfigHandler.DefaultCommands;
    }

    public class BotCommandInfo
    {
        public string CommandName { get; set; }
        public string Trigger { get; set; }
    }

    public static class BotConfigExtensions
    {
        /// <summary>
        /// Returns a list of bot command names (the bool property name) that are enabled (true)
        /// along with their corresponding trigger (if one exists).
        /// </summary>
        public static IEnumerable<BotCommandInfo> GetAllBotCommands(BotConfig config, bool onlyEnabled = false)
        {
            Type type = typeof(BotConfig);

            // Get all public instance properties that are booleans and start with "BotCmd"
            IEnumerable<PropertyInfo> boolProperties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.PropertyType == typeof(bool) && p.Name.StartsWith("BotCmd"));

            foreach (PropertyInfo boolProp in boolProperties)
            {
                bool enabled = (bool)boolProp.GetValue(config);
                if (onlyEnabled)
                    if (!enabled)
                        continue;
                // Construct the expected trigger property name (e.g., BotCmdNext -> BotCmdNextTrigger)
                string triggerPropName = boolProp.Name + "Trigger";
                PropertyInfo triggerProp = type.GetProperty(triggerPropName);
                string triggerValue = triggerProp != null ? (string)triggerProp.GetValue(config) : null;
                if (triggerValue != null && triggerValue.Contains("!"))
                {
                    triggerValue = triggerValue.Replace("!", "");
                }

                yield return new BotCommandInfo
                {
                    CommandName = boolProp.Name,
                    Trigger = triggerValue
                };
            }
        }
    }

    public class AppConfig
    {
        public bool AddSrToPlaylist { get; set; }
        public bool AnnounceInChat { get; set; }
        public bool AppendSpaces { get; set; }
        public bool AppendSpacesSplitFiles { get; set; }
        public bool AutoClearQueue { get; set; }
        public bool Autostart { get; set; }
        public bool AutoStartWebServer { get; set; }
        /// <summary>Legacy bool from before <see cref="ReleaseChannel"/>. Kept so old YAML still deserializes.</summary>
        public bool BetaUpdates { get; set; }
        /// <summary>Null in configs written before release channels existed.</summary>
        public ReleaseChannel? ReleaseChannel { get; set; }
        public bool BlockAllExplicitSongs { get; set; }
        public bool BotOnlyWorkWhenLive { get; set; }
        public bool CustomPauseTextEnabled { get; set; }
        public bool DonationReminder { get; set; }
        public bool DownloadCanvas { get; set; }
        public bool DownloadCover { get; set; } = true;
        public bool KeepAlbumCover { get; set; } = false;
        public bool LimitSrToPlaylist { get; set; }
        public bool MsgLoggingEnabled { get; set; }
        public bool OpenQueueOnStartup { get; set; }

        /// <summary>
        /// When <see cref="OpenQueueOnStartup"/> is true, open the standalone queue window instead of the Queue page.
        /// </summary>
        public bool OpenQueuePopOutOnStartup { get; set; }

        /// <summary>When true, the detached queue window stays above other windows.</summary>
        public bool QueueWindowAlwaysOnTop { get; set; }
        public bool RewardGoalEnabled { get; set; }
        public bool SaveHistory { get; set; }
        public bool SplitOutput { get; set; }
        public bool SpotifyControlVisible { get; set; }
        public bool Systray { get; set; }
        public bool Telemetry { get; set; }
        public bool TwAutoConnect { get; set; } = true;
        public bool TwSrCommand { get; set; }
        public bool TwSrReward { get; set; }
        public bool TwSrUnlimitedSr { get; set; }
        public bool UpdateRequired { get; set; } = true;

        /// <summary>
        /// Sends the current song and the request queue to the Songify server. On unless the user opts out:
        /// <see cref="ConfigHandler.MigrateUploadOptOut"/> turns it on for new and existing installs.
        /// </summary>
        public bool Upload { get; set; }
        public bool UploadOptOutMigrated { get; set; }
        public bool WidgetSetupDone { get; set; }
        public bool UseDefaultBrowser { get; set; }
        public bool UseOwnApp { get; set; }
        public PauseOptions PauseOption { get; set; } = PauseOptions.Nothing;
        public int ChromeFetchRate { get; set; } = 1;
        public int FontSize { get; set; } = 22;
        public int FontsizeQueue { get; set; } = 12;
        public int LastShownMotdId { get; set; }
        public int MaxSongLength { get; set; } = 10;
        public PlayerType Player { get; internal set; }
        public int PosX { get; set; } = 100;
        public int PosY { get; set; } = 100;
        public int RewardGoalAmount { get; set; }
        public int SpaceCount { get; set; } = 10;
        public int TwitchFetchPort { get; set; } = 4004;
        public int TwitchRedirectPort { get; set; } = 4003;
        public int TwSrCooldown { get; set; } = 5;
        public int TwSrMaxReq { get; set; } = 3;
        public int TwSrMaxReqBroadcaster { get; set; } = 3;
        public int TwSrMaxReqEveryone { get; set; } = 3;
        public int TwSrMaxReqFollower { get; set; } = 3;
        public int TwSrMaxReqModerator { get; set; } = 3;
        public int TwSrMaxReqSubscriber { get; set; } = 3;
        public int TwSrMaxReqSubscriberT2 { get; set; } = 3;
        public int TwSrMaxReqSubscriberT3 { get; set; } = 3;
        public int TwSrMaxReqVip { get; set; } = 3;
        public int TwSrPerUserCooldown { get; set; } = 0;
        public int TwSrUserLevel { get; set; } = 1;
        public int WebServerPort { get; set; } = 65530;

        /// <summary>
        /// When true, WebSocket and HTTP API access require <see cref="WebServerPassword"/>
        /// (via ?password= on the URL, X-Songify-Password, Authorization: Bearer, or auth/command password).
        /// Off by default — localhost is treated as trusted unless the user opts in.
        /// </summary>
        public bool WebServerPasswordEnabled { get; set; }

        /// <summary>Shared secret for optional WebSocket command authentication.</summary>
        public string WebServerPassword { get; set; } = "";

        /// <summary>Post to Twitch chat when a WebSocket <c>queue_add</c> request was added.</summary>
        public bool WebSocketChatRequestAdded { get; set; }

        /// <summary>Post to Twitch chat why a WebSocket <c>queue_add</c> request was not added.</summary>
        public bool WebSocketChatRequestFailed { get; set; }

        /// <summary>Post the result of other WebSocket commands (skip, volume, …) to Twitch chat.</summary>
        public bool WebSocketChatCommands { get; set; }

        public List<RefundCondition> RefundConditons { get; set; } = [];

        /// <summary>
        /// True after empty refund lists have been filled with default failure conditions.
        /// Distinguishes "never configured" from "user turned every refund off".
        /// </summary>
        public bool RefundConditionsMigrated { get; set; }
        public List<int> QueueWindowColumns { get; set; } = [0, 1, 2, 3, 4];
        public List<int> ReadNotificationIds { get; set; } = [];
        public List<int> UserLevelsCommand { get; set; } = [0, 1, 2, 3];
        public List<int> UserLevelsReward { get; set; } = [0, 1, 2, 3];
        public List<int> UserLevelsExplicitSongs { get; set; } = [];
        public List<BlockedArtist> ArtistBlacklist { get; set; } = [];
        public List<string> TwRewardId { get; set; } = [];
        public List<string> TwRewardSkipId { get; set; } = [];
        public List<BlockedUser> UserBlacklist { get; set; } = [];
        public List<BlockedSong> SongBlacklist { get; set; } = [];
        public string BaseUrl { get; set; } = "https://songify.rocks";
        public string Color { get; set; } = "Blue";
        public string CustomPauseText { get; set; } = "";
        public string Directory { get; set; } = "";
        public string Language { get; set; } = "en";
        public string OutputString { get; set; } = "{artist} - {title} {extra}";
        public string OutputString2 { get; set; } = "{artist} - {title} {extra}";
        public string RequesterPrefix { get; set; } = "Requested by ";
        public string RewardGoalSong { get; set; } = "";
        public PlaylistSnapshot SpotifyPlaylistId { get; set; } = new();
        public string SpotifySongLimitPlaylist { get; set; } = "";
        public string Theme { get; set; } = "Dark";

        /// <summary>WPF-UI window backdrop: None, Auto, Mica, Acrylic, Tabbed.</summary>
        public string WindowBackdrop { get; set; } = "Mica";

        /// <summary>
        /// Extra UI zoom on top of Windows DPI (1.0 = 100%, 2.0 = 200%).
        /// Helps 1440p / 4K when the 900×500 layout is too small to read.
        /// </summary>
        public double UiScale { get; set; } = 1.0;

        /// <summary>
        /// When true, the main shell can be resized below its designed minimum size (900×500).
        /// This may break the UI layout.
        /// </summary>
        public bool OverruleShellMinWidth { get; set; }

        /// <summary>
        /// WPF-UI <c>NavigationView.PaneDisplayMode</c>: Left (Expanded), Top, Bottom.
        /// Empty / unknown / legacy values (LeftMinimal, LeftFluent) fall back to Left.
        /// </summary>
        public string NavigationPaneDisplayMode { get; set; } = "Left";

        /// <summary>Whether the left navigation pane is expanded. Default true for Expanded mode.</summary>
        public bool NavigationPaneOpen { get; set; } = true;

        public string TwRewardGoalRewardId { get; set; } = "";
        public string Uuid { get; set; } = "";
        public bool ShowUserLevelBadges { get; set; } = true;
        public List<int> UnlimitedSrUserlevelsReward { get; set; } = [];
        public List<int> UnlimitedSrUserlevelsCommand { get; set; } = [];
        /// <summary>User levels that skip the per-user SR command cooldown.</summary>
        public List<int> CooldownExemptUserlevels { get; set; } = [];
        /// <summary>Individual users (matched by Twitch user id, name as fallback) that skip the per-user SR command cooldown.</summary>
        public List<BlockedUser> CooldownExemptUsers { get; set; } = [];
        public bool HideSpotifyPremiumWarning { get; set; }
        public bool LongBadgeNames { get; set; }
        public bool AddSrtoPlaylistOnly { get; set; } = false;
        public string SongifyApiKey { get; set; } = "";
        public bool SkipOnlyNonSrSongs { get; set; } = false;
        public bool SrForBits { get; set; } = false;
        public int SpotifyFetchRate { get; set; } = 2;

        /// <summary>
        /// When true, Spotify now-playing fetch runs only while live on Twitch or Test Mode is on.
        /// Default is off: fetch continues while the stream is offline.
        /// </summary>
        public bool EnableSpotifyLiveGate { get; set; }

        /// <summary>
        /// Legacy inverted flag (true = always fetch). Kept for YAML read/write compatibility
        /// and mapped once by <see cref="ConfigHandler.MigrateSpotifyLiveGate"/>.
        /// </summary>
        public bool BypassSpotifyFetchGate { get; set; } = true;

        /// <summary>True after the one-time move from <see cref="BypassSpotifyFetchGate"/> to opt-in <see cref="EnableSpotifyLiveGate"/>.</summary>
        public bool SpotifyLiveGateMigrated { get; set; }

        /// <summary>
        /// When false, Windows toast popups for Spotify errors/rate limits are suppressed.
        /// The in-app persistent issue banner is unaffected.
        /// </summary>
        public bool ShowSpotifyToasts { get; set; } = true;

        /// <summary>When true, Songify hourly downloads <see cref="ArtistBlocklistSyncUrl"/> and merges artists into the blocklist.</summary>
        public bool ArtistBlocklistSyncEnabled { get; set; }

        /// <summary>Raw CSV URL used for hourly artist blocklist sync.</summary>
        public string ArtistBlocklistSyncUrl { get; set; } = "";

        /// <summary>CSV header name mapped to artist display name. Empty = auto-detect.</summary>
        public string ArtistBlocklistSyncNameColumn { get; set; } = "";

        /// <summary>CSV header name mapped to Spotify artist id. Empty or "(None)" = no id column.</summary>
        public string ArtistBlocklistSyncIdColumn { get; set; } = "";

        /// <summary>UTC ISO-8601 timestamp of the last successful sync.</summary>
        public string ArtistBlocklistSyncLastUtc { get; set; } = "";

        public bool DebugLogging { get; set; } = false;

        /// <summary>
        /// How many daily log files to keep per type (normal and DEBUG-). Older files are deleted.
        /// 0 = keep all (no pruning).
        /// </summary>
        public int LogFileRetentionCount { get; set; } = 5;

        public string YoutubeApiKey { get; set; }
        public TwitchPollSettings TwitchPollSettings { get; set; } = new();
        public List<string> TwRewardSkipPoll { get; set; } = [];
        public bool SharedChatEnabled { get; set; } = false;

        /// <summary>
        /// Legacy: known bots were ignored automatically. Kept so existing configs can be migrated onto
        /// <see cref="IgnoredChatUsers"/>. New logic ignores only that list.
        /// </summary>
        public bool IgnoreBotMessages { get; set; } = true;

        /// <summary>Twitch logins or display names (no @) whose <c>!</c> messages are always ignored, including the broadcaster.</summary>
        public List<string> IgnoredChatUsers { get; set; } = [];

        /// <summary>Hex accent (e.g. #0078D4). Empty = Windows system accent.</summary>
        public string AccentColor { get; set; } = "";

        /// <summary>Most recently used custom accent hex values, newest first. Max 7.</summary>
        public List<string> RecentAccentColors { get; set; } = [];
        public string SrForBitsKeyWord { get; set; }
        public SpotifyPersistentIssue SpotifyPersistentIssue { get; set; }
        public List<SpotifyPersistentIssue> SpotifyPersistentIssues { get; set; } = new();

        /// <summary>
        /// Empty = use OS current SMTC session; otherwise match SourceAppUserModelId from the Windows media session.
        /// </summary>
        public string WindowsMediaSessionAumid { get; set; } = "";

        public string WebUserAgent = "Songify Data Provider";
        public string YtmdToken;
        public int MinimumBitsForSR = 1;

        /// <summary>True after the first-launch setup wizard was finished or skipped.</summary>
        public bool SetupCompleted { get; set; }

        /// <summary>True when the Overview "Getting started" card was dismissed.</summary>
        public bool SetupChecklistDismissed { get; set; }

        /// <summary>True when the Home widget promo card was dismissed.</summary>
        public bool WidgetPromoDismissed { get; set; }

        /// <summary>Settings section tags (System, Spotify, TwitchSongRequest, …) pinned to the top of Settings.</summary>
        public List<string> PinnedSettingsSections { get; set; } = [];

        /// <summary>Settings sidebar groups (General, Music, Twitch, Network, Other) the user collapsed.</summary>
        public List<string> CollapsedSettingsGroups { get; set; } = [];

        /// <summary>Last completed guided-setup flow version. 0 = never shown.</summary>
        public int SetupWizardVersion { get; set; }

        public int MinimumMessagesBetweenAnnounces { get; set; } = 0;
        public bool ChatReminderEnabled { get; set; }
        public bool ChatReminderOnlyWhenLive { get; set; } = true;
        public string ChatReminderMessage { get; set; } = "Want to hear your favorite song? Request it with !ssr followed by the song name or a link.";
        public int ChatReminderIntervalMinutes { get; set; } = 30;

        /// <summary>Chat messages needed since the last reminder before the next one is sent. 0 = no minimum.</summary>
        public int ChatReminderMinimumMessages { get; set; } = 10;
    }

    public class BlockedSpotifyArtists
    {
        public List<BlockedArtist> Artists { get; set; } = [];
    }
}