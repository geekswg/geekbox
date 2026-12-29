using System;
using System.IO;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace Screenbox.Core.Models;

/// <summary>
/// Immutable metadata snapshot for a single image in the GeekBox Gallery.
/// </summary>
public sealed class GalleryImage
{
    public GalleryImage(StorageFile file, BasicProperties? basicProperties = null, ImageProperties? imageProperties = null)
    {
        File = file;
        Name = file.Name;
        DisplayName = Path.GetFileNameWithoutExtension(file.Name);
        FileType = string.IsNullOrEmpty(file.FileType) ? string.Empty : file.FileType.ToUpperInvariant().TrimStart('.');
        FolderPath = string.IsNullOrEmpty(file.Path) ? string.Empty : Path.GetDirectoryName(file.Path) ?? string.Empty;
        FolderName = string.IsNullOrEmpty(FolderPath) ? string.Empty : Path.GetFileName(FolderPath.TrimEnd(Path.DirectorySeparatorChar));
        Size = basicProperties?.Size ?? 0;
        DateCreated = file.DateCreated;
        Width = imageProperties?.Width ?? 0;
        Height = imageProperties?.Height ?? 0;
    }

    public StorageFile File { get; }

    public string Location => File.Path;

    public string Name { get; }

    public string DisplayName { get; }

    public string FileType { get; }

    public string FolderPath { get; }

    public string FolderName { get; }

    public ulong Size { get; }

    public DateTimeOffset DateCreated { get; }

    public uint Width { get; }

    public uint Height { get; }

    public string Dimensions => Width > 0 && Height > 0 ? $"{Width} × {Height}" : string.Empty;
}
