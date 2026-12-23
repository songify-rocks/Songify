using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Songify_Slim.Util.General;
using Wpf.Ui.Controls;
using Button = Wpf.Ui.Controls.Button;
using TextBlock = System.Windows.Controls.TextBlock;

namespace Songify_Slim.Views
{
    /// <summary>
    /// Interaction logic for Window_ResponseParams.xaml
    /// </summary>
    public partial class Window_ResponseParams
    {
        private sealed class ResponseParamEntry
        {
            /// <summary>Placeholder that must work in the message for this entry to be shown.</summary>
            public string Name { get; }
            public string Key { get; }
            public string Description { get; }
            public string Keywords { get; }

            public ResponseParamEntry(string name, string description, string keywords, string key = null)
            {
                Name = name;
                Key = key ?? $"{{{name}}}";
                Description = description;
                Keywords = keywords ?? "";
            }
        }

        private List<ResponseParamEntry> _responseParamEntries = new List<ResponseParamEntry>();

        private Window _dockOwner;
        private HwndSource _source;
        private bool _docking;

        public Window_ResponseParams()
        {
            InitializeComponent();
            ThemeHandler.ApplyTheme();
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            PlaceholderHelp.Changed -= RefreshMessage;
            PlaceholderHelp.Changed += RefreshMessage;
            DockToOwner(Owner);
            LoadItems();
        }

        private void Window_Closed(object sender, EventArgs e)
        {
            Undock();
            PlaceholderHelp.Changed -= RefreshMessage;
        }

        private void BtnShowAll_OnClick(object sender, RoutedEventArgs e) => PlaceholderHelp.ShowAll();

        /// <summary>Shows which message the list is for, then rebuilds the list.</summary>
        private void RefreshMessage()
        {
            bool filtered = PlaceholderHelp.Supported != null;
            PnlMessage.Visibility = filtered ? Visibility.Visible : Visibility.Collapsed;
            if (filtered)
                TxtMessageName.Text = string.Format(Text("window_responseparams_for", "Parameters for: {0}"), PlaceholderHelp.MessageName);

            TxtHint.Text = filtered && PlaceholderHelp.Supported.Count == 0
                ? Text("window_responseparams_not_sent", "Songify does not send this message at the moment.")
                : Text("window_responseparams_hint_click_to_copy", "Click a parameter to copy it.");

            RefreshParamList();
        }

        private static string Text(string key, string fallback) =>
            Application.Current.TryFindResource(key) as string ?? fallback;

        private void TxtSearch_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            RefreshParamList();
        }

