using TundraDrive.Core.Integration;

namespace TundraDrive.Desktop.Services;

public interface IFileManagerIntegrationService
{
    FileManagerEnvironmentStatus DetectEnvironment();
    Task ApplyIntegrationAsync(CancellationToken cancellationToken = default);
    Task UpdateBookmarksAsync(CancellationToken cancellationToken = default);
}
