using Core;
using Core.Dto;

namespace LocalPlayer;

/// <summary>
/// Gets metadata of a local song file.
/// </summary>
public class LocalMetadataProvider : IMetadataProvider
{
    public SongSource SupportedSource { get; }

    public LocalMetadataProvider(SongSource supportedSource)
    {
        SupportedSource = supportedSource;
    }

    public Task<Song> GetMetadataAsync(string path)
    {
        using var file = TagLib.File.Create(path);
        var tag = file.Tag;

        var title = string.IsNullOrWhiteSpace(tag.Title) ? Path.GetFileNameWithoutExtension(path) : tag.Title;
        var artist = string.IsNullOrWhiteSpace(tag.FirstPerformer) ? "Unknown" : tag.FirstPerformer;
        var duration = file.Properties.Duration;

        List<Artist> artists = [new Artist("local", artist)];

        return Task.FromResult(SongFactory.CreateLocal(title, artist, duration, path, artists));
    }
}
