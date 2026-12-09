using CommandLine;
using Core;
using Core.Dto;
using Core.Exceptions;
using Data;
using Data.Exceptions;
using LocalPlayer;
using LocalPlayer.Exceptions;
using CLI.Exceptions;
using SpotifyPlayer.Exceptions;

namespace CLI;

static class Program
{
    private static readonly Type[] OptionTypes =
    [
        typeof(PlayOptions),
        typeof(PauseOptions),
        typeof(ResumeOptions),
        typeof(StopOptions),
        typeof(LyricsOptions),
        typeof(SearchOptions),
        typeof(CompleteSongOptions),
        typeof(QueueOptions),
        typeof(SkipOptions),
        typeof(BackOptions),
        typeof(NicknameOptions),
        typeof(AddOptions),
        typeof(ChangePlaylistOptions),
        typeof(ListPlaylistsOptions),
        typeof(ListSongsOptions),
        typeof(ListThemesOptions),
        typeof(ChangeThemeOptions),
        typeof(SpotifyModeOptions),
        typeof(SpotifyAuthOptions),
        typeof(SubsonicAuthOptions),
        typeof(LocalModeOptions),
        typeof(ChangeDeviceOptions),
        typeof(ListDevicesOptions)
    ];

    private static string[] NormalizeArgs(string[] args)
    {
        var normalized = args.Select(a => a switch
        {
            "-ss" => "--smart_shuffle",
            "-ns" => "--no_shuffle",
            _ => a
        }).ToArray();

        if (normalized.Length == 0)
        {
            return normalized;
        }

        normalized[0] = normalized[0] switch
        {
            "p" => "play",
            "h" => "pause",
            "r" => "resume",
            "s" => "stop",
            _ => normalized[0]
        };

        return normalized;
    }

    static async Task<int> Main(string[] args)
    {
        try
        {
            var normalizedArgs = NormalizeArgs(args);
            var parseResult = Parser.Default.ParseArguments(normalizedArgs, OptionTypes);

            return await parseResult
                .MapResult(
                    async (object opts) =>
                    {
                        var completionOnly = opts is CompleteSongOptions;
                        var (controller, localBackend) = await BuildControllerAsync(completionOnly);
                        using var disposable = localBackend as IDisposable;
                        var command = CommandMapper.Map(opts);
                        await command.ExecuteAsync(controller);

                        // In-process playback (LibVLC fallback) ends with this process, so stay alive until it finishes.
                        if (localBackend is LocalPlayer.LocalPlayer localPlayer)
                        {
                            await localPlayer.WaitForInProcessPlaybackAsync();
                        }

                        return 0;
                    },
                    errors => Task.FromResult(errors.IsHelp() || errors.IsVersion() ? 0 : 1));
        }
        catch (Exception ex) when (ex is CliException or PlaybackException or DatabaseException or LocalPlayerException or SpotifyPlayerException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Unexpected failure: {ex.Message}");
            return 1;
        }
    }

    private static string AppDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create),
        "termi-tunes");

    /// <summary>
    /// The database lives in one fixed place (override: TERMITUNES_DB), not in the working
    /// directory, so every command sees the same library, playlists and playback state.
    /// </summary>
    private static string ResolveDatabasePath()
    {
        var overridePath = Environment.GetEnvironmentVariable("TERMITUNES_DB");
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            return Path.GetFullPath(overridePath);
        }

        var path = Path.Combine(AppDataDirectory, "music.db");
        var legacyPath = Path.Combine(Environment.CurrentDirectory, "music.db");
        if (!File.Exists(path) && File.Exists(legacyPath))
        {
            // Earlier versions kept music.db in the working directory: take it over once.
            Directory.CreateDirectory(AppDataDirectory);
            File.Copy(legacyPath, path);
            Console.Error.WriteLine($"Copied existing library from '{legacyPath}' to '{path}'.");
        }

        return path;
    }

    /// <summary>Folder scanned for local audio files (override: TERMITUNES_LIBRARY; default: working directory).</summary>
    private static string ResolveLibraryRoot()
    {
        var overridePath = Environment.GetEnvironmentVariable("TERMITUNES_LIBRARY");
        return string.IsNullOrWhiteSpace(overridePath)
            ? Environment.CurrentDirectory
            : Path.GetFullPath(overridePath);
    }

    private static async Task<(PlaybackController Controller, IMusicBackend LocalBackend)> BuildControllerAsync(bool completionOnly)
    {
        var store = new SongService(ResolveDatabasePath());
        var spotifyBackend = new SpotifyPlayer.SpotifyPlayer();
        IMusicBackend localBackend;
        IMetadataProvider metadataProvider;
        ILyricsProvider lyricsProvider;

        if (completionOnly)
        {
            localBackend = new NoOpMusicBackend();
            metadataProvider = new NoOpMetadataProvider();
            lyricsProvider = new NoOpLyricsProvider();
        }
        else
        {
            localBackend = new LocalPlayer.LocalPlayer();
            metadataProvider = new LocalMetadataProvider(SongSource.Local);
            lyricsProvider = spotifyBackend;
        }

        // Plays through the same local player, so in-process playback is still awaited by Main.
        var subsonicBackend = new SubsonicPlayer.SubsonicBackend(localBackend);

        var controller = new PlaybackController(
            localBackend,
            spotifyBackend,
            store,
            metadataProvider,
            lyricsProvider,
            ResolveLibraryRoot(),
            subsonicBackend,
            completionOnly ? null : subsonicBackend); // completion stays fast and offline
        await controller.InitializeAsync();
        return (controller, localBackend);
    }

    private sealed class NoOpMusicBackend : IMusicBackend
    {
        public Task PlayAsync(Song song, bool loop) => throw new InvalidOperationException("Playback is unavailable in completion mode.");
        public Task PauseAsync() => throw new InvalidOperationException("Playback is unavailable in completion mode.");
        public Task ResumeAsync() => throw new InvalidOperationException("Playback is unavailable in completion mode.");
        public Task StopAsync() => throw new InvalidOperationException("Playback is unavailable in completion mode.");
    }

    private sealed class NoOpMetadataProvider : IMetadataProvider
    {
        public SongSource SupportedSource => SongSource.Local;

        public Task<Song> GetMetadataAsync(string path)
            => throw new InvalidOperationException("Metadata lookup is unavailable in completion mode.");
    }

    private sealed class NoOpLyricsProvider : ILyricsProvider
    {
        public Task GetLyrics(Song song) => Task.CompletedTask;
    }
}