        public void LoadItems()
        {
            _responseParamEntries =
            [
                new ResponseParamEntry("user",
                    Application.Current.TryFindResource("param_user_description") as string ??
                    "The user who triggered the command or channel reward",
                    "user chatter username name mention who command reward trigger"),

                new ResponseParamEntry("cmd",
                    Application.Current.TryFindResource("param_cmd_description") as string ??
                    "The chat command token the user sent (first word of the message)",
                    "command trigger token disabled"),

                new ResponseParamEntry("req",
                    Application.Current.TryFindResource("param_requester_description") as string ??
                    "The requester of the current song",
                    "requester current song now playing attribution"),

                new ResponseParamEntry("req",
                    Application.Current.TryFindResource("param_conditional_text_description") as string ??
                    "The text inside of '{{' and '}}' will only be posted if the current song is a song request",
                    "conditional optional braces song request only if", "{{ }}"),

                new ResponseParamEntry("artist",
                    Application.Current.TryFindResource("param_artist_description") as string ??
                    "Artists for the current song or song request",
                    "artist artists band musicians performers"),

                new ResponseParamEntry("single_artist",
                    Application.Current.TryFindResource("param_single_artist_description") as string ??
                    "Main artist for the current song or song request",
                    "single artist main first primary"),

                new ResponseParamEntry("title",
                    Application.Current.TryFindResource("param_title_description") as string ??
                    "Title of the current song or song request",
                    "title name track song"),

                new ResponseParamEntry("pos",
                    Application.Current.TryFindResource("param_position_description") as string ??
                    "Position of the song in the queue",
                    "pos position queue place number"),

                new ResponseParamEntry("playlist",
                    Application.Current.TryFindResource("param_playlist_description") as string ??
                    "Name of the playlist the song was added to",
                    "playlist songlike like added"),

                new ResponseParamEntry("state",
                    Application.Current.TryFindResource("param_state_description") as string ??
                    "Whether song requests are now enabled or disabled",
                    "state enabled disabled toggle"),

                new ResponseParamEntry("vol",
                    Application.Current.TryFindResource("param_volume_description") as string ??
                    "Volume in percent",
                    "volume vol loudness percent"),

                new ResponseParamEntry("errormsg",
                    Application.Current.TryFindResource("param_error_message_description") as string ??
                    "Error message if an error occurs",
                    "error fail exception message problem"),

                new ResponseParamEntry("maxlength",
                    Application.Current.TryFindResource("param_max_length_description") as string ??
                    "Max song length in minutes",
                    "max length duration minutes limit song length"),

                new ResponseParamEntry("maxreq",
                    Application.Current.TryFindResource("param_max_requests_description") as string ??
                    "Max requests per user",
                    "max requests limit per user cap queue quota songs"),

                new ResponseParamEntry("userreq",
                    Application.Current.TryFindResource("param_user_requests_description") as string ??
                    "This user's current number of songs in the request queue",
                    "user requests count how many queue songs yours"),

                new ResponseParamEntry("song",
                    Application.Current.TryFindResource("param_song_format_description") as string ??
                    "{Artist} - {Title}",
                    "song format artist title dash combined"),

                new ResponseParamEntry("playlist_name",
                    Application.Current.TryFindResource("param_playlist_name_description") as string ??
                    "Name of the playlist",
                    "playlist name title collection"),

                new ResponseParamEntry("playlist_url",
                    Application.Current.TryFindResource("param_playlist_url_description") as string ??
                    "URL of the playlist",
                    "playlist url link web address"),

                new ResponseParamEntry("songs",
                    Application.Current.TryFindResource("param_song_list_description") as string ??
                    "For !pos command only, creates a list of songs that user has in the queue with their position",
                    "pos position list songs queue order !pos", "{songs}{pos} {song}{/songs}"),

                new ResponseParamEntry("votes",
                    Application.Current.TryFindResource("param_votes_description") as string ??
                    "Number of votes for voteskip votes/total",
                    "votes voteskip skip poll tally"),

                new ResponseParamEntry("cd",
                    Application.Current.TryFindResource("param_cooldown_description") as string ??
                    "The cooldown of in seconds (for global cd and user cd)",
                    "cooldown cd timer wait seconds delay"),

                new ResponseParamEntry("url",
                    Application.Current.TryFindResource("param_url_description") as string ?? "Spotify song URL",
                    "url link spotify http uri"),

                new ResponseParamEntry("queue",
                    Application.Current.TryFindResource("param_queue_description") as string ??
                    "Next 5 songs in the queue",
                    "queue upcoming next songs list"),

                new ResponseParamEntry("commands",
                    Application.Current.TryFindResource("param_commands_description") as string ??
                    "List of all active commands",
                    "commands list help triggers"),

                new ResponseParamEntry("userlevel",
                    Application.Current.TryFindResource("param_userlevel_description") as string ??
                    "The users userlevel (Folower, Subscriber etc)",
                    "userlevel role moderator subscriber follower vip broadcaster"),

                new ResponseParamEntry("ttp",
                    Application.Current.TryFindResource("param_time_to_play_description") as string ??
                    "The time in mm:ss when the song request will play.",
                    "ttp time play wait estimate eta mm:ss"),

                new ResponseParamEntry("reason",
                    Application.Current.TryFindResource("param_refund_reason_description") as string ??
                    "The reason why the reward got refunded.",
                    "reason refund channel points reward cancelled")

            ];

            RefreshMessage();
        }

        private void RefreshParamList()
        {
            string filter = TxtSearch?.Text ?? "";
            PnlParams.Children.Clear();

            foreach (ResponseParamEntry entry in _responseParamEntries)
            {
                if (PlaceholderHelp.Supported?.Contains(entry.Name) == false)
                    continue;
                if (!MatchesFilter(filter, entry))
                    continue;

                PnlParams.Children.Add(CreateParamCard(entry));
            }
        }

        private static bool MatchesFilter(string filter, ResponseParamEntry entry)
        {
            if (string.IsNullOrWhiteSpace(filter))
                return true;

            string haystack = $"{entry.Key} {entry.Description} {entry.Keywords}".ToLowerInvariant();
            foreach (string token in filter.ToLowerInvariant().Split([' '], StringSplitOptions.RemoveEmptyEntries))
            {
                if (!haystack.Contains(token))
                    return false;
            }

            return true;
        }

        private UIElement CreateParamCard(ResponseParamEntry entry)
        {
            var keyBlock = new TextBlock
            {
                Text = entry.Key,
                FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = TryBrush("AccentTextFillColorPrimaryBrush") ?? Brushes.DodgerBlue
            };

            var copyBtn = new Button
            {
                Content = keyBlock,
                Appearance = ControlAppearance.Secondary,
                Padding = new Thickness(10, 4, 10, 4),
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 8, 0)
            };
            copyBtn.Click += BtnOnClick;

            var copiedHint = new TextBlock
            {
                Text = "",
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12,
                Opacity = 0,
                Foreground = TryBrush("TextFillColorSecondaryBrush") ?? Brushes.Gray
            };

