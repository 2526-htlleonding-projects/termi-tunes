using System.Text.Json;
using SpotifyPlayer.Exceptions;

namespace SpotifyPlayer;

internal sealed class SpotifyAuthStorage
{
    private readonly string _filePath;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public SpotifyAuthStorage()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create);
        if (string.IsNullOrWhiteSpace(appData))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            appData = Path.Combine(home, ".config");
        }

        var directory = Path.Combine(appData, "termi-tunes");
        _filePath = Path.Combine(directory, "spotify-auth.json");
    }

    public string FilePath => _filePath;

    public async Task<SpotifyAuthData?> LoadAsync()
    {
        if (!File.Exists(_filePath))
        {
            return null;
        }

        try
        {
            var json = await File.ReadAllTextAsync(_filePath);
            return JsonSerializer.Deserialize<SpotifyAuthData>(json, JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            throw new SpotifyAuthException($"Failed to read Spotify auth file '{_filePath}': {ex.Message}", ex);
        }
    }

    public async Task SaveAsync(SpotifyAuthData data)
    {
        try
        {
            var directory = Path.GetDirectoryName(_filePath) ?? throw new InvalidOperationException("Invalid auth storage path.");
            Directory.CreateDirectory(directory);
            var json = JsonSerializer.Serialize(data, JsonOptions);

            // The file holds access and refresh tokens: readable by the owner only.
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            await using (var writer = new StreamWriter(_filePath, new System.Text.UTF8Encoding(false), options))
            {
                await writer.WriteAsync(json);
            }

            if (!OperatingSystem.IsWindows())
            {
                // UnixCreateMode only applies to new files; tighten a file written by an older version too.
                File.SetUnixFileMode(_filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SpotifyAuthException($"Failed to write Spotify auth file '{_filePath}': {ex.Message}", ex);
        }
    }
}
