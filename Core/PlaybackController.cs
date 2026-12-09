using Core.Dto;
using Core.Exceptions;

namespace Core;

/// <summary>
/// The Music Master is the main part of this application, it controls playback and stores Playlists via commands that will be sent by the CLI / TLI.
/// </summary>
public class PlaybackController
{
    private const SongSource SPOTIFY = SongSource.Spotify;

    private readonly IMusicBackend _local;
    private readonly IMusicBackend _spotify;
    private readonly IPlaybackStore _store;
    private readonly IMetadataProvider _localMetadata;
    private readonly ILyricsProvider _lyricsProvider;
    private readonly string _libraryRoot;
    private readonly IMusicBackend? _subsonic;
    private readonly ICatalogProvider? _subsonicCatalog;
    private readonly Random _random = new();

    public PlaybackController(
        IMusicBackend local,
        IMusicBackend spotify,
        IPlaybackStore store,
        IMetadataProvider localMetadata,
        ILyricsProvider lyricsProvider,
        string libraryRoot,
        IMusicBackend? subsonic = null,
        ICatalogProvider? subsonicCatalog = null)
    {
        _local = local;
        _spotify = spotify;
        _store = store;
        _localMetadata = localMetadata;
        _lyricsProvider = lyricsProvider;
        _libraryRoot = libraryRoot;
        _subsonic = subsonic;
        _subsonicCatalog = subsonicCatalog;
    }

    public Task InitializeAsync() => _store.InitializeAsync();

    private static bool LooksLikePlaylistIndex(string target)
        => target.StartsWith('#') && int.TryParse(target[1..], out _);

    /// <summary>
    /// Resolves a playlist selector to the stored playlist name: "#index" first, then a
    /// case-insensitive name match, then (if allowed) a bare index. Null if nothing matches.
    /// </summary>
    /// <exception cref="InvalidSongParameterException">The selector is an index out of range.</exception>
    private async Task<string?> FindPlaylistAsync(string selector, bool allowBareIndex = false)
    {
        var playlists = await _store.GetPlaylistsAsync();

        string? PlaylistAt(int index)
        {
            if (index < 0 || index >= playlists.Count)
            {
                throw new InvalidSongParameterException($"playlist index {selector}");
            }

            return playlists[index];
        }

        if (LooksLikePlaylistIndex(selector))
        {
            return PlaylistAt(int.Parse(selector[1..]));
        }

        var byName = playlists.FirstOrDefault(p => string.Equals(p, selector, StringComparison.OrdinalIgnoreCase));
        if (byName != null)
        {
            return byName;
        }

        if (allowBareIndex && int.TryParse(selector, out var bareIndex))
        {
            return PlaylistAt(bareIndex);
        }

        return null;
    }

    private async Task<Song> SelectPlaylistSongAsync(IReadOnlyList<Song> songs, bool shuffle, bool smartShuffle)
    {
        if (songs.Count == 0)
        {
            throw new InvalidPlaybackStateException("play", "playlist is empty");
        }

        if (smartShuffle)
        {
            // Pick randomly, but never repeat the song that is playing right now (unless it is the only one).
            var current = await _store.GetCurrentSongAsync();
            IReadOnlyList<Song> candidates = current == null
                ? songs
                : songs.Where(s => !s.Equals(current)).ToList();
            if (candidates.Count == 0)
            {
                candidates = songs;
            }

            return candidates[_random.Next(candidates.Count)];
        }

        if (shuffle)
        {
            return songs[_random.Next(songs.Count)];
        }

        return songs[0];
    }

    private async Task<Song> ResolvePlaylistSongAsync(string playlistName, bool shuffle, bool smartShuffle)
    {
        var songs = await _store.GetPlaylistSongsAsync(playlistName);
        if (songs.Count == 0)
        {
            throw new InvalidPlaybackStateException("play playlist", $"playlist '{playlistName}' is empty");
        }

        await _store.SetCurrentPlaylistAsync(playlistName);
        return await SelectPlaylistSongAsync(songs, shuffle, smartShuffle);
    }

