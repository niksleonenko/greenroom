using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Greenroom;

internal sealed record SpotifySnapshot(
    bool IsAuthenticated,
    string ClientId,
    string ErrorMessage,
    string AppIconUrl,
    string ThumbnailUrl,
    string ShuffleIconUrl,
    string ShuffleTooltip,
    string PrevIconUrl,
    string PlayPauseIconUrl,
    string NextIconUrl,
    string RepeatIconUrl,
    string RepeatTooltip,
    string SaveIconUrl,
    string SaveTooltip,
    string Title,
    string Artist,
    string Album,
    string DeviceInfo,
    string PositionText,
    string DurationText,
    string TimelineText,
    double ProgressPercent,
    string ProgressBarUrl,
    string PlaybackFlags,
    string PlayPauseLabel,
    bool IsPlaying,
    bool IsSaved,
    bool IsShuffle,
    string RepeatState,
    bool HasMedia,
    List<QueueTrackItem> Queue);

internal sealed record QueueTrackItem(
    string Title,
    string Artist,
    string ImageUrl,
    string DurationText);

/// <summary>
/// Queries the Spotify Web API (/v1/me/player and /v1/me/tracks) for playback metadata
/// and dispatches playback + library save commands.
/// </summary>
internal sealed class SpotifyService
{
    private static readonly string SnapshotCachePath = Path.Combine(
        SpotifyAuthService.StoreDirectory,
        "last_snapshot.json");

    private readonly SpotifyAuthService _auth;
    private readonly HttpClient _http = new();
    private bool _lastIsPlaying;
    private bool _lastShuffleState;
    private string _lastRepeatState = "off";
    private string? _currentTrackId;
    private string? _currentLinkedTrackUri;
    private bool _currentIsSaved;
    private SpotifySnapshot? _lastSnapshot;
    private DateTimeOffset _rateLimitedUntilUtc;
    private readonly Dictionary<string, string> _squareArtworkCache = new(StringComparer.OrdinalIgnoreCase);
    private (string Uri, bool Saved, DateTimeOffset UntilUtc)? _optimisticSave;
    private (bool Shuffle, DateTimeOffset UntilUtc)? _optimisticShuffle;
    private (string Repeat, DateTimeOffset UntilUtc)? _optimisticRepeat;

    public SpotifySnapshot? CachedSnapshot => _lastSnapshot;

    public void ClearCache()
    {
        _lastSnapshot = null;
        try
        {
            if (File.Exists(SnapshotCachePath))
            {
                File.Delete(SnapshotCachePath);
            }
        }
        catch
        {
            // Ignore cache cleanup errors.
        }
    }

    public SpotifyService(SpotifyAuthService auth)
    {
        _auth = auth;
        if (_auth.IsAuthenticated)
        {
            _lastSnapshot = LoadCachedSnapshot();
        }
        else
        {
            ClearCache();
        }
    }

