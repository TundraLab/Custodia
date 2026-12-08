using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TundraDrive.Core.Models;
using TundraDrive.Desktop.Converters;

namespace TundraDrive.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private static readonly HttpClient ConflictPreviewHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(5)
    };

    private TaskCompletionSource<SyncConflictDecision>? _activeConflictTcs;

    [ObservableProperty]
    private bool _isConflictDialogVisible;

    [ObservableProperty]
    private string _conflictFileTitle = string.Empty;

    [ObservableProperty]
    private string _conflictLocationText = string.Empty;

    [ObservableProperty]
    private string _conflictLocalSizeText = string.Empty;

    [ObservableProperty]
    private string _conflictLocalDateText = string.Empty;

    [ObservableProperty]
    private string _conflictRemoteSizeText = string.Empty;

    [ObservableProperty]
    private string _conflictRemoteDateText = string.Empty;

    [ObservableProperty]
    private bool _conflictApplyToAllRemaining;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConflictLocalPreview))]
    private Bitmap? _conflictLocalPreviewBitmap;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConflictRemotePreview))]
    private Bitmap? _conflictRemotePreviewBitmap;

    public bool HasConflictLocalPreview => ConflictLocalPreviewBitmap is not null;
    public bool HasConflictRemotePreview => ConflictRemotePreviewBitmap is not null;

    internal async Task<SyncConflictDecision> ResolveConflictInteractivelyAsync(
        SyncConflictRequest request,
        CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<SyncConflictDecision>(TaskCreationOptions.RunContinuationsAsynchronously);

        var localPreview = TryLoadLocalConflictBitmap(request.LocalPath);
        var remotePreview = await TryLoadRemoteConflictBitmapAsync(request.RemoteThumbnailLink, cancellationToken);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            _activeConflictTcs?.TrySetResult(new SyncConflictDecision(SyncConflictResolutionChoice.KeepBoth, false));
            _activeConflictTcs = tcs;

            ReplaceBitmap(ConflictLocalPreviewBitmap, localPreview, b => ConflictLocalPreviewBitmap = b);
            ReplaceBitmap(ConflictRemotePreviewBitmap, remotePreview, b => ConflictRemotePreviewBitmap = b);

            ConflictFileTitle = Path.GetFileName(request.RelativePath);
            ConflictLocationText = $"{request.FolderDisplayName} / {request.RelativePath}";
            ConflictLocalSizeText = UiConverters.FormatBytes(request.LocalSizeBytes);
            ConflictLocalDateText = request.LocalModifiedUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss");
            ConflictRemoteSizeText = UiConverters.FormatBytes(request.RemoteSizeBytes);
            ConflictRemoteDateText = request.RemoteModifiedUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss");
            ConflictApplyToAllRemaining = false;
            IsConflictDialogVisible = true;
        });

        using var reg = cancellationToken.Register(() =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_activeConflictTcs, tcs))
                {
                    CloseConflictDialogAndClearPreviews();
                    tcs.TrySetCanceled(cancellationToken);
                }
            });
        });

        return await tcs.Task;
    }

    [RelayCommand]
    private void ChooseConflictKeepLocal() => CompleteActiveConflict(SyncConflictResolutionChoice.KeepLocal);

    [RelayCommand]
    private void ChooseConflictKeepRemote() => CompleteActiveConflict(SyncConflictResolutionChoice.KeepRemote);

    [RelayCommand]
    private void ChooseConflictKeepBoth() => CompleteActiveConflict(SyncConflictResolutionChoice.KeepBoth);

    [RelayCommand]
    private void ChooseConflictSkip() => CompleteActiveConflict(SyncConflictResolutionChoice.Skip);

    private void CompleteActiveConflict(SyncConflictResolutionChoice choice)
    {
        var applyAll = ConflictApplyToAllRemaining;
        var tcs = _activeConflictTcs;
        _activeConflictTcs = null;
        CloseConflictDialogAndClearPreviews();
        tcs?.TrySetResult(new SyncConflictDecision(choice, applyAll));
    }

    private void CloseConflictDialogAndClearPreviews()
    {
        IsConflictDialogVisible = false;
        ReplaceBitmap(ConflictLocalPreviewBitmap, null, b => ConflictLocalPreviewBitmap = b);
        ReplaceBitmap(ConflictRemotePreviewBitmap, null, b => ConflictRemotePreviewBitmap = b);
    }

    private void CancelPendingConflictPromptOnDispose()
    {
        var tcs = _activeConflictTcs;
        _activeConflictTcs = null;
        tcs?.TrySetCanceled();
    }

    private static void ReplaceBitmap(Bitmap? previous, Bitmap? next, Action<Bitmap?> setter)
    {
        setter(next);
        if (previous is not null && !ReferenceEquals(previous, next))
        {
            previous.Dispose();
        }
    }

    private static Bitmap? TryLoadLocalConflictBitmap(string localPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
            {
                return null;
            }

            var ext = Path.GetExtension(localPath).ToLowerInvariant();
            if (ext is not (".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".gif"))
            {
                return null;
            }

            var info = new FileInfo(localPath);
            if (info.Length <= 0 || info.Length > 12 * 1024 * 1024)
            {
                return null;
            }

            using var stream = File.OpenRead(localPath);
            return Bitmap.DecodeToWidth(stream, 220);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<Bitmap?> TryLoadRemoteConflictBitmapAsync(string? thumbnailUrl, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(thumbnailUrl))
        {
            return null;
        }

        try
        {
            using var bytes = await ConflictPreviewHttpClient.GetStreamAsync(thumbnailUrl, cancellationToken);
            using var ms = new MemoryStream();
            await bytes.CopyToAsync(ms, cancellationToken);
            ms.Position = 0;
            return Bitmap.DecodeToWidth(ms, 220);
        }
        catch
        {
            return null;
        }
    }
}
