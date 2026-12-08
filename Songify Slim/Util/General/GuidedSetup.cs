using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Songify_Slim.Models.Twitch;
using Songify_Slim.Util.Configuration;
using Songify_Slim.Views;
using static Songify_Slim.Util.General.Enums;

namespace Songify_Slim.Util.General;

internal sealed record SetupChecklistItem(
    string Id, string Title, bool IsDone, bool IsRequired, string SettingsTab, string FocusElement = "");

/// <summary>First-launch wizard + Overview checklist state.</summary>
internal static class GuidedSetup
{
    public const int CurrentWizardVersion = 3;
    public const string WidgetGalleryUrl = "https://songify.rocks/widgets/";
    public const string WidgetGeneratorBaseUrl = "https://widget.songify.rocks/";

    public static bool ShouldShowWizard()
    {
        MigrateExistingUsersIfNeeded();
        return !Settings.SetupCompleted;
    }

    public static void MigrateExistingUsersIfNeeded()
    {
        if (Settings.SetupCompleted)
            return;

        if (!LooksLikeExistingInstall())
            return;

        Settings.SetupCompleted = true;
        Settings.SetupWizardVersion = CurrentWizardVersion;
    }

    public static bool LooksLikeExistingInstall() =>
        Settings.UseOwnApp ||
        !string.IsNullOrWhiteSpace(Settings.ClientId) ||
        !string.IsNullOrWhiteSpace(Settings.TwitchAccessToken) ||
        !string.IsNullOrWhiteSpace(Settings.SpotifyRefreshToken);

    public static void MarkCompleted()
    {
        Settings.UseOwnApp = true;
        Settings.SetupCompleted = true;
        Settings.SetupWizardVersion = CurrentWizardVersion;
    }

    public static string DefaultOutputFilePath()
    {
        if (string.IsNullOrEmpty(Settings.Directory))
            return Path.Combine(AppPaths.GetAppDirectory(), "Songify.txt");
        return Path.Combine(Settings.Directory, "Songify.txt");
    }

    public static bool IsOutputReady() =>
        !string.IsNullOrWhiteSpace(DefaultOutputFilePath());

    public static bool IsSongRequestsConfigured() =>
        Settings.TwSrReward || Settings.TwSrCommand;

    public static bool IsSongRequestRewardSelected() =>
        Settings.TwRewardId is { Count: > 0 };

    public static void SetSongRequestReward(string rewardId, bool selected)
    {
        if (string.IsNullOrWhiteSpace(rewardId))
            return;
        List<string> ids = [.. Settings.TwRewardId ?? []];
        if (selected)
        {
            if (!ids.Contains(rewardId))
                ids.Add(rewardId);
        }
        else
        {
            ids.Remove(rewardId);
        }

        Settings.TwRewardId = ids;
    }

    public static void SetRewardUserLevel(int level, bool allowed)
    {
        List<int> levels = [.. Settings.UserLevelsReward ?? []];
        if (allowed)
        {
            if (!levels.Contains(level))
                levels.Add(level);
        }
        else
        {
            levels.Remove(level);
        }

        Settings.UserLevelsReward = levels;
    }

    public static void ApplyQueueLimitToAllLevels(int limit)
    {
        if (limit < 1)
            limit = 1;
        Settings.TwSrMaxReqEveryone = limit;
        Settings.TwSrMaxReqFollower = limit;
        Settings.TwSrMaxReqVip = limit;
        Settings.TwSrMaxReqSubscriber = limit;
        Settings.TwSrMaxReqSubscriberT2 = limit;
        Settings.TwSrMaxReqSubscriberT3 = limit;
        Settings.TwSrMaxReqModerator = limit;
        Settings.TwSrMaxReqBroadcaster = limit;
    }

    public static bool IsWidgetConfigured() =>
        Settings.WidgetSetupDone || Settings.WidgetPromoDismissed;

    public static string WidgetGeneratorUrl() =>
        WidgetGeneratorBaseUrl + Settings.Uuid;

    public static string LocalWebServerUrl() =>
        $"http://localhost:{Settings.WebServerPort}";

