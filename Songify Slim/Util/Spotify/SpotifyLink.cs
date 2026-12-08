using System;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using Songify_Slim.Models;
using Songify_Slim.Util.General;

namespace Songify_Slim.Util.Spotify;

/// <summary>
/// Links Spotify metadata and cover art back to Spotify, as its developer policy requires.
/// Set <c>SpotifyLink.Url</c> on an element to open that page on click. Anything that is not a
/// Spotify link is ignored, so content from other players stays as it is.
/// </summary>
public static partial class SpotifyLink
{
    [GeneratedRegex("^https://open\\.spotify\\.com/(track|episode)/[A-Za-z0-9]{22}$")]
    private static partial Regex ContentUrl();

    public static bool IsValid(string url) => url != null && ContentUrl().IsMatch(url);

    /// <summary>Link for a queue entry, or null when it is not a Spotify track.</summary>
    public static string For(RequestObject request)
    {
        if (request == null ||
            !string.Equals(request.PlayerType, nameof(Enums.RequestPlayerType.Spotify), StringComparison.OrdinalIgnoreCase))
            return null;

        string url = "https://open.spotify.com/track/" + request.Trackid;
        return IsValid(url) ? url : null;
    }

    public static readonly DependencyProperty UrlProperty = DependencyProperty.RegisterAttached(
        "Url", typeof(string), typeof(SpotifyLink), new PropertyMetadata(null, OnUrlChanged));

    public static string GetUrl(DependencyObject element) => (string)element.GetValue(UrlProperty);

    public static void SetUrl(DependencyObject element, string value) => element.SetValue(UrlProperty, value);

    private static void OnUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
            return;

        element.MouseLeftButtonUp -= OnClick;
        if (!IsValid(e.NewValue as string))
        {
            element.ClearValue(FrameworkElement.CursorProperty);
            element.ClearValue(FrameworkElement.ToolTipProperty);
            return;
        }

        element.MouseLeftButtonUp += OnClick;
        element.Cursor = Cursors.Hand;
        element.SetResourceReference(FrameworkElement.ToolTipProperty, "spotify_open");
    }

    private static void OnClick(object sender, MouseButtonEventArgs e)
    {
        string url = GetUrl((DependencyObject)sender);
        if (!IsValid(url))
            return;

        e.Handled = true;
        ShellHelper.OpenUrl(url);
    }
}

/// <summary>Converts a queue entry to its Spotify link, or null for other players.</summary>
public sealed class SpotifyLinkConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        SpotifyLink.For(value as RequestObject);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
