using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Greenroom;

internal sealed record SpotifyUserProfile(
    string DisplayName,
    string Id,
    string? ImageUrl,
    string? ProfileUrl,
    int? Followers);

internal sealed class SpotifySessionStore
{
    public string ClientId { get; set; } = string.Empty;
    public string AccessToken { get; set; } = string.Empty;
    public string RefreshToken { get; set; } = string.Empty;
    public string GrantedScopes { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
}

/// <summary>
/// Handles Spotify OAuth 2.0 Authorization Code with PKCE and token persistence
/// in %LocalAppData%\ExampleWidgetProvider\spotify.json.
/// </summary>
internal sealed class SpotifyAuthService
{
    public const string RedirectUri = "http://127.0.0.1:8888/callback";
    // Set your Spotify Developer App Client ID here so the widget connects in one click.
    private const string DefaultClientId = "f7568c1ddd7444dfa37a1463c1d9578a";
    private const string Scopes = "user-read-currently-playing user-read-playback-state user-modify-playback-state user-library-read user-library-modify user-read-recently-played";

    private static readonly string StorePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Greenroom",
        "spotify.json");

    private static readonly string ProfileCachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Greenroom",
        "user_profile.json");

    public static string StoreDirectory => Path.GetDirectoryName(StorePath)!;
    public static string StoreFileName => Path.GetFileName(StorePath);

    private readonly HttpClient _http = new();
    private readonly SemaphoreSlim _lock = new(1, 1);
    private SpotifySessionStore _store;
    private DateTime _storeLastWriteUtc;

    public SpotifyAuthService()
    {
        _store = LoadStore();
        _storeLastWriteUtc = GetStoreLastWriteUtc();
    }

    public string ClientId => string.IsNullOrWhiteSpace(_store.ClientId) ? DefaultClientId : _store.ClientId;
    public DateTimeOffset? TokenExpiresAt => IsAuthenticated && _store.ExpiresAt > DateTimeOffset.MinValue ? _store.ExpiresAt : null;
    public string GrantedScopes => _store.GrantedScopes;
    public TimeSpan? LastRateLimitRetryAfter { get; private set; }
    public bool IsAuthenticated
    {
        get
        {
            ReloadIfChanged();
            return !string.IsNullOrWhiteSpace(_store.RefreshToken) || !string.IsNullOrWhiteSpace(_store.AccessToken);
        }
    }

    public async Task<string?> GetValidAccessTokenAsync()
    {
        await _lock.WaitAsync();
        try
        {
            ReloadIfChanged();
            if (string.IsNullOrWhiteSpace(_store.AccessToken) && string.IsNullOrWhiteSpace(_store.RefreshToken))
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(_store.AccessToken) &&
                _store.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1))
            {
                return _store.AccessToken;
            }

            if (!string.IsNullOrWhiteSpace(_store.RefreshToken) && !string.IsNullOrWhiteSpace(_store.ClientId))
            {
                await RefreshTokenInternalAsync();
                return _store.AccessToken;
            }

            return null;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<(bool Success, string Message)> LoginAsync(string? clientId = null)
    {
        var resolvedClientId = string.IsNullOrWhiteSpace(clientId) ? ClientId : clientId.Trim();
        if (string.IsNullOrWhiteSpace(resolvedClientId))
        {
            return (false, "Set DefaultClientId in SpotifyAuthService.cs (or in the app's Spotify Account settings).");
        }

        clientId = resolvedClientId;
        _store.ClientId = clientId;
        SaveStore();

        var verifier = GenerateCodeVerifier();
        var challenge = GenerateCodeChallenge(verifier);
        var state = Guid.NewGuid().ToString("N");

        var authUrl = "https://accounts.spotify.com/authorize?" +
                      $"client_id={Uri.EscapeDataString(clientId)}" +
                      "&response_type=code" +
                      $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
                      $"&code_challenge_method=S256" +
                      $"&code_challenge={Uri.EscapeDataString(challenge)}" +
                      $"&state={Uri.EscapeDataString(state)}" +
                      $"&scope={Uri.EscapeDataString(Scopes)}";

        using var listener = new HttpListener();
        listener.Prefixes.Add("http://127.0.0.1:8888/callback/");
        try
        {
            listener.Start();
        }
        catch (Exception ex)
        {
            return (false, $"Failed to start local callback listener on port 8888: {ex.Message}");
        }

        Process.Start(new ProcessStartInfo(authUrl) { UseShellExecute = true });

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            var contextTask = listener.GetContextAsync();
            var completed = await Task.WhenAny(contextTask, Task.Delay(Timeout.Infinite, cts.Token));
            if (completed != contextTask)
            {
                return (false, "Spotify sign-in timed out.");
            }

            var context = await contextTask;
            var query = context.Request.QueryString;
            var error = query["error"];
            var code = query["code"];
            var returnedState = query["state"];

            string html = string.IsNullOrEmpty(error)
                ? "<html><body style='font-family:Segoe UI,sans-serif;padding:24px;'><h2>Spotify Connected!</h2><p>You can close this tab and return to your Windows 11 Widgets Board.</p></body></html>"
                : $"<html><body style='font-family:Segoe UI,sans-serif;padding:24px;'><h2>Spotify Sign-In Failed</h2><p>{WebUtility.HtmlEncode(error)}</p></body></html>";

            var buffer = Encoding.UTF8.GetBytes(html);
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.ContentLength64 = buffer.Length;
            await context.Response.OutputStream.WriteAsync(buffer);
            context.Response.Close();

            if (!string.IsNullOrEmpty(error))
            {
                return (false, $"Spotify authorization error: {error}");
            }

            if (string.IsNullOrEmpty(code) || !string.Equals(state, returnedState, StringComparison.Ordinal))
            {
                return (false, "Invalid authorization response from Spotify.");
            }

            return await ExchangeCodeAsync(clientId, code, verifier);
        }
        catch (Exception ex)
        {
            return (false, $"Spotify login failed: {ex.Message}");
        }
        finally
        {
            listener.Stop();
        }
    }

    public void Logout()
    {
        _lock.Wait();
        try
        {
            _store.AccessToken = string.Empty;
            _store.RefreshToken = string.Empty;
            _store.GrantedScopes = string.Empty;
            _store.ExpiresAt = DateTimeOffset.MinValue;
            SaveStore();
            try
            {
                if (File.Exists(ProfileCachePath))
                {
                    File.Delete(ProfileCachePath);
                }
            }
            catch { }
        }
        finally
        {
            _lock.Release();
        }
    }

    public SpotifyUserProfile? LoadCachedUserProfile()
    {
        try
        {
            if (IsAuthenticated && File.Exists(ProfileCachePath))
            {
                return JsonSerializer.Deserialize<SpotifyUserProfile>(File.ReadAllText(ProfileCachePath));
            }
        }
        catch
        {
        }

        return null;
    }

    public async Task<SpotifyUserProfile?> GetCurrentUserProfileAsync()
    {
        var token = await GetValidAccessTokenAsync();
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.spotify.com/v1/me");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var res = await _http.SendAsync(req);
            if ((int)res.StatusCode == 429)
            {
                LastRateLimitRetryAfter = res.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1);
                return null;
            }
            LastRateLimitRetryAfter = null;

            if (res.StatusCode == HttpStatusCode.Unauthorized)
            {
                Logout();
                return null;
            }

            if (!res.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await res.Content.ReadAsStringAsync();
            var profile = JsonSerializer.Deserialize<UserProfileResponse>(json);
            if (profile is null)
            {
                return null;
            }

            var id = profile.Id ?? string.Empty;
            var name = !string.IsNullOrWhiteSpace(profile.DisplayName) ? profile.DisplayName : id;
            var imageUrl = profile.Images?.FirstOrDefault(i => !string.IsNullOrWhiteSpace(i.Url))?.Url;
            var profileUrl = profile.ExternalUrls?.Spotify;
            var result = new SpotifyUserProfile(name, id, imageUrl, profileUrl, profile.Followers?.Total);
            try
            {
                Directory.CreateDirectory(StoreDirectory);
                File.WriteAllText(ProfileCachePath, JsonSerializer.Serialize(result));
            }
            catch { }
            return result;
        }
        catch
        {
            return null;
        }
    }

    private async Task<(bool Success, string Message)> ExchangeCodeAsync(string clientId, string code, string verifier)
    {
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = RedirectUri,
            ["code_verifier"] = verifier
        });

        using var response = await _http.PostAsync("https://accounts.spotify.com/api/token", form);
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            return (false, $"Token exchange failed ({(int)response.StatusCode}).");
        }

        var token = JsonSerializer.Deserialize<TokenResponse>(json);
        if (token is null || string.IsNullOrWhiteSpace(token.AccessToken))
        {
            return (false, "Spotify returned an empty access token.");
        }

        await _lock.WaitAsync();
        try
        {
            _store.AccessToken = token.AccessToken;
            if (!string.IsNullOrWhiteSpace(token.RefreshToken))
            {
                _store.RefreshToken = token.RefreshToken;
            }
            _store.GrantedScopes = Scopes;
            _store.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, token.ExpiresIn));
            SaveStore();
        }
        finally
        {
            _lock.Release();
        }

        return (true, "Connected to Spotify");
    }

    private async Task RefreshTokenInternalAsync()
    {
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = _store.ClientId,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = _store.RefreshToken
        });

        using var response = await _http.PostAsync("https://accounts.spotify.com/api/token", form);
        var json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
            {
                _store.AccessToken = string.Empty;
                _store.RefreshToken = string.Empty;
                SaveStore();
            }
            return;
        }

        var token = JsonSerializer.Deserialize<TokenResponse>(json);
        if (token is not null && !string.IsNullOrWhiteSpace(token.AccessToken))
        {
            _store.AccessToken = token.AccessToken;
            if (!string.IsNullOrWhiteSpace(token.RefreshToken))
            {
                _store.RefreshToken = token.RefreshToken;
            }
            _store.GrantedScopes = Scopes;
            _store.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, token.ExpiresIn));
            SaveStore();
        }
    }

    private static string GenerateCodeVerifier()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Base64UrlEncode(bytes);
    }

    private static string GenerateCodeChallenge(string verifier)
    {
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        return Base64UrlEncode(hash);
    }

    private static string Base64UrlEncode(ReadOnlySpan<byte> data)
    {
        return Convert.ToBase64String(data)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static SpotifySessionStore LoadStore()
    {
        try
        {
            if (File.Exists(StorePath))
            {
                var json = File.ReadAllText(StorePath);
                return JsonSerializer.Deserialize<SpotifySessionStore>(json) ?? new SpotifySessionStore();
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to load Spotify store: {ex.Message}");
        }

        return new SpotifySessionStore();
    }

    private void SaveStore()
    {
        try
        {
            var dir = Path.GetDirectoryName(StorePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(StorePath, JsonSerializer.Serialize(_store, new JsonSerializerOptions { WriteIndented = true }));
            _storeLastWriteUtc = GetStoreLastWriteUtc();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to save Spotify store: {ex.Message}");
        }
    }

    public bool ReloadIfChanged()
    {
        var currentWriteUtc = GetStoreLastWriteUtc();
        if (currentWriteUtc != _storeLastWriteUtc)
        {
            _store = LoadStore();
            _storeLastWriteUtc = currentWriteUtc;
            return true;
        }

        return false;
    }

    private static DateTime GetStoreLastWriteUtc() =>
        File.Exists(StorePath) ? File.GetLastWriteTimeUtc(StorePath) : DateTime.MinValue;

    private sealed class UserProfileResponse
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("display_name")]
        public string? DisplayName { get; set; }

        [JsonPropertyName("images")]
        public List<UserImage>? Images { get; set; }

        [JsonPropertyName("external_urls")]
        public ExternalUrls? ExternalUrls { get; set; }

        [JsonPropertyName("followers")]
        public FollowersInfo? Followers { get; set; }
    }

    private sealed class ExternalUrls
    {
        [JsonPropertyName("spotify")]
        public string? Spotify { get; set; }
    }

    private sealed class FollowersInfo
    {
        [JsonPropertyName("total")]
        public int Total { get; set; }
    }

    private sealed class UserImage
    {
        [JsonPropertyName("url")]
        public string? Url { get; set; }
    }

    private sealed class TokenResponse
    {
        [JsonPropertyName("access_token")]
        public string AccessToken { get; set; } = string.Empty;

        [JsonPropertyName("refresh_token")]
        public string? RefreshToken { get; set; }

        [JsonPropertyName("expires_in")]
        public int ExpiresIn { get; set; }
    }
}
