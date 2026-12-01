using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.UI.ViewManagement;

namespace Greenroom;

public sealed partial class MainWindow : Window
{
    private static readonly string AppStatePath = Path.Combine(SpotifyAuthService.StoreDirectory, "app_state.json");
    private readonly SpotifyAuthService _auth = new();
    private readonly SpotifyService _spotify;
    private readonly UISettings _uiSettings = new();
    private WidgetConfig _config = new();
    private SpotifySnapshot? _previewSnapshot;
    private bool _isLoadingConfig;
    private bool _hasRestoredPreviewIndex;
    private string _lastArtStyle = "current";
    private string _lastSmallArtPosition = "left";
    private string _lastLargeArtPosition = "default";

    public MainWindow()
    {
        InitializeComponent();
        _spotify = new SpotifyService(_auth);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.Resize(new SizeInt32(940, 760));
        var displayArea = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(
            AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary);
        var workArea = displayArea.WorkArea;
        AppWindow.Move(new PointInt32(
            workArea.X + Math.Max(0, (workArea.Width - 940) / 2),
            workArea.Y + Math.Max(0, (workArea.Height - 760) / 2)));

        ConnectionExpander.IsExpanded = true;
        ApplyDemoThemeFromAppState();
        LoadWidgetConfig();
        RefreshAuthStatus();
        PopulateAboutVersion();
        UpdateSpotifyBrandLogos();
        RootGrid.ActualThemeChanged += (_, _) => UpdateSpotifyBrandLogos();

        _uiSettings.ColorValuesChanged += (_, _) =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                ApplyAccentColor(_config.AccentColor);
                RenderLivePreviews();
            });
        };
    }

    private async void OnConnectClicked(object sender, RoutedEventArgs e)
    {
        ConnectButton.IsEnabled = false;
        var (success, message) = await _auth.LoginAsync();
        ConnectButton.IsEnabled = true;

        StatusInfoBar.Severity = success ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        StatusInfoBar.Message = message;
        StatusInfoBar.IsOpen = true;

        RefreshAuthStatus();
        if (success)
        {
            _ = Task.Run(WidgetProvider.RefreshAllWidgets);
        }
    }

    private void OnDisconnectClicked(object sender, RoutedEventArgs e)
    {
        _auth.Logout();
        _spotify.ClearCache();
        EraseAllLocalAppData();
        _previewSnapshot = null;
        LoadWidgetConfig();
        StatusInfoBar.Severity = InfoBarSeverity.Informational;
        StatusInfoBar.Message = "Disconnected from Spotify and erased local app data.";
        StatusInfoBar.IsOpen = true;
        RefreshAuthStatus();
        _ = Task.Run(WidgetProvider.RefreshAllWidgets);
    }

    private static void EraseAllLocalAppData()
    {
        var dataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Greenroom");

        if (!Directory.Exists(dataFolder))
        {
            return;
        }

        foreach (var file in Directory.GetFiles(dataFolder, "*", SearchOption.AllDirectories))
        {
            try
            {
                File.Delete(file);
            }
            catch
            {
                // Ignore locked or inaccessible files.
            }
        }

        foreach (var dir in Directory.GetDirectories(dataFolder, "*", SearchOption.AllDirectories)
                     .OrderByDescending(d => d.Length))
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // Ignore locked or inaccessible directories.
            }
        }
    }

    private void OnRefreshClicked(object sender, RoutedEventArgs e)
    {
        RefreshAuthStatus();
    }

    private void OnPreviewButtonClicked(object sender, RoutedEventArgs e)
    {
        // Preview buttons provide hover/press interactivity without triggering playback actions.
    }

    private void LoadWidgetConfig()
    {
        _isLoadingConfig = true;
        try
        {
            _config = WidgetConfig.LoadFromDisk();
            _lastArtStyle = _config.ArtStyle;
            _lastSmallArtPosition = _config.SmallArtPosition;
            _lastLargeArtPosition = _config.LargeArtPosition;
            ShowProgressToggle.IsOn = _config.ShowProgress;
            ShowAlbumToggle.IsOn = _config.ShowAlbum;
            ShowExtraControlsToggle.IsOn = _config.ShowExtraControls;

            ArtStyleCombo.SelectedIndex = _config.ArtStyle switch
            {
                "rounded" => 1,
                "circle" => 2,
                _ => 0
            };

            int accentIdx = 0;
            for (int i = 0; i < AccentColorCombo.Items.Count; i++)
            {
                if (AccentColorCombo.Items[i] is ComboBoxItem item &&
                    string.Equals(item.Tag as string, _config.AccentColor, StringComparison.OrdinalIgnoreCase))
                {
                    accentIdx = i;
                    break;
                }
            }
            AccentColorCombo.SelectedIndex = accentIdx;
            ApplyAccentColor(_config.AccentColor);

            SmallArtPositionCombo.SelectedIndex = _config.SmallArtPosition == "right" ? 1 : 0;
            LargeArtPositionCombo.SelectedIndex = _config.LargeArtPosition switch
            {
                "left" => 1,
                "right" => 2,
                _ => 0
            };

            QueueCountCombo.SelectedIndex = Math.Clamp(_config.QueueCount, 0, 3);
        }
        finally
        {
            _isLoadingConfig = false;
        }
    }

    private void OnPreviewCarouselLoaded(object sender, RoutedEventArgs e)
    {
        if (_hasRestoredPreviewIndex)
        {
            return;
        }

        int savedIndex = LoadLastPreviewIndex();
        PreviewCarousel.SelectedIndex = savedIndex;
        PreviewPips.SelectedPageIndex = savedIndex;
        _hasRestoredPreviewIndex = true;
    }

    private static int LoadLastPreviewIndex()
    {
        try
        {
            if (File.Exists(AppStatePath))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(AppStatePath));
                if (doc.RootElement.TryGetProperty("lastPreviewIndex", out var prop) && prop.TryGetInt32(out int idx))
                {
                    return Math.Clamp(idx, 0, 2);
                }
            }
        }
        catch
        {
        }

        return 0;
    }

    private void OnPreviewCarouselSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingConfig || !_hasRestoredPreviewIndex || PreviewCarousel.SelectedIndex < 0)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(SpotifyAuthService.StoreDirectory);
            File.WriteAllText(AppStatePath, System.Text.Json.JsonSerializer.Serialize(new
            {
                lastPreviewIndex = PreviewCarousel.SelectedIndex
            }));
        }
        catch
        {
        }
    }

    private void OnWidgetConfigChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoadingConfig)
        {
            return;
        }

        var accentColor = (AccentColorCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "default";
        var artStyle = (ArtStyleCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "current";
        var smallPos = (SmallArtPositionCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "left";
        var largePos = (LargeArtPositionCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "default";
        var queueTag = (QueueCountCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "3";
        int queueCount = int.TryParse(queueTag, out int q) ? Math.Clamp(q, 0, 3) : 3;

        _config = new WidgetConfig
        {
            AccentColor = accentColor,
            ArtStyle = artStyle,
            SmallArtPosition = smallPos,
            LargeArtPosition = largePos,
            ShowProgress = ShowProgressToggle.IsOn,
            ShowAlbum = ShowAlbumToggle.IsOn,
            ShowExtraControls = ShowExtraControlsToggle.IsOn,
            QueueCount = queueCount
        };
        _config.SaveToDisk();
        ApplyAccentColor(accentColor);
        RenderLivePreviews(animate: true);
    }

    private static bool IsDemoModeEnabled()
    {
        try
        {
            if (File.Exists(AppStatePath))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(AppStatePath));
                return doc.RootElement.TryGetProperty("demoMode", out var prop) && prop.ValueKind == System.Text.Json.JsonValueKind.True;
            }
        }
        catch
        {
        }

        return false;
    }

    private void ApplyDemoThemeFromAppState()
    {
        try
        {
            if (File.Exists(AppStatePath))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(AppStatePath));
                if (doc.RootElement.TryGetProperty("demoTheme", out var prop) && prop.GetString() is string theme)
                {
                    RootGrid.RequestedTheme = string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase)
                        ? ElementTheme.Light
                        : string.Equals(theme, "dark", StringComparison.OrdinalIgnoreCase)
                            ? ElementTheme.Dark
                            : ElementTheme.Default;
                }
            }
        }
        catch
        {
        }
    }

    private void RefreshAuthStatus()
    {
        if (IsDemoModeEnabled())
        {
            ConnectButton.Visibility = Visibility.Collapsed;
            DisconnectButton.Visibility = Visibility.Visible;
            RefreshButton.Visibility = Visibility.Visible;
            DisconnectButton.IsEnabled = true;
            StatusBadgeText.Text = "Connected";
            ConnectionSubtitle.Visibility = Visibility.Collapsed;
            UserNameText.Text = "Adele Vance";
            UserDetailsText.Text = "@adelev · 1,284 followers";
            UserAvatar.DisplayName = "Adele Vance";
            UserAvatar.ProfilePicture = null;
            OpenProfileButton.NavigateUri = new Uri("https://open.spotify.com");
            OpenProfileButton.Visibility = Visibility.Visible;
            UserProfilePanel.Visibility = Visibility.Visible;
            _previewSnapshot = null;
            RenderLivePreviews();
            return;
        }

        bool connected = _auth.IsAuthenticated;
        ConnectButton.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
        DisconnectButton.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
        RefreshButton.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
        DisconnectButton.IsEnabled = connected;
        StatusBadgeText.Text = connected ? "Connected" : "Disconnected";
        ConnectionSubtitle.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;

        if (!connected)
        {
            UserProfilePanel.Visibility = Visibility.Collapsed;
            UserNameText.Text = string.Empty;
            UserDetailsText.Text = string.Empty;
            UserAvatar.DisplayName = string.Empty;
            UserAvatar.ProfilePicture = null;
            OpenProfileButton.Visibility = Visibility.Collapsed;
            OpenProfileButton.NavigateUri = null;
            _previewSnapshot = null;
            RenderLivePreviews();
            return;
        }

        _ = LoadUserProfileAsync();
        _ = LoadLivePreviewSnapshotAsync();
    }

    private async Task LoadLivePreviewSnapshotAsync()
    {
        if (_spotify.CachedSnapshot is { HasMedia: true } cached)
        {
            _previewSnapshot = cached;
            RenderLivePreviews();
        }

        var accentHex = WidgetConfig.ResolveAccentHex(_config.AccentColor, _uiSettings);
        var live = await _spotify.GetSnapshotAsync(null, true, true, accentHex);
        if (live.HasMedia)
        {
            _previewSnapshot = live;
        }
        RenderLivePreviews();
    }

    private void RenderLivePreviews(bool animate = false)
    {
        var snap = _previewSnapshot;
        bool hasMedia = snap is { HasMedia: true };

        string title = hasMedia ? snap!.Title : "Never Gonna Give You Up";
        string artist = hasMedia ? snap!.Artist : "Rick Astley";
        string album = hasMedia ? snap!.Album : "Whenever You Need Somebody";
        string posText = hasMedia && !string.IsNullOrEmpty(snap!.PositionText) ? snap.PositionText : "1:42";
        string durText = hasMedia && !string.IsNullOrEmpty(snap!.DurationText) ? snap.DurationText : "3:33";
        double progress = hasMedia ? snap!.ProgressPercent : 48.0;
        bool isPlaying = hasMedia && snap!.IsPlaying;
        bool isShuffle = !hasMedia || snap!.IsShuffle;
        bool isSaved = !hasMedia || snap!.IsSaved;
        string artUrl = hasMedia && Uri.TryCreate(snap!.ThumbnailUrl, UriKind.Absolute, out _)
            ? snap.ThumbnailUrl
            : "https://i.scdn.co/image/ab67616d0000b27315ebbedaacef61af244262a8";

        var artSource = Uri.TryCreate(artUrl, UriKind.Absolute, out var artUri)
            ? new BitmapImage(artUri)
            : null;

        SmallArtBrush.ImageSource = artSource;
        MediumArtBrush.ImageSource = artSource;
        LargeArtBrush.ImageSource = artSource;

        SmallArtBorder.CornerRadius = _config.ArtStyle switch
        {
            "circle" => new CornerRadius(32),
            "rounded" => new CornerRadius(14),
            _ => new CornerRadius(0)
        };
        double largeSize = _config.LargeArtPosition == "default" ? 96 : 84;
        var largeRadius = _config.ArtStyle switch
        {
            "circle" => new CornerRadius(largeSize / 2.0),
            "rounded" => new CornerRadius(18),
            _ => new CornerRadius(0)
        };
        MediumArtBorder.CornerRadius = largeRadius;
        LargeArtBorder.CornerRadius = largeRadius;

        ApplySmallArtLayout();
        ApplyLargeArtLayout(MediumHeaderGrid, MediumArtBorder, MediumTextStack, MediumTitleText, MediumArtistText, MediumAlbumText, 96);
        ApplyLargeArtLayout(LargeHeaderGrid, LargeArtBorder, LargeTextStack, LargeTitleText, LargeArtistText, LargeAlbumText, 88);

        if (animate && !string.Equals(_lastArtStyle, _config.ArtStyle, StringComparison.Ordinal))
        {
            PulseArtBorder(SmallArtBorder);
            PulseArtBorder(MediumArtBorder);
            PulseArtBorder(LargeArtBorder);
        }
        if (animate && !string.Equals(_lastSmallArtPosition, _config.SmallArtPosition, StringComparison.Ordinal))
        {
            FadeInElement(SmallContentGrid);
            PulseArtBorder(SmallArtBorder);
        }
        if (animate && !string.Equals(_lastLargeArtPosition, _config.LargeArtPosition, StringComparison.Ordinal))
        {
            FadeInElement(MediumHeaderGrid);
            FadeInElement(LargeHeaderGrid);
            PulseArtBorder(MediumArtBorder);
            PulseArtBorder(LargeArtBorder);
        }
        _lastArtStyle = _config.ArtStyle;
        _lastSmallArtPosition = _config.SmallArtPosition;
        _lastLargeArtPosition = _config.LargeArtPosition;

        SmallTitleText.Text = title;
        SmallArtistText.Text = artist;
        SmallAlbumText.Text = album;
        SetAnimatedVisibility(SmallAlbumText, _config.ShowAlbum && !string.IsNullOrWhiteSpace(album), animate);
        MediumTitleText.Text = title;
        MediumArtistText.Text = artist;
        MediumAlbumText.Text = album;
        SetAnimatedVisibility(MediumAlbumText, _config.ShowAlbum && !string.IsNullOrWhiteSpace(album), animate);
        LargeTitleText.Text = title;
        LargeArtistText.Text = artist;
        LargeAlbumText.Text = album;
        SetAnimatedVisibility(LargeAlbumText, _config.ShowAlbum && !string.IsNullOrWhiteSpace(album), animate);

        SetAnimatedVisibility(SmallProgressRow, _config.ShowProgress, animate);
        SetAnimatedVisibility(MediumProgressRow, _config.ShowProgress, animate);
        SetAnimatedVisibility(LargeProgressRow, _config.ShowProgress, animate);

        SmallPosText.Text = posText;
        SmallDurText.Text = durText;
        MediumPosText.Text = posText;
        MediumDurText.Text = durText;
        LargePosText.Text = posText;
        LargeDurText.Text = durText;

        SetAnimatedVisibility(MediumShuffleBtn, _config.ShowExtraControls, animate);
        SetAnimatedVisibility(MediumRepeatBtn, _config.ShowExtraControls, animate);
        SetAnimatedVisibility(MediumSaveBtn, _config.ShowExtraControls, animate);
        SetAnimatedVisibility(LargeShuffleBtn, _config.ShowExtraControls, animate);
        SetAnimatedVisibility(LargeRepeatBtn, _config.ShowExtraControls, animate);
        SetAnimatedVisibility(LargeSaveBtn, _config.ShowExtraControls, animate);

        bool isDark = Application.Current.RequestedTheme == ApplicationTheme.Dark;
        var accentHex = WidgetConfig.ResolveAccentHex(_config.AccentColor, _uiSettings);
        _ = UpdateProgressImagesAsync(progress, isDark, accentHex);
        _ = UpdateTintedPreviewIconsAsync(isDark, isShuffle, hasMedia ? snap!.RepeatState : "off", isSaved, accentHex);

        BitmapImage LoadIcon(string fileName)
        {
            var rel = !isDark
                ? Path.Combine("Public", "Icons", "Light", fileName)
                : Path.Combine("Public", "Icons", fileName);
            return new BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, rel)));
        }

        var prevSrc = LoadIcon("Previous.png");
        var playPauseSrc = isPlaying ? LoadIcon("Pause.png") : LoadIcon("Play.png");
        var nextSrc = LoadIcon("Next.png");

        MediumPrevIcon.Source = prevSrc;
        LargePrevIcon.Source = prevSrc;
        SmallPlayPauseIcon.Source = playPauseSrc;
        MediumPlayPauseIcon.Source = playPauseSrc;
        LargePlayPauseIcon.Source = playPauseSrc;
        MediumNextIcon.Source = nextSrc;
        LargeNextIcon.Source = nextSrc;

        var queueItems = hasMedia
            ? snap!.Queue.Take(_config.QueueCount).ToList()
            : Enumerable.Range(0, _config.QueueCount).Select(i => i switch
            {
                0 => new QueueTrackItem("Together Forever", "Rick Astley", artUrl, "3:24"),
                1 => new QueueTrackItem("Whenever You Need Somebody", "Rick Astley", artUrl, "3:52"),
                _ => new QueueTrackItem("She Wants to Dance with Me", "Rick Astley", artUrl, "3:14")
            }).ToList();

        var queueRadius = _config.ArtStyle switch
        {
            "circle" => new CornerRadius(14),
            "rounded" => new CornerRadius(7),
            _ => new CornerRadius(0)
        };
        bool queueChanged = LargeQueueList.ItemsSource is System.Collections.ICollection prev && prev.Count != queueItems.Count;
        LargeQueueList.ItemsSource = queueItems.Select(q => new
        {
            q.Title,
            q.Artist,
            q.ImageUrl,
            q.DurationText,
            ArtCornerRadius = queueRadius
        }).ToList();
        SetAnimatedVisibility(LargeQueuePanel, _config.QueueCount > 0 && queueItems.Count > 0, animate);
        if (animate && queueChanged && queueItems.Count > 0)
        {
            FadeInElement(LargeQueueList);
        }
    }

    private void ApplySmallArtLayout()
    {
        bool right = _config.SmallArtPosition == "right";
        Grid.SetColumn(SmallArtBorder, right ? 2 : 0);
        SmallArtBorder.Margin = right ? new Thickness(12, 0, 0, 0) : new Thickness(0, 0, 12, 0);
        Grid.SetColumn(SmallPlayPauseBtn, right ? 0 : 2);
        SmallPlayPauseBtn.Margin = right ? new Thickness(0, 0, 8, 0) : new Thickness(8, 0, 0, 0);
        SmallTextStack.HorizontalAlignment = HorizontalAlignment.Stretch;
        var hAlign = right ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        var tAlign = right ? TextAlignment.Right : TextAlignment.Left;
        SmallTitleText.HorizontalAlignment = hAlign;
        SmallTitleText.TextAlignment = tAlign;
        SmallArtistText.HorizontalAlignment = hAlign;
        SmallArtistText.TextAlignment = tAlign;
        SmallAlbumText.HorizontalAlignment = hAlign;
        SmallAlbumText.TextAlignment = tAlign;
    }

    private void ApplyLargeArtLayout(
        Grid headerGrid,
        Border artBorder,
        StackPanel textStack,
        TextBlock titleText,
        TextBlock artistText,
        TextBlock? albumText,
        double defaultSize)
    {
        switch (_config.LargeArtPosition)
        {
            case "left":
                artBorder.Width = 84;
                artBorder.Height = 84;
                artBorder.HorizontalAlignment = HorizontalAlignment.Left;
                artBorder.Margin = new Thickness(0, 0, 12, 0);
                Grid.SetRow(artBorder, 0);
                Grid.SetColumn(artBorder, 0);

                Grid.SetRow(textStack, 0);
                Grid.SetColumn(textStack, 1);
                textStack.HorizontalAlignment = HorizontalAlignment.Stretch;
                textStack.Margin = new Thickness(0);
                SetTextAlignment(HorizontalAlignment.Left, TextAlignment.Left);
                break;

            case "right":
                artBorder.Width = 84;
                artBorder.Height = 84;
                artBorder.HorizontalAlignment = HorizontalAlignment.Right;
                artBorder.Margin = new Thickness(12, 0, 0, 0);
                Grid.SetRow(artBorder, 0);
                Grid.SetColumn(artBorder, 2);

                Grid.SetRow(textStack, 0);
                Grid.SetColumn(textStack, 1);
                textStack.HorizontalAlignment = HorizontalAlignment.Stretch;
                textStack.Margin = new Thickness(0);
                SetTextAlignment(HorizontalAlignment.Right, TextAlignment.Right);
                break;

            default:
                artBorder.Width = defaultSize;
                artBorder.Height = defaultSize;
                artBorder.HorizontalAlignment = HorizontalAlignment.Center;
                artBorder.Margin = new Thickness(0);
                Grid.SetRow(artBorder, 0);
                Grid.SetColumn(artBorder, 1);

                Grid.SetRow(textStack, 1);
                Grid.SetColumn(textStack, 1);
                textStack.HorizontalAlignment = HorizontalAlignment.Stretch;
                textStack.Margin = new Thickness(0, 8, 0, 0);
                SetTextAlignment(HorizontalAlignment.Center, TextAlignment.Center);
                break;
        }

        void SetTextAlignment(HorizontalAlignment hAlign, TextAlignment tAlign)
        {
            titleText.HorizontalAlignment = hAlign;
            titleText.TextAlignment = tAlign;
            artistText.HorizontalAlignment = hAlign;
            artistText.TextAlignment = tAlign;
            if (albumText is not null)
            {
                albumText.HorizontalAlignment = hAlign;
                albumText.TextAlignment = tAlign;
            }
        }
    }

    private void ApplyAccentColor(string accentSetting)
    {
        var hex = WidgetConfig.ResolveAccentHex(accentSetting, _uiSettings);
        var (r, g, b) = ImageHelper.ParseHexRgb(hex);
        var color = ColorHelper.FromArgb(255, r, g, b);
        foreach (var key in new[]
        {
            "GreenroomAccentBrush",
            "ToggleSwitchFillOn",
            "ToggleSwitchFillOnPointerOver",
            "ToggleSwitchFillOnPressed",
            "HyperlinkButtonForeground",
            "HyperlinkButtonForegroundPointerOver",
            "HyperlinkButtonForegroundPressed",
            "AccentButtonBackground",
            "ComboBoxItemPillFillBrush"
        })
        {
            if (RootGrid.Resources[key] is SolidColorBrush brush)
            {
                brush.Color = color;
            }
        }
        Application.Current.Resources["ComboBoxItemPillFillBrush"] = new SolidColorBrush(color);

        if (RootGrid.Resources["AccentButtonBackgroundPointerOver"] is SolidColorBrush hoverBrush)
        {
            hoverBrush.Color = ColorHelper.FromArgb(230, r, g, b);
        }
        if (RootGrid.Resources["AccentButtonBackgroundPressed"] is SolidColorBrush pressedBrush)
        {
            pressedBrush.Color = ColorHelper.FromArgb(204, r, g, b);
        }

        double luminance = (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;
        bool useDarkForeground = luminance > 0.65;
        var fgColor = useDarkForeground ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White;
        foreach (var fgKey in new[] { "AccentButtonForeground", "AccentButtonForegroundPointerOver", "AccentButtonForegroundPressed" })
        {
            if (RootGrid.Resources[fgKey] is SolidColorBrush fgBrush)
            {
                fgBrush.Color = fgColor;
            }
        }
        ConnectSpotifyIcon.Source = new BitmapImage(new Uri(useDarkForeground
            ? "ms-appx:///Assets/Spotify_Primary_Logo_RGB_Black.png"
            : "ms-appx:///Assets/Spotify_Primary_Logo_RGB_White.png"));

        var sys = _uiSettings.GetColorValue(UIColorType.Accent);
        DynamicAccentSwatch.Background = new SolidColorBrush(ColorHelper.FromArgb(255, sys.R, sys.G, sys.B));
    }

    private static async Task<BitmapImage?> DecodeDataUriAsync(string dataUri)
    {
        if (!dataUri.StartsWith("data:image/png;base64,", StringComparison.Ordinal))
        {
            return null;
        }

        var bytes = Convert.FromBase64String(dataUri["data:image/png;base64,".Length..]);
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        await stream.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(bytes));
        stream.Seek(0);

        var bmp = new BitmapImage();
        await bmp.SetSourceAsync(stream);
        return bmp;
    }

    private async Task UpdateTintedPreviewIconsAsync(bool isDark, bool isShuffle, string repeatState, bool isSaved, string accentHex)
    {
        try
        {
            string ThemeIcon(string file) => !isDark
                ? Path.Combine("Public", "Icons", "Light", file)
                : Path.Combine("Public", "Icons", file);

            var shuffleUri = isShuffle
                ? await ImageHelper.GetTintedIconDataUriAsync(Path.Combine("Public", "Icons", "ShuffleOn.png"), accentHex)
                : ImageHelper.GetBundledIconDataUri(ThemeIcon("ShuffleOff.png"));
            var repeatUri = repeatState switch
            {
                "track" => await ImageHelper.GetTintedIconDataUriAsync(Path.Combine("Public", "Icons", "RepeatOne.png"), accentHex),
                "context" => await ImageHelper.GetTintedIconDataUriAsync(Path.Combine("Public", "Icons", "RepeatAll.png"), accentHex),
                _ => ImageHelper.GetBundledIconDataUri(ThemeIcon("RepeatOff.png"))
            };
            var saveUri = isSaved
                ? await ImageHelper.GetTintedIconDataUriAsync(Path.Combine("Public", "Icons", "Check.png"), accentHex)
                : ImageHelper.GetBundledIconDataUri(ThemeIcon("Add.png"));

            var shuffleBmp = await DecodeDataUriAsync(shuffleUri);
            var repeatBmp = await DecodeDataUriAsync(repeatUri);
            var saveBmp = await DecodeDataUriAsync(saveUri);

            MediumShuffleIcon.Source = shuffleBmp;
            LargeShuffleIcon.Source = shuffleBmp;
            MediumRepeatIcon.Source = repeatBmp;
            LargeRepeatIcon.Source = repeatBmp;
            MediumSaveIcon.Source = saveBmp;
            LargeSaveIcon.Source = saveBmp;
        }
        catch
        {
        }
    }

    private async Task UpdateProgressImagesAsync(double progress, bool isDark, string accentHex)
    {
        try
        {
            var dataUri = await ImageHelper.CreateProgressBarDataUriAsync(progress, isDark, accentHex);
            var bmp = await DecodeDataUriAsync(dataUri);
            if (bmp is null)
            {
                return;
            }

            SmallProgressImage.Source = bmp;
            MediumProgressImage.Source = bmp;
            LargeProgressImage.Source = bmp;
        }
        catch
        {
        }
    }

    private static void SetAnimatedVisibility(FrameworkElement element, bool visible, bool animate)
    {
        var targetVis = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!animate)
        {
            element.Visibility = targetVis;
            element.Opacity = visible ? 1.0 : 0.0;
            return;
        }

        if (element.Visibility == targetVis && (visible ? element.Opacity >= 0.99 : element.Opacity <= 0.01))
        {
            return;
        }

        element.Tag = visible;
        if (visible && element.Visibility == Visibility.Collapsed)
        {
            element.Opacity = 0.0;
            element.Visibility = Visibility.Visible;
        }

        var anim = new DoubleAnimation
        {
            To = visible ? 1.0 : 0.0,
            Duration = TimeSpan.FromMilliseconds(180),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(anim, element);
        Storyboard.SetTargetProperty(anim, "Opacity");

        var sb = new Storyboard();
        sb.Children.Add(anim);
        sb.Completed += (_, _) =>
        {
            if (element.Tag is bool stillVisible && !stillVisible)
            {
                element.Visibility = Visibility.Collapsed;
            }
        };
        sb.Begin();
    }

    private static void FadeInElement(FrameworkElement element)
    {
        element.Opacity = 0.35;
        var anim = new DoubleAnimation
        {
            To = 1.0,
            Duration = TimeSpan.FromMilliseconds(180),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(anim, element);
        Storyboard.SetTargetProperty(anim, "Opacity");
        var sb = new Storyboard();
        sb.Children.Add(anim);
        sb.Begin();
    }

    private static void PulseArtBorder(FrameworkElement border)
    {
        if (border.RenderTransform is not ScaleTransform st)
        {
            st = new ScaleTransform();
            border.RenderTransform = st;
            border.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var animX = new DoubleAnimation
        {
            From = 0.88,
            To = 1.0,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = ease
        };
        var animY = new DoubleAnimation
        {
            From = 0.88,
            To = 1.0,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = ease
        };

        Storyboard.SetTarget(animX, st);
        Storyboard.SetTargetProperty(animX, "ScaleX");
        Storyboard.SetTarget(animY, st);
        Storyboard.SetTargetProperty(animY, "ScaleY");

        var sb = new Storyboard();
        sb.Children.Add(animX);
        sb.Children.Add(animY);
        sb.Begin();
    }

    private async Task LoadUserProfileAsync()
    {
        if (_auth.LoadCachedUserProfile() is { } cached)
        {
            ApplyUserProfile(cached);
        }

        var profile = await _auth.GetCurrentUserProfileAsync();
        if (!_auth.IsAuthenticated)
        {
            RefreshAuthStatus();
            return;
        }

        if (profile is not null)
        {
            ApplyUserProfile(profile);
        }
        else if (_auth.LastRateLimitRetryAfter is { } retryAfter && _auth.LoadCachedUserProfile() is null)
        {
            ConnectionSubtitle.Text = retryAfter.TotalHours >= 1
                ? $"Spotify rate-limited (~{Math.Ceiling(retryAfter.TotalHours):0}h cooldown)"
                : $"Spotify rate-limited (~{Math.Max(1, (int)Math.Ceiling(retryAfter.TotalMinutes))}m cooldown)";
            ConnectionSubtitle.Visibility = Visibility.Visible;
        }
    }

    private void ApplyUserProfile(SpotifyUserProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.DisplayName))
        {
            return;
        }

        UserNameText.Text = profile.DisplayName;

        var details = new List<string>();
        if (!string.IsNullOrWhiteSpace(profile.Id))
        {
            details.Add($"@{profile.Id}");
        }
        if (profile.Followers is int followers)
        {
            details.Add($"{followers:N0} {(followers == 1 ? "follower" : "followers")}");
        }
        UserDetailsText.Text = string.Join(" · ", details);

        UserAvatar.DisplayName = profile.DisplayName;
        UserAvatar.ProfilePicture = Uri.TryCreate(profile.ImageUrl, UriKind.Absolute, out var uri)
            ? new BitmapImage(uri)
            : null;

        if (Uri.TryCreate(profile.ProfileUrl, UriKind.Absolute, out var profileUri))
        {
            OpenProfileButton.NavigateUri = profileUri;
            OpenProfileButton.Visibility = Visibility.Visible;
        }
        else
        {
            OpenProfileButton.NavigateUri = null;
            OpenProfileButton.Visibility = Visibility.Collapsed;
        }

        UserProfilePanel.Visibility = Visibility.Visible;
    }

    private async void OnPrivacyDetailClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string key })
        {
            return;
        }

        string title;
        string summary;
        string codePreview;

        switch (key)
        {
            case "pkce":
                title = "OAuth 2.0 with PKCE";
                summary = "From SpotifyAuthService.cs — Greenroom generates a cryptographic code verifier and SHA-256 challenge, then opens Spotify's official login page and listens once on http://127.0.0.1:8888/callback/.";
                codePreview = """
                    var verifier = GenerateCodeVerifier();
                    var challenge = GenerateCodeChallenge(verifier); // SHA-256 Base64Url
                    var state = Guid.NewGuid().ToString("N");

                    var authUrl = "https://accounts.spotify.com/authorize?" +
                                  $"client_id={Uri.EscapeDataString(clientId)}" +
                                  "&response_type=code" +
                                  $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
                                  "&code_challenge_method=S256" +
                                  $"&code_challenge={Uri.EscapeDataString(challenge)}" +
                                  $"&state={Uri.EscapeDataString(state)}" +
                                  $"&scope={Uri.EscapeDataString(Scopes)}";

                    // Token exchange: POST https://accounts.spotify.com/api/token
                    // grant_type=authorization_code & code_verifier=<verifier>
                    """;
                break;

            case "storage":
                title = "Local-Only Storage";
                summary = "All files stay inside your local Windows app data folder. Clicking Disconnect clears your saved access and refresh tokens.";
                var configJson = System.Text.Json.JsonSerializer.Serialize(
                    _config,
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
                var dataFolder = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Greenroom");
                codePreview = $$"""
                    // Folder: {{dataFolder}}

                    // 1. spotify.json (tokens redacted)
                    {
                      "ClientId": "<your-spotify-client-id>",
                      "AccessToken": "<redacted-oauth-access-token>",
                      "RefreshToken": "<redacted-oauth-refresh-token>",
                      "ExpiresAtUtc": "2026-12-01T15:30:00Z",
                      "GrantedScopes": "user-read-currently-playing ..."
                    }

                    // 2. widget_config.json (your current settings)
                    {{configJson}}
                    """;
                break;

            case "api":
                title = "Direct Spotify API Requests";
                summary = "From SpotifyService.cs & SpotifyAuthService.cs — Every request is sent directly to Spotify's official HTTPS endpoints with your Bearer token.";
                codePreview = """
                    // Header sent on each request:
                    Authorization: Bearer <access_token>

                    // Endpoints called by Greenroom:
                    GET  https://api.spotify.com/v1/me
                    GET  https://api.spotify.com/v1/me/player?additional_types=track,episode
                    GET  https://api.spotify.com/v1/me/player/queue
                    GET  https://api.spotify.com/v1/me/player/recently-played?limit=1
                    PUT  https://api.spotify.com/v1/me/player/play | pause
                    POST https://api.spotify.com/v1/me/player/next | previous
                    PUT  https://api.spotify.com/v1/me/player/shuffle?state={bool}
                    PUT  https://api.spotify.com/v1/me/player/repeat?state={mode}
                    GET  https://api.spotify.com/v1/me/library/contains?uris={uri}
                    PUT  https://api.spotify.com/v1/me/library?uris={uri}
                    GET  https://api.spotify.com/v1/search?q={query}&type=track&limit=10
                    """;
                break;

            case "scopes":
                title = "Minimal Scopes";
                summary = "Exact Scopes constant requested in SpotifyAuthService.cs and why each permission is needed:";
                codePreview = """
                    private const string Scopes =
                        "user-read-currently-playing " +
                        "user-read-playback-state " +
                        "user-modify-playback-state " +
                        "user-library-read " +
                        "user-library-modify " +
                        "user-read-recently-played";

                    // Scope breakdown:
                    // - user-read-currently-playing  -> current track, artist, album, progress
                    // - user-read-playback-state     -> play/pause, shuffle, repeat, queue
                    // - user-modify-playback-state   -> widget play, pause, next, prev, shuffle, repeat
                    // - user-library-read            -> show heart/saved state on tracks
                    // - user-library-modify          -> Save / Unsave track button in widget
                    // - user-read-recently-played    -> fallback track when Spotify is idle
                    """;
                break;

            default:
                return;
        }

        var contentStack = new StackPanel { Spacing = 12 };
        contentStack.Children.Add(new TextBlock
        {
            Text = summary,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });

        var codeViewer = new ScrollViewer
        {
            MaxHeight = 320,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock
            {
                Text = codePreview,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.NoWrap
            }
        };

        var codeBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12),
            BorderThickness = new Thickness(1),
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            Child = codeViewer
        };
        contentStack.Children.Add(codeBorder);

        var dialog = new ContentDialog
        {
            Title = title,
            Content = contentStack,
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot
        };

        await dialog.ShowAsync();
    }

    private void UpdateSpotifyBrandLogos()
    {
        var isDark = RootGrid.ActualTheme == ElementTheme.Dark;
        var uri = new Uri(isDark
            ? "ms-appx:///Assets/Spotify_Full_Logo_RGB_White.png"
            : "ms-appx:///Assets/Spotify_Full_Logo_RGB_Black.png");
        var bmp = new BitmapImage(uri);
        AboutSpotifyLogo.Source = bmp;
    }

    private void PopulateAboutVersion()
    {
        var pkgVersion = Windows.ApplicationModel.Package.Current.Id.Version;
        var versionStr = $"{pkgVersion.Major}.{pkgVersion.Minor}.{pkgVersion.Build}.{pkgVersion.Revision}";
        var infoAttr = typeof(App).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault();
        var buildNumber = infoAttr?.InformationalVersion.Split('+').Skip(1).FirstOrDefault();
        AboutVersionText.Text = string.IsNullOrWhiteSpace(buildNumber)
            ? versionStr
            : $"{versionStr} (Build {buildNumber})";
    }

    private void OnBottomExpanderExpanding(Expander sender, ExpanderExpandingEventArgs args)
    {
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            SettingsScrollViewer.UpdateLayout();
            SettingsScrollViewer.ChangeView(null, SettingsScrollViewer.ScrollableHeight, null, false);
        });
    }
}
