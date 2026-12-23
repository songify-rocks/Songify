using System;
using Songify_Slim.Util.Songify.Twitch;
using Xunit;

namespace Songify.Tests;

public class ChatReminderScheduleTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);
    private readonly ChatReminderSchedule _schedule = new();

    private bool Check(double minute, int minimumMessages = 0, bool active = true)
        => _schedule.TryTake(TimeSpan.FromMinutes(minute), active, Interval, minimumMessages);

    private void Chat(int messages)
    {
        for (int i = 0; i < messages; i++)
            _schedule.CountMessage();
    }

    [Fact]
    public void Sends_once_per_interval()
    {
        Assert.False(Check(100));
        Assert.False(Check(109.9));
        Assert.True(Check(110));
        Assert.False(Check(110.1));
        Assert.True(Check(120));
    }

    [Fact]
    public void Quiet_chat_holds_the_reminder_until_enough_messages_arrive()
    {
        Check(0, 3);
        Chat(2);
        Assert.False(Check(10, 3));
        Assert.False(Check(60, 3));
        Chat(1);
        Assert.True(Check(61, 3));
    }

    [Fact]
    public void Enough_messages_do_not_shorten_the_interval()
    {
        Check(0, 3);
        Chat(50);
        Assert.False(Check(5, 3));
        Assert.True(Check(10, 3));
    }

    [Fact]
    public void Message_count_starts_over_after_a_reminder()
    {
        Check(0, 3);
        Chat(50);
        Assert.True(Check(10, 3));
        Assert.False(Check(20, 3));
    }

    [Fact]
    public void Going_offline_resets_time_and_messages()
    {
        Check(0, 3);
        Chat(5);
        Assert.False(Check(10, 3, active: false));
        Assert.False(Check(11, 3));
        Assert.False(Check(21, 3));
        Chat(3);
        Assert.True(Check(22, 3));
    }
}
