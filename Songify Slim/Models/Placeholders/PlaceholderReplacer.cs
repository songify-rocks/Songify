using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Songify_Slim.Models.Placeholders
{
    /// <summary>
    /// Fills the placeholders of every bot message. Known placeholders without a value are removed,
    /// unknown ones stay as typed so a typo is visible. Inserted values are never searched for
    /// placeholders again, so a song title can't trigger a replacement.
    /// </summary>
    public static class PlaceholderReplacer
    {
        /// <summary>Every placeholder a bot message can use. Add new ones here.</summary>
        private static readonly Dictionary<string, Func<PlaceholderContext, string>> Placeholders = new()
        {
            ["user"] = c => c.User,
            ["artist"] = c => c.Artist,
            ["single_artist"] = c => c.SingleArtist,
            ["title"] = c => c.Title,
            ["song"] = c => c.Song,
            ["url"] = c => c.Url,
            ["uri"] = c => c.Uri,
            ["req"] = c => c.Req,
            ["requester"] = c => c.Req,
            ["maxreq"] = c => c.MaxReq,
            ["userreq"] = c => c.UserReq,
            ["maxlength"] = c => c.MaxLength,
            ["errormsg"] = c => c.ErrorMsg,
            ["votes"] = c => c.Votes,
            ["playlist_name"] = c => c.PlaylistName,
            ["playlist_url"] = c => c.PlaylistUrl,
            ["playlist"] = c => c.Playlist,
            ["cd"] = c => c.Cd,
            ["reason"] = c => c.Reason,
            ["state"] = c => c.State,
            ["cmd"] = c => c.Cmd,
            ["commands"] = c => c.Commands,
            ["userlevel"] = c => c.UserLevel,
            ["pos"] = c => c.Pos,
            ["position"] = c => c.Pos,
            ["ttp"] = c => c.Ttp,
            ["queue"] = c => c.Queue,
            ["songs"] = c => c.Songs,
            ["/songs"] = _ => null,
            ["vol"] = c => c.Vol,
            ["active_player"] = c => c.ActivePlayer,
            ["request_player"] = c => c.RequestPlayer,
            ["source"] = c => c.Source,
            // Used by the output file formats. Has never had a value in chat.
            ["extra"] = _ => null,
        };

        // Either a {{ block }} or a single {placeholder} with an optional "@" in front.
        // (?!\}) lets a block end in a placeholder: {{requested by {req}}}
        private static readonly Regex Pattern = new(
            @"\{\{(?<block>.*?)\}\}(?!\})|(?<at>@?)\{(?<name>/?[a-z_]+)\}",
            RegexOptions.Compiled | RegexOptions.Singleline);

        private static readonly Regex SinglePlaceholder = new(@"@?\{(?<name>/?[a-z_]+)\}", RegexOptions.Compiled);

        private static readonly Regex RepeatedSpaces = new("[ ]{2,}", RegexOptions.Compiled);

        /// <summary>Fills a complete message and removes the gaps that empty placeholders leave.</summary>
        public static string Render(string template, PlaceholderContext context)
            => CollapseSpaces(Fill(template, context));

        /// <summary>Like chat would show the message when only the supported placeholders have a value.</summary>
        public static string RenderPreview(string template, PlaceholderContext context, IReadOnlyCollection<string> supported)
        {
            if (supported == null)
                return Render(template, context);

            if (!supported.Contains("req"))
                context.Req = null;
            string filtered = SinglePlaceholder.Replace(template ?? "", match =>
            {
                string name = match.Groups["name"].Value;
                return IsKnown(name) && !supported.Contains(name) ? "" : match.Value;
            });
            return Render(filtered, context);
        }

        public static bool IsKnown(string name) => Placeholders.ContainsKey(name);

        /// <summary>Fills a part of a message and keeps its spacing.</summary>
        public static string Fill(string template, PlaceholderContext context)
        {
            if (string.IsNullOrEmpty(template))
                return "";

            return Pattern.Replace(template, match =>
            {
                if (match.Groups["block"].Success)
                    return string.IsNullOrEmpty(context.Req) ? "" : Fill(match.Groups["block"].Value, context);

                if (!Placeholders.TryGetValue(match.Groups["name"].Value, out Func<PlaceholderContext, string> getValue))
                    return match.Value;

                string value = getValue(context);
                return string.IsNullOrEmpty(value) ? "" : match.Groups["at"].Value + value;
            });
        }

        public static string CollapseSpaces(string text)
            => RepeatedSpaces.Replace(text, " ").Trim();

        /// <summary>
        /// Cuts the per-song part out of a "{songs}…{/songs}" message. <paramref name="outer"/> keeps a
        /// {songs} placeholder where the finished list goes.
        /// </summary>
        public static bool TrySplitSongList(string template, out string outer, out string perSong)
        {
            const string open = "{songs}";
            const string close = "{/songs}";
            outer = template ?? "";
            perSong = "";

            int start = outer.IndexOf(open, StringComparison.Ordinal);
            int end = start < 0 ? -1 : outer.IndexOf(close, start, StringComparison.Ordinal);
            if (end < 0)
                return false;

            int contentStart = start + open.Length;
            perSong = outer.Substring(contentStart, end - contentStart);
            outer = outer.Remove(contentStart, end + close.Length - contentStart);
            return true;
        }
    }
}
