using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Songify_Slim.Util.Configuration;
using Songify_Slim.Util.UI;
using Wpf.Ui.Controls;
using Button = Wpf.Ui.Controls.Button;
using TextBlock = System.Windows.Controls.TextBlock;

namespace Songify_Slim.Views.WPFUI.Pages;

public partial class SettingsPage : Page
{
    private sealed record NavGroup(string SectionId, string HeaderResourceKey, SymbolRegular? FluentSymbol, string? BrandGeometryKey, string[] Tags);

    /// <summary>One searchable label inside a settings tab.</summary>
    private sealed record SearchEntry(string Text, string TabTag, FrameworkElement Target);

    /// <summary>Modern IA: General → Music → Twitch → Chat → Network.</summary>
    private static readonly NavGroup[] NavGroups =
    [
        new("General", "window_settings_nav_general", SymbolRegular.Settings24, null, ["System", "Appearance", "Output", "Config"]),
        new("Music", "window_settings_nav_music", SymbolRegular.MusicNote224, null, ["Spotify", "Youtube"]),
        new("Twitch", "menu_twitch", null, AppIcons.Twitch,
            ["Twitch", "TwitchSongRequest", "TwitchRewards", "TwitchPolls"]),
        new("Chat", "window_settings_nav_chat", SymbolRegular.Chat24, null,
            ["TwitchCommands", "TwitchResponses", "ChatAnnouncements", "ChatFiltering"]),
        new("Network", "window_settings_nav_network", SymbolRegular.Server24, null, ["WebServer", "Proxy"])
    ];

    /// <summary>Tag used by <see cref="SelectTab"/> / <see cref="GetSelectedTabTag"/> for the overview.</summary>
    internal const string OverviewTag = "Overview";

    /// <summary>ListBoxItem.Tag of the Overview nav entry (tabs use their TabItem, headers a section id).</summary>
    private static readonly object OverviewMarker = new();

    private const int MaxSearchResults = 40;
    private const double MinTileWidth = 190;

    private static readonly IValueConverter UppercaseConverter = new ToUpperConverter();
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    private readonly List<UniformGrid> _tileGrids = [];
    private readonly Dictionary<string, List<ListBoxItem>> _groupItems = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RotateTransform> _groupChevrons = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, TabItem> _tabsByTag = new(StringComparer.OrdinalIgnoreCase);
    private List<SearchEntry> _searchIndex;
    private bool _navBuilt;
    private bool _suppressNavSelection;
    private bool _suppressSearchRestore;
    private bool _overviewBeforeSearch = true;

    internal static SettingsPage Instance { get; private set; }

    public SettingsPage() => InitializeComponent();

    private void SettingsPage_OnLoaded(object sender, RoutedEventArgs e)
    {
        Instance = this;
        EnsureNavBuilt();
        SearchBox.PlaceholderText = L("window_settings_search_placeholder", "Search settings");
        OverviewView.SizeChanged -= OverviewView_OnSizeChanged;
        OverviewView.SizeChanged += OverviewView_OnSizeChanged;
    }

    #region Public navigation API

    /// <summary>
    /// Selects the first tab in the named top-level section (General / Music / Twitch / Chat / Network).
    /// </summary>
    public void SelectSection(string section)
    {
        EnsureNavBuilt();
        if (string.IsNullOrWhiteSpace(section) || NavList == null)
            return;

        NavGroup group = NavGroups.FirstOrDefault(g =>
            string.Equals(g.SectionId, section, StringComparison.OrdinalIgnoreCase));
        string firstTag = group?.Tags.FirstOrDefault(t => _tabsByTag.ContainsKey(t));
        if (firstTag != null)
            SelectTab(firstTag);
    }

    /// <summary>Selects a settings tab by Tag (Spotify, Twitch, Output, …, or Overview) and keeps the left nav in sync.</summary>
    public void SelectTab(string tabTag, string elementName = null)
    {
        EnsureNavBuilt();
        if (string.IsNullOrWhiteSpace(tabTag) || NavList == null)
            return;

        ClearSearchSilently();

        if (string.Equals(tabTag, OverviewTag, StringComparison.OrdinalIgnoreCase))
        {
            ShowOverview();
            return;
        }

        SelectNavItemForTag(tabTag);
        ShowPanel();
        Panel?.SelectTab(tabTag, elementName);
    }

