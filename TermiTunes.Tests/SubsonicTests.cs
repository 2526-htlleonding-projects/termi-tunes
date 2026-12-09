using System.Net;
using System.Text;
using Core;
using Core.Commands;
using Core.Dto;
using Core.Exceptions;
using Data;
using SubsonicPlayer;

namespace TermiTunes.Tests;

/// <summary>
/// OpenSubsonic support, against a fake HTTP server and the real SQLite store in a temporary folder.
/// </summary>
public sealed class SubsonicTests : IDisposable
{
    private const string SearchJson = """
        {"subsonic-response":{"status":"ok","version":"1.16.1","openSubsonic":true,
          "searchResult3":{"song":[
            {"id":"tr-1","title":"Victory Lap","artist":"Nipsey Hussle","duration":200,"suffix":"mp3",
             "artists":[{"id":"ar-1","name":"Nipsey Hussle"}]},
            {"id":"tr-2","title":"Racks in the Middle","artist":"Nipsey Hussle","duration":230}
          ]}}}
        """;

    private const string PingJson = """{"subsonic-response":{"status":"ok","version":"1.16.1","type":"navidrome","serverVersion":"0.53.3","openSubsonic":true}}""";

    private readonly string _dir = Directory.CreateTempSubdirectory("termi-tunes-subsonic-").FullName;
    private readonly FakeServer _server = new();
    private readonly RecordingBackend _player = new();
    private readonly SubsonicCredentialStore _credentialStore;
    private readonly SubsonicBackend _backend;

    public SubsonicTests()
    {
        _credentialStore = new SubsonicCredentialStore(Path.Combine(_dir, "subsonic.json"));
        _backend = new SubsonicBackend(_player, _credentialStore, new SubsonicClient(new HttpClient(_server)), Path.Combine(_dir, "cache"));
    }

