using System.Text.Json;
using Core.Exceptions;

namespace SubsonicPlayer;

/// <summary>Keeps the Subsonic credentials in a JSON file only its owner can read.</summary>
public sealed class SubsonicCredentialStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public SubsonicCredentialStore(string? filePath = null)
    {
        FilePath = filePath ?? DefaultPath();
    }

    public string FilePath { get; }

    private static string DefaultPath()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create);
        if (string.IsNullOrWhiteSpace(appData))
        {
            appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        }

        return Path.Combine(appData, "termi-tunes", "subsonic.json");
    }

    public SubsonicCredentials? Load()
    {
        if (!File.Exists(FilePath))
        {
            return null;
        }

        try
        {
            var credentials = JsonSerializer.Deserialize<SubsonicCredentials>(File.ReadAllText(FilePath), JsonOptions);
            return credentials is { IsComplete: true } ? credentials : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            throw new RemoteServiceException($"Failed to read Subsonic settings '{FilePath}': {ex.Message}", ex);
        }
    }

    public void Save(SubsonicCredentials credentials)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var writer = new StreamWriter(FilePath, new System.Text.UTF8Encoding(false), options))
            {
                writer.Write(JsonSerializer.Serialize(credentials, JsonOptions));
            }

            if (!OperatingSystem.IsWindows())
            {
                // UnixCreateMode only applies to new files; tighten an existing one too.
                File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new RemoteServiceException($"Failed to write Subsonic settings '{FilePath}': {ex.Message}", ex);
        }
    }

    public bool Delete()
    {
        if (!File.Exists(FilePath))
        {
            return false;
        }

        File.Delete(FilePath);
        return true;
    }
}
