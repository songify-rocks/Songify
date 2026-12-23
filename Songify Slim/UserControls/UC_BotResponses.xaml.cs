using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Songify_Slim.Models.BotResponses;
using Songify_Slim.Models.Placeholders;
using Songify_Slim.Util.General;

namespace Songify_Slim.UserControls;

/// <summary>
/// Catalog-driven editor for song-request bot responses, one card per group.
/// </summary>
public partial class UcBotResponses
{
    public IReadOnlyList<BotResponseGroup> Groups => BotResponseCatalog.Groups;

    public UcBotResponses() => InitializeComponent();

    private static void SetPreview(TextBox tb)
    {
        string response;

        if (tb != null)
        {
            response = PlaceholderReplacer.RenderPreview(tb.Text, CreateSampleContext(),
                tb.DataContext is BotResponseItem item ? PlaceholderSets.ForResponse(item.Id) : null);
        }
        else
            response = "";

        Application.Current.Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            SettingsUi.SetBotResponsePreview(response);
        }));
    }

    private static PlaceholderContext CreateSampleContext() => new()
    {
        User = "SomeUser",
        Artist = "Rick Astley",
        SingleArtist = "Rick Astley",
        Title = "Never Gonna Give You Up",
        Song = "Rick Astley - Never Gonna Give You Up",
        Url = "https://open.spotify.com/track/4cOdK2wGLETKBW3PvgPWqT",
        Req = "SomeUser",
        UserReq = "1",
        MaxReq = "5",
        MaxLength = "10",
        Pos = "2",
        Ttp = "1m 37s",
        Cd = "5",
        UserLevel = "Subscriber",
        Cmd = "!ssr",
        Reason = "Song is too long"
    };

    private void GroupTitle_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBlock { DataContext: BotResponseGroup group } title)
            title.SetResourceReference(TextBlock.TextProperty, group.TitleResourceKey);
    }

    private void ResponseTitle_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBlock title || title.DataContext is not BotResponseItem item)
            return;

        title.SetResourceReference(TextBlock.TextProperty, item.TitleResourceKey);
    }

    private void ResponseTextBox_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not TextBox textBox || textBox.DataContext is not BotResponseItem item)
            return;

        textBox.Text = item.Get() ?? string.Empty;
        AttachContextMenu(textBox, item);

        IReadOnlyList<string> supported = PlaceholderSets.ForResponse(item.Id);
        if (supported is { Count: > 0 })
            textBox.ToolTip = string.Join("  ", supported.Select(name => $"{{{name}}}"));
    }

    private static void AttachContextMenu(TextBox textBox, BotResponseItem item)
    {
        ContextMenu contextMenu = new();

        MenuItem cutItem = new() { Header = "Cut", Command = ApplicationCommands.Cut, CommandTarget = textBox };
        MenuItem copyItem = new() { Header = "Copy", Command = ApplicationCommands.Copy, CommandTarget = textBox };
        MenuItem pasteItem = new() { Header = "Paste", Command = ApplicationCommands.Paste, CommandTarget = textBox };

        MenuItem resetItem = new() { Header = "Reset to default" };
        resetItem.Click += (_, _) => { textBox.Text = item.DefaultText; };

        contextMenu.Items.Add(cutItem);
        contextMenu.Items.Add(copyItem);
        contextMenu.Items.Add(pasteItem);
        contextMenu.Items.Add(new Separator());
        contextMenu.Items.Add(resetItem);

        contextMenu.Opened += (_, _) =>
        {
            bool hasSelection = !string.IsNullOrEmpty(textBox.SelectedText);
            cutItem.IsEnabled = hasSelection;
            copyItem.IsEnabled = hasSelection;
            pasteItem.IsEnabled = Clipboard.ContainsText();
        };

        textBox.ContextMenu = contextMenu;
    }

    private void Tb_GotFocus(object sender, RoutedEventArgs e)
    {
        SetPreview(sender as TextBox);
        if (sender is TextBox { DataContext: BotResponseItem item })
        {
            PlaceholderHelp.SetMessage(
                TryFindResource(item.TitleResourceKey) as string ?? item.Id,
                PlaceholderSets.ForResponse(item.Id));
        }
    }

    private void Tb_LostFocus(object sender, RoutedEventArgs e)
    {
        SetPreview(null);
    }

    private void Tb_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is not TextBox textBox || textBox.DataContext is not BotResponseItem item)
            return;

        item.Set(textBox.Text);
        SetPreview(textBox);
    }

    private void UserControl_Loaded(object sender, RoutedEventArgs e)
    {
        // Values are applied per TextBox in ResponseTextBox_Loaded.
        // Reload from Settings in case the control is re-hosted after a settings refresh.
        foreach (TextBox textBox in GlobalObjects.FindVisualChildren<TextBox>(this))
        {
            if (textBox.DataContext is BotResponseItem item)
                textBox.Text = item.Get() ?? string.Empty;
        }
    }
}
