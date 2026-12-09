using System.Security.Cryptography;
using System.Text;
using Core;
using Core.Dto;
using Core.Exceptions;

namespace SubsonicPlayer;

/// <summary>
/// Plays songs from an (Open)Subsonic server. A song is downloaded once into a local cache and then
/// handed to the local player, so pause, resume, stop and background playback work exactly as for
/// local files, and the credentials never show up in a player's command line.
/// </summary>
public sealed class SubsonicBackend : IMusicBackend, ICatalogProvider, ISubsonicAuthBackend
{
    /// <summary>How many downloaded songs the cache keeps; older ones are removed.</summary>
    private const int CacheLimit = 100;

    private readonly IMusicBackend _player;
    private readonly SubsonicCredentialStore _store;
    private readonly SubsonicClient _client;
    private readonly string _cacheDirectory;
    private SubsonicCredentials? _credentials;
    private bool _loaded;

    /// <param name="player">The local backend that plays the downloaded files.</param>
    public SubsonicBackend(IMusicBackend player, SubsonicCredentialStore? store = null, SubsonicClient? client = null, string? cacheDirectory = null)
    {
        _player = player;
        _store = store ?? new SubsonicCredentialStore();
        _client = client ?? new SubsonicClient();
        _cacheDirectory = cacheDirectory ?? DefaultCacheDirectory();
    }

    private static string DefaultCacheDirectory()
    {
        var cacheHome = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        if (string.IsNullOrWhiteSpace(cacheHome))
        {
            cacheHome = OperatingSystem.IsWindows()
                ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create)
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
        }

        return Path.Combine(cacheHome, "termi-tunes", "subsonic");
    }

    private SubsonicCredentials? Credentials
    {
        get
        {
            if (!_loaded)
            {
                _credentials = _store.Load();
                _loaded = true;
            }

            return _credentials;
        }
    }

    private SubsonicCredentials RequireCredentials()
        => Credentials ?? throw new RemoteServiceException("No Subsonic server is set up. Run: subsonic-auth <server-url> -u <username>");

    public bool IsConfigured => Credentials != null;

    // -- Catalog --

    public Task<IReadOnlyList<Song>> SearchAsync(string query, int limit)
        => _client.SearchSongsAsync(RequireCredentials(), query, limit);

    // -- Auth --

    public async Task<string> LoginAsync(string serverUrl, string? username, string? password, string? apiKey)
    {
        var hasPassword = !string.IsNullOrEmpty(password);
        var hasApiKey = !string.IsNullOrEmpty(apiKey);
        if (hasPassword == hasApiKey)
        {
            throw new InvalidInputException("Log in to Subsonic with either a password or an API key.");
        }

        SubsonicCredentials credentials;
        if (hasApiKey)
        {
            credentials = SubsonicClient.CreateApiKeyCredentials(serverUrl, apiKey!);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(username))
            {
                throw new InvalidInputException("Subsonic password login needs a username.");
            }

            credentials = SubsonicClient.CreatePasswordCredentials(serverUrl, username.Trim(), password!);
        }

        var server = await _client.PingAsync(credentials);
        _store.Save(credentials);
        _credentials = credentials;
        _loaded = true;

        if (new Uri(credentials.ServerUrl) is { Scheme: "http", IsLoopback: false })
        {
            Console.Error.WriteLine("Warning: the server uses plain http, so your login token travels unencrypted. Prefer https.");
        }

        return server;
    }

    public Task<bool> LogoutAsync()
    {
        _credentials = null;
        _loaded = true;
        return Task.FromResult(_store.Delete());
    }

    // -- Playback --

    public async Task PlayAsync(Song song, bool loop)
    {
        var file = await EnsureCachedAsync(song);
        var cached = new Song(song.Id, song.Title, song.Artist, song.Duration, SongSource.Local, file, song.Nickname, song.Creators);
        await _player.PlayAsync(cached, loop);
    }

    public Task PauseAsync() => _player.PauseAsync();
    public Task ResumeAsync() => _player.ResumeAsync();
    public Task StopAsync() => _player.StopAsync();

    /// <summary>Cache file name for a song: a hash, because server ids may hold any characters.</summary>
    internal static string CacheFileName(string serverUrl, string songId)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{serverUrl}\n{songId}"))).ToLowerInvariant()[..32] + ".audio";

    private async Task<string> EnsureCachedAsync(Song song)
    {
        var credentials = RequireCredentials();
        Directory.CreateDirectory(_cacheDirectory);
        var path = Path.Combine(_cacheDirectory, CacheFileName(credentials.ServerUrl, song.Id));

        if (File.Exists(path))
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            return path;
        }

        Console.WriteLine($"Downloading '{song.Title}' from Subsonic...");
        await _client.DownloadAsync(credentials, song.Id, path);
        PruneCache(path);
        return path;
    }

    private void PruneCache(string keep)
    {
        try
        {
            var stale = new DirectoryInfo(_cacheDirectory)
                .EnumerateFiles("*.audio")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(CacheLimit)
                .Where(f => f.FullName != keep);
            foreach (var file in stale)
            {
                file.Delete();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A cache that cannot be trimmed only costs disk space; playback goes on.
            Console.Error.WriteLine($"Could not trim the Subsonic cache: {ex.Message}");
        }
    }
}
