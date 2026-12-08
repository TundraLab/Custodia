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
    public void RefreshCredentialsAndAccounts()
    {
        HasCredentialsJson = File.Exists(_authManager.CredentialsFilePath);
        CredentialsFilePathDisplay = CompactPath(_authManager.CredentialsFilePath);
        AccountsRootDirectoryDisplay = CompactPath(_authManager.AccountsDirectoryPath);
        var globalMeta = _authManager.InspectCredentialsFile();
        CredentialsJsonStatusText = HasCredentialsJson
            ? Loc.Format("CredentialsJsonStatusReadyFmt", CredentialsFilePathDisplay)
            : Loc.Text("CredentialsJsonStatusMissing");
        CredentialsMetadataText = globalMeta is not null
            ? (string.IsNullOrWhiteSpace(globalMeta.ProjectId)
                ? Loc.Format("CredentialsClientOnlyFmt", globalMeta.MaskedClientId)
                : Loc.Format("CredentialsProjectClientFmt", globalMeta.ProjectId, globalMeta.MaskedClientId))
            : string.Empty;
        OnPropertyChanged(nameof(CredentialsStatusBadgeText));
        OnPropertyChanged(nameof(CanRevokeCredentialsJson));

        var candidates = _authManager.FindDownloadsCredentialsCandidates();
        var topCandidate = candidates.FirstOrDefault(c =>
            globalMeta is null || !c.MaskedClientId.Equals(globalMeta.MaskedClientId, StringComparison.Ordinal));
        if (topCandidate is not null)
        {
            DetectedDownloadsJsonPath = topCandidate.FilePath;
            DetectedDownloadsSummary = string.IsNullOrWhiteSpace(topCandidate.ProjectId)
                ? $"{topCandidate.FileName} ({topCandidate.MaskedClientId})"
                : $"{topCandidate.FileName} ({topCandidate.ProjectId})";
            HasDetectedDownloadsJson = true;
        }
        else
        {
            DetectedDownloadsJsonPath = string.Empty;
            DetectedDownloadsSummary = string.Empty;
            HasDetectedDownloadsJson = false;
        }

        ConnectedAccounts.Clear();
        var activeId = _syncService.CurrentAccount.IsConnected ? _syncService.CurrentAccount.Id : null;
        string? firstExpiredEmail = null;
        foreach (var account in _syncService.SavedAccounts)
        {
            var isActive = string.Equals(account.Id, activeId, StringComparison.Ordinal);
            var isExpired = !account.IsConnected && !isActive;
            if (isExpired && string.IsNullOrWhiteSpace(firstExpiredEmail) && !string.IsNullOrWhiteSpace(account.EmailAddress))
            {
                firstExpiredEmail = account.EmailAddress;
            }

            var accountMeta = _authManager.InspectCredentialsFile(account.Id, account.EmailAddress);
            var accountDir = _authManager.GetAccountFolderPath(account.Id, account.EmailAddress);
            ConnectedAccounts.Add(new SettingsAccountItemViewModel(
                account,
                isActive,
                isExpired,
                accountMeta,
                accountDir,
                Loc,
                SwitchAccountFromSettingsAsync,
                ReconnectAccountFromSettingsAsync,
                ReplaceAccountJsonFromSettingsAsync,
                OpenAccountFolderFromSettingsAsync,
                RevokeSingleAccountAsync));
        }

        ExpiredAccountAlertText = string.IsNullOrWhiteSpace(firstExpiredEmail)
            ? string.Empty
            : Loc.Format("AccountExpiredBannerFmt", firstExpiredEmail);
        ConnectedAccountsCount = ConnectedAccounts.Count;
    }

    public void ReportInvalidDroppedCredentialsFile()
    {
        SetCredentialsFeedback(Loc.Text("CredentialsDropErrorNotJson"), isError: true);
    }

    private void SetCredentialsFeedback(string message, bool isError)
    {
        CredentialsFeedbackMessage = message;
        IsCredentialsFeedbackError = isError;
    }

    private static string CompactPath(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home) && path.StartsWith(home, StringComparison.Ordinal))
        {
            return "~" + path[home.Length..];
        }
        return path;
    }

    private async Task SwitchAccountFromSettingsAsync(string accountId)
    {
        IsCredentialsBusy = true;
        try
        {
            var switched = await _syncService.SwitchAccountAsync(accountId);
            RefreshCredentialsAndAccounts();
            if (switched is not null)
            {
                SetCredentialsFeedback(Loc.Format("SwitchedToFmt", switched.EmailAddress), isError: false);
            }
        }
        catch (Exception ex)
        {
            SetCredentialsFeedback(Loc.Format("ConnectErrorFmt", ex.Message), isError: true);
        }
        finally
        {
            IsCredentialsBusy = false;
        }
    }

    private async Task ReconnectAccountFromSettingsAsync(string accountId)
    {
        IsCredentialsBusy = true;
        SetCredentialsFeedback(Loc.Text("OpeningBrowserAuth"), isError: false);
        try
        {
            var reconnected = await _syncService.ReconnectAccountAsync(accountId);
            RefreshCredentialsAndAccounts();
            SetCredentialsFeedback(Loc.Format("ConnectedAsFmt", reconnected.EmailAddress), isError: false);
        }
        catch (OperationCanceledException)
        {
            SetCredentialsFeedback(Loc.Text("AuthCancelledMessage"), isError: true);
        }
        catch (Exception ex)
        {
            SetCredentialsFeedback(Loc.Format("ConnectErrorFmt", ex.Message), isError: true);
        }
        finally
        {
            IsCredentialsBusy = false;
        }
    }

    private async Task ReplaceAccountJsonFromSettingsAsync(string accountId)
    {
        if (PickCredentialsFileCallback is null)
        {
            return;
        }

        var selected = await PickCredentialsFileCallback.Invoke();
        if (string.IsNullOrWhiteSpace(selected))
        {
            return;
        }

        IsCredentialsBusy = true;
        SetCredentialsFeedback(Loc.Text("OpeningBrowserAuth"), isError: false);
        try
        {
            var updated = await _syncService.ReconnectAccountAsync(accountId, selected);
            RefreshCredentialsAndAccounts();
            SetCredentialsFeedback(Loc.Format("AccountJsonReplacedFmt", updated.EmailAddress), isError: false);
        }
        catch (OperationCanceledException)
        {
            SetCredentialsFeedback(Loc.Text("AuthCancelledMessage"), isError: true);
        }
        catch (Exception ex)
        {
            SetCredentialsFeedback(Loc.Format("CredentialsImportErrorFmt", ex.Message), isError: true);
        }
        finally
        {
            IsCredentialsBusy = false;
        }
    }

    private async Task OpenAccountFolderFromSettingsAsync(string accountId, string email)
    {
        var dir = _authManager.GetAccountFolderPath(accountId, email);
        Directory.CreateDirectory(dir);
        if (OpenLocalFolderCallback is not null)
        {
            await OpenLocalFolderCallback.Invoke(dir);
        }
    }

    private Task RevokeSingleAccountAsync(string accountId)
    {
        var target = ConnectedAccounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
        PendingRemoveAccountId = accountId;
        PendingRemoveAccountEmail = target?.EmailAddress ?? string.Empty;
        PendingRemoveDeleteFolders = false;
        return Task.CompletedTask;
    }

    [RelayCommand]
    private async Task ConfirmRemoveAccountAsync()
    {
        if (string.IsNullOrWhiteSpace(PendingRemoveAccountId))
        {
            return;
        }

        var targetId = PendingRemoveAccountId;
        var deleteFolders = PendingRemoveDeleteFolders;
        PendingRemoveAccountId = null;
        PendingRemoveAccountEmail = string.Empty;
        PendingRemoveDeleteFolders = false;

        IsCredentialsBusy = true;
        try
        {
            await _syncService.DisconnectAccountAsync(targetId, deleteFolderConfiguration: deleteFolders);
            RefreshCredentialsAndAccounts();
            SetCredentialsFeedback(
                deleteFolders
                    ? Loc.Text("AccountAndFoldersRemovedFeedback")
                    : Loc.Text("AccountRemovedFoldersKeptFeedback"),
                isError: false);
        }
        catch (Exception ex)
        {
            SetCredentialsFeedback(Loc.Format("DisconnectErrorFmt", ex.Message), isError: true);
        }
        finally
        {
            IsCredentialsBusy = false;
        }
    }

    [RelayCommand]
    private void CancelRemoveAccount()
    {
        PendingRemoveAccountId = null;
        PendingRemoveAccountEmail = string.Empty;
        PendingRemoveDeleteFolders = false;
    }

    [RelayCommand]
    private void AddAccountFromSettings()
    {
        IsAddAccountPromptVisible = false;
        ClearStagedAccountJson();
        IsAddAccountDropZoneOpen = true;
    }

    [RelayCommand]
    private void CancelAddAccountDropZone()
    {
        ClearStagedAccountJson();
        IsAddAccountDropZoneOpen = false;
    }

    [RelayCommand]
    private async Task PickStagedAccountJsonAsync()
    {
        if (PickCredentialsFileCallback is null)
        {
            return;
        }

        var path = await PickCredentialsFileCallback.Invoke();
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        StageAccountJsonFile(path);
    }

    public void StageAccountJsonFile(string path)
    {
        IsAddAccountDropZoneOpen = true;
        var cleanPath = path.Trim();
        var fileName = Path.GetFileName(cleanPath);
        StagedAccountFileName = string.IsNullOrWhiteSpace(fileName) ? cleanPath : fileName;

        var fileLength = File.Exists(cleanPath) ? new FileInfo(cleanPath).Length : 0L;
        StagedAccountFileSize = FormatCompactFileSize(fileLength);

        if (AuthCredentialManager.TryValidateDesktopOAuthJson(cleanPath, out var errorCode, out _))
        {
            StagedAccountJsonPath = cleanPath;
            IsStagedAccountJsonError = false;
            IsStagedAccountJsonValid = true;
            StagedAccountValidationMessage = Loc.Text("DropZoneValidStatus");
        }
        else
        {
            StagedAccountJsonPath = string.Empty;
            IsStagedAccountJsonValid = false;
            IsStagedAccountJsonError = true;
            StagedAccountValidationMessage = errorCode switch
            {
                "not_json" => Loc.Text("DropZoneInvalidNotJson"),
                "web_not_supported" => Loc.Text("DropZoneInvalidWeb"),
                _ => Loc.Text("DropZoneInvalidRandom")
            };
        }
    }

    [RelayCommand]
    private async Task ConnectStagedAccountAsync()
    {
        if (!CanConnectStagedAccount || string.IsNullOrWhiteSpace(StagedAccountJsonPath))
        {
            return;
        }

        var path = StagedAccountJsonPath;
        IsCredentialsBusy = true;
        OnPropertyChanged(nameof(CanConnectStagedAccount));
        SetCredentialsFeedback(Loc.Text("OpeningBrowserAuth"), isError: false);
        try
        {
            var account = await _syncService.ConnectAccountAsync(addNewAccount: true, customCredentialsJsonPath: path);
            RefreshCredentialsAndAccounts();
            ClearStagedAccountJson();
            IsAddAccountDropZoneOpen = false;
            SetCredentialsFeedback(Loc.Format("ConnectedAsFmt", account.EmailAddress), isError: false);
        }
        catch (OperationCanceledException)
        {
            SetCredentialsFeedback(Loc.Text("AuthCancelledMessage"), isError: true);
        }
        catch (Exception ex)
        {
            SetCredentialsFeedback(Loc.Format("ConnectErrorFmt", ex.Message), isError: true);
        }
        finally
        {
            IsCredentialsBusy = false;
            OnPropertyChanged(nameof(CanConnectStagedAccount));
        }
    }

    private void ClearStagedAccountJson()
    {
        StagedAccountJsonPath = string.Empty;
        StagedAccountFileName = string.Empty;
        StagedAccountFileSize = string.Empty;
        IsStagedAccountJsonValid = false;
        IsStagedAccountJsonError = false;
        StagedAccountValidationMessage = string.Empty;
    }

    private static string FormatCompactFileSize(long bytes)
    {
        if (bytes < 1024L)
        {
            return $"{bytes} B";
        }

        var kb = bytes / 1024.0;
        if (kb < 1024.0)
        {
            return $"{kb:0.00} KB";
        }

        return $"{kb / 1024.0:0.00} MB";
    }

    [RelayCommand]
    private async Task ImportJsonAndAddAccountFromSettingsAsync()
    {
        IsAddAccountPromptVisible = false;
        if (PickCredentialsFileCallback is null)
        {
            return;
        }

        var path = await PickCredentialsFileCallback.Invoke();
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        IsCredentialsBusy = true;
        SetCredentialsFeedback(Loc.Text("OpeningBrowserAuth"), isError: false);
        try
        {
            var account = await _syncService.ConnectAccountAsync(addNewAccount: true, customCredentialsJsonPath: path);
            RefreshCredentialsAndAccounts();
            SetCredentialsFeedback(Loc.Format("ConnectedAsFmt", account.EmailAddress), isError: false);
        }
        catch (OperationCanceledException)
        {
            SetCredentialsFeedback(Loc.Text("AuthCancelledMessage"), isError: true);
        }
        catch (Exception ex)
        {
            SetCredentialsFeedback(Loc.Format("ConnectErrorFmt", ex.Message), isError: true);
        }
        finally
        {
            IsCredentialsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ContinueWithCurrentJsonFromSettingsAsync()
    {
        IsAddAccountPromptVisible = false;
        IsCredentialsBusy = true;
        OnPropertyChanged(nameof(CanConnectWithCurrentJsonInDropZone));
        SetCredentialsFeedback(Loc.Text("OpeningBrowserAuth"), isError: false);
        try
        {
            var account = await _syncService.ConnectAccountAsync(addNewAccount: true);
            RefreshCredentialsAndAccounts();
            ClearStagedAccountJson();
            IsAddAccountDropZoneOpen = false;
            SetCredentialsFeedback(Loc.Format("ConnectedAsFmt", account.EmailAddress), isError: false);
        }
        catch (OperationCanceledException)
        {
            SetCredentialsFeedback(Loc.Text("AuthCancelledMessage"), isError: true);
        }
        catch (Exception ex)
        {
            SetCredentialsFeedback(Loc.Format("ConnectErrorFmt", ex.Message), isError: true);
        }
        finally
        {
            IsCredentialsBusy = false;
            OnPropertyChanged(nameof(CanConnectWithCurrentJsonInDropZone));
        }
    }

    [RelayCommand]
    private void CancelAddAccountPromptFromSettings() => IsAddAccountPromptVisible = false;

    [RelayCommand]
    private async Task ImportCredentialsJsonAsync()
    {
        if (PickCredentialsFileCallback is null)
        {
            return;
        }

        var selected = await PickCredentialsFileCallback.Invoke();
        if (string.IsNullOrWhiteSpace(selected))
        {
            return;
        }

        await ImportCredentialsFromPathAsync(selected);
    }

    [RelayCommand]
    private async Task ImportDetectedDownloadsJsonAsync()
    {
        if (string.IsNullOrWhiteSpace(DetectedDownloadsJsonPath))
        {
            return;
        }

        await ImportCredentialsFromPathAsync(DetectedDownloadsJsonPath);
    }

    public async Task ImportCredentialsFromPathAsync(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return;
        }

        IsCredentialsBusy = true;
        try
        {
            await _authManager.ImportCredentialsFileAsync(sourcePath);
            RefreshCredentialsAndAccounts();
            SetCredentialsFeedback(Loc.Text("CredentialsImportedSuccess"), isError: false);
        }
        catch (Exception ex)
        {
            SetCredentialsFeedback(Loc.Format("CredentialsImportErrorFmt", ex.Message), isError: true);
        }
        finally
        {
            IsCredentialsBusy = false;
        }
    }

    [RelayCommand]
    private async Task OpenCredentialsFolderAsync()
    {
        if (OpenLocalFolderCallback is null)
        {
            return;
        }

        var dir = Path.GetDirectoryName(_authManager.CredentialsFilePath);
        await OpenLocalFolderCallback.Invoke(string.IsNullOrWhiteSpace(dir) ? AppPaths.ConfigDirectory : dir);
    }

    [RelayCommand]
    private async Task OpenAccountsRootFolderAsync()
    {
        Directory.CreateDirectory(_authManager.AccountsDirectoryPath);
        if (OpenLocalFolderCallback is not null)
        {
            await OpenLocalFolderCallback.Invoke(_authManager.AccountsDirectoryPath);
        }
    }

    [RelayCommand]
    private async Task RevokeCredentialsJsonAsync()
    {
        IsCredentialsBusy = true;
        try
        {
            await _syncService.RevokeCredentialsFileAsync();
            RefreshCredentialsAndAccounts();
            SetCredentialsFeedback(Loc.Text("CredentialsJsonRevokedFeedback"), isError: false);
        }
        catch (Exception ex)
        {
            SetCredentialsFeedback(Loc.Format("CredentialsImportErrorFmt", ex.Message), isError: true);
        }
        finally
        {
            IsCredentialsBusy = false;
        }
    }

}