    public static void ApplySongRequestChoices(bool channelPoints, bool commands)
    {
        Settings.TwSrReward = channelPoints;
        Settings.TwSrCommand = commands;

        TwitchCommand songRequestCmd = Settings.Commands?
            .FirstOrDefault(c => c.CommandType == CommandType.SongRequest);
        if (songRequestCmd == null)
            return;

        songRequestCmd.IsEnabled = commands;
        Settings.UpdateCommand(songRequestCmd);
    }

    /// <summary>The user explicitly chose a hosted widget, which needs the song upload.</summary>
    public static void EnableWidgetUpload()
    {
        MarkWidgetSetupDone();
        if (!Settings.Upload)
            Settings.Upload = true;
    }

    public static void MarkWidgetSetupDone()
    {
        if (!Settings.WidgetSetupDone)
            Settings.WidgetSetupDone = true;
    }

    public static void EnsureWebServerRunning()
    {
        Settings.AutoStartWebServer = true;
        if (!GlobalObjects.WebServer.Run)
            GlobalObjects.WebServer.StartWebServer(Settings.WebServerPort);
    }

    public static IReadOnlyList<SetupChecklistItem> GetChecklistItems()
    {
        bool spotifyPlayer = Settings.Player == PlayerType.Spotify;
        string Loc(string key, string fallback) =>
            Application.Current?.TryFindResource(key) as string ?? fallback;

        List<SetupChecklistItem> items = [];
        if (spotifyPlayer)
        {
            items.Add(new SetupChecklistItem(
                "spotify",
                Loc("setup_checklist_spotify", "Link Spotify"),
                AccountLinking.IsSpotifyLinked(),
                IsRequired: true,
                "Spotify"));
        }

        items.Add(new SetupChecklistItem(
            "twitch",
            Loc("setup_checklist_twitch", "Link Twitch (for song requests)"),
            AccountLinking.IsTwitchMainLinked(),
            IsRequired: false,
            "Twitch"));

        items.Add(new SetupChecklistItem(
            "token",
            Loc("setup_checklist_token", "Add Songify API token"),
            AccountLinking.HasSongifyApiToken(),
            IsRequired: true,
            "Config",
            "CardSongifyApiToken"));

        items.Add(new SetupChecklistItem(
            "requests",
            Loc("setup_checklist_requests", "Choose channel points or chat commands"),
            IsSongRequestsConfigured() || !AccountLinking.IsTwitchMainLinked(),
            IsRequired: false,
            Settings.TwSrReward ? "TwitchRewards" : "TwitchSongRequest"));

        items.Add(new SetupChecklistItem(
            "reward",
            Loc("setup_checklist_reward", "Pick a song request reward"),
            IsSongRequestRewardSelected() || !Settings.TwSrReward || !AccountLinking.IsTwitchMainLinked(),
            IsRequired: false,
            "TwitchRewards"));

        items.Add(new SetupChecklistItem(
            "output",
            Loc("setup_checklist_output", "Song output file (OBS)"),
            IsOutputReady(),
            IsRequired: false,
            "Output"));

        items.Add(new SetupChecklistItem(
            "widget",
            Loc("setup_checklist_widget", "Set up a stream widget"),
            Settings.WidgetSetupDone,
            IsRequired: false,
            "Output"));

        return items;
    }

    public static bool ShouldShowChecklist()
    {
        if (Settings.SetupChecklistDismissed)
            return false;

        foreach (SetupChecklistItem item in GetChecklistItems())
        {
            if (!item.IsDone && (item.IsRequired || item.Id is "twitch" or "token" or "requests" or "reward"))
                return true;
        }

        return false;
    }

    /// <returns><c>true</c> if the user asked to start the in-app orientation tour.</returns>
    public static Task<bool> ShowWizardAsync(Window owner)
    {
        Window existing = null;
        if (Application.Current != null)
        {
            foreach (Window window in Application.Current.Windows)
            {
                if (window is WindowSetupWizard found)
                {
                    existing = found;
                    break;
                }
            }
        }

        if (existing != null)
        {
            existing.Activate();
            return Task.FromResult(false);
        }

        WindowSetupWizard wizard = new()
        {
            Owner = owner ?? Application.Current?.MainWindow
        };
        wizard.ShowDialog();
        return Task.FromResult(wizard.StartTourRequested);
    }
}