    public async Task<SpotifySnapshot> GetSnapshotAsync(string? errorOverride = null, bool isDarkTheme = true, bool includeQueue = false, string? accentHex = null)
    {
        string IconPath(string fileName) => isDarkTheme
            ? Path.Combine("Public", "Icons", fileName)
            : Path.Combine("Public", "Icons", "Light", fileName);

        var shuffleOffIcon = ImageHelper.GetBundledIconDataUri(IconPath("ShuffleOff.png"));
        var shuffleOnIcon = await ImageHelper.GetTintedIconDataUriAsync(Path.Combine("Public", "Icons", "ShuffleOn.png"), accentHex);
        var prevIcon = ImageHelper.GetBundledIconDataUri(IconPath("Previous.png"));
        var playIcon = ImageHelper.GetBundledIconDataUri(IconPath("Play.png"));
        var pauseIcon = ImageHelper.GetBundledIconDataUri(IconPath("Pause.png"));
        var nextIcon = ImageHelper.GetBundledIconDataUri(IconPath("Next.png"));
        var repeatOffIcon = ImageHelper.GetBundledIconDataUri(IconPath("RepeatOff.png"));
        var repeatAllIcon = await ImageHelper.GetTintedIconDataUriAsync(Path.Combine("Public", "Icons", "RepeatAll.png"), accentHex);
        var repeatOneIcon = await ImageHelper.GetTintedIconDataUriAsync(Path.Combine("Public", "Icons", "RepeatOne.png"), accentHex);
        var addIcon = ImageHelper.GetBundledIconDataUri(IconPath("Add.png"));
        var checkIcon = await ImageHelper.GetTintedIconDataUriAsync(Path.Combine("Public", "Icons", "Check.png"), accentHex);
        var audioIcon = ImageHelper.GetBundledIconDataUri(IconPath("Audio.png"));

        SpotifySnapshot EmptySnapshot(
            bool isAuth,
            string title,
            string artist,
            string deviceInfo = "",
            string? err = null) => new(
                IsAuthenticated: isAuth,
                ClientId: _auth.ClientId,
                ErrorMessage: err ?? errorOverride ?? string.Empty,
                AppIconUrl: audioIcon,
                ThumbnailUrl: audioIcon,
                ShuffleIconUrl: shuffleOffIcon,
                ShuffleTooltip: "Shuffle",
                PrevIconUrl: prevIcon,
                PlayPauseIconUrl: playIcon,
                NextIconUrl: nextIcon,
                RepeatIconUrl: repeatOffIcon,
                RepeatTooltip: "Repeat: Off",
                SaveIconUrl: addIcon,
                SaveTooltip: "Save to Liked Songs",
                Title: title,
                Artist: artist,
                Album: string.Empty,
                DeviceInfo: deviceInfo,
                PositionText: string.Empty,
                DurationText: string.Empty,
                TimelineText: string.Empty,
                ProgressPercent: 0,
                ProgressBarUrl: string.Empty,
                PlaybackFlags: string.Empty,
                PlayPauseLabel: "Play",
                IsPlaying: false,
                IsSaved: false,
                IsShuffle: false,
                RepeatState: "off",
                HasMedia: false,
                Queue: []);

        var token = await _auth.GetValidAccessTokenAsync();
        if (string.IsNullOrWhiteSpace(token))
        {
            ClearCache();
            _currentTrackId = null;
            _currentIsSaved = false;
            return EmptySnapshot(false, "Connect Spotify", string.Empty);
        }

        async Task<SpotifySnapshot?> TryGetCachedOrRecentAsync(string? errMsg)
        {
            if (_lastSnapshot is { HasMedia: true } cached)
            {
                var cachedRepeatIcon = cached.RepeatState switch
                {
                    "track" => repeatOneIcon,
                    "context" => repeatAllIcon,
                    _ => repeatOffIcon
                };
                var cachedProgressBar = cached.ProgressPercent > 0 || !string.IsNullOrEmpty(cached.DurationText)
                    ? await ImageHelper.CreateProgressBarDataUriAsync(cached.ProgressPercent, isDarkTheme, accentHex)
                    : string.Empty;

                var idle = cached with
                {
                    IsAuthenticated = true,
                    ClientId = _auth.ClientId,
                    ErrorMessage = errMsg ?? errorOverride ?? string.Empty,
                    AppIconUrl = audioIcon,
                    ShuffleIconUrl = cached.IsShuffle ? shuffleOnIcon : shuffleOffIcon,
                    PrevIconUrl = prevIcon,
                    PlayPauseIconUrl = playIcon,
                    NextIconUrl = nextIcon,
                    RepeatIconUrl = cachedRepeatIcon,
                    SaveIconUrl = cached.IsSaved ? checkIcon : addIcon,
                    ProgressBarUrl = cachedProgressBar,
                    PlayPauseLabel = "Play",
                    IsPlaying = false
                };
                _lastSnapshot = idle;
                return idle;
            }

            var recent = await TryFetchRecentlyPlayedAsync(token, isDarkTheme, audioIcon, shuffleOffIcon, prevIcon, playIcon, nextIcon, repeatOffIcon, addIcon, checkIcon, errMsg ?? errorOverride, accentHex);
            if (recent is not null)
            {
                _lastSnapshot = recent;
                SaveCachedSnapshot(recent);
            }
            return recent;
        }

        if (DateTimeOffset.UtcNow < _rateLimitedUntilUtc)
        {
            return await TryGetCachedOrRecentAsync(null)
                ?? EmptySnapshot(true, "Spotify Rate Limited", "Cooling down briefly before refreshing");
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.spotify.com/v1/me/player?additional_types=track,episode");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var res = await _http.SendAsync(req);
            if ((int)res.StatusCode == 429)
            {
                var retryAfter = res.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(30);
                _rateLimitedUntilUtc = DateTimeOffset.UtcNow.Add(retryAfter);
                return await TryGetCachedOrRecentAsync(null)
                    ?? EmptySnapshot(true, "Spotify Rate Limited", "Cooling down briefly before refreshing");
            }
            if (res.StatusCode == HttpStatusCode.Unauthorized)
            {
                _auth.Logout();
                ClearCache();
                _lastIsPlaying = false;
                _currentTrackId = null;
                _currentIsSaved = false;
                return EmptySnapshot(false, "Connect Spotify", string.Empty, err: errorOverride ?? "Spotify session expired. Please reconnect.");
            }

            if (res.StatusCode == HttpStatusCode.NoContent)
            {
                _lastIsPlaying = false;
                _currentTrackId = null;
                _currentIsSaved = false;
                return await TryGetCachedOrRecentAsync(null)
                    ?? EmptySnapshot(true, "Nothing Playing on Spotify", "Start playing a track on any Spotify device");
            }

            if (!res.IsSuccessStatusCode)
            {
                var err = errorOverride ?? $"Spotify API error ({(int)res.StatusCode})";
                return await TryGetCachedOrRecentAsync(err)
                    ?? EmptySnapshot(true, "Spotify Unavailable", $"HTTP {(int)res.StatusCode}", err: err);
            }

            var json = await res.Content.ReadAsStringAsync();
            var player = JsonSerializer.Deserialize<SpotifyPlayerState>(json);
            if (player?.Item is null)
            {
                _lastIsPlaying = false;
                _currentTrackId = null;
                _currentIsSaved = false;
                return await TryGetCachedOrRecentAsync(null)
                    ?? EmptySnapshot(true, "Nothing Playing on Spotify", "Open Spotify and play a track", player?.Device?.Name ?? string.Empty);
            }

            _lastIsPlaying = player.IsPlaying;
            _lastShuffleState = _optimisticShuffle is { } optShuffle && DateTimeOffset.UtcNow < optShuffle.UntilUtc
                ? optShuffle.Shuffle
                : player.ShuffleState;
            _lastRepeatState = _optimisticRepeat is { } optRepeat && DateTimeOffset.UtcNow < optRepeat.UntilUtc
                ? optRepeat.Repeat
                : (string.IsNullOrWhiteSpace(player.RepeatState) ? "off" : player.RepeatState.ToLowerInvariant());
            _currentTrackId = !string.IsNullOrWhiteSpace(player.Item.Uri)
                ? player.Item.Uri
                : (!string.IsNullOrWhiteSpace(player.Item.Id) ? $"spotify:track:{player.Item.Id}" : null);
            _currentLinkedTrackUri = player.Item.LinkedFrom?.Uri;
            _currentIsSaved = await CheckTrackSavedAsync(token, _currentTrackId, _currentLinkedTrackUri);
            var queue = includeQueue ? await GetQueueAsync(token, audioIcon, 3) : [];

            var artists = player.Item.Artists is { Count: > 0 }
                ? string.Join(", ", player.Item.Artists.Select(a => a.Name).Where(n => !string.IsNullOrWhiteSpace(n)))
                : "Unknown Artist";

            var thumbUrl = await ResolveArtworkUrlAsync(token, player.Item, audioIcon);
            var positionText = player.Item.DurationMs > 0 ? FormatDuration(player.ProgressMs) : string.Empty;
            var durationText = player.Item.DurationMs > 0 ? FormatDuration(player.Item.DurationMs) : string.Empty;
            var timelineText = player.Item.DurationMs > 0
                ? $"{positionText} / {durationText}"
                : string.Empty;
            double progressPercent = player.Item.DurationMs > 0
                ? Math.Clamp(player.ProgressMs * 100.0 / player.Item.DurationMs, 0.0, 100.0)
                : 0.0;
            var progressBarUrl = player.Item.DurationMs > 0
                ? await ImageHelper.CreateProgressBarDataUriAsync(progressPercent, isDarkTheme, accentHex)
                : string.Empty;

            var flags = new List<string>();
            if (_lastShuffleState)
            {
                flags.Add("Shuffle");
            }
            if (_lastRepeatState != "off")
            {
                flags.Add(_lastRepeatState == "track" ? "Repeat Track" : "Repeat All");
            }

            var (repeatIcon, repeatTip) = _lastRepeatState switch
            {
                "track" => (repeatOneIcon, "Repeat: Track"),
                "context" => (repeatAllIcon, "Repeat: All"),
                _ => (repeatOffIcon, "Repeat: Off")
            };

            var deviceInfo = player.Device is not null && !string.IsNullOrWhiteSpace(player.Device.Name)
                ? $"{player.Device.Name} ({player.Device.Type})"
                : string.Empty;

            var snapshot = new SpotifySnapshot(
                IsAuthenticated: true,
                ClientId: _auth.ClientId,
                ErrorMessage: errorOverride ?? string.Empty,
                AppIconUrl: audioIcon,
                ThumbnailUrl: thumbUrl,
                ShuffleIconUrl: _lastShuffleState ? shuffleOnIcon : shuffleOffIcon,
                ShuffleTooltip: _lastShuffleState ? "Shuffle: On" : "Shuffle: Off",
                PrevIconUrl: prevIcon,
                PlayPauseIconUrl: player.IsPlaying ? pauseIcon : playIcon,
                NextIconUrl: nextIcon,
                RepeatIconUrl: repeatIcon,
                RepeatTooltip: repeatTip,
                SaveIconUrl: _currentIsSaved ? checkIcon : addIcon,
                SaveTooltip: _currentIsSaved ? "Saved in Liked Songs (click to remove)" : "Save to Liked Songs",
                Title: string.IsNullOrWhiteSpace(player.Item.Name) ? "Unknown Track" : player.Item.Name,
                Artist: artists,
                Album: player.Item.Album?.Name ?? string.Empty,
                DeviceInfo: deviceInfo,
                PositionText: positionText,
                DurationText: durationText,
                TimelineText: timelineText,
                ProgressPercent: progressPercent,
                ProgressBarUrl: progressBarUrl,
                PlaybackFlags: string.Join(" • ", flags),
                PlayPauseLabel: player.IsPlaying ? "Pause" : "Play",
                IsPlaying: player.IsPlaying,
                IsSaved: _currentIsSaved,
                IsShuffle: _lastShuffleState,
                RepeatState: _lastRepeatState,
                HasMedia: true,
                Queue: queue);

            _lastSnapshot = snapshot;
            SaveCachedSnapshot(snapshot);
            return snapshot;
        }
        catch (Exception ex)
        {
            if (_lastSnapshot is { HasMedia: true } cached)
            {
                return cached with
                {
                    ErrorMessage = errorOverride ?? ex.Message,
                    PlayPauseIconUrl = playIcon,
                    PlayPauseLabel = "Play",
                    IsPlaying = false
                };
            }

            return EmptySnapshot(true, "Spotify Connection Error", ex.Message, err: errorOverride ?? ex.Message);
        }
    }