    private IEnumerable<string> EnumerateAudioFiles(string root)
    {
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp3", ".wav", ".flac", ".ogg", ".m4a", ".aac", ".wma"
        };

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true
        };

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(root, "*", options);
        }
        catch
        {
            yield break;
        }

        using var enumerator = files.GetEnumerator();
        while (true)
        {
            string file;
            try
            {
                if (!enumerator.MoveNext())
                {
                    yield break;
                }
                file = enumerator.Current;
            }
            catch
            {
                yield break;
            }

            if (extensions.Contains(Path.GetExtension(file)))
            {
                yield return file;
            }
        }
    }

    private async Task<Song> BuildLocalSongAsync(string path)
    {
        // Store absolute paths so the song can be played again from any working directory.
        var fullPath = Path.GetFullPath(path);

        Song song;
        try
        {
            song = await _localMetadata.GetMetadataAsync(fullPath);
        }
        catch
        {
            var name = Path.GetFileNameWithoutExtension(fullPath);
            song = SongFactory.CreateLocal(name, "Unknown", TimeSpan.Zero, fullPath, [new Artist("unknown", "Unknown")]);
        }

        await _store.UpsertSongAsync(song);
        await EnsureUniqueNicknameAsync(song);

        // Return the stored version: it carries the song's real (possibly custom) nickname.
        return await _store.GetSongAsync(song.Id, song.Source) ?? song;
    }

    private async Task<IReadOnlyList<Song>> SearchLibraryAsync(string query, int limit = 10)
    {
        var fromStore = await _store.SearchSongsAsync(query, limit);
        var songs = new List<Song>(fromStore);
        if (songs.Count >= limit)
        {
            return songs;
        }

        var existing = new HashSet<string>(songs.Select(s => $"{s.Source}:{s.Id}"));
        var knownPaths = new HashSet<string>(songs.Select(s => s.SourcePath).Where(p => p.Length > 0));

        foreach (var file in EnumerateAudioFiles(_libraryRoot))
        {
            var fileName = Path.GetFileNameWithoutExtension(file);
            if (!fileName.Contains(query, StringComparison.OrdinalIgnoreCase) || knownPaths.Contains(file))
            {
                continue;
            }

            var song = await BuildLocalSongAsync(file);
            var key = $"{song.Source}:{song.Id}";
            if (existing.Add(key))
            {
                songs.Add(song);
                if (songs.Count >= limit)
                {
                    break;
                }
            }
        }

        if (songs.Count < limit)
        {
            await AddSubsonicResultsAsync(query, limit, songs, existing);
        }

        return songs;
    }

    /// <summary>
    /// Tops up <paramref name="songs"/> with matches from the Subsonic server, if one is set up.
    /// A server that cannot be reached does not break the search: local results are still returned.
    /// </summary>
    private async Task AddSubsonicResultsAsync(string query, int limit, List<Song> songs, HashSet<string> existing)
    {
        if (_subsonicCatalog is not { IsConfigured: true })
        {
            return;
        }

        IReadOnlyList<Song> remote;
        try
        {
            remote = await _subsonicCatalog.SearchAsync(query, limit);
        }
        catch (RemoteServiceException ex)
        {
            Console.Error.WriteLine($"Subsonic search skipped: {ex.Message}");
            return;
        }

        foreach (var found in remote)
        {
            if (!existing.Add($"{found.Source}:{found.Id}"))
            {
                continue;
            }

            await _store.UpsertSongAsync(found);
            await EnsureUniqueNicknameAsync(found);
            songs.Add(await _store.GetSongAsync(found.Id, found.Source) ?? found);
            if (songs.Count >= limit)
            {
                break;
            }
        }
    }

    public async Task<IReadOnlyList<Song>> SearchCatalog(string query, int limit = 10)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        return await SearchLibraryAsync(query.Trim(), limit);
    }

    public async Task<IReadOnlyList<string>> GetSongCompletions(string query, int limit = 50)
    {
        if (limit <= 0)
        {
            return [];
        }

        var normalized = query.Trim();
        var fetchLimit = Math.Max(200, limit * 20);
        var matches = await _store.SearchSongsAsync(normalized, fetchLimit);

        var currentPlaylist = await _store.GetCurrentPlaylistAsync();
        var preferred = string.IsNullOrWhiteSpace(currentPlaylist)
            ? []
            : await _store.GetPlaylistSongsAsync(currentPlaylist);
        var preferredKeys = new HashSet<string>(preferred.Select(s => $"{s.Source}:{s.Id}"));

        var ranked = matches
            .Select(song => new
            {
                Song = song,
                InCurrentPlaylist = preferredKeys.Contains($"{song.Source}:{song.Id}"),
                NicknameStartsWith = string.IsNullOrWhiteSpace(normalized) ||
                                     song.Nickname.StartsWith(normalized, StringComparison.OrdinalIgnoreCase),
                TitleStartsWith = string.IsNullOrWhiteSpace(normalized) ||
                                  song.Title.StartsWith(normalized, StringComparison.OrdinalIgnoreCase)
            })
            .OrderByDescending(x => x.InCurrentPlaylist)
            .ThenByDescending(x => x.NicknameStartsWith)
            .ThenByDescending(x => x.TitleStartsWith)
            .ThenBy(x => x.Song.Nickname, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Song.Nickname)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToList();

        return ranked;
    }

    /// <param name="allowPlaylists">
    /// When false, the target always means a single song: playlist names and "#index" are not
    /// interpreted, and the current playlist is not changed (used by add and queue).
    /// </param>
    private async Task<Song> ResolveTargetAsync(string target, bool shuffle, bool smartShuffle, bool allowPlaylists = true)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            if (!allowPlaylists)
            {
                throw new InvalidSongParameterException("target");
            }

            var playlist = await _store.GetCurrentPlaylistAsync();
            if (string.IsNullOrWhiteSpace(playlist))
            {
                throw new InvalidSongParameterException("target");
            }

            var songs = await _store.GetPlaylistSongsAsync(playlist);
            if (songs.Count == 0)
            {
                throw new InvalidPlaybackStateException("play", $"playlist '{playlist}' is empty");
            }

            return await SelectPlaylistSongAsync(songs, shuffle, smartShuffle);
        }

        target = target.Trim();

        if (allowPlaylists && LooksLikePlaylistIndex(target))
        {
            var indexed = await FindPlaylistAsync(target);
            return await ResolvePlaylistSongAsync(indexed!, shuffle, smartShuffle);
        }

        var byNick = await FindSongByNicknameAsync(target);
        if (byNick != null)
        {
            return byNick;
        }

        if (allowPlaylists)
        {
            var playlistName = await FindPlaylistAsync(target);
            if (playlistName != null)
            {
                var playlistCandidates = await _store.GetPlaylistSongsAsync(playlistName);
                if (playlistCandidates.Count > 0)
                {
                    await _store.SetCurrentPlaylistAsync(playlistName);
                    return await SelectPlaylistSongAsync(playlistCandidates, shuffle, smartShuffle);
                }
            }
        }

        if (File.Exists(target))
        {
            return await BuildLocalSongAsync(target);
        }

        var results = await SearchLibraryAsync(target, 1);
        if (results.Count == 0)
        {
            throw new InvalidSongParameterException($"song or playlist '{target}'");
        }

        return results[0];
    }

    /// <summary>
    /// Looks a song up by nickname as typed, then by its normalized form ("Victory Lap" -> "victory_lap").
    /// </summary>
    private async Task<Song?> FindSongByNicknameAsync(string nickname)
    {
        var song = await _store.GetSongByNicknameAsync(nickname);
        if (song != null)
        {
            return song;
        }

        var normalized = SongFactory.GenerateDefaultNickname(nickname);
        if (normalized.Length == 0 || normalized == nickname)
        {
            return null;
        }

        return await _store.GetSongByNicknameAsync(normalized);
    }

    private async Task<bool> OwnsNicknameAsync(Song song, string nickname)
    {
        var owner = await _store.GetSongByNicknameAsync(nickname);
        return owner != null && owner.Equals(song);
    }

    private async Task<bool> IsNicknameFreeForAsync(Song song, string nickname)
        => !await _store.NicknameExistsAsync(nickname) || await OwnsNicknameAsync(song, nickname);

    /// <summary>
    /// Makes sure the stored song owns a usable nickname. A song that already owns its nickname
    /// (including a custom one set via cnick) keeps it; otherwise it gets the first free one of
    /// title, title_artist, title_artist_2, ...
    /// </summary>
    private async Task EnsureUniqueNicknameAsync(Song song)
    {
        var stored = await _store.GetSongAsync(song.Id, song.Source) ?? song;
        if (stored.Nickname.Length > 0 && await OwnsNicknameAsync(stored, stored.Nickname))
        {
            return;
        }

        var baseNick = SongFactory.GenerateDefaultNickname(stored.Title);
        if (baseNick.Length == 0)
        {
            baseNick = "track";
        }

        var artist = SongFactory.GenerateDefaultNickname(stored.Artist);
        var prefix = artist.Length == 0 ? baseNick : $"{baseNick}_{artist}";

        foreach (var candidate in new[] { baseNick, prefix })
        {
            if (await IsNicknameFreeForAsync(stored, candidate))
            {
                await _store.SetNicknameAsync(stored.Id, stored.Source, candidate);
                return;
            }
        }

        for (var counter = 2; ; counter++)
        {
            var candidate = $"{prefix}_{counter}";
            if (await IsNicknameFreeForAsync(stored, candidate))
            {
                await _store.SetNicknameAsync(stored.Id, stored.Source, candidate);
                return;
            }
        }
    }

    private IMusicBackend BackendFor(Song song) => song.Source switch
    {
        SPOTIFY => _spotify,
        SongSource.Subsonic => _subsonic ?? throw new BackendUnavailableException("subsonic"),
        _ => _local
    };

    private async Task<bool> IsSpotifyOnlyModeAsync()
        => string.Equals(await _store.GetSettingAsync("mode"), "spotify", StringComparison.OrdinalIgnoreCase);

    private async Task EnsureSongModeCompatibilityAsync(Song song)
    {
        if (song.Source != SongSource.Spotify && await IsSpotifyOnlyModeAsync())
        {
            throw new BackendUnavailableException("local");
        }
    }

    private async Task<Song> GetCurrentSongOrThrow()
    {
        var current = await _store.GetCurrentSongAsync();
        if (current == null)
        {
            throw new NoActiveSongException();
        }

        return current;
    }

    /// <summary>
    /// Play a given song.
    /// </summary>
    /// <param name="song"></param>
    /// <returns></returns>
    /// <exception cref="NotImplementedException"></exception>
    public Task Play(Song song, bool shuffle, bool loop = false, bool smartShuffle = false)
    {
        return PlayInternal(song, shuffle, loop, smartShuffle, recordHistory: true);
    }

    /// <param name="recordHistory">False when going back, so repeated "back" walks further into history.</param>
    private async Task PlayInternal(Song song, bool shuffle, bool loop, bool smartShuffle, bool recordHistory)
    {
        await EnsureSongModeCompatibilityAsync(song);

        var previous = await _store.GetCurrentSongAsync();
        var backend = BackendFor(song);
        if (previous != null && BackendFor(previous) != backend)
        {
            await BackendFor(previous).StopAsync();
        }

        // Start playback before touching stored state, so a failed play (missing file,
        // no player installed) does not leave the store claiming the song is playing.
        await backend.PlayAsync(song, loop);

        if (recordHistory && previous != null && !previous.Equals(song))
        {
            await _store.PushHistoryAsync(previous);
        }

        await _store.UpsertSongAsync(song);
        await EnsureUniqueNicknameAsync(song);
        await _store.SetCurrentSongAsync(song);
        await _store.SetSettingAsync("shuffle", shuffle ? "true" : "false");
        await _store.SetSettingAsync("shuffle_mode", smartShuffle ? "smart" : shuffle ? "shuffle" : "off");
        await _store.SetSettingAsync("loop", loop ? "true" : "false");
        await _store.SetSettingAsync("playback_state", PlaybackState.Playing.ToString());
        await _store.AddSongToPlaylistAsync("Recents", song);
    }
    /// <summary>
    /// Pause the playback.
    /// </summary>
    /// <returns></returns>
    /// <exception cref="NotImplementedException"></exception>
    public Task Pause()
    {
        return PauseInternal();
    }

    private async Task PauseInternal()
    {
        var current = await GetCurrentSongOrThrow();
        await BackendFor(current).PauseAsync();
        await _store.SetSettingAsync("playback_state", PlaybackState.Paused.ToString());
    }
    
    /// <summary>
    /// Resume the playback.
    /// </summary>
    /// <returns></returns>
    /// <exception cref="NotImplementedException"></exception>
    public Task Resume()
    {
        return ResumeInternal();
    }

    private async Task ResumeInternal()
    {
        var current = await GetCurrentSongOrThrow();
        await BackendFor(current).ResumeAsync();
        await _store.SetSettingAsync("playback_state", PlaybackState.Playing.ToString());
    }

    /// <summary>
    /// Pause playback, clear song, resume no longer possible.
    /// </summary>
    /// <returns></returns>
    /// <exception cref="NotImplementedException"></exception>
    public Task Stop()
    {
        return StopInternal();
    }

    private async Task StopInternal()
    {
        var currentSong = await GetCurrentSongOrThrow();
        await BackendFor(currentSong).StopAsync();
        await _store.PushHistoryAsync(currentSong);
        await _store.SetCurrentSongAsync(null);
        await _store.SetSettingAsync("playback_state", PlaybackState.Stopped.ToString());
    }

    /// <summary>
    /// Play the next song in queue.
    /// </summary>
    /// <returns></returns>
    public Task PlayNext()
    {
        return PlayNextInternal();
    }

    private async Task PlayNextInternal()
    {
        // Skip always moves on, even in loop mode: loop repeats the song while it plays.
        var loop = string.Equals(await _store.GetSettingAsync("loop"), "true", StringComparison.OrdinalIgnoreCase);
        var song = await _store.DequeueAsync();
        if (song == null)
        {
            throw new InvalidPlaybackStateException("play next", "queue is empty");
        }

        var shuffleMode = await _store.GetSettingAsync("shuffle_mode");
        await Play(
            song,
            string.Equals(shuffleMode, "shuffle", StringComparison.OrdinalIgnoreCase),
            loop,
            string.Equals(shuffleMode, "smart", StringComparison.OrdinalIgnoreCase));
    }
    
    /// <summary>
    /// Play the last addition to played Songs.
    /// </summary>
    /// <returns></returns>
    /// <exception cref="InvalidPlaybackStateException"></exception>
    public Task PlayPrevious()
    {
        return PlayPreviousInternal();
    }

    private async Task PlayPreviousInternal()
    {
        var song = await _store.PopHistoryAsync();
        if (song == null)
        {
            throw new InvalidPlaybackStateException("play previous", "not been played before");
        }

        var loop = string.Equals(await _store.GetSettingAsync("loop"), "true", StringComparison.OrdinalIgnoreCase);
        var shuffleMode = await _store.GetSettingAsync("shuffle_mode");
        await PlayInternal(
            song,
            string.Equals(shuffleMode, "shuffle", StringComparison.OrdinalIgnoreCase),
            loop,
            string.Equals(shuffleMode, "smart", StringComparison.OrdinalIgnoreCase),
            recordHistory: false);
    }

    public async Task<Song> Search(string target, bool shuffle = false, bool smartShuffle = false)
    {
        return await ResolveTargetAsync(target, shuffle, smartShuffle);
    }

    public async Task Lyrics(bool printAll)
    {
        var current = await GetCurrentSongOrThrow();
        if (current.Source != SongSource.Spotify)
        {
            Console.WriteLine("Lyrics are currently only available for Spotify tracks.");
            return;
        }

        await _lyricsProvider.GetLyrics(current);
    }

    public async Task Add(string? target, string? playlist)
    {
        Song song;
        if (string.IsNullOrWhiteSpace(target))
        {
            song = await GetCurrentSongOrThrow();
        }
        else
        {
            song = await ResolveTargetAsync(target, false, false, allowPlaylists: false);
        }

        var targetPlaylist = string.IsNullOrWhiteSpace(playlist)
            ? (await _store.GetCurrentPlaylistAsync()) ?? "Recents"
            : (await FindPlaylistAsync(playlist.Trim())) ?? playlist.Trim();

        await _store.AddSongToPlaylistAsync(targetPlaylist, song);
        await _store.SetCurrentPlaylistAsync(targetPlaylist);
        Console.WriteLine($"Added '{song.Title}' to playlist '{targetPlaylist}'.");
    }

    public async Task ChangeNick(string target, string nick)
    {
        var song = await FindSongByNicknameAsync(target);
        if (song == null)
        {
            throw new InvalidSongParameterException($"song nickname '{target}'");
        }

        await _store.SetNicknameAsync(song.Id, song.Source, nick.Trim());
        Console.WriteLine($"Nickname '{song.Nickname}' changed to '{SongFactory.GenerateDefaultNickname(nick)}'.");
    }

    public async Task ChangePlaylist(string name)
    {
        var playlistName = (await FindPlaylistAsync(name.Trim())) ?? name.Trim();

        await _store.EnsurePlaylistAsync(playlistName);
        await _store.SetCurrentPlaylistAsync(playlistName);
        Console.WriteLine($"Current playlist set to '{playlistName}'.");
    }

    public async Task<IReadOnlyList<string>> ListPlaylists()
    {
        return await _store.GetPlaylistsAsync();
    }

    public async Task<IReadOnlyList<Song>> ListSongs(string? playlistSelector)
    {
        string playlistName;
        if (string.IsNullOrWhiteSpace(playlistSelector))
        {
            playlistName = (await _store.GetCurrentPlaylistAsync()) ?? "Recents";
        }
        else
        {
            var selector = playlistSelector.Trim();
            playlistName = await FindPlaylistAsync(selector, allowBareIndex: true)
                           ?? throw new InvalidSongParameterException($"playlist '{selector}'");
        }

        return await _store.GetPlaylistSongsAsync(playlistName);
    }

    public async Task Queue(string target)
    {
        var song = await ResolveTargetAsync(target, false, false, allowPlaylists: false);
        await _store.EnqueueAsync(song);
        Console.WriteLine($"Queued '{song.Title}' by {song.Artist}.");
    }

    public async Task ChangeTheme(string themeName)
    {
        var normalized = themeName.Trim().ToLowerInvariant();
        var themes = await ListThemes();
        if (!themes.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidSongParameterException($"theme '{themeName}'");
        }

        await _store.SetSettingAsync("theme", normalized);
        Console.WriteLine($"Theme changed to '{normalized}'.");
    }

    public Task<IReadOnlyList<string>> ListThemes()
    {
        IReadOnlyList<string> themes = ["default", "blue", "green", "purple", "mono"];
        return Task.FromResult(themes);
    }

    public async Task<IReadOnlyList<string>> ListDevices()
    {
        return await _store.GetDevicesAsync();
    }

    public async Task ChangeDevice(string deviceName)
    {
        var normalized = deviceName.Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new InvalidSongParameterException("device");
        }

        await _store.AddDeviceIfMissingAsync(normalized);
        await _store.SetSettingAsync("device", normalized);
        Console.WriteLine($"Playback device set to '{normalized}'.");
    }

    public async Task SwitchSpotifyMode()
    {
        await _store.SetSettingAsync("mode", "spotify");
        Console.WriteLine("Switched to spotify-only mode.");
    }

    public async Task SwitchLocalMode()
    {
        await _store.SetSettingAsync("mode", "local");
        Console.WriteLine("Switched to local playback mode.");
    }

    public async Task SpotifyAuth()
    {
        if (_spotify is not ISpotifyAuthBackend authBackend)
        {
            throw new InvalidPlaybackStateException("authenticate spotify", "spotify backend does not support auth");
        }

        await authBackend.AuthenticateAsync();
    }

    private ISubsonicAuthBackend SubsonicAuthBackend()
        => _subsonic as ISubsonicAuthBackend
           ?? throw new InvalidPlaybackStateException("connect to subsonic", "subsonic backend does not support login");

    public async Task SubsonicLogin(string serverUrl, string? username, string? password, string? apiKey)
    {
        var server = await SubsonicAuthBackend().LoginAsync(serverUrl, username, password, apiKey);
        Console.WriteLine($"Connected to {server}. Subsonic songs now show up in search and play.");
    }

    public async Task SubsonicLogout()
    {
        var removed = await SubsonicAuthBackend().LogoutAsync();
        Console.WriteLine(removed ? "Subsonic credentials removed." : "No Subsonic server was set up.");
    }
}

// -- Utils --

public enum PlaybackState
{
    Stopped,
    Paused,
    Playing
}
