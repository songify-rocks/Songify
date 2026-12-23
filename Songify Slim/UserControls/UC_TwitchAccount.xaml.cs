using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Songify_Slim.Util.General;
using TwitchLib.Api.Helix.Models.Users.GetUsers;

namespace Songify_Slim.UserControls;

/// <summary>
/// One row of the Twitch accounts card. Not linked, linked and expired share the same layout:
/// who it is on the left, what can be done on the right.
/// </summary>
public partial class UcTwitchAccount
{
    private static readonly Uri DefaultImage = new("pack://application:,,,/Songify;component/Resources/songify.ico");

    /// <summary>Room kept for picture and text before the buttons move below them.</summary>
    private const double MinIdentityWidth = 270;

    private Enums.TwitchAccount _account;

    public event RoutedEventHandler LoginClick;
    public event RoutedEventHandler ManualLoginClick;
    public event RoutedEventHandler LogoutClick;

    public UcTwitchAccount()
    {
        InitializeComponent();
        Account = Enums.TwitchAccount.Main;
        ShowAccount(null, false, default);
    }

    public Enums.TwitchAccount Account
    {
        get => _account;
        set
        {
            _account = value;
            TxtRole.SetResourceReference(TextBlock.TextProperty,
                IsMain ? "window_settings_broadcaster" : "window_settings_bot");
        }
    }

    private bool IsMain => _account == Enums.TwitchAccount.Main;

    /// <summary>Hides name and picture (privacy mode); the buttons stay.</summary>
    public bool IsIdentityVisible
    {
        set => PnlIdentity.Visibility = value ? Visibility.Visible : Visibility.Hidden;
    }

    /// <param name="user">The linked user, or null when no account is linked.</param>
    /// <param name="loginExpired">True when Twitch no longer accepts the saved login.</param>
    /// <param name="expiresAtUtc">When the login expires; the default value means unknown.</param>
    public void ShowAccount(User user, bool loginExpired, DateTime expiresAtUtc)
    {
        bool linked = user != null;
        bool needsLogin = !linked || loginExpired;

        if (linked)
            TxtName.Text = user.DisplayName;
        else
            TxtName.SetResourceReference(TextBlock.TextProperty, "window_settings_spotify_not_linked");

        if (!linked)
            TxtStatus.SetResourceReference(TextBlock.TextProperty,
                IsMain ? "window_settings_twitch_main_hint" : "window_settings_twitch_bot_hint");
        else if (loginExpired)
            TxtStatus.SetResourceReference(TextBlock.TextProperty, "window_settings_twitch_login_expired");
        else
            TxtStatus.Text = expiresAtUtc == default
                ? ""
                : $"{TryFindResource("window_settings_expires_on") as string ?? "Expires on"} {expiresAtUtc.ToLocalTime():d}";
        TxtStatus.SetResourceReference(TextBlock.ForegroundProperty,
            linked && loginExpired ? "SystemFillColorCautionBrush" : "TextFillColorSecondaryBrush");

        BtnLogin.Visibility = needsLogin ? Visibility.Visible : Visibility.Collapsed;
        BtnManualLogin.Visibility = needsLogin ? Visibility.Visible : Visibility.Collapsed;
        BtnLogout.Visibility = linked ? Visibility.Visible : Visibility.Collapsed;

        ShowImage(user?.ProfileImageUrl);
        ImgProfile.Opacity = needsLogin ? 0.5 : 1;
    }

    private void ShowImage(string url)
    {
        try
        {
            ImgProfile.ImageSource = new BitmapImage(
                string.IsNullOrEmpty(url) ? DefaultImage : new Uri(url, UriKind.Absolute));
        }
        catch (Exception e)
        {
            Logger.Error(LogSource.Twitch, $"Couldn't load the profile picture ({_account})", e);
        }
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool below = ActualWidth - PnlActions.ActualWidth < MinIdentityWidth;
        Grid.SetRow(PnlActions, below ? 1 : 0);
        Grid.SetColumn(PnlActions, below ? 0 : 1);
        Grid.SetColumnSpan(PnlActions, below ? 2 : 1);
        PnlActions.Margin = below ? new Thickness(0, 8, 0, 0) : new Thickness(12, 0, 0, 0);
    }

    private void BtnLogin_Click(object sender, RoutedEventArgs e) => LoginClick?.Invoke(this, e);

    private void BtnManualLogin_Click(object sender, RoutedEventArgs e) => ManualLoginClick?.Invoke(this, e);

    private void BtnLogout_Click(object sender, RoutedEventArgs e) => LogoutClick?.Invoke(this, e);
}
