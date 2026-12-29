using System;
using System.Threading.Tasks;

namespace Screenbox.Core.Coordinators;

/// <summary>
/// Owns the Pictures library query watcher and refresh timer for the Gallery module.
/// </summary>
public interface IGalleryCoordinator : IDisposable
{
    /// <summary>
    /// Initializes the Pictures library and subscribes to content changes if access is granted.
    /// </summary>
    Task EnsureWatchingAsync();

    /// <summary>
    /// Rebuilds the query watcher (e.g. after the indexer setting changes).
    /// </summary>
    Task RefreshWatchersAsync();

    /// <summary>
    /// Scans the Pictures library and applies the result to <see cref="Contexts.GalleryContext"/>.
    /// </summary>
    Task FetchImagesAsync();
}
