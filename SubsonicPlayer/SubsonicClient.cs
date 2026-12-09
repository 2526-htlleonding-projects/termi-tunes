using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Core.Dto;
using Core.Exceptions;

namespace SubsonicPlayer;

/// <summary>
/// Minimal client for the (Open)Subsonic REST API: ping, search3 and stream.
/// See https://opensubsonic.netlify.app/docs/.
/// </summary>
public sealed class SubsonicClient
{
    private const string ApiVersion = "1.16.1";
    private const string ClientName = "termi-tunes";

    private readonly HttpClient _http;

    public SubsonicClient(HttpClient? http = null)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
    }

    /// <summary>Normalizes a server URL ("music.example.com" -> "https://music.example.com"), without a trailing slash or "/rest".</summary>
    public static string NormalizeServerUrl(string serverUrl)
    {
        var trimmed = serverUrl.Trim().TrimEnd('/');
        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            trimmed = "https://" + trimmed;
        }

        if (trimmed.EndsWith("/rest", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^"/rest".Length];
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidSongParameterException($"Subsonic server URL '{serverUrl}'");
        }

        return trimmed;
    }

    /// <summary>Builds token-auth credentials: a fresh random salt and md5(password + salt) as token.</summary>
    public static SubsonicCredentials CreatePasswordCredentials(string serverUrl, string username, string password)
    {
        var salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        var token = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(password + salt))).ToLowerInvariant();
        return new SubsonicCredentials { ServerUrl = NormalizeServerUrl(serverUrl), Username = username, Token = token, Salt = salt };
    }

    public static SubsonicCredentials CreateApiKeyCredentials(string serverUrl, string apiKey)
        => new() { ServerUrl = NormalizeServerUrl(serverUrl), ApiKey = apiKey };

    internal static Uri BuildUri(SubsonicCredentials credentials, string endpoint, IEnumerable<KeyValuePair<string, string>> parameters)
    {
        var query = new List<KeyValuePair<string, string>>();
        if (credentials.UsesApiKey)
        {
            query.Add(new("apiKey", credentials.ApiKey!));
        }
        else
        {
            query.Add(new("u", credentials.Username!));
            query.Add(new("t", credentials.Token!));
            query.Add(new("s", credentials.Salt!));
        }

        query.Add(new("v", ApiVersion));
        query.Add(new("c", ClientName));
        query.Add(new("f", "json"));
        query.AddRange(parameters);

        var encoded = string.Join('&', query.Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));
        return new Uri($"{credentials.ServerUrl}/rest/{endpoint}?{encoded}");
    }

    /// <summary>Checks that the server answers and accepts the credentials. Returns e.g. "navidrome 0.53.3 (OpenSubsonic)".</summary>
    public async Task<string> PingAsync(SubsonicCredentials credentials, CancellationToken ct = default)
    {
        var response = await GetAsync(credentials, "ping", [], ct);
        var type = response.TryGetProperty("type", out var t) ? t.GetString() : null;
        var serverVersion = response.TryGetProperty("serverVersion", out var sv) ? sv.GetString() : null;
        var open = response.TryGetProperty("openSubsonic", out var os) && os.ValueKind == JsonValueKind.True;

        var name = string.Join(' ', new[] { type, serverVersion }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (name.Length == 0)
        {
            name = "Subsonic server";
        }

        return $"{name} at {credentials.ServerUrl}{(open ? " (OpenSubsonic)" : string.Empty)}";
    }

    public async Task<IReadOnlyList<Song>> SearchSongsAsync(SubsonicCredentials credentials, string query, int limit, CancellationToken ct = default)
    {
        var response = await GetAsync(credentials, "search3",
        [
            new("query", query),
            new("songCount", Math.Max(1, limit).ToString()),
            new("artistCount", "0"),
            new("albumCount", "0")
        ], ct);

        if (!response.TryGetProperty("searchResult3", out var result) ||
            !result.TryGetProperty("song", out var songs) ||
            songs.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return songs.EnumerateArray().Select(ParseSong).OfType<Song>().ToList();
    }

    internal static Song? ParseSong(JsonElement element)
    {
        var id = GetString(element, "id");
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var title = GetString(element, "title") ?? id;
        var artist = GetString(element, "artist") ?? "Unknown";
        var seconds = element.TryGetProperty("duration", out var d) && d.TryGetInt32(out var value) ? value : 0;

        var creators = new List<Artist>();
        if (element.TryGetProperty("artists", out var artists) && artists.ValueKind == JsonValueKind.Array)
        {
            creators.AddRange(artists.EnumerateArray()
                .Select(a => new Artist(GetString(a, "id") ?? string.Empty, GetString(a, "name") ?? string.Empty))
                .Where(a => a.Name.Length > 0));
        }

        if (creators.Count == 0)
        {
            creators.Add(new Artist(GetString(element, "artistId") ?? string.Empty, artist));
        }

        return SongFactory.CreateSubsonic(title, artist, TimeSpan.FromSeconds(seconds), id, creators);
    }

    /// <summary>Downloads the song's audio to <paramref name="destination"/> (via a temporary ".part" file).</summary>
    public async Task DownloadAsync(SubsonicCredentials credentials, string songId, string destination, CancellationToken ct = default)
    {
        var uri = BuildUri(credentials, "stream", [new("id", songId)]);
        using var response = await SendAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);

        // Errors come back as a normal subsonic-response document instead of audio.
        if (IsSubsonicDocument(response.Content.Headers.ContentType))
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            ParseResponse(body);
            throw new RemoteServiceException($"Subsonic server returned no audio for song '{songId}'.");
        }

        var partial = destination + ".part";
        try
        {
            await using (var source = await response.Content.ReadAsStreamAsync(ct))
            await using (var target = File.Create(partial))
            {
                await source.CopyToAsync(target, ct);
            }

            File.Move(partial, destination, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or TaskCanceledException)
        {
            File.Delete(partial);
            throw new RemoteServiceException($"Downloading song '{songId}' from Subsonic failed: {ex.Message}", ex);
        }
    }

    private static bool IsSubsonicDocument(MediaTypeHeaderValue? contentType)
        => contentType?.MediaType is "application/json" or "text/json" or "application/xml" or "text/xml";

    private async Task<JsonElement> GetAsync(SubsonicCredentials credentials, string endpoint, IEnumerable<KeyValuePair<string, string>> parameters, CancellationToken ct)
    {
        using var response = await SendAsync(BuildUri(credentials, endpoint, parameters), HttpCompletionOption.ResponseContentRead, ct);
        return ParseResponse(await response.Content.ReadAsStringAsync(ct));
    }

    private async Task<HttpResponseMessage> SendAsync(Uri uri, HttpCompletionOption completion, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await _http.GetAsync(uri, completion, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // The URI carries credentials, so only the host goes into the message.
            throw new RemoteServiceException($"Could not reach Subsonic server {uri.Host}: {ex.Message}", ex);
        }

        if (!response.IsSuccessStatusCode && !IsSubsonicDocument(response.Content.Headers.ContentType))
        {
            var status = (int)response.StatusCode;
            response.Dispose();
            throw new RemoteServiceException($"Subsonic server {uri.Host} answered HTTP {status}.");
        }

        return response;
    }

    /// <summary>Returns the "subsonic-response" object, or throws with the server's error message.</summary>
    internal static JsonElement ParseResponse(string body)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(body);
            root = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new RemoteServiceException("Subsonic server sent a response that is not JSON. Is the URL right?", ex);
        }

        if (!root.TryGetProperty("subsonic-response", out var response))
        {
            throw new RemoteServiceException("Subsonic server sent an unexpected response. Is the URL right?");
        }

        if (GetString(response, "status") == "ok")
        {
            return response;
        }

        var code = 0;
        var message = "unknown error";
        if (response.TryGetProperty("error", out var error))
        {
            code = error.TryGetProperty("code", out var c) && c.TryGetInt32(out var parsed) ? parsed : 0;
            message = GetString(error, "message") ?? message;
        }

        var hint = code switch
        {
            40 or 44 => " Check the username and password or API key (subsonic-auth).",
            41 => " This server does not accept token login: use an API key (subsonic-auth --api-key).",
            42 => " This server does not support this login method.",
            43 => " Log in either with a password or with an API key, not both.",
            _ => string.Empty
        };
        throw new RemoteServiceException($"Subsonic error {code}: {message}.{hint}");
    }

    private static string? GetString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
