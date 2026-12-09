namespace Core.Exceptions;

/// <summary>A remote music server (e.g. OpenSubsonic) could not be reached, refused the request or returned an error.</summary>
public sealed class RemoteServiceException : PlaybackException
{
    public RemoteServiceException(string message, Exception? inner = null)
        : base(message, inner) {}
}
