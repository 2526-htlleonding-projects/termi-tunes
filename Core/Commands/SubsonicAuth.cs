using System.Text;
using Core.Exceptions;

namespace Core.Commands;

/// <summary>
/// Logs in to an (Open)Subsonic server, or removes the stored login. The password or API key is
/// read from TERMITUNES_SUBSONIC_PASSWORD / TERMITUNES_SUBSONIC_API_KEY, or else asked for without
/// echoing, so it never ends up in the shell history.
/// </summary>
public class SubsonicAuth : ICommand
{
    public const string PasswordVariable = "TERMITUNES_SUBSONIC_PASSWORD";
    public const string ApiKeyVariable = "TERMITUNES_SUBSONIC_API_KEY";

    public string? ServerUrl { get; init; }
    public string? Username { get; init; }
    public bool UseApiKey { get; init; }
    public bool Logout { get; init; }

    /// <summary>Reads a secret; replaceable in tests.</summary>
    public Func<string, string?> ReadSecret { get; init; } = PromptHidden;

    public async Task ExecuteAsync(PlaybackController controller)
    {
        if (Logout)
        {
            await controller.SubsonicLogout();
            return;
        }

        if (string.IsNullOrWhiteSpace(ServerUrl))
        {
            throw new InvalidInputException("Give the Subsonic server URL, e.g. subsonic-auth https://music.example.com -u alice");
        }

        if (UseApiKey)
        {
            var apiKey = Environment.GetEnvironmentVariable(ApiKeyVariable);
            if (string.IsNullOrEmpty(apiKey))
            {
                apiKey = ReadSecret("API key: ");
            }

            await controller.SubsonicLogin(ServerUrl, null, null, Require(apiKey, "API key"));
            return;
        }

        if (string.IsNullOrWhiteSpace(Username))
        {
            throw new InvalidInputException("Give a username with -u, or log in with --api-key.");
        }

        var password = Environment.GetEnvironmentVariable(PasswordVariable);
        if (string.IsNullOrEmpty(password))
        {
            password = ReadSecret($"Password for {Username}: ");
        }

        await controller.SubsonicLogin(ServerUrl, Username, Require(password, "password"), null);
    }

    private static string Require(string? secret, string what)
        => string.IsNullOrEmpty(secret) ? throw new InvalidInputException($"No Subsonic {what} given.") : secret;

    private static string? PromptHidden(string prompt)
    {
        if (Console.IsInputRedirected)
        {
            // Piped input: read one line as is (e.g. from a password manager).
            return Console.ReadLine();
        }

        Console.Write(prompt);
        var secret = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                break;
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (secret.Length > 0)
                {
                    secret.Length--;
                }

                continue;
            }

            if (!char.IsControl(key.KeyChar))
            {
                secret.Append(key.KeyChar);
            }
        }

        Console.WriteLine();
        return secret.ToString();
    }
}
