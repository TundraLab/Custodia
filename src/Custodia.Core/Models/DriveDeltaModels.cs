namespace TundraDrive.Core.Models;

public sealed record DriveChangeEntry(
    string FileId,
    bool Removed,
    RemoteDriveNode? File,
    string? DriveId = null);

public sealed record DriveChangesPage(
    IReadOnlyList<DriveChangeEntry> Changes,
    string? NextPageToken,
    string? NewStartPageToken);

public sealed record SharedDriveInfo(
    string Id,
    string Name,
    DateTimeOffset? CreatedTimeUtc = null);

public sealed record DriveRevisionInfo(
    string Id,
    DateTimeOffset ModifiedTimeUtc,
    long SizeBytes,
    string MimeType,
    string? OriginalFilename,
    string? LastModifyingUserName,
    string? LastModifyingUserEmail,
    bool KeepForever,
    bool IsCurrent = false);

public enum SyncConflictResolutionChoice
{
    KeepLocal = 0,
    KeepRemote = 1,
    KeepBoth = 2,
    Skip = 3
}

public sealed record SyncConflictRequest(
    string SyncFolderId,
    string FolderDisplayName,
    string RelativePath,
    string LocalPath,
    long LocalSizeBytes,
    DateTimeOffset LocalModifiedUtc,
    string RemoteFileId,
    string RemoteFileName,
    string RemoteMimeType,
    long RemoteSizeBytes,
    DateTimeOffset RemoteModifiedUtc,
    string? RemoteThumbnailLink);

public sealed record SyncConflictDecision(
    SyncConflictResolutionChoice Choice,
    bool ApplyToRemaining = false);
