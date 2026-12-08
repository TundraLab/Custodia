using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TundraDrive.Api;
using TundraDrive.Core.Configuration;
using TundraDrive.Core.Models;
using TundraDrive.Core.Remote;
using TundraDrive.Core.Security;
using TundraDrive.Core.Sync;
using TundraDrive.Core.VirtualDrive;
using TundraDrive.Desktop.Converters;
using TundraDrive.Desktop.Localization;
using TundraDrive.Desktop.Services;

namespace TundraDrive.Desktop.ViewModels;

public sealed partial class SettingsViewModel
{
    [RelayCommand]
    private async Task OpenVirtualDriveFolderAsync()
    {
        var mountPath = _virtualDrive is not null && !string.IsNullOrWhiteSpace(_virtualDrive.MountPath)
            ? _virtualDrive.MountPath
            : (string.IsNullOrWhiteSpace(_settingsService.Current.VirtualDriveMountPath)
                ? AppPaths.DefaultVirtualDrivePath
                : _settingsService.Current.VirtualDriveMountPath);

        if (OpenLocalFolderCallback is not null && Directory.Exists(mountPath))
        {
            await OpenLocalFolderCallback.Invoke(mountPath);
        }
    }

    [RelayCommand]
    private async Task ReapplyFileManagerIntegrationAsync()
    {
        if ((_fileManagerIntegration is null && _virtualDrive is null) || IsApplyingFileManagerIntegration)
        {
            return;
        }

        _autoSaveCts?.Cancel();
        var current = _settingsService.Current;
        current.NautilusIntegrationEnabled = NautilusIntegrationEnabled;
        current.DolphinIntegrationEnabled = DolphinIntegrationEnabled;
        current.FileManagerBookmarksEnabled = FileManagerBookmarksEnabled;
        current.VirtualDriveEnabled = VirtualDriveEnabled;
        await _settingsService.SaveAsync(current);
        await ApplyFileManagerIntegrationInternalAsync(showFeedback: true);
    }

    private async Task ApplyFileManagerIntegrationInternalAsync(bool showFeedback)
    {
        if (_fileManagerIntegration is null && _virtualDrive is null)
        {
            RefreshFileManagerIntegrationStatus();
            RefreshVirtualDriveStatus();
            return;
        }

        IsApplyingFileManagerIntegration = true;
        try
        {
            if (_virtualDrive is not null)
            {
                await _virtualDrive.StartOrRefreshAsync();
            }

            if (_fileManagerIntegration is not null)
            {
                await _fileManagerIntegration.ApplyIntegrationAsync();
            }

            RefreshVirtualDriveStatus();
            RefreshFileManagerIntegrationStatus();

            if (showFeedback)
            {
                var env = _fileManagerIntegration?.DetectEnvironment();
                FileManagerFeedbackText = NautilusIntegrationEnabled && env is not null && env.IsNautilusInstalled && env.IsNautilusPythonInstalled
                    ? Loc.Text("FileManagerReappliedWithNautilusRestartHint")
                    : Loc.Text("FileManagerReappliedFeedback");
            }
        }
        catch
        {
        }
        finally
        {
            IsApplyingFileManagerIntegration = false;
        }
    }

    private void RefreshVirtualDriveStatus()
    {
        if (_virtualDrive is null)
        {
            IsVirtualDriveMounted = false;
            VirtualDriveStatusText = VirtualDriveEnabled
                ? string.Empty
                : Loc.Text("VirtualDriveStatusDisabled");
            return;
        }

        IsVirtualDriveMounted = _virtualDrive.IsMounted;
        VirtualDriveStatusText = _virtualDrive.State switch
        {
            VirtualDriveMountState.Mounted => Loc.Format("VirtualDriveStatusMountedFmt", CompactPath(_virtualDrive.MountPath)),
            VirtualDriveMountState.WaitingForAccount => Loc.Text("VirtualDriveStatusWaitingAccount"),
            VirtualDriveMountState.FuseUnavailable => Loc.Text("VirtualDriveStatusFuseMissing"),
            VirtualDriveMountState.Error => Loc.Format("VirtualDriveStatusErrorFmt", _virtualDrive.LastError ?? "error"),
            _ => VirtualDriveEnabled
                ? Loc.Text("VirtualDriveStatusWaitingAccount")
                : Loc.Text("VirtualDriveStatusDisabled")
        };
    }

