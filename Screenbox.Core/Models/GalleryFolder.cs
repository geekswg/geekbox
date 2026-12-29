namespace Screenbox.Core.Models;

/// <summary>
/// A folder grouping inside the Gallery library snapshot.
/// </summary>
public sealed class GalleryFolder
{
    public GalleryFolder(string path, string name, int count, GalleryImage? cover)
    {
        Path = path;
        Name = name;
        Count = count;
        Cover = cover;
    }

    public string Path { get; }

    public string Name { get; }

    public int Count { get; }

    public string CountText => Count.ToString();

    public GalleryImage? Cover { get; }
}
