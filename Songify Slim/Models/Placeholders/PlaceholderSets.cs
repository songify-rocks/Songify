using System.Collections.Generic;
using System.Linq;
using Songify_Slim.Util.General;

namespace Songify_Slim.Models.Placeholders
{
    /// <summary>
    /// Which placeholders have a value in which message. The editor shows these, so change them together
    /// with the <see cref="PlaceholderContext"/> that TwitchHandler passes for the message.
    /// </summary>
    public static class PlaceholderSets
    {
        private static readonly string[] SongValues = ["song", "artist", "single_artist", "title", "url"];
        private static readonly string[] CommandValues = ["user", "req", "maxreq", "maxlength", "votes", "cd"];
        private static readonly string[] PlayingSongValues = [.. SongValues, "playlist_name", "playlist_url"];

        private static readonly string[] RequestSuccess =
            ["user", .. SongValues, "req", "pos", "ttp", "userreq", "maxreq", "maxlength"];

        private static readonly string[] RejectedSong = ["user", .. SongValues, "maxlength"];

        private static readonly Dictionary<Enums.CommandType, string[]> Commands = new()
        {
            [Enums.CommandType.SongRequest] = RequestSuccess,
            [Enums.CommandType.Song] = [.. CommandValues, .. PlayingSongValues],
            [Enums.CommandType.Next] = ["user", "song"],
            [Enums.CommandType.Skip] = CommandValues,
            [Enums.CommandType.Voteskip] = [.. CommandValues, .. PlayingSongValues],
            [Enums.CommandType.Remove] = ["user", "song", "artist", "single_artist", "title", "req"],
            [Enums.CommandType.Position] = ["user", "songs"],
            [Enums.CommandType.Queue] = ["user", "queue", "songs"],
            [Enums.CommandType.Songlike] = ["playlist", .. CommandValues, .. PlayingSongValues],
            [Enums.CommandType.Volume] = ["user", "vol"],
            [Enums.CommandType.Play] = CommandValues,
            [Enums.CommandType.Pause] = CommandValues,
            [Enums.CommandType.Commands] = ["user", "commands"],
            [Enums.CommandType.BanSong] = [.. CommandValues, .. PlayingSongValues],
            [Enums.CommandType.ToggleSr] = ["state", .. CommandValues],
            [Enums.CommandType.SkipPoll] = CommandValues,
            [Enums.CommandType.Playlist] = ["user", "playlist_name", "playlist_url"],
        };

        /// <summary>Keys are the ids in BotResponseCatalog.</summary>
        private static readonly Dictionary<string, string[]> Responses = new()
        {
            ["SongRequestSuccess"] = RequestSuccess,
            ["SongInQueue"] = [.. RejectedSong, "maxreq"],
            ["MaxSongs"] = ["user", "maxreq"],
            ["SongTooLong"] = RejectedSong,
            ["UserLevelTooLowCommand"] = ["user", "userlevel"],
            ["CommandDisabled"] = ["user", "cmd", "maxreq", "maxlength"],
            ["UserLevelTooLowReward"] = ["user", "userlevel"],
            ["ArtistBlocked"] = RejectedSong,
            ["SongBlocked"] = RejectedSong,
            ["ExplicitSongs"] = RejectedSong,
            ["CommandCooldown"] = ["user", "cd"],
            ["UserCooldown"] = ["user", "cd", "maxreq", "maxlength"],
            ["NoTrackFound"] = ["user"],
            ["Refund"] = ["user", "reason", "maxreq", "maxlength"],
            // Nothing sends these messages, so no placeholder has a value.
            ["NotInPlaylist"] = [],
            ["FetchError"] = [],
            ["NoSong"] = [],
        };

        /// <summary>Posted without a user.</summary>
        public static IReadOnlyList<string> ChatReminder { get; } =
            [.. PlayingSongValues, .. CommandValues.Where(name => name != "user")];

        /// <summary>Null when the command has no list yet.</summary>
        public static IReadOnlyList<string> ForCommand(Enums.CommandType command)
            => Commands.TryGetValue(command, out string[] names) ? names : null;

        /// <summary>Null when the response has no list yet, empty when the response is never sent.</summary>
        public static IReadOnlyList<string> ForResponse(string id)
            => Responses.TryGetValue(id, out string[] names) ? names : null;
    }
}