    public async Task<string?> ExecuteControlAsync(string verb)
    {
        var token = await _auth.GetValidAccessTokenAsync();
        if (string.IsNullOrWhiteSpace(token))
        {
            return "Please connect Spotify first.";
        }

        if (verb == "media_save_toggle")
        {
            return await ToggleTrackSavedAsync(token);
        }

        var nextRepeat = _lastRepeatState switch
        {
            "off" => "context",
            "context" => "track",
            _ => "off"
        };

        (HttpMethod method, string endpoint) = verb switch
        {
            "media_shuffle" => (HttpMethod.Put, $"https://api.spotify.com/v1/me/player/shuffle?state={(!_lastShuffleState).ToString().ToLowerInvariant()}"),
            "media_prev" => (HttpMethod.Post, "https://api.spotify.com/v1/me/player/previous"),
            "media_next" => (HttpMethod.Post, "https://api.spotify.com/v1/me/player/next"),
            "media_play_pause" => _lastIsPlaying
                ? (HttpMethod.Put, "https://api.spotify.com/v1/me/player/pause")
                : (HttpMethod.Put, "https://api.spotify.com/v1/me/player/play"),
            "media_repeat" => (HttpMethod.Put, $"https://api.spotify.com/v1/me/player/repeat?state={nextRepeat}"),
            _ => (HttpMethod.Get, string.Empty)
        };

        if (string.IsNullOrEmpty(endpoint))
        {
            return null;
        }

        try
        {
            using var req = new HttpRequestMessage(method, endpoint);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var res = await _http.SendAsync(req);

            if (res.StatusCode == HttpStatusCode.Unauthorized)
            {
                _auth.Logout();
                _lastSnapshot = null;
                return "Spotify session expired. Please reconnect.";
            }

            if (res.StatusCode == HttpStatusCode.Forbidden)
            {
                return "Playback controls require Spotify Premium.";
            }

            if (!res.IsSuccessStatusCode)
            {
                return $"Spotify control failed ({(int)res.StatusCode}).";
            }

            if (verb == "media_shuffle")
            {
                _lastShuffleState = !_lastShuffleState;
                _optimisticShuffle = (_lastShuffleState, DateTimeOffset.UtcNow.AddSeconds(3));
            }
            else if (verb == "media_repeat")
            {
                _lastRepeatState = nextRepeat;
                _optimisticRepeat = (_lastRepeatState, DateTimeOffset.UtcNow.AddSeconds(3));
            }

            // Brief pause so Spotify's state reflects the command before re-querying.
            await Task.Delay(350);
            return null;
        }
        catch (Exception ex)
        {
            return $"Spotify control error: {ex.Message}";
        }
    }

