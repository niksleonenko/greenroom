using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Windows.Widgets;
using Microsoft.Windows.Widgets.Providers;
using Windows.UI.ViewManagement;

namespace Greenroom;

/// <summary>
/// Tracks runtime state for an individual pinned widget instance.
/// </summary>
internal sealed class WidgetConfig
{
    public bool ShowProgress { get; set; } = true;
    public bool ShowAlbum { get; set; } = true;
    public int QueueCount { get; set; } = 3;
    public bool ShowExtraControls { get; set; } = true;
    public string ArtStyle { get; set; } = "current";
    public string SmallArtPosition { get; set; } = "left";
    public string LargeArtPosition { get; set; } = "default";
    public string AccentColor { get; set; } = "default";

    public static string ResolveAccentHex(string? setting, UISettings? ui = null)
    {
        if (string.Equals(setting, "dynamic", StringComparison.OrdinalIgnoreCase))
        {
            var c = (ui ?? new UISettings()).GetColorValue(UIColorType.Accent);
            return $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        }

        if (!string.IsNullOrWhiteSpace(setting) &&
            setting.StartsWith('#') &&
            setting.Length == 7)
        {
            return setting.ToUpperInvariant();
        }

        return "#1DB954";
    }

    public static string ConfigPath => Path.Combine(SpotifyAuthService.StoreDirectory, "widget_config.json");

    public static WidgetConfig LoadFromDisk()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                return FromCustomState(File.ReadAllText(ConfigPath));
            }
        }
        catch
        {
        }

        return new WidgetConfig();
    }

    public void SaveToDisk()
    {
        try
        {
            Directory.CreateDirectory(SpotifyAuthService.StoreDirectory);
            File.WriteAllText(ConfigPath, ToCustomState());
        }
        catch
        {
        }
    }

    public static WidgetConfig FromCustomState(string? customState)
    {
        if (!string.IsNullOrWhiteSpace(customState))
        {
            try
            {
                var cfg = JsonSerializer.Deserialize<WidgetConfig>(customState);
                if (cfg is not null)
                {
                    cfg.QueueCount = Math.Clamp(cfg.QueueCount, 0, 3);
                    cfg.ArtStyle = cfg.ArtStyle is "rounded" or "circle" ? cfg.ArtStyle : "current";
                    cfg.SmallArtPosition = cfg.SmallArtPosition is "right" ? "right" : "left";
                    cfg.LargeArtPosition = cfg.LargeArtPosition is "left" or "right" ? cfg.LargeArtPosition : "default";
                    cfg.AccentColor = string.IsNullOrWhiteSpace(cfg.AccentColor) ? "default" : cfg.AccentColor;
                    return cfg;
                }
            }
            catch
            {
                // Ignore invalid CustomState JSON and fall back to defaults.
            }
        }

        return new WidgetConfig();
    }

    public string ToCustomState() => JsonSerializer.Serialize(this);
}

internal sealed class CompactWidgetInfo
{
    public required string WidgetId { get; init; }
    public required string WidgetName { get; init; }
    public string CustomState { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public bool IsCustomizing { get; set; }
    public bool HasSentTemplate { get; set; }
    public WidgetSize Size { get; set; } = WidgetSize.Medium;
    public WidgetConfig Config { get; set; } = new();
    public string? LastRenderedSignature { get; set; }
}

/// <summary>
/// Implements <see cref="IWidgetProvider"/> and <see cref="IWidgetProvider2"/> to handle lifecycle events,
/// customization, and user actions from the Windows 11 Widgets Board for the Spotify widget.
/// </summary>
public sealed class WidgetProvider : IWidgetProvider, IWidgetProvider2
{
    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);
    private const string NowPlayingWidgetId = "NowPlaying_Widget";
    private const string NowPlayingTemplateFile = "NowPlayingWidgetTemplate.json";
    private const string NowPlayingCustomizeTemplateFile = "NowPlayingCustomizeTemplate.json";

    private static readonly ConcurrentDictionary<string, CompactWidgetInfo> RunningWidgets = new();
    private static readonly SpotifyAuthService SpotifyAuth = new();
    private static readonly SpotifyService Spotify = new(SpotifyAuth);
    private static readonly UISettings UiSettings = new();
    private static readonly FileSystemWatcher? StoreWatcher;
    private static CancellationTokenSource? _storeWatchDebounceCts;

