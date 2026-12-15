using System;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Songify_Slim.Util.Configuration;
using Songify_Slim.Util.General;

namespace Songify_Slim.Views.WPFUI.Controls;

/// <summary>
/// Web server addresses, WebSocket command reference, the live <c>/ws/data</c> payload and the received commands.
/// Refreshes on a timer that only runs while the control is visible.
/// </summary>
public partial class WebSocketInspector
{
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private string _shownPayload;
    private int _shownActivityVersion = -1;

    public WebSocketInspector()
    {
        InitializeComponent();
        _refreshTimer.Tick += (_, _) => Refresh();
        CbCommands.ItemsSource = WebSocketCommandCatalog.Commands;
        CbCommands.SelectedItem = WebSocketCommandCatalog.Commands.FirstOrDefault(c => c.Action == "queue_add");
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            Refresh();
            _refreshTimer.Start();
        }
        else
        {
            _refreshTimer.Stop();
        }
    }

    private void Refresh()
    {
        string host = $"127.0.0.1:{Settings.WebServerPort}";
        SetText(TbCommandUrl, $"ws://{host}/");
        SetText(TbDataUrl, $"ws://{host}/ws/data");
        SetText(TbHttpUrl, $"http://{host}/");

        bool running = GlobalObjects.WebServer.Run;
        BtnOpenTester.IsEnabled = running;
        TbServerStopped.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        TbPasswordHint.Visibility = Settings.WebServerPasswordEnabled ? Visibility.Visible : Visibility.Collapsed;

        RefreshLiveData();
        RefreshActivity();
    }

    private void RefreshLiveData()
    {
        string payload = GlobalObjects.ApiResponse ?? "";
        if (TglPause.IsChecked == true || payload == _shownPayload)
            return;

        _shownPayload = payload;
        SetText(TbLiveData, payload);
    }

    private void RefreshActivity()
    {
        int version = WebSocketActivityLog.Version;
        if (version == _shownActivityVersion)
            return;

        _shownActivityVersion = version;
        StringBuilder text = new();
        foreach (WebSocketActivityLog.Entry entry in WebSocketActivityLog.Snapshot().Reverse())
        {
            text.Append($"{entry.Time:HH:mm:ss}  → {entry.Message}");
            if (entry.Count > 1)
                text.Append($"  (×{entry.Count})");
            text.AppendLine();
            if (entry.Response.Length > 0)
                text.AppendLine($"          ← {entry.Response}");
        }

        SetText(TbActivity, text.ToString());
    }

    /// <summary>Updates the text without losing the scroll position.</summary>
    private static void SetText(TextBox box, string text)
    {
        if (box.Text == text)
            return;

        double vertical = box.VerticalOffset;
        double horizontal = box.HorizontalOffset;
        box.Text = text;
        box.ScrollToVerticalOffset(vertical);
        box.ScrollToHorizontalOffset(horizontal);
    }

    private void CbCommands_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CbCommands.SelectedItem is not WebSocketDocCommand command)
            return;

        TbCommandDescription.Text = command.Description;
        bool hasAliases = command.Aliases is { Length: > 0 };
        TbCommandAliases.Visibility = hasAliases ? Visibility.Visible : Visibility.Collapsed;
        if (hasAliases)
            TbCommandAliases.Text = $"{Properties.Resources.ResourceManager.GetString("window_settings_ws_aliases")} {string.Join(", ", command.Aliases)}";
        TbCommandExample.Text = JToken.Parse(command.ExampleJson).ToString(Formatting.Indented);
    }

    private void BtnCopy_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: TextBox { Text.Length: > 0 } source })
            return;

        try
        {
            Clipboard.SetDataObject(source.Text);
        }
        catch (Exception ex)
        {
            // Another program can hold the clipboard open.
            Logger.Error(LogSource.Core, "Could not copy to the clipboard.", ex);
        }
    }

    private void BtnOpenTester_OnClick(object sender, RoutedEventArgs e) =>
        ShellHelper.OpenUrl($"http://127.0.0.1:{Settings.WebServerPort}/ws-docs");

    private void BtnClearActivity_OnClick(object sender, RoutedEventArgs e)
    {
        WebSocketActivityLog.Clear();
        RefreshActivity();
    }
}
