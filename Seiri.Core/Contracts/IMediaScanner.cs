using Seiri.Core.Models;

namespace Seiri.Core.Contracts;

public interface IMediaScanner
{
    int CountMedia(string libraryRoot, string generatedFolderName);

    IAsyncEnumerable<MediaItem> ScanAsync(string libraryRoot, string generatedFolderName, CancellationToken cancellationToken = default);
}