    static WidgetProvider()
    {
        UiSettings.ColorValuesChanged += (_, _) =>
        {
            foreach (var info in RunningWidgets.Values)
            {
                if (info.WidgetName == NowPlayingWidgetId && info.IsActive)
                {
                    UpdateWidget(info);
                }
            }
        };

        try
        {
            Directory.CreateDirectory(SpotifyAuthService.StoreDirectory);
            StoreWatcher = new FileSystemWatcher(SpotifyAuthService.StoreDirectory, "*.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime,
                EnableRaisingEvents = true
            };
            StoreWatcher.Changed += OnStoreFileChanged;
            StoreWatcher.Created += OnStoreFileChanged;
            StoreWatcher.Deleted += OnStoreFileChanged;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to watch Spotify store: {ex.Message}");
        }
    }

    private static void OnStoreFileChanged(object sender, FileSystemEventArgs e)
    {
        var previous = Interlocked.Exchange(ref _storeWatchDebounceCts, new CancellationTokenSource());
        previous?.Cancel();
        previous?.Dispose();

        var cts = _storeWatchDebounceCts;
        if (cts is null)
        {
            return;
        }

        bool isConfig = string.Equals(e.Name, "widget_config.json", StringComparison.OrdinalIgnoreCase);
        bool isAuth = string.Equals(e.Name, SpotifyAuthService.StoreFileName, StringComparison.OrdinalIgnoreCase);
        if (!isConfig && !isAuth)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(150, cts.Token);
                if (isConfig)
                {
                    var latest = WidgetConfig.LoadFromDisk();
                    foreach (var info in RunningWidgets.Values)
                    {
                        info.Config = WidgetConfig.FromCustomState(latest.ToCustomState());
                        info.CustomState = info.Config.ToCustomState();
                    }
                    RefreshAllWidgets();
                }
                else if (isAuth && SpotifyAuth.ReloadIfChanged())
                {
                    Spotify.ClearCache();
                    RefreshAllWidgets();
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Failed to handle Spotify store change: {ex.Message}");
            }
        });
    }

    public static void RefreshAllWidgets()
    {
        foreach (var info in RunningWidgets.Values)
        {
            if (info.WidgetName == NowPlayingWidgetId)
            {
                UpdateWidget(info, includeTemplate: true);
            }
        }
    }

    public WidgetProvider()
    {
        RecoverRunningWidgets();
    }

    public void CreateWidget(WidgetContext widgetContext)
    {
        var cfg = WidgetConfig.LoadFromDisk();
        var info = new CompactWidgetInfo
        {
            WidgetId = widgetContext.Id,
            WidgetName = widgetContext.DefinitionId,
            CustomState = cfg.ToCustomState(),
            Config = cfg,
            Size = widgetContext.Size,
            IsActive = widgetContext.IsActive
        };

        RunningWidgets[widgetContext.Id] = info;
        UpdateWidget(info, includeTemplate: true);
    }

    public void DeleteWidget(string widgetId, string customState)
    {
        RunningWidgets.TryRemove(widgetId, out _);
    }

    public void OnActionInvoked(WidgetActionInvokedArgs actionInvokedArgs)
    {
        var widgetId = actionInvokedArgs.WidgetContext.Id;
        if (!RunningWidgets.TryGetValue(widgetId, out var info))
        {
            return;
        }

        switch (actionInvokedArgs.Verb)
        {
            case "spotify_login":
                try
                {
                    AllowSetForegroundWindow(-1);
                    var appExePath = Path.Combine(AppContext.BaseDirectory, "Greenroom.exe");
                    Process.Start(new ProcessStartInfo(appExePath) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    UpdateWidget(info, includeTemplate: true, errorOverride: $"Unable to open Greenroom: {ex.Message}");
                }
                break;

            case "spotify_logout":
                info.IsCustomizing = false;
                SpotifyAuth.Logout();
                Spotify.ClearCache();
                UpdateWidget(info, includeTemplate: true);
                break;

            case "customize_save":
                ApplyCustomizationInput(info, actionInvokedArgs.Data);
                info.IsCustomizing = false;
                UpdateWidget(info, includeTemplate: true);
                break;

            case "customize_cancel":
                info.IsCustomizing = false;
                UpdateWidget(info, includeTemplate: true);
                break;

            case "spotify_refresh":
                UpdateWidget(info);
                break;

            case "media_shuffle":
            case "media_prev":
            case "media_play_pause":
            case "media_next":
            case "media_repeat":
            case "media_save_toggle":
                var controlError = Spotify.ExecuteControlAsync(actionInvokedArgs.Verb).GetAwaiter().GetResult();
                UpdateWidget(info, includeTemplate: !SpotifyAuth.IsAuthenticated, errorOverride: controlError);
                break;
        }
    }

    public void OnWidgetContextChanged(WidgetContextChangedArgs contextChangedArgs)
    {
        var ctx = contextChangedArgs.WidgetContext;
        if (RunningWidgets.TryGetValue(ctx.Id, out var info))
        {
            info.Size = ctx.Size;
            info.IsActive = ctx.IsActive;
            if (info.IsCustomizing)
            {
                return;
            }

            // Push cached snapshot immediately (zero network delay) so resizing doesn't show empty space.
            if (Spotify.CachedSnapshot is not null)
            {
                UpdateWidget(info, includeTemplate: !info.HasSentTemplate, useCachedOnly: true);
            }

            if (ctx.Size == WidgetSize.Large || Spotify.CachedSnapshot is null)
            {
                _ = Task.Run(() => UpdateWidget(info, includeTemplate: false));
            }
        }
    }

    public void OnCustomizationRequested(WidgetCustomizationRequestedArgs customizationRequestedArgs)
    {
        var ctx = customizationRequestedArgs.WidgetContext;
        var info = RunningWidgets.GetOrAdd(ctx.Id, _ => new CompactWidgetInfo
        {
            WidgetId = ctx.Id,
            WidgetName = ctx.DefinitionId,
            CustomState = customizationRequestedArgs.CustomState ?? string.Empty,
            Config = WidgetConfig.FromCustomState(customizationRequestedArgs.CustomState),
            Size = ctx.Size,
            IsActive = ctx.IsActive
        });

        info.IsCustomizing = true;
        PushCustomizationCard(info);
    }

    public void Activate(WidgetContext widgetContext)
    {
        var widgetId = widgetContext.Id;
        if (RunningWidgets.TryGetValue(widgetId, out var info))
        {
            info.IsActive = true;
            info.Size = widgetContext.Size;
            if (info.IsCustomizing)
            {
                PushCustomizationCard(info);
                return;
            }

            UpdateWidget(info, includeTemplate: !info.HasSentTemplate);
        }
    }

    public void Deactivate(string widgetId)
    {
        if (RunningWidgets.TryGetValue(widgetId, out var info))
        {
            info.IsActive = false;
        }
    }

    private static string ExtractClientId(string? actionDataJson)
    {
        if (!string.IsNullOrWhiteSpace(actionDataJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(actionDataJson);
                if (doc.RootElement.TryGetProperty("clientId", out var prop) &&
                    prop.ValueKind == JsonValueKind.String)
                {
                    return prop.GetString() ?? string.Empty;
                }
            }
            catch
            {
                // Ignore malformed action payload and fall back to stored ClientId.
            }
        }

        return SpotifyAuth.ClientId;
    }

    private static void RecoverRunningWidgets()
    {
        try
        {
            var widgetInfos = WidgetManager.GetDefault().GetWidgetInfos();
            if (widgetInfos is null)
            {
                return;
            }

            foreach (var widgetInfo in widgetInfos)
            {
                var ctx = widgetInfo.WidgetContext;
                var cfg = File.Exists(WidgetConfig.ConfigPath)
                    ? WidgetConfig.LoadFromDisk()
                    : WidgetConfig.FromCustomState(widgetInfo.CustomState);
                RunningWidgets.TryAdd(ctx.Id, new CompactWidgetInfo
                {
                    WidgetId = ctx.Id,
                    WidgetName = ctx.DefinitionId,
                    CustomState = cfg.ToCustomState(),
                    Config = cfg,
                    IsActive = ctx.IsActive,
                    Size = ctx.Size
                });
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to recover running widgets: {ex.Message}");
        }
    }

    private static bool IsDarkTheme()
    {
        var bg = UiSettings.GetColorValue(UIColorType.Background);
        return (bg.R + bg.G + bg.B) < 384;
    }

    private static void UpdateWidget(CompactWidgetInfo info, bool includeTemplate = false, string? errorOverride = null, bool useCachedOnly = false)
    {
        if (info.WidgetName != NowPlayingWidgetId)
        {
            return;
        }

        var accentHex = WidgetConfig.ResolveAccentHex(info.Config.AccentColor, UiSettings);
        var snapshot = useCachedOnly && Spotify.CachedSnapshot is not null
            ? Spotify.CachedSnapshot
            : Spotify.GetSnapshotAsync(errorOverride, IsDarkTheme(), info.Size == WidgetSize.Large, accentHex).GetAwaiter().GetResult();

        PushSnapshotToWidget(info, snapshot, includeTemplate, onlyIfChanged: false);
    }

    private static void ApplyCustomizationInput(CompactWidgetInfo info, string? actionDataJson)
    {
        if (string.IsNullOrWhiteSpace(actionDataJson))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(actionDataJson);
            var root = doc.RootElement;

            if (root.TryGetProperty("showProgress", out var sp))
            {
                info.Config.ShowProgress = !string.Equals(sp.GetString(), "false", StringComparison.OrdinalIgnoreCase);
            }
            if (root.TryGetProperty("showAlbum", out var sa))
            {
                info.Config.ShowAlbum = !string.Equals(sa.GetString(), "false", StringComparison.OrdinalIgnoreCase);
            }
            if (root.TryGetProperty("showExtraControls", out var sc))
            {
                info.Config.ShowExtraControls = !string.Equals(sc.GetString(), "false", StringComparison.OrdinalIgnoreCase);
            }
            if (root.TryGetProperty("queueCount", out var qc) && int.TryParse(qc.GetString(), out int qCount))
            {
                info.Config.QueueCount = Math.Clamp(qCount, 0, 3);
            }
            if (root.TryGetProperty("artStyle", out var art))
            {
                var style = art.GetString();
                info.Config.ArtStyle = style is "rounded" or "circle" ? style : "current";
            }

            info.CustomState = info.Config.ToCustomState();
        }
        catch
        {
            // Ignore malformed customization input.
        }
    }

    private static void PushCustomizationCard(CompactWidgetInfo info)
    {
        var templatePath = Path.Combine(AppContext.BaseDirectory, "Templates", NowPlayingCustomizeTemplateFile);
        if (!File.Exists(templatePath))
        {
            Console.Error.WriteLine($"Missing customization template file: {templatePath}");
            return;
        }

        string IconPath(string fileName) => IsDarkTheme()
            ? Path.Combine("Public", "Icons", fileName)
            : Path.Combine("Public", "Icons", "Light", fileName);

        var dataJson = JsonSerializer.Serialize(new
        {
            isAuthenticated = SpotifyAuth.IsAuthenticated,
            showProgress = info.Config.ShowProgress ? "true" : "false",
            showAlbum = info.Config.ShowAlbum ? "true" : "false",
            showExtraControls = info.Config.ShowExtraControls ? "true" : "false",
            queueCount = info.Config.QueueCount.ToString(),
            artStyle = info.Config.ArtStyle,
            timelineIconUrl = ImageHelper.GetBundledIconDataUri(IconPath("Timeline.png")),
            albumIconUrl = ImageHelper.GetBundledIconDataUri(IconPath("Album.png")),
            controlsIconUrl = ImageHelper.GetBundledIconDataUri(IconPath("Controls.png")),
            queueIconUrl = ImageHelper.GetBundledIconDataUri(IconPath("Queue.png")),
            artworkIconUrl = ImageHelper.GetBundledIconDataUri(IconPath("Artwork.png")),
            saveIconUrl = ImageHelper.GetBundledIconDataUri(IconPath("Save.png")),
            cancelIconUrl = ImageHelper.GetBundledIconDataUri(IconPath("Cancel.png")),
            signOutIconUrl = ImageHelper.GetBundledIconDataUri(IconPath("SignOut.png"))
        });

        var options = new WidgetUpdateRequestOptions(info.WidgetId)
        {
            Template = File.ReadAllText(templatePath),
            Data = dataJson,
            CustomState = info.CustomState
        };

        info.HasSentTemplate = false;
        info.LastRenderedSignature = null;
        WidgetManager.GetDefault().UpdateWidget(options);
    }

    private static string BuildSignature(CompactWidgetInfo info, SpotifySnapshot snapshot)
    {
        var queueSig = info.Size == WidgetSize.Large
            ? string.Join(",", snapshot.Queue.Take(info.Config.QueueCount).Select(q => $"{q.Title}:{q.Artist}"))
            : string.Empty;
        var accentHex = WidgetConfig.ResolveAccentHex(info.Config.AccentColor, UiSettings);
        return string.Join("|",
            info.Size,
            info.CustomState,
            accentHex,
            snapshot.IsAuthenticated,
            snapshot.HasMedia,
            snapshot.Title,
            snapshot.Artist,
            snapshot.Album,
            snapshot.ThumbnailUrl,
            snapshot.IsPlaying,
            snapshot.IsSaved,
            snapshot.IsShuffle,
            snapshot.RepeatState,
            snapshot.ErrorMessage,
            queueSig);
    }

    private static void PushSnapshotToWidget(CompactWidgetInfo info, SpotifySnapshot snapshot, bool includeTemplate, bool onlyIfChanged)
    {
        var signature = BuildSignature(info, snapshot);
        if (onlyIfChanged && !includeTemplate && info.HasSentTemplate && signature == info.LastRenderedSignature)
        {
            return;
        }

        info.LastRenderedSignature = signature;
        var visibleQueue = snapshot.Queue.Take(info.Config.QueueCount).ToList();
        var resolvedThumb = info.Config.ArtStyle == "rounded"
            ? ImageHelper.CreateRoundedArtworkDataUriAsync(snapshot.ThumbnailUrl).GetAwaiter().GetResult()
            : snapshot.ThumbnailUrl;

        var dataJson = JsonSerializer.Serialize(new
        {
            widgetSize = info.Size.ToString().ToLowerInvariant(),
            showProgress = info.Config.ShowProgress,
            showAlbum = info.Config.ShowAlbum,
            showExtraControls = info.Config.ShowExtraControls,
            queueCount = info.Config.QueueCount,
            artStyle = info.Config.ArtStyle,
            smallArtPosition = info.Config.SmallArtPosition,
            largeArtPosition = info.Config.LargeArtPosition,
            isAuthenticated = snapshot.IsAuthenticated,
            hasMedia = snapshot.HasMedia,
            hasQueue = visibleQueue.Count > 0,
            queue = visibleQueue.Select(q => new
            {
                title = q.Title,
                artist = q.Artist,
                imageUrl = info.Config.ArtStyle == "rounded"
                    ? ImageHelper.CreateRoundedArtworkDataUriAsync(q.ImageUrl).GetAwaiter().GetResult()
                    : q.ImageUrl,
                durationText = q.DurationText,
                artStyle = info.Config.ArtStyle
            }),
            clientId = snapshot.ClientId,
            errorMessage = snapshot.ErrorMessage,
            appIconUrl = snapshot.AppIconUrl,
            openAppIconUrl = ImageHelper.GetBundledIconDataUri(
                IsDarkTheme() ? "Public/Icons/OpenApp.png" : "Public/Icons/Light/OpenApp.png"),
            thumbnailUrl = resolvedThumb,
            shuffleIconUrl = snapshot.ShuffleIconUrl,
            shuffleTooltip = snapshot.ShuffleTooltip,
            prevIconUrl = snapshot.PrevIconUrl,
            playPauseIconUrl = snapshot.PlayPauseIconUrl,
            nextIconUrl = snapshot.NextIconUrl,
            repeatIconUrl = snapshot.RepeatIconUrl,
            repeatTooltip = snapshot.RepeatTooltip,
            saveIconUrl = snapshot.SaveIconUrl,
            saveTooltip = snapshot.SaveTooltip,
            title = snapshot.Title,
            artist = snapshot.Artist,
            album = snapshot.Album,
            deviceInfo = snapshot.DeviceInfo,
            positionText = snapshot.PositionText,
            durationText = snapshot.DurationText,
            progressBarUrl = snapshot.ProgressBarUrl,
            playbackFlags = snapshot.PlaybackFlags,
            playPauseLabel = snapshot.PlayPauseLabel
        });

        var updateOptions = new WidgetUpdateRequestOptions(info.WidgetId)
        {
            Data = dataJson,
            CustomState = info.CustomState
        };

        if (includeTemplate || !info.HasSentTemplate)
        {
            var templatePath = Path.Combine(AppContext.BaseDirectory, "Templates", NowPlayingTemplateFile);
            if (!File.Exists(templatePath))
            {
                Console.Error.WriteLine($"Missing template file: {templatePath}");
                return;
            }

            updateOptions.Template = File.ReadAllText(templatePath);
            info.HasSentTemplate = true;
        }

        WidgetManager.GetDefault().UpdateWidget(updateOptions);
    }
}