    public void Dispose()
    {
        System.Data.SQLite.SQLiteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private async Task LoginAsync()
    {
        _server.Respond("ping", PingJson);
        await _backend.LoginAsync("music.example.com/", "alice", "s3cret", null);
    }

    private async Task<PlaybackController> ControllerAsync()
    {
        var store = new SongService(Path.Combine(_dir, "music.db"));
        var library = Directory.CreateDirectory(Path.Combine(_dir, "library")).FullName;
        var controller = new PlaybackController(_player, new RecordingBackend(), store, new NoMetadata(), new NoLyrics(), library, _backend, _backend);
        await controller.InitializeAsync();
        return controller;
    }

    [Fact]
    public void BuildUri_TokenAuth_SendsUserTokenAndSaltButNoPassword()
    {
        var credentials = SubsonicClient.CreatePasswordCredentials("https://music.example.com/rest/", "alice", "s3cret");

        var uri = SubsonicClient.BuildUri(credentials, "ping", []).AbsoluteUri;

        Assert.StartsWith("https://music.example.com/rest/ping?", uri);
        Assert.Contains("u=alice", uri);
        Assert.Contains($"t={credentials.Token}", uri);
        Assert.Contains($"s={credentials.Salt}", uri);
        Assert.Contains("f=json", uri);
        Assert.DoesNotContain("s3cret", uri);
        Assert.DoesNotContain("p=", uri);
    }

    [Fact]
    public void BuildUri_ApiKey_SendsOnlyTheKey()
    {
        var credentials = SubsonicClient.CreateApiKeyCredentials("https://music.example.com", "key 1");

        var uri = SubsonicClient.BuildUri(credentials, "ping", []).AbsoluteUri;

        Assert.Contains("apiKey=key%201", uri);
        Assert.DoesNotContain("u=", uri);
    }

    [Fact]
    public void ParseResponse_WrongCredentials_ThrowsWithHint()
    {
        var ex = Assert.Throws<RemoteServiceException>(() => SubsonicClient.ParseResponse(
            """{"subsonic-response":{"status":"failed","error":{"code":40,"message":"Wrong username or password"}}}"""));

        Assert.Contains("Wrong username or password", ex.Message);
        Assert.Contains("subsonic-auth", ex.Message);
    }

    [Fact]
    public async Task Login_StoresTokenNotPassword_OwnerOnly()
    {
        await LoginAsync();

        var json = await File.ReadAllTextAsync(_credentialStore.FilePath);
        Assert.DoesNotContain("s3cret", json);
        Assert.Contains("https://music.example.com", json);
        Assert.True(_backend.IsConfigured);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_credentialStore.FilePath));
        }
    }

    [Fact]
    public async Task Login_RejectedByServer_StoresNothing()
    {
        _server.Respond("ping", """{"subsonic-response":{"status":"failed","error":{"code":40,"message":"Wrong username or password"}}}""");

        await Assert.ThrowsAsync<RemoteServiceException>(() => _backend.LoginAsync("https://music.example.com", "alice", "nope", null));

        Assert.False(File.Exists(_credentialStore.FilePath));
    }

    [Fact]
    public async Task Search_ReturnsSubsonicSongsWithNicknames()
    {
        await LoginAsync();
        _server.Respond("search3", SearchJson);
        var controller = await ControllerAsync();

        var results = await controller.SearchCatalog("nipsey");

        Assert.Equal(2, results.Count);
        Assert.All(results, s => Assert.Equal(SongSource.Subsonic, s.Source));
        Assert.Equal("victory_lap", results[0].Nickname);
        Assert.Equal(TimeSpan.FromSeconds(200), results[0].Duration);
    }

    [Fact]
    public async Task Search_NotLoggedIn_DoesNotContactServer()
    {
        var controller = await ControllerAsync();

        var results = await controller.SearchCatalog("nipsey");

        Assert.Empty(results);
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task Search_ServerDown_StillReturnsLocalResults()
    {
        await LoginAsync();
        _server.FailAll = true;
        var controller = await ControllerAsync();

        var results = await controller.SearchCatalog("nipsey");

        Assert.Empty(results);
    }

    [Fact]
    public async Task Play_DownloadsOnceThenPlaysFromCache()
    {
        await LoginAsync();
        _server.Respond("search3", SearchJson);
        _server.RespondAudio("stream", [1, 2, 3, 4]);
        var controller = await ControllerAsync();

        await new Play { Target = "victory lap" }.ExecuteAsync(controller);
        var firstPath = _player.LastPlayed!.SourcePath;
        await new Play { Target = "victory_lap" }.ExecuteAsync(controller);

        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await File.ReadAllBytesAsync(firstPath));
        Assert.Equal(firstPath, _player.LastPlayed!.SourcePath);
        Assert.Equal(1, _server.Requests.Count(r => r == "stream"));
    }

    [Fact]
    public async Task Play_StreamError_ReportsServerMessage()
    {
        await LoginAsync();
        _server.Respond("stream", """{"subsonic-response":{"status":"failed","error":{"code":70,"message":"Song not found"}}}""");
        var song = SongFactory.CreateSubsonic("Gone", "Nobody", TimeSpan.Zero, "missing", []);

        var ex = await Assert.ThrowsAsync<RemoteServiceException>(() => _backend.PlayAsync(song, loop: false));

        Assert.Contains("Song not found", ex.Message);
        Assert.Null(_player.LastPlayed);
    }

    [Fact]
    public async Task AuthCommand_ReadsPasswordWithoutArgument()
    {
        _server.Respond("ping", PingJson);
        var controller = await ControllerAsync();

        await new SubsonicAuth { ServerUrl = "https://music.example.com", Username = "alice", ReadSecret = _ => "s3cret" }
            .ExecuteAsync(controller);
        await new SubsonicAuth { Logout = true }.ExecuteAsync(controller);

        Assert.False(File.Exists(_credentialStore.FilePath));
        Assert.False(_backend.IsConfigured);
    }

    /// <summary>Answers /rest/&lt;endpoint&gt; requests with canned bodies and records which endpoints were called.</summary>
    private sealed class FakeServer : HttpMessageHandler
    {
        private readonly Dictionary<string, (byte[] Body, string ContentType)> _responses = new();

        public List<string> Requests { get; } = [];
        public bool FailAll { get; set; }

        public void Respond(string endpoint, string json) => _responses[endpoint] = (Encoding.UTF8.GetBytes(json), "application/json");
        public void RespondAudio(string endpoint, byte[] audio) => _responses[endpoint] = (audio, "audio/mpeg");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (FailAll)
            {
                throw new HttpRequestException("connection refused");
            }

            var endpoint = request.RequestUri!.AbsolutePath.Split('/').Last();
            Requests.Add(endpoint);
            if (!_responses.TryGetValue(endpoint, out var response))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            var content = new ByteArrayContent(response.Body);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(response.ContentType);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class RecordingBackend : IMusicBackend
    {
        public Song? LastPlayed { get; private set; }

        public Task PlayAsync(Song song, bool loop)
        {
            LastPlayed = song;
            return Task.CompletedTask;
        }

        public Task PauseAsync() => Task.CompletedTask;
        public Task ResumeAsync() => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }

    private sealed class NoMetadata : IMetadataProvider
    {
        public SongSource SupportedSource => SongSource.Local;
        public Task<Song> GetMetadataAsync(string path) => throw new IOException("no local files in these tests");
    }

    private sealed class NoLyrics : ILyricsProvider
    {
        public Task GetLyrics(Song song) => Task.CompletedTask;
    }
}
