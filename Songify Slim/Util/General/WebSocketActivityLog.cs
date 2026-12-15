using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Songify_Slim.Util.General
{
    /// <summary>The last WebSocket messages Songify received and how it answered. Kept in memory only.</summary>
    public static class WebSocketActivityLog
    {
        public sealed record Entry(DateTime Time, string Message, string Response, int Count);

        private const int MaxEntries = 100;
        private const int MaxMessageLength = 1000;

        private static readonly Regex PasswordValue = new(
            @"(password[""']?\s*:\s*)(""(?:\\.|[^""\\])*""?|'(?:\\.|[^'\\])*'?|[^,}\s]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly object Sync = new();
        private static readonly List<Entry> Entries = [];
        private static int _version;

        /// <summary>Changes whenever the log does, so the UI can skip redundant redraws.</summary>
        public static int Version
        {
            get { lock (Sync) return _version; }
        }

        public static void Add(string message, string response)
        {
            message = MaskPasswords(message ?? "").Trim();
            if (message.Length > MaxMessageLength)
                message = message.Substring(0, MaxMessageLength) + "…";
            response ??= "";

            lock (Sync)
            {
                _version++;

                // Integrations may repeat the same message every few seconds. Count those instead of flooding the log.
                Entry last = Entries.Count > 0 ? Entries[^1] : null;
                if (last != null && last.Message == message && last.Response == response)
                {
                    Entries[^1] = last with { Time = DateTime.Now, Count = last.Count + 1 };
                    return;
                }

                Entries.Add(new Entry(DateTime.Now, message, response, 1));
                if (Entries.Count > MaxEntries)
                    Entries.RemoveAt(0);
            }
        }

        public static void Clear()
        {
            lock (Sync)
            {
                Entries.Clear();
                _version++;
            }
        }

        public static IReadOnlyList<Entry> Snapshot()
        {
            lock (Sync)
                return Entries.ToArray();
        }

        internal static string MaskPasswords(string message) => PasswordValue.Replace(message, "$1\"***\"");
    }
}
