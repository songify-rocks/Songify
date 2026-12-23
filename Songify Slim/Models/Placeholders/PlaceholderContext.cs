using System.Linq;
using Songify_Slim.Models.Spotify;

namespace Songify_Slim.Models.Placeholders
{
    /// <summary>
    /// The values one bot message knows. Leave everything else null: <see cref="PlaceholderReplacer"/>
    /// removes known placeholders that have no value.
    /// </summary>
    public class PlaceholderContext
    {
        public string User { get; set; }
        public string Artist { get; set; }
        public string SingleArtist { get; set; }
        public string Title { get; set; }
        public string Song { get; set; }
        public string Url { get; set; }
        public string Uri { get; set; }

        /// <summary>Requester of the song. Text in {{ }} is only shown when this is set.</summary>
        public string Req { get; set; }

        public string MaxReq { get; set; }
        public string UserReq { get; set; }
        public string MaxLength { get; set; }
        public string ErrorMsg { get; set; }
        public string Votes { get; set; }
        public string PlaylistName { get; set; }
        public string PlaylistUrl { get; set; }

        /// <summary>Name of the playlist a liked song was added to.</summary>
        public string Playlist { get; set; }

        public string Cd { get; set; }
        public string Reason { get; set; }
        public string State { get; set; }
        public string Cmd { get; set; }
        public string Commands { get; set; }
        public string UserLevel { get; set; }
        public string Pos { get; set; }
        public string Ttp { get; set; }
        public string Queue { get; set; }

        /// <summary>The finished list that takes the place of a {songs}…{/songs} block.</summary>
        public string Songs { get; set; }

        public string Vol { get; set; }
        public string ActivePlayer { get; set; }
        public string RequestPlayer { get; set; }
        public string Source { get; set; }

        /// <summary>Fills the song and playlist values from a playing track.</summary>
        public PlaceholderContext(TrackInfo track = null)
        {
            if (track == null) return;
            Artist = track.FullArtists != null
                ? string.Join(", ", track.FullArtists.Select(artist => artist.Name))
                : track.Artists;
            // Without a real artist list the text can't be split safely ("Tyler, The Creator").
            SingleArtist = track.FullArtists?.FirstOrDefault()?.Name ?? track.Artists;
            Title = track.Title;
            Song = FormatSong(track.Artists, track.Title);
            Url = track.Url;
            Uri = track.SongId;
            PlaylistName = track.Playlist?.Name;
            PlaylistUrl = track.Playlist?.Url;
        }

        /// <summary>"Artist - Title", without a lone dash when one of them is missing.</summary>
        public static string FormatSong(string artist, string title)
            => string.Join(" - ", new[] { artist, title }.Where(part => !string.IsNullOrWhiteSpace(part)));
    }
}
