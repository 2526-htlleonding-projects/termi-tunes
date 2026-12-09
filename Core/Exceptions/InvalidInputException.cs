namespace Core.Exceptions;

/// <summary>The user's input is missing or inconsistent; the message says what to give instead.</summary>
public sealed class InvalidInputException : PlaybackException
{
    public InvalidInputException(string message)
        : base(message) {}
}
