namespace SubsonicPlayer;

/// <summary>
/// What is needed to call an (Open)Subsonic server. Either <see cref="ApiKey"/> is set
/// (OpenSubsonic apiKeyAuthentication), or <see cref="Username"/>, <see cref="Token"/> and
/// <see cref="Salt"/> are (token auth: token = md5(password + salt)). The plain password is never stored.
/// </summary>
public sealed record SubsonicCredentials
{
    public required string ServerUrl { get; init; }
    public string? Username { get; init; }
    public string? Token { get; init; }
    public string? Salt { get; init; }
    public string? ApiKey { get; init; }

    public bool UsesApiKey => !string.IsNullOrEmpty(ApiKey);

    public bool IsComplete => !string.IsNullOrWhiteSpace(ServerUrl) &&
                              (UsesApiKey || (!string.IsNullOrEmpty(Username) && !string.IsNullOrEmpty(Token) && !string.IsNullOrEmpty(Salt)));
}