    private void RefreshFileManagerIntegrationStatus()
    {
        if (_fileManagerIntegration is null)
        {
            NautilusIntegrationStatusText = NautilusIntegrationEnabled
                ? string.Empty
                : Loc.Text("FileManagerStatusDisabled");
            DolphinIntegrationStatusText = DolphinIntegrationEnabled
                ? string.Empty
                : Loc.Text("FileManagerStatusDisabled");
            return;
        }

        var env = _fileManagerIntegration.DetectEnvironment();

        NautilusIntegrationStatusText = !NautilusIntegrationEnabled
            ? Loc.Text("FileManagerStatusDisabled")
            : !env.IsNautilusInstalled
                ? Loc.Text("NautilusStatusNotDetected")
                : env.IsNautilusPythonInstalled
                    ? Loc.Text("NautilusStatusFullActive")
                    : Loc.Text("NautilusStatusScriptsFallback");

        DolphinIntegrationStatusText = !DolphinIntegrationEnabled
            ? Loc.Text("FileManagerStatusDisabled")
            : !env.IsDolphinInstalled
                ? Loc.Text("DolphinStatusNotDetected")
                : Loc.Text("DolphinStatusActive");
    }

    [RelayCommand]
    private async Task OpenRepositoryAsync()
    {
        if (OpenExternalUriCallback is not null)
        {
            await OpenExternalUriCallback.Invoke(new Uri(RepositoryUrl));
        }
    }

    [RelayCommand]
    private async Task OpenApiDocsAsync()
    {
        if (OpenExternalUriCallback is null)
        {
            return;
        }

        var pdfPath = Loc.IsEnglish
            ? ResolveLocalDocsPath("Custodia-API.en.pdf")
              ?? ResolveLocalDocsPath("Custodia-API.pdf")
              ?? ResolveLocalDocsPath("TundraDrive-API.pdf")
            : ResolveLocalDocsPath("Custodia-API.pdf")
              ?? ResolveLocalDocsPath("TundraDrive-API.pdf");
        if (pdfPath is not null)
        {
            await OpenExternalUriCallback.Invoke(new Uri(pdfPath));
            return;
        }

        var localDocsPath = Loc.IsEnglish
            ? ResolveLocalDocsPath("docs", "en", "API.md") ?? ResolveLocalDocsPath("docs", "API.md")
            : ResolveLocalDocsPath("docs", "API.md");
        var remotePdf = Loc.IsEnglish ? "docs/en/Custodia-API.en.pdf" : "Custodia-API.pdf";
        var target = localDocsPath is not null
            ? new Uri(localDocsPath)
            : new Uri($"{RepositoryUrl}/blob/main/{remotePdf}");
        await OpenExternalUriCallback.Invoke(target);
    }

    [RelayCommand]
    private async Task OpenApiSpecAsync()
    {
        if (OpenExternalUriCallback is not null && _apiServer.IsRunning)
        {
            await OpenExternalUriCallback.Invoke(new Uri($"{_apiServer.BoundAddress}/api/v1/openapi.json"));
        }
    }

    [RelayCommand]
    private async Task CopyApiTokenAsync()
    {
        var token = _apiServer.GetOrCreateApiToken();
        if (CopyTextCallback is not null && !string.IsNullOrWhiteSpace(token))
        {
            await CopyTextCallback.Invoke(token);
            ApiTokenFeedbackMessage = Loc.ApiTokenCopiedFeedback;
        }
    }

    [RelayCommand]
    private void RegenerateApiToken()
    {
        _apiServer.RegenerateApiToken();
        ApiTokenFeedbackMessage = Loc.ApiTokenRegeneratedFeedback;
    }

}
