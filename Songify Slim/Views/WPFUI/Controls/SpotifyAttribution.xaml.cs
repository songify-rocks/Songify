using System.Windows;
using System.Windows.Controls;
using Songify_Slim.Util.Spotify;

namespace Songify_Slim.Views.WPFUI.Controls;

/// <summary>Spotify mark that links to the shown content. Hidden unless <see cref="Url"/> is a Spotify link.</summary>
public partial class SpotifyAttribution : UserControl
{
    public static readonly DependencyProperty UrlProperty = DependencyProperty.Register(
        nameof(Url), typeof(string), typeof(SpotifyAttribution), new PropertyMetadata(null, OnUrlChanged));

    public SpotifyAttribution()
    {
        InitializeComponent();
    }

    public string Url
    {
        get => (string)GetValue(UrlProperty);
        set => SetValue(UrlProperty, value);
    }

    private static void OnUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (SpotifyAttribution)d;
        string url = e.NewValue as string;
        SpotifyLink.SetUrl(control.Mark, url);
        control.Visibility = SpotifyLink.IsValid(url) ? Visibility.Visible : Visibility.Collapsed;
    }
}
