using Core.Dto;

namespace Core;

/// <summary>
/// A remote song catalog (e.g. an OpenSubsonic server) that search and play can draw results from.
/// </summary>
public interface ICatalogProvider
{
    /// <summary>False when the catalog is not set up; search then skips it without contacting anything.</summary>
    bool IsConfigured { get; }

    Task<IReadOnlyList<Song>> SearchAsync(string query, int limit);
}
