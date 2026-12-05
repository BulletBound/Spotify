using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Spotify.Services;

public sealed class SpotifyApiService(IHttpClientFactory httpClientFactory, IConfiguration configuration)
{
    private const string AuthorizeEndpoint = "https://accounts.spotify.com/authorize";
    private const string TokenEndpoint = "https://accounts.spotify.com/api/token";
    private const string CurrentTrackEndpoint = "https://api.spotify.com/v1/me/player/currently-playing";
    private readonly ConcurrentDictionary<string, PendingLogin> _pendingLogins = new();
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private SpotifyToken? _token;

    public string RedirectUri => configuration["Spotify:RedirectUri"] ?? "http://127.0.0.1:5257/auth/callback";
    public bool IsConnected => _token is not null;

    public string CreateAuthorizationUrl(string clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            throw new ArgumentException("Die Spotify Client-ID fehlt.", nameof(clientId));
        }

        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var verifier = Base64UrlEncode(RandomNumberGenerator.GetBytes(64));
        var challenge = Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        _pendingLogins[state] = new PendingLogin(clientId.Trim(), verifier);

        var query = new Dictionary<string, string>
        {
            ["client_id"] = clientId.Trim(),
            ["response_type"] = "code",
            ["redirect_uri"] = RedirectUri,
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = challenge,
            ["state"] = state,
            ["scope"] = "user-read-currently-playing user-read-playback-state"
        };

        return $"{AuthorizeEndpoint}?{string.Join("&", query.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"))}";
    }

    public async Task CompleteLoginAsync(string code, string state, CancellationToken cancellationToken = default)
    {
        if (!_pendingLogins.TryRemove(state, out var login))
        {
            throw new InvalidOperationException("Die Spotify-Anmeldung ist abgelaufen oder der Status stimmt nicht überein. Bitte erneut verbinden.");
        }

        using var response = await httpClientFactory.CreateClient().PostAsync(TokenEndpoint, new FormUrlEncodedContent(
        [
            new("client_id", login.ClientId),
            new("grant_type", "authorization_code"),
            new("code", code),
            new("redirect_uri", RedirectUri),
            new("code_verifier", login.Verifier)
        ]), cancellationToken);

        _token = await ReadTokenResponseAsync(response, login.ClientId, null, cancellationToken);
    }

    public async Task<NowPlaying?> GetCurrentTrackAsync(CancellationToken cancellationToken = default)
    {
        var token = await GetValidTokenAsync(cancellationToken);
        if (token is null)
        {
            return null;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, CurrentTrackEndpoint);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token.AccessToken);
        using var response = await httpClientFactory.CreateClient().SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return null;
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new InvalidOperationException("Spotify hat die Anmeldung abgelehnt. Bitte verbinde dein Konto erneut.");
        }

        if (!response.IsSuccessStatusCode)
        {
            var details = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new HttpRequestException($"Spotify konnte den aktuellen Titel nicht laden ({(int)response.StatusCode}): {details}");
        }

        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        var root = document.RootElement;
        if (!root.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var artists = item.TryGetProperty("artists", out var artistArray) && artistArray.ValueKind == JsonValueKind.Array
            ? string.Join(", ", artistArray.EnumerateArray().Select(artist => ReadString(artist, "name")).Where(name => name.Length > 0))
            : string.Empty;
        var album = item.TryGetProperty("album", out var albumElement) ? albumElement : default;
        var imageUrl = album.ValueKind == JsonValueKind.Object && album.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array
            ? images.EnumerateArray().Select(image => ReadString(image, "url")).FirstOrDefault(url => url.Length > 0)
            : null;

        return new NowPlaying(
            ReadString(item, "name"),
            artists,
            ReadString(album, "name"),
            imageUrl,
            root.TryGetProperty("is_playing", out var isPlaying) && isPlaying.ValueKind == JsonValueKind.True,
            ReadInt(root, "progress_ms"),
            ReadInt(item, "duration_ms"));
    }

    private async Task<SpotifyToken?> GetValidTokenAsync(CancellationToken cancellationToken)
    {
        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (_token is null)
            {
                return null;
            }

            if (_token.ExpiresAt > DateTimeOffset.UtcNow.AddSeconds(60))
            {
                return _token;
            }

            using var response = await httpClientFactory.CreateClient().PostAsync(TokenEndpoint, new FormUrlEncodedContent(
            [
                new("client_id", _token.ClientId),
                new("grant_type", "refresh_token"),
                new("refresh_token", _token.RefreshToken)
            ]), cancellationToken);

            _token = await ReadTokenResponseAsync(response, _token.ClientId, _token.RefreshToken, cancellationToken);
            return _token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private static async Task<SpotifyToken> ReadTokenResponseAsync(HttpResponseMessage response, string clientId, string? fallbackRefreshToken, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Spotify-Anmeldung fehlgeschlagen ({(int)response.StatusCode}): {body}");
        }

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        return new SpotifyToken(
            clientId,
            ReadString(root, "access_token"),
            root.TryGetProperty("refresh_token", out var refreshToken) ? refreshToken.GetString() ?? fallbackRefreshToken ?? string.Empty : fallbackRefreshToken ?? string.Empty,
            DateTimeOffset.UtcNow.AddSeconds(ReadInt(root, "expires_in")));
    }

    private static string ReadString(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static int ReadInt(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(propertyName, out var value) && value.TryGetInt32(out var result)
            ? result
            : 0;

    private static string Base64UrlEncode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed record PendingLogin(string ClientId, string Verifier);
    private sealed record SpotifyToken(string ClientId, string AccessToken, string RefreshToken, DateTimeOffset ExpiresAt);
}

public sealed record NowPlaying(string Title, string Artist, string Album, string? ImageUrl, bool IsPlaying, int ProgressMs, int DurationMs);
