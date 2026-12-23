using System;
using System.Threading;
using Songify_Slim.Util.Configuration;
using Songify_Slim.Util.General;
using TwitchLib.EventSub.Core.SubscriptionTypes.Channel;

namespace Songify_Slim.Util.Songify.Twitch;

/// <summary>
/// Decides when the next reminder is due. Holds no settings and no clock, so the rules can be tested.
/// </summary>
internal sealed class ChatReminderSchedule
{
    private readonly object _sync = new();
    private TimeSpan? _waitingSince;
    private int _messages;

    public void CountMessage()
    {
        lock (_sync)
            _messages++;
    }

    /// <summary>
    /// True when the interval has passed and chat was active enough. Starts the next round when it returns true.
    /// While inactive the schedule is reset, so a full interval passes after enabling the reminder or going live.
    /// If only the messages are missing, the reminder stays pending until they arrive.
    /// </summary>
    public bool TryTake(TimeSpan now, bool active, TimeSpan interval, int minimumMessages)
    {
        lock (_sync)
        {
            if (!active || _waitingSince == null)
            {
                _waitingSince = active ? now : null;
                _messages = 0;
                return false;
            }

            if (now - _waitingSince.Value < interval || _messages < minimumMessages)
                return false;

            _waitingSince = now;
            _messages = 0;
            return true;
        }
    }
}

/// <summary>
/// Posts the user's reminder message in Twitch chat at a fixed interval, by default only while the stream is live.
/// </summary>
internal static class ChatReminder
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(10);
    private static readonly ChatReminderSchedule Schedule = new();
    private static readonly Timer CheckTimer = new(OnCheck);
    private static volatile string _lastSentMessage;

    public static void Start() => CheckTimer.Change(CheckInterval, CheckInterval);

    public static void Stop() => CheckTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    /// <summary>
    /// Counts a chat message towards the minimum. Messages from the bot account, ignored users and
    /// other channels in a shared chat say nothing about how active this chat is.
    /// </summary>
    public static void CountMessage(ChannelChatMessage message)
    {
        if (IsFromBotAccount(message) || TwitchChatIgnore.ShouldIgnore(message))
            return;

        if (message.SourceBroadcasterUserId != null &&
            message.SourceBroadcasterUserId != Settings.TwitchUser?.Id)
            return;

        Schedule.CountMessage();
    }

    /// <summary>
    /// True for our own reminder coming back from chat. A reminder that starts with "!sr" must not
    /// be handled as a song request.
    /// </summary>
    public static bool IsOwnReminder(ChannelChatMessage message)
        => _lastSentMessage != null &&
           IsFromBotAccount(message) &&
           string.Equals(message.Message.Text.Trim(), _lastSentMessage, StringComparison.Ordinal);

    private static bool IsFromBotAccount(ChannelChatMessage message)
        => message.ChatterUserId == Settings.TwitchChatAccount?.Id;

    private static async void OnCheck(object state)
    {
        try
        {
            string message = Settings.ChatReminderMessage.Trim();
            bool active = Settings.ChatReminderEnabled &&
                          message.Length > 0 &&
                          (Settings.IsLive || !Settings.ChatReminderOnlyWhenLive) &&
                          TwitchHandler.TwitchApi != null &&
                          !string.IsNullOrEmpty(Settings.TwitchChatAccount?.Token);

            if (!Schedule.TryTake(
                    TimeSpan.FromMilliseconds(Environment.TickCount64),
                    active,
                    TimeSpan.FromMinutes(Settings.ChatReminderIntervalMinutes),
                    Settings.ChatReminderMinimumMessages))
                return;

            message = TwitchHandler.RenderChatReminder(message);
            if (message.Length == 0)
                return;

            _lastSentMessage = message;
            await TwitchHandler.SendChatMessage(message);
        }
        catch (Exception e)
        {
            Logger.Error(LogSource.Twitch, "Failed to send the chat reminder", e);
        }
    }
}
