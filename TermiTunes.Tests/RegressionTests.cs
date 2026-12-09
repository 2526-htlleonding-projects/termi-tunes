using Core;
using Core.Dto;
using Data;

namespace TermiTunes.Tests;

/// <summary>
/// Regression tests that run the controller against the real SQLite store in a temporary folder.
/// </summary>
public sealed class RegressionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("termi-tunes-tests-").FullName;
    private readonly SongService _store;
    private readonly RecordingBackend _local = new();
    private readonly PlaybackController _controller;

    public RegressionTests()
    {
        _store = new SongService(Path.Combine(_dir, "music.db"));
        var library = Directory.CreateDirectory(Path.Combine(_dir, "library")).FullName;
        _controller = new PlaybackController(_local, new RecordingBackend(), _store, new ThrowingMetadata(), new NoLyrics(), library);
        _controller.InitializeAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        System.Data.SQLite.SQLiteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private static Song Local(string title, string artist = "Tester")
        => SongFactory.CreateLocal(title, artist, TimeSpan.FromSeconds(60), $"/music/{title}.mp3", []);

    [Fact]
    public async Task Play_Repeatedly_KeepsOneStableNickname()
    {
        var song = Local("Victory Lap");

        for (var i = 0; i < 3; i++)
        {
            await _controller.Play(song, shuffle: false);
        }

        Assert.Equal(song.Id, (await _store.GetSongByNicknameAsync("victory_lap"))?.Id);
        Assert.False(await _store.NicknameExistsAsync("victory_lap_tester"));
        Assert.False(await _store.NicknameExistsAsync("victory_lap_tester_2"));
        Assert.Equal("victory_lap", (await _store.GetSongAsync(song.Id, song.Source))!.Nickname);
    }

    [Fact]
    public async Task Play_KeepsCustomNickname()
    {
        var song = Local("Victory Lap");
        await _controller.Play(song, shuffle: false);
        await _controller.ChangeNick("victory_lap", "fav");

        await _controller.Play(song, shuffle: false);

        Assert.Equal("fav", (await _store.GetSongAsync(song.Id, song.Source))!.Nickname);
        Assert.False(await _store.NicknameExistsAsync("victory_lap"));
    }

    [Fact]
    public async Task Play_SameTitleDifferentArtist_GetsArtistSuffix()
    {
        await _controller.Play(Local("Intro", "Alpha"), shuffle: false);
        var second = Local("Intro", "Beta");

        await _controller.Play(second, shuffle: false);

        Assert.Equal(second.Id, (await _store.GetSongByNicknameAsync("intro_beta"))?.Id);
    }

    [Fact]
    public async Task Play_NonLatinTitles_GetDistinctNicknames()
    {
        var first = Local("東京", "歌手");
        var second = Local("大阪", "歌手");

        await _controller.Play(first, shuffle: false);
        await _controller.Play(second, shuffle: false);

        var firstNick = (await _store.GetSongAsync(first.Id, first.Source))!.Nickname;
        var secondNick = (await _store.GetSongAsync(second.Id, second.Source))!.Nickname;
        Assert.NotEqual("", firstNick);
        Assert.NotEqual(firstNick, secondNick);
        Assert.Equal(second.Id, (await _store.GetSongByNicknameAsync(secondNick))?.Id);
    }

    [Fact]
    public async Task Play_BackendFailure_LeavesStoredStateUntouched()
    {
        var first = Local("First");
        await _controller.Play(first, shuffle: false);
        _local.FailNext = true;

        await Assert.ThrowsAsync<IOException>(() => _controller.Play(Local("Second"), shuffle: false));

        Assert.Equal(first.Id, (await _store.GetCurrentSongAsync())?.Id);
        Assert.Single(await _store.GetPlaylistSongsAsync("Recents"));
        Assert.Null(await _store.PopHistoryAsync());
    }

    [Fact]
    public async Task Skip_WithLoopOn_PlaysNextQueuedSong()
    {
        await _controller.Play(Local("Current"), shuffle: false, loop: true);
        var next = Local("Next");
        await _store.EnqueueAsync(next);

        await _controller.PlayNext();

        Assert.Equal(next.Id, _local.LastPlayed?.Id);
        Assert.True(_local.LastLoop);
    }

    [Fact]
    public async Task Back_Twice_WalksFurtherIntoHistory()
    {
        var a = Local("A");
        var b = Local("B");
        await _controller.Play(a, shuffle: false);
        await _controller.Play(b, shuffle: false);
        await _controller.Play(Local("C"), shuffle: false);

        await _controller.PlayPrevious();
        Assert.Equal(b.Id, _local.LastPlayed?.Id);

        await _controller.PlayPrevious();
        Assert.Equal(a.Id, _local.LastPlayed?.Id);
    }

    [Fact]
    public async Task ListSongs_PlaylistNameIsCaseInsensitive()
    {
        await _controller.Play(Local("Track"), shuffle: false);

        var songs = await _controller.ListSongs("recents");

        Assert.Single(songs);
    }

    [Fact]
    public async Task Add_TargetNamingOnlyAPlaylist_IsNotTreatedAsSongAndChangesNothing()
    {
        await _store.AddSongToPlaylistAsync("Mix", Local("Other"));
        await _store.SetCurrentPlaylistAsync("Recents");

        await Assert.ThrowsAsync<Core.Exceptions.InvalidSongParameterException>(() => _controller.Add("mix", null));

        Assert.Equal("Recents", await _store.GetCurrentPlaylistAsync());
        Assert.Single(await _store.GetPlaylistSongsAsync("Mix"));
    }

    [Fact]
    public async Task Search_WildcardCharactersMatchLiterally()
    {
        await _store.UpsertSongAsync(Local("Plain"));
        await _store.UpsertSongAsync(Local("100% Pure"));

        var results = await _store.SearchSongsAsync("%");

        Assert.Single(results);
        Assert.Equal("100% Pure", results[0].Title);
    }

    [Fact]
    public async Task Search_ReturnsAtMostLimit()
    {
        var library = Path.Combine(_dir, "library");
        for (var i = 0; i < 3; i++)
        {
            await File.WriteAllBytesAsync(Path.Combine(library, $"song {i}.mp3"), []);
            await _store.UpsertSongAsync(Local($"song stored {i}"));
        }

        var results = await _controller.SearchCatalog("song", limit: 3);

        Assert.Equal(3, results.Count);
    }

    private sealed class RecordingBackend : IMusicBackend
    {
        public bool FailNext { get; set; }
        public Song? LastPlayed { get; private set; }
        public bool LastLoop { get; private set; }

        public Task PlayAsync(Song song, bool loop)
        {
            if (FailNext)
            {
                FailNext = false;
                throw new IOException("player missing");
            }

            LastPlayed = song;
            LastLoop = loop;
            return Task.CompletedTask;
        }

        public Task PauseAsync() => Task.CompletedTask;
        public Task ResumeAsync() => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }

    private sealed class ThrowingMetadata : IMetadataProvider
    {
        public SongSource SupportedSource => SongSource.Local;
        public Task<Song> GetMetadataAsync(string path) => throw new IOException("no tags in test files");
    }

    private sealed class NoLyrics : ILyricsProvider
    {
        public Task GetLyrics(Song song) => Task.CompletedTask;
    }
}