            var header = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 0, 0, 6),
                Children = { copyBtn, copiedHint }
            };

            var description = new TextBlock
            {
                Text = entry.Description,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = TryBrush("TextFillColorSecondaryBrush") ?? Brushes.Gray
            };

            var body = new StackPanel
            {
                Children = { header, description }
            };

            return new Border
            {
                Margin = new Thickness(0, 0, 0, 8),
                Padding = new Thickness(12, 10, 12, 10),
                CornerRadius = new CornerRadius(8),
                Background = TryBrush("CardBackgroundFillColorDefaultBrush")
                              ?? TryBrush("ControlFillColorDefaultBrush")
                              ?? Brushes.Transparent,
                BorderBrush = TryBrush("CardStrokeColorDefaultBrush")
                              ?? TryBrush("ControlStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
                Child = body
            };
        }

        private static Brush TryBrush(string key) =>
            Application.Current?.TryFindResource(key) as Brush;

        private async void BtnOnClick(object sender, RoutedEventArgs e)
        {
            if (sender is not System.Windows.Controls.Button button) return;

            string keyText = button.Content switch
            {
                TextBlock tbx => tbx.Text,
                _ => button.Content?.ToString() ?? ""
            };

            if (!string.IsNullOrEmpty(keyText))
                Clipboard.SetDataObject(keyText);

            if (button.Parent is not StackPanel pnl) return;

            foreach (UIElement pnlChild in pnl.Children)
            {
                if (pnlChild is not TextBlock tb) continue;

                tb.Opacity = 0;
                tb.Text = Application.Current.TryFindResource("common_copied") as string ?? "Copied";
                tb.Text += "!";

                for (int i = 0; i < 5; i++)
                {
                    tb.Opacity += 0.2;
                    await Task.Delay(10);
                }
                tb.Opacity = 1;

                await Task.Delay(2000);

                for (int i = 0; i < 5; i++)
                {
                    tb.Opacity -= 0.2;
                    await Task.Delay(10);
                }
                tb.Opacity = 0;
                tb.Text = "";
            }
        }

        /// <summary>Docks this window to the left edge of its owner until it is closed.</summary>
        private void DockToOwner(Window owner)
        {
            Undock();
            if (owner == null)
                return;

            _dockOwner = owner;
            owner.LocationChanged += Owner_LocationChanged;
            owner.SizeChanged += Owner_SizeChanged;
            owner.StateChanged += Owner_LocationChanged;
            SizeChanged += Window_SizeChanged;
            _source = PresentationSource.FromVisual(this) as HwndSource;
            _source?.AddHook(BlockDragging);
            MoveNextToOwner();
        }

        private void Undock()
        {
            if (_dockOwner == null)
                return;

            _dockOwner.LocationChanged -= Owner_LocationChanged;
            _dockOwner.SizeChanged -= Owner_SizeChanged;
            _dockOwner.StateChanged -= Owner_LocationChanged;
            SizeChanged -= Window_SizeChanged;
            _source?.RemoveHook(BlockDragging);
            _source = null;
            _dockOwner = null;
        }

        private void Owner_LocationChanged(object sender, EventArgs e) => MoveNextToOwner();

        private void Window_SizeChanged(object sender, SizeChangedEventArgs e) => MoveNextToOwner();

        private void Owner_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            // Keep matching heights equal, but leave a height the user chose alone.
            if (_dockOwner.WindowState == WindowState.Normal && Math.Abs(Height - e.PreviousSize.Height) < 1)
                Height = e.NewSize.Height;
            MoveNextToOwner();
        }

        private void MoveNextToOwner()
        {
            // A maximized or minimized owner reports a position that is not the visible one.
            if (_dockOwner == null || _dockOwner.WindowState != WindowState.Normal)
                return;

            double left = _dockOwner.Left - ActualWidth;
            // Beyond the leftmost screen the window could not be seen or reached.
            if (left < SystemParameters.VirtualScreenLeft)
                left = _dockOwner.Left + _dockOwner.ActualWidth;

            _docking = true;
            try
            {
                Left = left;
                Top = _dockOwner.Top;
            }
            finally
            {
                _docking = false;
            }
        }

        /// <summary>Ignores every move that does not come from <see cref="MoveNextToOwner"/>.</summary>
        private IntPtr BlockDragging(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int wmWindowPosChanging = 0x0046;
            const int swpNoMove = 0x0002;

            if (msg == wmWindowPosChanging && !_docking && _dockOwner?.WindowState == WindowState.Normal)
            {
                WindowPos position = Marshal.PtrToStructure<WindowPos>(lParam);
                position.Flags |= swpNoMove;
                Marshal.StructureToPtr(position, lParam, false);
            }

            return IntPtr.Zero;
        }

        /// <summary>Win32 WINDOWPOS.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct WindowPos
        {
            public IntPtr Hwnd;
            public IntPtr HwndInsertAfter;
            public int X;
            public int Y;
            public int Width;
            public int Height;
            public int Flags;
        }
    }
}