    internal string GetSelectedTabTag()
    {
        if (OverviewView.Visibility == Visibility.Visible ||
            (SearchView.Visibility == Visibility.Visible && _overviewBeforeSearch))
            return OverviewTag;
        if (NavList?.SelectedItem is ListBoxItem { Tag: TabItem tab })
            return tab.Tag?.ToString();
        return Panel?.TabCtrl?.SelectedItem is TabItem selected ? selected.Tag?.ToString() : null;
    }

    #endregion

    #region Views

    private void ShowOverview()
    {
        BuildOverview();
        Panel.Visibility = Visibility.Collapsed;
        SearchView.Visibility = Visibility.Collapsed;
        OverviewView.Visibility = Visibility.Visible;
        OverviewView.ScrollToTop();
        SelectNavItem(item => ReferenceEquals(item.Tag, OverviewMarker));
    }

    private void ShowPanel()
    {
        OverviewView.Visibility = Visibility.Collapsed;
        SearchView.Visibility = Visibility.Collapsed;
        Panel.Visibility = Visibility.Visible;
    }

    private void ShowSearch()
    {
        if (SearchView.Visibility != Visibility.Visible)
            _overviewBeforeSearch = OverviewView.Visibility == Visibility.Visible;

        Panel.Visibility = Visibility.Collapsed;
        OverviewView.Visibility = Visibility.Collapsed;
        SearchView.Visibility = Visibility.Visible;
    }

    private void GoToTab(string tag)
    {
        ClearSearchSilently();
        SelectNavItemForTag(tag);
        ShowPanel();
        if (_tabsByTag.TryGetValue(tag, out TabItem tab))
            Panel.TabCtrl.SelectedItem = tab;
    }

    #endregion

    #region Sidebar

