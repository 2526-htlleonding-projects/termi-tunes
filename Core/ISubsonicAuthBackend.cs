namespace Core;

/// <summary>
/// Connects to and disconnects from an (Open)Subsonic server.
/// Exactly one of <c>password</c> and <c>apiKey</c> is given to <see cref="LoginAsync"/>.
/// </summary>
public interface ISubsonicAuthBackend
{
    /// <summary>Verifies the credentials against the server and stores them. Returns a short server description.</summary>
    Task<string> LoginAsync(string serverUrl, string? username, string? password, string? apiKey);

    /// <summary>Removes stored credentials. Returns false if none were stored.</summary>
    Task<bool> LogoutAsync();
}
