using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TundraDrive.Core.Configuration;
using TundraDrive.Core.Models;
using TundraDrive.Desktop.Converters;

namespace TundraDrive.Desktop.ViewModels;

public sealed class FileRevisionEntryViewModel
{
    public string RevisionId { get; init; } = string.Empty;
    public string DateDisplay { get; init; } = string.Empty;
    public string AuthorDisplay { get; init; } = string.Empty;
    public string SizeDisplay { get; init; } = string.Empty;
    public bool IsCurrent { get; init; }
    public bool CanRestore => !IsCurrent;
    public string CurrentBadgeText { get; init; } = string.Empty;
    public string DownloadButtonText { get; init; } = string.Empty;
    public string RestoreButtonText { get; init; } = string.Empty;
    public IAsyncRelayCommand DownloadCommand { get; init; } = null!;
    public IAsyncRelayCommand RestoreCommand { get; init; } = null!;
}

public sealed partial class FileHubViewModel
{
    [ObservableProperty]
    private bool _isVersionHistoryOpen;

    [ObservableProperty]
    private bool _isVersionHistoryBusy;

    [ObservableProperty]
    private string _versionHistoryTitle = string.Empty;

    [ObservableProperty]
    private string _versionHistoryStatusMessage = string.Empty;

    private string _versionHistoryRemoteId = string.Empty;
    private string _versionHistoryFileName = string.Empty;
    private string _versionHistoryMimeType = string.Empty;

    public ObservableCollection<FileRevisionEntryViewModel> VersionHistoryItems { get; } = [];

    public bool HasVersionHistoryItems => VersionHistoryItems.Count > 0;

    public bool CanViewVersionHistory =>
        !IsTrashView &&
        !IsLocalFilter &&
        SelectedCount <= 1 &&
        GetSingleEffectiveSelectedItem() is { IsFolder: false, IsGoogleWorkspaceDoc: false } item &&
        !string.IsNullOrWhiteSpace(item.RemoteFileId);

    [RelayCommand]
    private async Task OpenVersionHistoryAsync()
    {
        var target = GetSingleEffectiveSelectedItem();
        if (target is null || target.IsFolder || target.IsGoogleWorkspaceDoc || string.IsNullOrWhiteSpace(target.RemoteFileId))
        {
            return;
        }

        _versionHistoryRemoteId = target.RemoteFileId;
        _versionHistoryFileName = target.Name;
        _versionHistoryMimeType = target.MimeType;
        VersionHistoryTitle = target.Name;
        VersionHistoryStatusMessage = string.Empty;
        VersionHistoryItems.Clear();
        OnPropertyChanged(nameof(HasVersionHistoryItems));

        IsVersionHistoryOpen = true;
        await LoadVersionHistoryCoreAsync();
    }

    [RelayCommand]
    private void CloseVersionHistory()
    {
        IsVersionHistoryOpen = false;
        VersionHistoryStatusMessage = string.Empty;
    }

    private async Task LoadVersionHistoryCoreAsync()
    {
        if (string.IsNullOrWhiteSpace(_versionHistoryRemoteId))
        {
            return;
        }

        IsVersionHistoryBusy = true;
        try
        {
            var revisions = await _syncService.GetFileRevisionsAsync(_versionHistoryRemoteId);
            VersionHistoryItems.Clear();

            var currentBadge = Loc.Text("VersionHistoryCurrentBadge");
            var downloadLabel = Loc.Text("VersionHistoryDownloadButton");
            var restoreLabel = Loc.Text("VersionHistoryRestoreButton");

            foreach (var rev in revisions)
            {
                var author = !string.IsNullOrWhiteSpace(rev.LastModifyingUserName)
                    ? (!string.IsNullOrWhiteSpace(rev.LastModifyingUserEmail)
                        ? $"{rev.LastModifyingUserName} ({rev.LastModifyingUserEmail})"
                        : rev.LastModifyingUserName)
                    : (rev.LastModifyingUserEmail ?? string.Empty);

                var revId = rev.Id;
                VersionHistoryItems.Add(new FileRevisionEntryViewModel
                {
                    RevisionId = revId,
                    DateDisplay = rev.ModifiedTimeUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss"),
                    AuthorDisplay = author,
                    SizeDisplay = UiConverters.FormatBytes(rev.SizeBytes),
                    IsCurrent = rev.IsCurrent,
                    CurrentBadgeText = currentBadge,
                    DownloadButtonText = downloadLabel,
                    RestoreButtonText = restoreLabel,
                    DownloadCommand = new AsyncRelayCommand(() => DownloadRevisionByIdAsync(revId)),
                    RestoreCommand = new AsyncRelayCommand(() => RestoreRevisionByIdAsync(revId))
                });
            }

            OnPropertyChanged(nameof(HasVersionHistoryItems));
            if (VersionHistoryItems.Count == 0)
            {
                VersionHistoryStatusMessage = Loc.Text("VersionHistoryEmpty");
            }
        }
        catch (Exception ex)
        {
            VersionHistoryStatusMessage = Loc.Format("FileHubErrorFmt", ex.Message);
        }
        finally
        {
            IsVersionHistoryBusy = false;
        }
    }

    private async Task DownloadRevisionByIdAsync(string revisionId)
    {
        if (string.IsNullOrWhiteSpace(_versionHistoryRemoteId) || string.IsNullOrWhiteSpace(revisionId))
        {
            return;
        }

        IsVersionHistoryBusy = true;
        try
        {
            var baseDir = !string.IsNullOrWhiteSpace(_settingsService?.Current.DownloadDirectory)
                ? _settingsService.Current.DownloadDirectory
                : AppPaths.DefaultDownloadDirectory;
            Directory.CreateDirectory(baseDir);

            var stem = Path.GetFileNameWithoutExtension(_versionHistoryFileName);
            var ext = Path.GetExtension(_versionHistoryFileName);
            var suggestedName = $"{stem} (rev-{revisionId}){ext}";
            string? targetPath = PickSaveFileCallback is not null
                ? await PickSaveFileCallback.Invoke(suggestedName)
                : Path.Combine(baseDir, suggestedName);

            if (string.IsNullOrWhiteSpace(targetPath))
            {
                return;
            }

            var saved = await _syncService.DownloadFileRevisionAsync(_versionHistoryRemoteId, revisionId, targetPath);
            var message = Loc.Format("VersionHistoryDownloadedStatusFmt", saved);
            VersionHistoryStatusMessage = message;
            StatusSummary = message;
        }
        catch (Exception ex)
        {
            VersionHistoryStatusMessage = Loc.Format("FileHubErrorFmt", ex.Message);
        }
        finally
        {
            IsVersionHistoryBusy = false;
        }
    }

    private async Task RestoreRevisionByIdAsync(string revisionId)
    {
        if (string.IsNullOrWhiteSpace(_versionHistoryRemoteId) || string.IsNullOrWhiteSpace(revisionId))
        {
            return;
        }

        IsVersionHistoryBusy = true;
        try
        {
            await _syncService.RestoreFileRevisionAsync(
                _versionHistoryRemoteId,
                _versionHistoryFileName,
                revisionId,
                _versionHistoryMimeType);

            var message = Loc.Format("VersionHistoryRestoredStatusFmt", _versionHistoryFileName);
            VersionHistoryStatusMessage = message;
            StatusSummary = message;
            await LoadVersionHistoryCoreAsync();
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            VersionHistoryStatusMessage = Loc.Format("FileHubErrorFmt", ex.Message);
        }
        finally
        {
            IsVersionHistoryBusy = false;
        }
    }
}
