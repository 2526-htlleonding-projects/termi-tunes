using Core.Dto;

namespace Core;

/// <summary>
/// The IMusicPlayer interface ties together the Spotify and Local Players. 
/// </summary>
public interface IMusicBackend
{
    /// <param name="loop">Repeat the song until it is stopped or replaced.</param>
    Task PlayAsync(Song song, bool loop);
    Task PauseAsync();
    Task ResumeAsync();
    Task StopAsync();
}
