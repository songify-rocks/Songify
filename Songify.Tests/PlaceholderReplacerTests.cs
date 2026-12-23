using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Songify_Slim.Models.BotResponses;
using Songify_Slim.Models.Placeholders;
using Songify_Slim.Models.Spotify;
using Songify_Slim.Util.Configuration;
using Xunit;

namespace Songify.Tests;

public class PlaceholderReplacerTests
{
    private static string Render(string template, PlaceholderContext context = null)
        => PlaceholderReplacer.Render(template, context ?? new PlaceholderContext());

    [Fact]
    public void Known_placeholders_are_filled()
        => Assert.Equal("@Jan added A - T", Render("@{user} added {artist} - {title}",
            new PlaceholderContext { User = "Jan", Artist = "A", Title = "T" }));

    [Fact]
    public void Missing_values_disappear_with_their_at_sign_and_gap()
        => Assert.Equal("Now playing: T", Render("@{user} Now playing: {single_artist} {title}",
            new PlaceholderContext { Title = "T" }));

    [Fact]
    public void Unknown_placeholders_stay_as_typed()
        => Assert.Equal("@{usr} {artits} {Title}", Render("@{usr} {artits} {Title}"));

    [Theory]
    [InlineData("T {{requested by @{req}}}", "Jan", "T requested by @Jan")]
    [InlineData("T {{requested by @{req}}}", null, "T")]
    [InlineData("T {{by {req}!}} end", "Jan", "T by Jan! end")]
    [InlineData("T {{by {req}!}} end", "", "T end")]
    [InlineData("{{a {req}}} T {{b}}", "Jan", "a Jan T b")]
    public void Conditional_text_needs_a_requester(string template, string requester, string expected)
        => Assert.Equal(expected, Render(template, new PlaceholderContext { Req = requester }));

    [Fact]
    public void Inserted_values_are_not_replaced_again()
        => Assert.Equal("{user} {{x}} by Jan", Render("{title} by {user}",
            new PlaceholderContext { User = "Jan", Title = "{user} {{x}}" }));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Empty_templates_give_an_empty_message(string template)
        => Assert.Equal("", Render(template));

    [Fact]
    public void Song_list_replaces_its_block()
    {
        Assert.True(PlaceholderReplacer.TrySplitSongList("@{user} {songs}{pos} {song}{/songs} bye", out string outer, out string perSong));
        Assert.Equal("{pos} {song}", perSong);
        Assert.Equal("@Jan #1 A | #2 B bye", Render(outer, new PlaceholderContext { User = "Jan", Songs = "#1 A | #2 B" }));
    }

    [Theory]
    [InlineData("{queue}")]
    [InlineData("{songs}{pos}")]
    [InlineData("{/songs}{songs}")]
    [InlineData(null)]
    public void Song_list_needs_both_markers(string template)
        => Assert.False(PlaceholderReplacer.TrySplitSongList(template, out _, out _));

    [Fact]
    public void Track_context_keeps_commas_in_an_artist_name()
    {
        PlaceholderContext context = new(new TrackInfo { Artists = "Tyler, The Creator", Title = "EARFQUAKE" });
        Assert.Equal("Tyler, The Creator", context.SingleArtist);
        Assert.Equal("Tyler, The Creator - EARFQUAKE", context.Song);
    }

    [Fact]
    public void Song_without_artist_has_no_lone_dash()
        => Assert.Equal("Title", new PlaceholderContext(new TrackInfo { Artists = "", Title = "Title" }).Song);

    public static IEnumerable<object[]> DefaultMessages()
    {
        BotConfig config = new();
        IEnumerable<string> responses = typeof(BotConfig).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.PropertyType == typeof(string) && p.Name.StartsWith("BotResp"))
            .Select(p => (string)p.GetValue(config));
        IEnumerable<string> commands = ConfigHandler.DefaultCommands.SelectMany(c =>
            new[] { c.Response }.Concat(c.CustomProperties?.Values.OfType<string>() ?? []));

        return responses.Concat(commands)
            .Append(new AppConfig().ChatReminderMessage)
            .Where(m => !string.IsNullOrEmpty(m))
            .Distinct()
            .Select(m => new object[] { m });
    }

    /// <summary>Fails when a default message uses a placeholder that the replacer doesn't know.</summary>
    [Theory]
    [MemberData(nameof(DefaultMessages))]
    public void Default_messages_never_show_a_raw_placeholder(string template)
    {
        foreach (string requester in new[] { null, "Jan" })
        {
            string message = Render(template, new PlaceholderContext { Req = requester });
            Assert.DoesNotContain("{", message);
            Assert.DoesNotContain("}", message);
        }
    }

    public static IEnumerable<object[]> MessagesWithSets() =>
        ConfigHandler.DefaultCommands
            .Select(c => new object[] { c.CommandType.ToString(), c.Response, PlaceholderSets.ForCommand(c.CommandType) })
            .Concat(BotResponseCatalog.All
                .Select(r => new object[] { r.Id, r.DefaultText, PlaceholderSets.ForResponse(r.Id) }))
            .Append(["ChatReminder", new AppConfig().ChatReminderMessage, PlaceholderSets.ChatReminder]);

    /// <summary>Fails when a new command or response has no entry in PlaceholderSets.</summary>
    [Theory]
    [MemberData(nameof(MessagesWithSets))]
    public void Default_messages_only_use_supported_placeholders(string id, string template, IReadOnlyList<string> supported)
    {
        Assert.True(supported != null, $"{id} has no placeholder set");
        Assert.All(supported, name => Assert.True(PlaceholderReplacer.IsKnown(name), name));
        Assert.Equal(supported.Count, supported.Distinct().Count());

        if (supported.Count == 0)
            return; // never sent
        if (PlaceholderReplacer.TrySplitSongList(template, out string outer, out _))
            template = outer;
        foreach (Match match in Regex.Matches(template ?? "", @"\{([a-z_]+)\}"))
            Assert.Contains(match.Groups[1].Value, supported);
    }

    [Fact]
    public void Preview_hides_placeholders_the_message_does_not_support()
    {
        PlaceholderContext context = new() { User = "Jan", Song = "A - T", Req = "Bob" };
        Assert.Equal("Hi Jan {typo}",
            PlaceholderReplacer.RenderPreview("Hi {user} {song} {{by @{req}}} {typo}", context, ["user"]));
    }
}