    private void EnsureNavBuilt()
    {
        if (_navBuilt || Panel?.TabCtrl == null)
            return;

        // Content-only host: left nav drives selection; hide the built-in tab strip.
        var contentFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        contentFactory.SetBinding(
            ContentPresenter.ContentProperty,
            new Binding(nameof(TabControl.SelectedContent))
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent)
            });
        Panel.TabCtrl.Template = new ControlTemplate(typeof(TabControl)) { VisualTree = contentFactory };

        _tabsByTag = Panel.TabCtrl.Items.OfType<TabItem>()
            .Where(t => t.Tag != null)
            .ToDictionary(t => t.Tag.ToString()!, t => t, StringComparer.OrdinalIgnoreCase);

        _navBuilt = true;
        BuildNav();
        ShowOverview();
    }

    /// <summary>(Re)builds the sidebar: Overview, Pinned, then the fixed groups. Keeps the current selection.</summary>
    private void BuildNav()
    {
        object selectedTag = (NavList.SelectedItem as ListBoxItem)?.Tag;
        List<string> pinned = GetPinnedTags();

        _suppressNavSelection = true;
        try
        {
            NavList.Items.Clear();
            _groupItems.Clear();
            _groupChevrons.Clear();
            NavList.Items.Add(CreateOverviewNavItem());

            HashSet<string> placed = new(StringComparer.OrdinalIgnoreCase);
            foreach (NavGroup group in NavGroups)
            {
                NavList.Items.Add(CreateGroupHeader(group.SectionId, group.HeaderResourceKey, group.SectionId, group.FluentSymbol, group.BrandGeometryKey));
                foreach (string tag in group.Tags)
                {
                    if (!_tabsByTag.TryGetValue(tag, out TabItem tab))
                        continue;
                    AddGroupItem(group.SectionId, CreateNavItem(tab, pinned.Contains(tag, StringComparer.OrdinalIgnoreCase)));
                    placed.Add(tag);
                }
            }

            // Any unexpected tabs still show (sorted) under "Other"
            List<TabItem> leftovers = GetLeftoverTabs(placed);
            if (leftovers.Count > 0)
            {
                NavList.Items.Add(CreateGroupHeader("Other", "window_settings_nav_other", "Other", SymbolRegular.MoreHorizontal24, null));
                foreach (TabItem tab in leftovers)
                    AddGroupItem("Other", CreateNavItem(tab, pinned.Contains(tab.Tag.ToString(), StringComparer.OrdinalIgnoreCase)));
            }

            HashSet<string> collapsed = new(Settings.CollapsedSettingsGroups, StringComparer.OrdinalIgnoreCase);
            foreach (string groupId in _groupItems.Keys)
                ApplyGroupState(groupId, expanded: !collapsed.Contains(groupId));

            ListBoxItem restore = NavList.Items.OfType<ListBoxItem>()
                .FirstOrDefault(i => selectedTag != null && ReferenceEquals(i.Tag, selectedTag));
            NavList.SelectedItem = restore;
        }
        finally
        {
            _suppressNavSelection = false;
        }
    }

    private List<TabItem> GetLeftoverTabs(HashSet<string> placed) =>
        _tabsByTag
            .Where(kv => !placed.Contains(kv.Key))
            .OrderBy(kv => kv.Value.Header?.ToString() ?? kv.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(kv => kv.Value)
            .ToList();

    private void SelectNavItemForTag(string tag)
    {
        if (!_tabsByTag.TryGetValue(tag, out TabItem tab))
            return;

        // Opening a section (search, pinned tile, deep link) always reveals it in the sidebar.
        foreach (KeyValuePair<string, List<ListBoxItem>> group in _groupItems)
        {
            if (group.Value.Any(i => ReferenceEquals(i.Tag, tab)))
                SetGroupExpanded(group.Key, true);
        }

        SelectNavItem(item => ReferenceEquals(item.Tag, tab));
    }

    #region Collapsible groups

    private void AddGroupItem(string groupId, ListBoxItem item)
    {
        if (!_groupItems.TryGetValue(groupId, out List<ListBoxItem> items))
            _groupItems[groupId] = items = [];
        items.Add(item);
        NavList.Items.Add(item);
    }

    private void ToggleGroup(string groupId)
    {
        bool expanded = _groupItems.TryGetValue(groupId, out List<ListBoxItem> items) &&
                        items.Any(i => i.Visibility == Visibility.Visible);
        SetGroupExpanded(groupId, !expanded);
    }

    /// <summary>Shows or hides a group's sections and remembers the state.</summary>
    private void SetGroupExpanded(string groupId, bool expanded)
    {
        List<string> collapsed = Settings.CollapsedSettingsGroups;
        bool isCollapsed = collapsed.Contains(groupId, StringComparer.OrdinalIgnoreCase);
        if (isCollapsed == !expanded)
        {
            ApplyGroupState(groupId, expanded);
            return;
        }

        if (expanded)
            collapsed.RemoveAll(g => string.Equals(g, groupId, StringComparison.OrdinalIgnoreCase));
        else
            collapsed.Add(groupId);
        Settings.CollapsedSettingsGroups = collapsed;

        ApplyGroupState(groupId, expanded);
    }

    private void ApplyGroupState(string groupId, bool expanded)
    {
        if (_groupItems.TryGetValue(groupId, out List<ListBoxItem> items))
        {
            foreach (ListBoxItem item in items)
                item.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        }

        if (_groupChevrons.TryGetValue(groupId, out RotateTransform rotation))
            rotation.Angle = expanded ? 0 : -90;
    }

    #endregion

    private void SelectNavItem(Func<ListBoxItem, bool> predicate)
    {
        ListBoxItem target = NavList.Items.OfType<ListBoxItem>().FirstOrDefault(predicate);
        if (target == null || ReferenceEquals(NavList.SelectedItem, target))
            return;

        _suppressNavSelection = true;
        try
        {
            NavList.SelectedItem = target;
        }
        finally
        {
            _suppressNavSelection = false;
        }
    }

    private void NavList_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressNavSelection || NavList.SelectedItem is not ListBoxItem item)
            return;

        if (ReferenceEquals(item.Tag, OverviewMarker))
        {
            ClearSearchSilently();
            ShowOverview();
            return;
        }

        // Group headers are not selectable destinations
        if (item.Tag is not TabItem tab)
        {
            if (e.RemovedItems.Count > 0 && e.RemovedItems[0] is ListBoxItem previous)
            {
                _suppressNavSelection = true;
                NavList.SelectedItem = previous;
                _suppressNavSelection = false;
            }
            return;
        }

        ClearSearchSilently();
        ShowPanel();
        Panel.TabCtrl.SelectedItem = tab;
    }

    private ListBoxItem CreateOverviewNavItem()
    {
        FrameworkElement icon = AppIcons.Fluent(SymbolRegular.Star24, 14);
        icon.Margin = new Thickness(0, 0, 8, 0);

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(icon);
        row.Children.Add(new TextBlock
        {
            Text = L("window_settings_nav_pinned", "Pinned"),
            VerticalAlignment = VerticalAlignment.Center
        });

        return new ListBoxItem { Content = row, Tag = OverviewMarker };
    }

    private ListBoxItem CreateGroupHeader(string sectionId, string headerResourceKey, string fallback, SymbolRegular? fluent, string? brandKey)
    {
        FrameworkElement? icon = null;
        if (!string.IsNullOrEmpty(brandKey))
            icon = AppIcons.TryBrand(brandKey, 12);
        else if (fluent is { } symbol)
            icon = AppIcons.Fluent(symbol, 12);

        var label = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Opacity = 0.9,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (Application.Current?.TryFindResource(headerResourceKey) is string)
        {
            // Proxy DynamicResource → uppercase binding so section titles follow language switches.
            var resourceHost = new FrameworkElement { Visibility = Visibility.Collapsed, Width = 0, Height = 0 };
            resourceHost.SetResourceReference(FrameworkElement.TagProperty, headerResourceKey);
            label.SetBinding(TextBlock.TextProperty, new Binding(nameof(FrameworkElement.Tag))
            {
                Source = resourceHost,
                Converter = UppercaseConverter
            });
            // Keep host alive with the visual tree (resource lookup + DynamicResource updates).
            row.Children.Add(resourceHost);
        }
        else
        {
            // New keys may not be translated yet; the per-language resource set has no English fallback.
            label.Text = fallback.ToUpper(CultureInfo.CurrentUICulture);
        }

        if (icon != null)
            row.Children.Add(icon);
        row.Children.Add(label);

        // Chevron on the right; rotated -90° while the group is collapsed.
        FrameworkElement chevron = AppIcons.Fluent(SymbolRegular.ChevronDown24, 10);
        var rotation = new RotateTransform(0);
        chevron.RenderTransform = rotation;
        chevron.RenderTransformOrigin = new Point(0.5, 0.5);
        chevron.HorizontalAlignment = HorizontalAlignment.Right;
        chevron.VerticalAlignment = VerticalAlignment.Center;
        chevron.Margin = new Thickness(0, 0, 4, 0);
        chevron.SetResourceReference(ForegroundProperty, "TextFillColorSecondaryBrush");
        _groupChevrons[sectionId] = rotation;

        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.Children.Add(row);
        Grid.SetColumn(chevron, 1);
        layout.Children.Add(chevron);

        var header = new ListBoxItem
        {
            Content = layout,
            Tag = sectionId, // section name for group lookups
            // Keep enabled so DynamicResource foreground isn't coerced to GrayText in light theme.
            Focusable = false,
            Cursor = Cursors.Hand,
            Padding = new Thickness(4, 8, 4, 6),
            Margin = new Thickness(0, 8, 0, 0),
            Background = Brushes.Transparent
        };

        // Handle the press ourselves so the header toggles its group instead of becoming selected.
        header.PreviewMouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            ToggleGroup(sectionId);
        };

        return header;
    }

    private ListBoxItem CreateNavItem(TabItem tab, bool isPinned)
    {
        string tag = tab.Tag?.ToString() ?? "";

        FrameworkElement icon = NavIconForTag(tag);
        if (icon != null)
            icon.Margin = new Thickness(0, 0, 8, 0);

        var row = new Grid { VerticalAlignment = VerticalAlignment.Center };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (icon != null)
            row.Children.Add(icon);

        TextBlock label = CreateTabHeaderText(tab);
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(label, 1);
        row.Children.Add(label);

        Button star = CreatePinButton(tag, isPinned, iconSize: 14);
        star.Margin = new Thickness(4, -4, -6, -4);
        star.Visibility = isPinned ? Visibility.Visible : Visibility.Hidden;
        Grid.SetColumn(star, 2);
        row.Children.Add(star);

        var item = new ListBoxItem { Content = row, Tag = tab };
        if (!isPinned)
        {
            item.MouseEnter += (_, _) => star.Visibility = Visibility.Visible;
            item.MouseLeave += (_, _) => star.Visibility = Visibility.Hidden;
        }

        return item;
    }

    private static FrameworkElement NavIconForTag(string tag, double size = 14) => tag switch
    {
        "System" => AppIcons.Fluent(SymbolRegular.Settings24, size),
        "Appearance" => AppIcons.Fluent(SymbolRegular.Color24, size),
        "Output" => AppIcons.Fluent(SymbolRegular.Folder24, size),
        "Config" => AppIcons.Fluent(SymbolRegular.Document24, size),
        "Spotify" => AppIcons.Fluent(SymbolRegular.MusicNote224, size),
        "Youtube" => AppIcons.Fluent(SymbolRegular.Video24, size),
        "Twitch" => AppIcons.TryBrand(AppIcons.Twitch, size) ?? AppIcons.Fluent(SymbolRegular.Live24, size),
        "TwitchRewards" => AppIcons.Fluent(SymbolRegular.Gift24, size),
        "TwitchPolls" => AppIcons.Fluent(SymbolRegular.Megaphone24, size),
        "TwitchSongRequest" => AppIcons.Fluent(SymbolRegular.MusicNote124, size),
        "TwitchCommands" => AppIcons.Fluent(SymbolRegular.Keyboard24, size),
        "TwitchResponses" => AppIcons.Fluent(SymbolRegular.Comment24, size),
        "ChatAnnouncements" => AppIcons.Fluent(SymbolRegular.Timer24, size),
        "ChatFiltering" => AppIcons.Fluent(SymbolRegular.Filter24, size),
        "WebServer" => AppIcons.Fluent(SymbolRegular.Server24, size),
        "Proxy" => AppIcons.Fluent(SymbolRegular.PlugConnected24, size),
        _ => AppIcons.Fluent(SymbolRegular.MoreHorizontal24, size)
    };

    #endregion

    #region Pinning

    /// <summary>Pinned tags that still map to an existing tab, in pin order.</summary>
    private List<string> GetPinnedTags() =>
        Settings.PinnedSettingsSections
            .Where(t => !string.IsNullOrWhiteSpace(t) && _tabsByTag.ContainsKey(t))
            .Select(t => _tabsByTag[t].Tag.ToString())
            .ToList();

    private void TogglePin(string tag)
    {
        List<string> pinned = GetPinnedTags();
        if (pinned.RemoveAll(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)) == 0)
            pinned.Add(tag);

        Settings.PinnedSettingsSections = pinned;
        BuildNav();
        if (OverviewView.Visibility == Visibility.Visible)
            BuildOverview();
    }

    private Button CreatePinButton(string tag, bool isPinned, double iconSize)
    {
        var symbol = new SymbolIcon
        {
            Symbol = SymbolRegular.Star24,
            Filled = isPinned,
            FontSize = iconSize
        };
        symbol.SetResourceReference(ForegroundProperty,
            isPinned ? "SystemFillColorCautionBrush" : "TextFillColorTertiaryBrush");

        var button = new Button
        {
            Appearance = ControlAppearance.Transparent,
            Icon = symbol,
            Padding = new Thickness(4),
            MinWidth = 0,
            MinHeight = 0,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center,
            Focusable = false,
            ToolTip = isPinned
                ? L("window_settings_unpin", "Unpin")
                : L("window_settings_pin", "Pin to top")
        };
        button.Click += (_, e) =>
        {
            e.Handled = true;
            TogglePin(tag);
        };
        return button;
    }

    #endregion

    #region Overview

    private void BuildOverview()
    {
        if (!_navBuilt)
            return;

        OverviewHost.Children.Clear();
        _tileGrids.Clear();

        List<string> pinned = GetPinnedTags();
        if (pinned.Count > 0)
        {
            UniformGrid grid = CreateTileGrid();
            foreach (string tag in pinned)
                grid.Children.Add(CreatePinnedTile(_tabsByTag[tag]));
            OverviewHost.Children.Add(grid);
        }
        else
        {
            var hint = new TextBlock
            {
                Text = L("window_settings_overview_pin_hint",
                    "Pin the sections you use most with the star in the sidebar. They'll show up here."),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                Margin = new Thickness(0, 4, 0, 4)
            };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            OverviewHost.Children.Add(hint);
        }

        UpdateTileColumns();
    }

    private UniformGrid CreateTileGrid()
    {
        var grid = new UniformGrid { Columns = 3, Margin = new Thickness(-4, 0, -4, 0) };
        _tileGrids.Add(grid);
        return grid;
    }

    private void OverviewView_OnSizeChanged(object sender, SizeChangedEventArgs e) => UpdateTileColumns();

    private void UpdateTileColumns()
    {
        double width = OverviewView.ActualWidth - 15;
        int columns = width > 0 ? Math.Max(1, (int)(width / MinTileWidth)) : 3;
        foreach (UniformGrid grid in _tileGrids)
            grid.Columns = columns;
    }

    /// <summary>Large tile for a pinned section: icon, name, group, chevron.</summary>
    private FrameworkElement CreatePinnedTile(TabItem tab)
    {
        string tag = tab.Tag.ToString();

        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        FrameworkElement icon = NavIconForTag(tag, 22);
        icon.Margin = new Thickness(0, 0, 12, 0);
        icon.VerticalAlignment = VerticalAlignment.Center;
        icon.SetResourceReference(ForegroundProperty, "AccentTextFillColorPrimaryBrush");
        content.Children.Add(icon);

        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        TextBlock title = CreateTabHeaderText(tab);
        title.FontSize = 14;
        title.FontWeight = FontWeights.SemiBold;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        texts.Children.Add(title);
        var subtitle = new TextBlock
        {
            Text = GroupTitleForTag(tag),
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        subtitle.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        texts.Children.Add(subtitle);
        Grid.SetColumn(texts, 1);
        content.Children.Add(texts);

        Button star = CreatePinButton(tag, isPinned: true, iconSize: 16);
        Grid.SetColumn(star, 2);
        content.Children.Add(star);

        var card = new CardAction
        {
            Content = content,
            Margin = new Thickness(4),
            Padding = new Thickness(14, 12, 10, 12),
            MinHeight = 68,
            IsChevronVisible = false,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        card.Click += (_, _) => GoToTab(tag);
        return card;
    }

    private static TextBlock CreateSectionLabel(string text, double topMargin)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, topMargin, 0, 6)
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return label;
    }

    #endregion

    #region Search

    private void SearchBox_OnTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_navBuilt)
            return;

        string query = Whitespace.Replace(SearchBox.Text ?? "", " ").Trim();
        if (query.Length == 0)
        {
            _searchIndex = null;
            if (_suppressSearchRestore || SearchView.Visibility != Visibility.Visible)
                return;

            if (_overviewBeforeSearch)
            {
                ShowOverview();
            }
            else
            {
                SearchView.Visibility = Visibility.Collapsed;
                Panel.Visibility = Visibility.Visible;
            }
            return;
        }

        // Built when a search starts so it reflects the current language and visible controls.
        _searchIndex ??= BuildSearchIndex();
        ShowSearch();
        RenderSearchResults(query);
    }

    private void SearchBox_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !string.IsNullOrEmpty(SearchBox.Text))
        {
            SearchBox.Text = "";
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && SearchView.Visibility == Visibility.Visible)
        {
            // Open the first result.
            CardAction first = SearchHost.Children.OfType<CardAction>().FirstOrDefault();
            first?.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, first));
            e.Handled = true;
        }
    }

    private void ClearSearchSilently()
    {
        if (string.IsNullOrEmpty(SearchBox?.Text))
            return;

        _suppressSearchRestore = true;
        try
        {
            SearchBox.Text = "";
        }
        finally
        {
            _suppressSearchRestore = false;
        }
    }

    /// <summary>
    /// Collects the visible labels of every settings tab (toggle/checkbox text, headings, labels, buttons)
    /// by walking the logical tree, so it covers tabs that were never opened.
    /// </summary>
    private List<SearchEntry> BuildSearchIndex()
    {
        List<SearchEntry> entries = [];
        foreach (TabItem tab in _tabsByTag.Values)
        {
            HashSet<string> seen = new(StringComparer.CurrentCultureIgnoreCase);
            if (tab.Content is DependencyObject root)
                CollectSearchEntries(root, tab.Tag.ToString(), entries, seen);
        }
        return entries;
    }

    private static void CollectSearchEntries(DependencyObject node, string tabTag, List<SearchEntry> entries, HashSet<string> seen)
    {
        // Skip hidden parts and controls whose children are values/options rather than labels.
        if (node is UIElement { Visibility: Visibility.Collapsed } ||
            node is System.Windows.Controls.ComboBox
                or System.Windows.Controls.TextBox
                or System.Windows.Controls.PasswordBox
                or System.Windows.Controls.MenuItem
                or System.Windows.Controls.ContextMenu)
            return;

        string text = node switch
        {
            TextBlock tb => tb.Text,
            ButtonBase { Content: string s } => s,
            Label { Content: string s } => s,
            TabItem { Header: string s } => s,
            _ => null
        };

        if (node is FrameworkElement element && IsSearchableText(text))
        {
            text = Whitespace.Replace(text, " ").Trim();
            if (seen.Add(text))
                entries.Add(new SearchEntry(text, tabTag, element));
        }

        foreach (object child in LogicalTreeHelper.GetChildren(node))
        {
            if (child is DependencyObject dependencyChild)
                CollectSearchEntries(dependencyChild, tabTag, entries, seen);
        }
    }

    private static bool IsSearchableText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        string trimmed = text.Trim();
        return trimmed.Length is >= 2 and <= 160 && trimmed.Any(char.IsLetter);
    }

    private void RenderSearchResults(string query)
    {
        SearchHost.Children.Clear();
        string[] tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        // Sections whose name (or group name) matches.
        List<TabItem> sectionHits = _tabsByTag.Values
            .Where(tab => MatchesAll($"{tab.Header} {GroupTitleForTag(tab.Tag.ToString())}", tokens))
            .ToList();

        // Individual settings; labels that contain the whole query rank first.
        List<SearchEntry> settingHits = _searchIndex
            .Where(entry => MatchesAll($"{entry.Text} {SectionTitle(entry.TabTag)}", tokens))
            .Select((entry, order) => (entry, order))
            .OrderBy(x => x.entry.Text.StartsWith(query, StringComparison.CurrentCultureIgnoreCase) ? 0
                : x.entry.Text.Contains(query, StringComparison.CurrentCultureIgnoreCase) ? 1 : 2)
            .ThenBy(x => x.order)
            .Select(x => x.entry)
            .Take(MaxSearchResults)
            .ToList();

        if (sectionHits.Count == 0 && settingHits.Count == 0)
        {
            var none = new TextBlock
            {
                Text = string.Format(L("window_settings_search_no_results", "No settings match \"{0}\""), query),
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0)
            };
            none.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            SearchHost.Children.Add(none);
            return;
        }

        if (sectionHits.Count > 0)
        {
            SearchHost.Children.Add(CreateSectionLabel(L("window_settings_search_sections", "Sections"), topMargin: 0));
            foreach (TabItem tab in sectionHits)
            {
                string tag = tab.Tag.ToString();
                SearchHost.Children.Add(CreateResultRow(
                    tab.Header?.ToString() ?? tag,
                    GroupTitleForTag(tag),
                    tag,
                    () => GoToTab(tag)));
            }
        }

        if (settingHits.Count > 0)
        {
            SearchHost.Children.Add(CreateSectionLabel(L("window_settings_search_settings", "Settings"),
                topMargin: sectionHits.Count > 0 ? 16 : 0));
            foreach (SearchEntry entry in settingHits)
            {
                SearchEntry hit = entry;
                SearchHost.Children.Add(CreateResultRow(
                    hit.Text,
                    $"{GroupTitleForTag(hit.TabTag)} › {SectionTitle(hit.TabTag)}",
                    hit.TabTag,
                    () => GoToSetting(hit)));
            }
        }
    }

    private CardAction CreateResultRow(string title, string subtitle, string tag, Action open)
    {
        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        FrameworkElement icon = NavIconForTag(tag, 16);
        icon.Margin = new Thickness(0, 0, 12, 0);
        icon.VerticalAlignment = VerticalAlignment.Center;
        content.Children.Add(icon);

        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock { Text = title, FontSize = 14, TextWrapping = TextWrapping.Wrap });
        var crumb = new TextBlock { Text = subtitle, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        crumb.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        texts.Children.Add(crumb);
        Grid.SetColumn(texts, 1);
        content.Children.Add(texts);

        var row = new CardAction
        {
            Content = content,
            Margin = new Thickness(0, 0, 0, 4),
            Padding = new Thickness(12, 8, 12, 8),
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        row.Click += (_, _) => open();
        return row;
    }

    private async void GoToSetting(SearchEntry entry)
    {
        try
        {
            GoToTab(entry.TabTag);
            await Panel.RevealElementAsync(entry.Target);
        }
        catch (Exception ex)
        {
            Util.General.Logger.Error(Util.General.LogSource.Core, "Failed to open setting from search", ex);
        }
    }

    private static bool MatchesAll(string haystack, string[] tokens) =>
        tokens.All(t => haystack.Contains(t, StringComparison.CurrentCultureIgnoreCase));

    #endregion

    #region Text helpers

    private string L(string key, string fallback) => TryFindResource(key) as string ?? fallback;

    private string SectionTitle(string tag) =>
        _tabsByTag.TryGetValue(tag, out TabItem tab) ? tab.Header?.ToString() ?? tag : tag;

    private string GroupTitle(NavGroup group) => L(group.HeaderResourceKey, group.SectionId);

    private string GroupTitleForTag(string tag)
    {
        NavGroup group = NavGroups.FirstOrDefault(g => g.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase));
        return group != null ? GroupTitle(group) : L("window_settings_nav_other", "Other");
    }

    /// <summary>Tab headers already use DynamicResource — bind so labels update with language.</summary>
    private static TextBlock CreateTabHeaderText(TabItem tab)
    {
        var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        label.SetBinding(TextBlock.TextProperty, new Binding(nameof(HeaderedContentControl.Header)) { Source = tab });
        return label;
    }

    #endregion

    private async void SettingsPage_OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            // Opening Settings lands on the overview; deep links (OpenSettingsTabAsync) select a tab right after.
            if (_navBuilt)
            {
                ClearSearchSilently();
                ShowOverview();
            }
            return;
        }

        if (Panel != null)
            await Panel.ConfirmCloseAsync();
    }

    private void BtnResponseParams_OnClick(object sender, RoutedEventArgs e)
        => Panel.OpenResponseParams();

    private sealed class ToUpperConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => value?.ToString()?.ToUpper(culture ?? CultureInfo.CurrentUICulture) ?? "";

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
}
