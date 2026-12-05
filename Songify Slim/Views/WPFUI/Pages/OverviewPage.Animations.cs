using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace Songify_Slim.Views.WPFUI.Pages;

/// <summary>
/// Transitions on the Home page: now-playing title/artist swap, cover crossfade, and the
/// "Up next" row shifting left when the queue advances.
/// </summary>
public partial class OverviewPage
{
    private static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };
    private static readonly IEasingFunction EaseIn = new CubicEase { EasingMode = EasingMode.EaseIn };
    private static readonly IEasingFunction EaseInOut = new CubicEase { EasingMode = EasingMode.EaseInOut };

    // Now playing
    private string _displayedTrackKey;
    private bool _hasDisplayedTrack;
    private bool _textTransitionRunning;
    private bool _coverHooked;

    // Up next
    private List<UpNextItem> _upNextShown = [];
    private List<UpNextItem> _upNextPending;
    private bool _upNextAnimating;
    private int _upNextGeneration;

    /// <summary>Respects Windows' "Animation effects" setting.</summary>
    private bool AnimationsEnabled => SystemParameters.ClientAreaAnimation && IsLoaded && IsVisible;

    #region Now playing

    /// <summary>
    /// Updates title/artist. When the track changes, the old text slides out and the new one slides in;
    /// repeated calls for the same track (the refresh timer) leave a running transition alone.
    /// </summary>
    private void SetNowPlayingText(string trackKey, string title, string artist)
    {
        bool changed = !string.Equals(trackKey, _displayedTrackKey, StringComparison.Ordinal);
        bool animate = changed && _hasDisplayedTrack && AnimationsEnabled;
        _displayedTrackKey = trackKey;
        _hasDisplayedTrack = true;

        if (animate)
        {
            AnimateTextSwap(trackKey, title, artist);
            return;
        }

        if (_textTransitionRunning)
        {
            if (!changed)
                return; // The running transition sets the text when the old one is out.
            StopTextTransition();
        }

        TxtNowPlaying.Text = title;
        TxtArtist.Text = artist;
    }

    private void AnimateTextSwap(string trackKey, string title, string artist)
    {
        _textTransitionRunning = true;
        TimeSpan outDuration = TimeSpan.FromMilliseconds(140);

        DoubleAnimation titleOut = new(0, outDuration) { EasingFunction = EaseIn };
        titleOut.Completed += (_, _) =>
        {
            if (!string.Equals(_displayedTrackKey, trackKey, StringComparison.Ordinal))
                return; // A newer change took over.

            TxtNowPlaying.Text = title;
            TxtArtist.Text = artist;
            SlideIn(TxtNowPlaying, TimeSpan.Zero, null);
            SlideIn(TxtArtist, TimeSpan.FromMilliseconds(50), () => _textTransitionRunning = false);
        };

        TxtNowPlaying.BeginAnimation(OpacityProperty, titleOut);
        TxtArtist.BeginAnimation(OpacityProperty, new DoubleAnimation(0, outDuration) { EasingFunction = EaseIn });
        GetTranslate(TxtNowPlaying).BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-12, outDuration) { EasingFunction = EaseIn });
        GetTranslate(TxtArtist).BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-12, outDuration) { EasingFunction = EaseIn });
    }

    private static void SlideIn(UIElement element, TimeSpan delay, Action completed)
    {
        TimeSpan duration = TimeSpan.FromMilliseconds(260);

        DoubleAnimation fade = new(0, 1, duration) { BeginTime = delay, EasingFunction = EaseOut };
        if (completed != null)
            fade.Completed += (_, _) => completed();

        element.BeginAnimation(OpacityProperty, fade);
        GetTranslate(element).BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(16, 0, duration) { BeginTime = delay, EasingFunction = EaseOut });
    }

    private void StopTextTransition()
    {
        foreach (UIElement element in new UIElement[] { TxtNowPlaying, TxtArtist })
        {
            element.BeginAnimation(OpacityProperty, null);
            element.Opacity = 1;
            TranslateTransform translate = GetTranslate(element);
            translate.BeginAnimation(TranslateTransform.XProperty, null);
            translate.X = 0;
        }

        _textTransitionRunning = false;
    }

    /// <summary>
    /// Shows a new cover. If one was already showing, the old cover stays underneath and the new one
    /// fades in once its image has downloaded.
    /// </summary>
    private void SetCoverWithCrossfade(BitmapImage next)
    {
        if (!_coverHooked)
        {
            // If the cover gets hidden (no art, canvas video), don't leave the old one behind.
            ImgCover.IsVisibleChanged += (_, _) =>
            {
                if (!ImgCover.IsVisible)
                    ImgCoverPrevious.Visibility = Visibility.Collapsed;
            };
            _coverHooked = true;
        }

        ImageSource previous = ImgCover.Source;
        bool animate = previous != null && ImgCover.Visibility == Visibility.Visible && AnimationsEnabled;

        ImgCover.BeginAnimation(OpacityProperty, null);
        ImgCover.Source = next;

        if (!animate)
        {
            ImgCover.Opacity = 1;
            ImgCoverPrevious.Visibility = Visibility.Collapsed;
            return;
        }

        ImgCoverPrevious.Source = previous;
        ImgCoverPrevious.Visibility = Visibility.Visible;
        ImgCover.Opacity = 0;

        bool started = false;
        void Start()
        {
            if (started || !ReferenceEquals(ImgCover.Source, next))
                return;
            started = true;

            DoubleAnimation fadeIn = new(0, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = EaseOut };
            fadeIn.Completed += (_, _) =>
            {
                if (ReferenceEquals(ImgCover.Source, next))
                    ImgCoverPrevious.Visibility = Visibility.Collapsed;
            };
            ImgCover.BeginAnimation(OpacityProperty, fadeIn);
        }

        if (next.IsDownloading)
        {
            next.DownloadCompleted += (_, _) => Start();
            next.DownloadFailed += (_, _) => Start();
        }
        else
        {
            Start();
        }
    }

    #endregion

    #region Up next

    /// <summary>
    /// Shows the up-next items. When the queue moved forward by one, the first card drops out, the rest
    /// slide one slot left and new cards fade in; any other change cross-fades the row.
    /// </summary>
    private void ShowUpNextItems(List<UpNextItem> items, bool animate)
    {
        if (_upNextAnimating)
        {
            _upNextPending = items; // Applied when the running animation finishes.
            return;
        }

        List<UpNextItem> old = _upNextShown;
        _upNextShown = items;

        if (!animate || !AnimationsEnabled || old.Count == 0)
        {
            SetUpNextSource(items, fadeInFrom: old.Count == 0 && animate ? 0 : -1);
            return;
        }

        List<string> oldKeys = old.Select(i => i.Key).ToList();
        List<string> newKeys = items.Select(i => i.Key).ToList();

        if (oldKeys.SequenceEqual(newKeys))
        {
            SetUpNextSource(items, fadeInFrom: -1); // Same songs, details changed (requester, cover).
            return;
        }

        bool advanced = newKeys.Count >= oldKeys.Count - 1 &&
                        oldKeys.Skip(1).SequenceEqual(newKeys.Take(oldKeys.Count - 1));
        if (advanced)
            AnimateUpNextAdvance(old.Count, items);
        else
            AnimateUpNextReplace(items);
    }

    private void AnimateUpNextAdvance(int oldCount, List<UpNextItem> items)
    {
        List<FrameworkElement> cards = Enumerable.Range(0, oldCount)
            .Select(i => UpNextList.ItemContainerGenerator.ContainerFromIndex(i) as FrameworkElement)
            .ToList();
        if (cards.Any(c => c == null) || cards[0].ActualWidth <= 0)
        {
            SetUpNextSource(items, fadeInFrom: Math.Max(0, oldCount - 1));
            return;
        }

        _upNextAnimating = true;
        int generation = ++_upNextGeneration;
        double slot = cards[0].ActualWidth; // UniformGrid: every column has the same width.

        // Build every animation first: Completed must be attached before BeginAnimation freezes it.
        TimeSpan dropDuration = TimeSpan.FromMilliseconds(220);
        DoubleAnimation dropFade = new(0, dropDuration) { EasingFunction = EaseIn };
        DoubleAnimation drop = new(18, dropDuration) { EasingFunction = EaseIn };

        List<DoubleAnimation> slides = [];
        for (int i = 1; i < cards.Count; i++)
        {
            slides.Add(new DoubleAnimation(-slot, TimeSpan.FromMilliseconds(340))
            {
                BeginTime = TimeSpan.FromMilliseconds(80 + (i - 1) * 30),
                EasingFunction = EaseInOut
            });
        }

        // The last slide (or the drop, with a single card) ends the whole move.
        DoubleAnimation last = slides.Count > 0 ? slides[^1] : drop;
        last.Completed += (_, _) =>
        {
            if (generation != _upNextGeneration)
                return;

            // New containers start untransformed, which is exactly where the slid cards ended up.
            SetUpNextSource(items, fadeInFrom: oldCount - 1);
            FinishUpNextAnimation();
        };

        // The first card drops out; the rest slide one slot to the left.
        cards[0].BeginAnimation(OpacityProperty, dropFade);
        GetTranslate(cards[0]).BeginAnimation(TranslateTransform.YProperty, drop);
        for (int i = 1; i < cards.Count; i++)
            GetTranslate(cards[i]).BeginAnimation(TranslateTransform.XProperty, slides[i - 1]);
    }

    private void AnimateUpNextReplace(List<UpNextItem> items)
    {
        _upNextAnimating = true;
        int generation = ++_upNextGeneration;

        DoubleAnimation fadeOut = new(0, TimeSpan.FromMilliseconds(140)) { EasingFunction = EaseIn };
        fadeOut.Completed += (_, _) =>
        {
            if (generation != _upNextGeneration)
                return;

            UpNextList.BeginAnimation(OpacityProperty, null);
            UpNextList.Opacity = 1;
            SetUpNextSource(items, fadeInFrom: 0);
            FinishUpNextAnimation();
        };
        UpNextList.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void FinishUpNextAnimation()
    {
        _upNextAnimating = false;
        if (_upNextPending == null)
            return;

        List<UpNextItem> pending = _upNextPending;
        _upNextPending = null;
        ShowUpNextItems(pending, animate: true);
    }

    /// <summary>Stops any up-next animation (e.g. the queue became empty).</summary>
    private void CancelUpNextAnimation()
    {
        _upNextGeneration++;
        _upNextAnimating = false;
        _upNextPending = null;
        _upNextShown = [];
        UpNextList.BeginAnimation(OpacityProperty, null);
        UpNextList.Opacity = 1;
    }

    /// <summary>Sets the items; cards from <paramref name="fadeInFrom"/> on fade and slide in (-1 = none).</summary>
    private void SetUpNextSource(List<UpNextItem> items, int fadeInFrom)
    {
        UpNextList.ItemsSource = items;
        if (fadeInFrom < 0 || fadeInFrom >= items.Count || !AnimationsEnabled)
            return;

        UpNextList.UpdateLayout();
        for (int i = fadeInFrom; i < items.Count; i++)
        {
            if (UpNextList.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement card)
                continue;

            TimeSpan delay = TimeSpan.FromMilliseconds((i - fadeInFrom) * 60);
            TimeSpan duration = TimeSpan.FromMilliseconds(280);
            card.Opacity = 0;
            card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { BeginTime = delay, EasingFunction = EaseOut });
            GetTranslate(card).BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(20, 0, duration) { BeginTime = delay, EasingFunction = EaseOut });
        }
    }

    #endregion

    private static TranslateTransform GetTranslate(UIElement element)
    {
        if (element.RenderTransform is TranslateTransform translate)
            return translate;

        translate = new TranslateTransform();
        element.RenderTransform = translate;
        return translate;
    }
}