    private async Task<List<QueueTrackItem>> GetQueueAsync(string token, string fallbackIconUrl, int limit)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.spotify.com/v1/me/player/queue");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var res = await _http.SendAsync(req);
            if (!res.IsSuccessStatusCode)
            {
                return [];
            }

            var json = await res.Content.ReadAsStringAsync();
            var data = JsonSerializer.Deserialize<QueueResponse>(json);
            if (data?.Queue is null)
            {
                return [];
            }

            return data.Queue
                .Where(t => !string.IsNullOrWhiteSpace(t.Name))
                .Take(limit)
                .Select(t => new QueueTrackItem(
                    Title: t.Name!,
                    Artist: t.Artists is { Count: > 0 }
                        ? string.Join(", ", t.Artists.Select(a => a.Name).Where(n => !string.IsNullOrWhiteSpace(n)))
                        : "Unknown Artist",
                    ImageUrl: PickThumbnailUrl(t.Album?.Images ?? t.Images) ?? fallbackIconUrl,
                    DurationText: t.DurationMs > 0 ? FormatDuration(t.DurationMs) : string.Empty))
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private async Task<bool> CheckTrackSavedAsync(string token, string? trackUri, string? linkedTrackUri)
    {
        if (string.IsNullOrWhiteSpace(trackUri) ||
            (!trackUri.StartsWith("spotify:track:", StringComparison.OrdinalIgnoreCase) &&
             !trackUri.StartsWith("spotify:episode:", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (_optimisticSave is { } opt &&
            string.Equals(opt.Uri, trackUri, StringComparison.OrdinalIgnoreCase) &&
            DateTimeOffset.UtcNow < opt.UntilUtc)
        {
            return opt.Saved;
        }

        var uris = !string.IsNullOrWhiteSpace(linkedTrackUri) &&
                   linkedTrackUri.StartsWith("spotify:track:", StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(linkedTrackUri, trackUri, StringComparison.OrdinalIgnoreCase)
            ? $"{trackUri},{linkedTrackUri}"
            : trackUri;

        try
        {
            using var req = new HttpRequestMessage(
                HttpMethod.Get,
                $"https://api.spotify.com/v1/me/library/contains?uris={Uri.EscapeDataString(uris)}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var res = await _http.SendAsync(req);
            if (!res.IsSuccessStatusCode)
            {
                return false;
            }

            var json = await res.Content.ReadAsStringAsync();
            var list = JsonSerializer.Deserialize<bool[]>(json);
            return list is { Length: > 0 } && list.Any(saved => saved);
        }
        catch
        {
            return false;
        }
    }

    private async Task<string?> ToggleTrackSavedAsync(string token)
    {
        if (string.IsNullOrWhiteSpace(_currentTrackId))
        {
            return "No active track to save.";
        }

        try
        {
            bool targetSaved = !_currentIsSaved;
            var method = targetSaved ? HttpMethod.Put : HttpMethod.Delete;
            using var req = new HttpRequestMessage(
                method,
                $"https://api.spotify.com/v1/me/library?uris={Uri.EscapeDataString(_currentTrackId)}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var res = await _http.SendAsync(req);
            if (!res.IsSuccessStatusCode)
            {
                return $"Failed to update Liked Songs ({(int)res.StatusCode}).";
            }

            _currentIsSaved = targetSaved;
            _optimisticSave = (_currentTrackId, targetSaved, DateTimeOffset.UtcNow.AddSeconds(3));
            await Task.Delay(250);
            return null;
        }
        catch (Exception ex)
        {
            return $"Library error: {ex.Message}";
        }
    }

    private async Task<string> ResolveArtworkUrlAsync(string token, SpotifyTrack track, string fallbackIconUrl)
    {
        var images = track.Album?.Images ?? track.Images;
        var primary = PickThumbnailUrl(images);
        if (!IsNonSquareVideoArtwork(images))
        {
            return primary ?? fallbackIconUrl;
        }

        var firstArtist = track.Artists?.Select(a => a.Name).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
        var cacheKey = !string.IsNullOrWhiteSpace(track.Id)
            ? track.Id!
            : $"{track.Name}|{firstArtist}";

        if (_squareArtworkCache.TryGetValue(cacheKey, out var cachedUrl))
        {
            return cachedUrl;
        }

        if (!string.IsNullOrWhiteSpace(track.Name))
        {
            var albumName = track.Album?.Name;
            var query = string.IsNullOrWhiteSpace(firstArtist)
                ? $"track:\"{track.Name}\""
                : $"track:\"{track.Name}\" artist:\"{firstArtist}\"";

            try
            {
                var url = $"https://api.spotify.com/v1/search?q={Uri.EscapeDataString(query)}&type=track&limit=10";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

                using var res = await _http.SendAsync(req);
                if (res.IsSuccessStatusCode)
                {
                    var json = await res.Content.ReadAsStringAsync();
                    var data = JsonSerializer.Deserialize<SearchTracksResponse>(json);
                    var squareCandidates = data?.Tracks?.Items?
                        .Where(t => t.Album?.Images is { Count: > 0 } imgs && !IsNonSquareVideoArtwork(imgs))
                        .ToList();

                    if (squareCandidates is { Count: > 0 })
                    {
                        var savedSet = await GetSavedUriSetAsync(
                            token,
                            squareCandidates.Select(t => t.Uri).Where(u => !string.IsNullOrWhiteSpace(u))!);

                        var squareMatch =
                            squareCandidates.FirstOrDefault(t =>
                                !string.IsNullOrWhiteSpace(t.Uri) &&
                                savedSet.Contains(t.Uri!) &&
                                string.Equals(t.Name, track.Name, StringComparison.OrdinalIgnoreCase))
                            ?? squareCandidates.FirstOrDefault(t =>
                                !string.IsNullOrWhiteSpace(t.Uri) &&
                                savedSet.Contains(t.Uri!))
                            ?? squareCandidates.FirstOrDefault(t =>
                                string.Equals(t.Name, track.Name, StringComparison.OrdinalIgnoreCase) &&
                                !string.IsNullOrWhiteSpace(albumName) &&
                                string.Equals(t.Album?.Name, albumName, StringComparison.OrdinalIgnoreCase))
                            ?? squareCandidates.FirstOrDefault(t =>
                                string.Equals(t.Name, track.Name, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(t.Album?.AlbumType, "album", StringComparison.OrdinalIgnoreCase))
                            ?? squareCandidates.FirstOrDefault(t =>
                                string.Equals(t.Name, track.Name, StringComparison.OrdinalIgnoreCase))
                            ?? squareCandidates[0];

                        var resolved = PickThumbnailUrl(squareMatch.Album?.Images);
                        if (!string.IsNullOrWhiteSpace(resolved))
                        {
                            _squareArtworkCache[cacheKey] = resolved;
                            return resolved;
                        }
                    }
                }
            }
            catch
            {
                // Fall back to the original artwork URL on search failure.
            }
        }

        return primary ?? fallbackIconUrl;
    }

    private async Task<HashSet<string>> GetSavedUriSetAsync(string token, IEnumerable<string> uris)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = uris.Distinct(StringComparer.OrdinalIgnoreCase).Take(40).ToList();
        if (list.Count == 0)
        {
            return result;
        }

        try
        {
            var joined = string.Join(",", list);
            using var req = new HttpRequestMessage(
                HttpMethod.Get,
                $"https://api.spotify.com/v1/me/library/contains?uris={Uri.EscapeDataString(joined)}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var res = await _http.SendAsync(req);
            if (!res.IsSuccessStatusCode)
            {
                return result;
            }

            var json = await res.Content.ReadAsStringAsync();
            var flags = JsonSerializer.Deserialize<bool[]>(json);
            if (flags is null)
            {
                return result;
            }

            for (int i = 0; i < Math.Min(list.Count, flags.Length); i++)
            {
                if (flags[i])
                {
                    result.Add(list[i]);
                }
            }
        }
        catch
        {
            // Ignore library check errors and fall back to metadata matching.
        }

        return result;
    }

    private static bool IsNonSquareVideoArtwork(List<SpotifyImage>? images)
    {
        if (images is null || images.Count == 0)
        {
            return false;
        }

        return images.All(i =>
            (i.Width is > 0 && i.Height is > 0 && i.Width != i.Height) ||
            (!string.IsNullOrWhiteSpace(i.Url) && i.Url.Contains("/image/ab6742d3", StringComparison.OrdinalIgnoreCase)));
    }

    private static string? PickThumbnailUrl(List<SpotifyImage>? images)
    {
        if (images is null || images.Count == 0)
        {
            return null;
        }

        return images
            .OrderBy(i => Math.Abs((i.Width ?? 300) - 300))
            .Select(i => i.Url)
            .FirstOrDefault(u => !string.IsNullOrWhiteSpace(u));
    }

    private static string FormatDuration(int ms)
    {
        var ts = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return ts.TotalHours >= 1
            ? ts.ToString(@"h\:mm\:ss")
            : ts.ToString(@"m\:ss");
    }

    private sealed class SpotifyPlayerState
    {
        [JsonPropertyName("is_playing")]
        public bool IsPlaying { get; set; }

        [JsonPropertyName("progress_ms")]
        public int ProgressMs { get; set; }

        [JsonPropertyName("shuffle_state")]
        public bool ShuffleState { get; set; }

        [JsonPropertyName("repeat_state")]
        public string? RepeatState { get; set; }

        [JsonPropertyName("device")]
        public SpotifyDevice? Device { get; set; }

        [JsonPropertyName("item")]
        public SpotifyTrack? Item { get; set; }
    }

    private sealed class SpotifyDevice
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("type")]
        public string? Type { get; set; }
    }

    private sealed class SpotifyTrack
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("uri")]
        public string? Uri { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("duration_ms")]
        public int DurationMs { get; set; }

        [JsonPropertyName("artists")]
        public List<SpotifyArtist>? Artists { get; set; }

        [JsonPropertyName("album")]
        public SpotifyAlbum? Album { get; set; }

        [JsonPropertyName("images")]
        public List<SpotifyImage>? Images { get; set; }

        [JsonPropertyName("linked_from")]
        public SpotifyLinkedTrack? LinkedFrom { get; set; }
    }

    private sealed class SpotifyLinkedTrack
    {
        [JsonPropertyName("uri")]
        public string? Uri { get; set; }
    }

    private sealed class SpotifyArtist
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }
    }

    private sealed class SpotifyAlbum
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("album_type")]
        public string? AlbumType { get; set; }

