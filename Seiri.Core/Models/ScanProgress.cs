namespace Seiri.Core.Models;

public enum LibraryJobPhase
{
    Counting,
    Scanning,
    Indexing,
    Thumbnails
}

public readonly record struct ScanProgress(string FolderName, LibraryJobPhase Phase, int Done, int? Total);