        [JsonPropertyName("images")]
        public List<SpotifyImage>? Images { get; set; }
    }

    private sealed class SpotifyImage
    {
        [JsonPropertyName("url")]
        public string? Url { get; set; }

        [JsonPropertyName("width")]
        public int? Width { get; set; }

        [JsonPropertyName("height")]
        public int? Height { get; set; }
    }

    private sealed class SearchTracksResponse
    {
        [JsonPropertyName("tracks")]
        public SearchTracksPage? Tracks { get; set; }
    }

    private sealed class SearchTracksPage
    {
        [JsonPropertyName("items")]
        public List<SpotifyTrack>? Items { get; set; }
    }

    private async Task<SpotifySnapshot?> TryFetchRecentlyPlayedAsync(
        string token,
        bool isDarkTheme,
        string audioIcon,
        string shuffleOffIcon,
        string prevIcon,
        string playIcon,
        string nextIcon,
        string repeatOffIcon,
        string addIcon,
        string checkIcon,
        string? errorMessage,
        string? accentHex)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.spotify.com/v1/me/player/recently-played?limit=1");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var res = await _http.SendAsync(req);
            if (!res.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await res.Content.ReadAsStringAsync();
            var data = JsonSerializer.Deserialize<RecentlyPlayedResponse>(json);
            var track = data?.Items?.FirstOrDefault()?.Track;
            if (track is null || string.IsNullOrWhiteSpace(track.Name))
            {
                return null;
            }

            var trackUri = !string.IsNullOrWhiteSpace(track.Uri)
                ? track.Uri
                : (!string.IsNullOrWhiteSpace(track.Id) ? $"spotify:track:{track.Id}" : null);
            var isSaved = await CheckTrackSavedAsync(token, trackUri, track.LinkedFrom?.Uri);
            var artists = track.Artists is { Count: > 0 }
                ? string.Join(", ", track.Artists.Select(a => a.Name).Where(n => !string.IsNullOrWhiteSpace(n)))
                : "Unknown Artist";
            var thumbUrl = await ResolveArtworkUrlAsync(token, track, audioIcon);
            var positionText = track.DurationMs > 0 ? FormatDuration(0) : string.Empty;
            var durationText = track.DurationMs > 0 ? FormatDuration(track.DurationMs) : string.Empty;
            var timelineText = track.DurationMs > 0 ? $"{positionText} / {durationText}" : string.Empty;
            var progressBarUrl = track.DurationMs > 0
                ? await ImageHelper.CreateProgressBarDataUriAsync(0.0, isDarkTheme, accentHex)
                : string.Empty;

            return new SpotifySnapshot(
                IsAuthenticated: true,
                ClientId: _auth.ClientId,
                ErrorMessage: errorMessage ?? string.Empty,
                AppIconUrl: audioIcon,
                ThumbnailUrl: thumbUrl,
                ShuffleIconUrl: shuffleOffIcon,
                ShuffleTooltip: "Shuffle: Off",
                PrevIconUrl: prevIcon,
                PlayPauseIconUrl: playIcon,
                NextIconUrl: nextIcon,
                RepeatIconUrl: repeatOffIcon,
                RepeatTooltip: "Repeat: Off",
                SaveIconUrl: isSaved ? checkIcon : addIcon,
                SaveTooltip: isSaved ? "Saved in Liked Songs (click to remove)" : "Save to Liked Songs",
                Title: track.Name,
                Artist: artists,
                Album: track.Album?.Name ?? string.Empty,
                DeviceInfo: string.Empty,
                PositionText: positionText,
                DurationText: durationText,
                TimelineText: timelineText,
                ProgressPercent: 0.0,
                ProgressBarUrl: progressBarUrl,
                PlaybackFlags: string.Empty,
                PlayPauseLabel: "Play",
                IsPlaying: false,
                IsSaved: isSaved,
                IsShuffle: false,
                RepeatState: "off",
                HasMedia: true,
                Queue: []);
        }
        catch
        {
            return null;
        }
    }

    private static SpotifySnapshot? LoadCachedSnapshot()
    {
        try
        {
            if (File.Exists(SnapshotCachePath))
            {
                var json = File.ReadAllText(SnapshotCachePath);
                var snapshot = JsonSerializer.Deserialize<SpotifySnapshot>(json);
                return snapshot is { HasMedia: true } ? snapshot : null;
            }
        }
        catch
        {
            // Ignore corrupt cache file.
        }

        return null;
    }

    private static void SaveCachedSnapshot(SpotifySnapshot snapshot)
    {
        try
        {
            var dir = Path.GetDirectoryName(SnapshotCachePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(SnapshotCachePath, JsonSerializer.Serialize(snapshot));
        }
        catch
        {
            // Ignore cache write errors.
        }
    }

    private sealed class RecentlyPlayedResponse
    {
        [JsonPropertyName("items")]
        public List<RecentlyPlayedItem>? Items { get; set; }
    }

    private sealed class RecentlyPlayedItem
    {
        [JsonPropertyName("track")]
        public SpotifyTrack? Track { get; set; }
    }

    private sealed class QueueResponse
    {
        [JsonPropertyName("queue")]
        public List<SpotifyTrack>? Queue { get; set; }
    }
}
