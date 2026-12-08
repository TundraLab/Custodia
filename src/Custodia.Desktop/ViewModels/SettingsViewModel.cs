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

public sealed partial class SettingsAccountItemViewModel : ObservableObject
{
    public string Id { get; }
    public string DisplayName { get; }
    public string EmailAddress { get; }
    public string QuotaSummary { get; }
    public bool IsActive { get; }
    public bool IsSessionExpired { get; }
    public bool CanSwitch => !IsActive && !IsSessionExpired;
    public string ActiveBadgeText { get; }
    public string ExpiredBadgeText { get; }
    public string JsonBadgeText { get; }
    public IBrush JsonBadgeBgBrush { get; }
    public IBrush JsonBadgeFgBrush { get; }
    public string JsonDetailText { get; }
    public string AccountFolderDisplay { get; }
    public string SwitchButtonText { get; }
    public string ReconnectButtonText { get; }
    public string ReplaceJsonButtonText { get; }
    public string OpenFolderButtonText { get; }
    public string RevokeButtonText { get; }
    public IAsyncRelayCommand SwitchCommand { get; }
    public IAsyncRelayCommand ReconnectCommand { get; }
    public IAsyncRelayCommand ReplaceJsonCommand { get; }
    public IAsyncRelayCommand OpenFolderCommand { get; }
    public IAsyncRelayCommand RevokeCommand { get; }
    public ILocalizationService Loc { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAvatar))]
    private Bitmap? _avatarBitmap;

    public bool HasAvatar => AvatarBitmap is not null;

    public SettingsAccountItemViewModel(
        DriveAccount account,
        bool isActive,
        bool isSessionExpired,
        CredentialsFileMetadata? jsonMeta,
        string accountFolderPath,
        ILocalizationService loc,
        Func<string, Task> onSwitch,
        Func<string, Task> onReconnect,
        Func<string, Task> onReplaceJson,
        Func<string, string, Task> onOpenFolder,
        Func<string, Task> onRevoke)
    {
        Id = account.Id;
        Loc = loc;
        DisplayName = string.IsNullOrWhiteSpace(account.DisplayName) ? account.EmailAddress : account.DisplayName;
        EmailAddress = account.EmailAddress;
        var limitText = account.Quota.LimitBytes > 0
            ? UiConverters.FormatBytes(account.Quota.LimitBytes)
            : loc.Text("Unlimited");
        QuotaSummary = loc.Format("QuotaUsageFmt", UiConverters.FormatBytes(account.Quota.UsageBytes), limitText);
        IsActive = isActive;
        IsSessionExpired = isSessionExpired;

        if (jsonMeta is null)
        {
            JsonBadgeText = loc.Text("CredentialsMissingBadge");
            JsonBadgeBgBrush = ThemeAccentService.ResolveThemeBrush("#4A1C20", "#FDE2DF");
            JsonBadgeFgBrush = ThemeAccentService.ResolveThemeBrush("#FFDAD6", "#5F1412");
            JsonDetailText = loc.Text("AccountJsonMissingDetail");
        }
        else if (jsonMeta.IsPerAccount)
        {
            JsonBadgeText = loc.Text("AccountJsonCustomBadge");
            JsonBadgeBgBrush = ThemeAccentService.ResolveThemeBrush("#374955", "#D8E6F8");
            JsonBadgeFgBrush = ThemeAccentService.ResolveThemeBrush("#D3E4F3", "#0D2948");
            JsonDetailText = string.IsNullOrWhiteSpace(jsonMeta.ProjectId)
                ? jsonMeta.MaskedClientId
                : $"{jsonMeta.ProjectId} • {jsonMeta.MaskedClientId}";
        }
        else
        {
            JsonBadgeText = loc.Text("AccountJsonGlobalBadge");
            JsonBadgeBgBrush = ThemeAccentService.ResolveThemeBrush("#282A2F", "#E4E8F0");
            JsonBadgeFgBrush = ThemeAccentService.ResolveThemeBrush("#C4C6D0", "#44474F");
            JsonDetailText = string.IsNullOrWhiteSpace(jsonMeta.ProjectId)
                ? jsonMeta.MaskedClientId
                : $"{jsonMeta.ProjectId} • {jsonMeta.MaskedClientId}";
        }

        AccountFolderDisplay = CompactHomePath(accountFolderPath);
        ActiveBadgeText = loc.Text("ActiveAccountBadge");
        ExpiredBadgeText = loc.Text("AccountExpiredBadge");
        SwitchButtonText = loc.Text("SwitchToAccountButton");
        ReconnectButtonText = loc.Text("ReconnectAccountButton");
        ReplaceJsonButtonText = loc.Text("ReplaceAccountJsonButton");
        OpenFolderButtonText = loc.Text("OpenAccountFolderButton");
        RevokeButtonText = loc.Text("RevokeAccountButton");

        SwitchCommand = new AsyncRelayCommand(() => onSwitch(account.Id));
        ReconnectCommand = new AsyncRelayCommand(() => onReconnect(account.Id));
        ReplaceJsonCommand = new AsyncRelayCommand(() => onReplaceJson(account.Id));
        OpenFolderCommand = new AsyncRelayCommand(() => onOpenFolder(account.Id, account.EmailAddress));
        RevokeCommand = new AsyncRelayCommand(() => onRevoke(account.Id));

        if (!string.IsNullOrWhiteSpace(account.PhotoUrl))
        {
            _ = LoadAvatarAsync(account.PhotoUrl);
        }
    }

    private static string CompactHomePath(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home) && path.StartsWith(home, StringComparison.Ordinal))
        {
            return "~" + path[home.Length..];
        }
        return path;
    }

    private async Task LoadAvatarAsync(string photoUrl)
    {
        var bmp = await AvatarLoader.LoadAsync(photoUrl);
        if (bmp is not null)
        {
            Dispatcher.UIThread.Post(() => AvatarBitmap = bmp);
        }
    }
}

public sealed class RemotePairedDeviceItemViewModel
{
    public RemotePairedDeviceItemViewModel(
        string deviceId,
        string deviceName,
        string metaText,
        string revokeLabel,
        IAsyncRelayCommand revokeCommand,
        bool isTablet = false,
        string deviceKindLabel = "")
    {
        DeviceId = deviceId;
        DeviceName = deviceName;
        MetaText = metaText;
        RevokeLabel = revokeLabel;
        RevokeCommand = revokeCommand;
        IsTablet = isTablet;
        DeviceKindLabel = deviceKindLabel;
    }

    public string DeviceId { get; }
    public string DeviceName { get; }
    public string MetaText { get; }
    public string RevokeLabel { get; }
    public bool IsTablet { get; }
    public string DeviceKindLabel { get; }
    public IAsyncRelayCommand RevokeCommand { get; }

    public static bool DetectIsTablet(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return false;
        }

        return deviceName.Contains("SM-X", StringComparison.OrdinalIgnoreCase) ||
               deviceName.Contains("SM-T", StringComparison.OrdinalIgnoreCase) ||
               deviceName.Contains("SM-P", StringComparison.OrdinalIgnoreCase) ||
               deviceName.Contains("Tab", StringComparison.OrdinalIgnoreCase) ||
               deviceName.Contains("Pad", StringComparison.OrdinalIgnoreCase) ||
               deviceName.Contains("Lenovo TB", StringComparison.OrdinalIgnoreCase);
    }
}

public sealed partial class SettingsViewModel : ViewModelBase
{
    private readonly IAppSettingsService _settingsService;
    private readonly IEmbeddedApiServer _apiServer;
    private readonly IAutostartManager _autostartManager;
    private readonly IDesktopNotificationService _notificationService;
    private readonly IAuthCredentialManager _authManager;
    private readonly IDriveSyncService _syncService;
    private readonly MemoryCleanerService _memoryCleaner;
    private readonly NotificationSoundService? _soundService;
    private readonly IFileManagerIntegrationService? _fileManagerIntegration;
    private readonly IVirtualDriveService? _virtualDrive;
    private readonly IRemoteControlService? _remoteControl;
    private CancellationTokenSource? _saveFeedbackCts;
    private CancellationTokenSource? _reloadFeedbackCts;
    private CancellationTokenSource? _autoSaveCts;
    private bool _suppressAutoSave;

    public ILocalizationService Loc { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGeneralTab))]
    [NotifyPropertyChangedFor(nameof(IsAccountsTab))]
    [NotifyPropertyChangedFor(nameof(IsSyncTab))]
    [NotifyPropertyChangedFor(nameof(IsRemoteTab))]
    [NotifyPropertyChangedFor(nameof(IsApiTab))]
    private int _selectedSettingsTabIndex;

    public bool IsGeneralTab => SelectedSettingsTabIndex == 0;
    public bool IsAccountsTab => SelectedSettingsTabIndex == 1;
    public bool IsSyncTab => SelectedSettingsTabIndex == 2;
    public bool IsRemoteTab => SelectedSettingsTabIndex == 3;
    public bool IsApiTab => SelectedSettingsTabIndex == 4;

    [RelayCommand]
    private void SelectGeneralTab() => SelectedSettingsTabIndex = 0;

    [RelayCommand]
    private void SelectAccountsTab() => SelectedSettingsTabIndex = 1;

    [RelayCommand]
    private void SelectSyncTab() => SelectedSettingsTabIndex = 2;

    [RelayCommand]
    private void SelectRemoteTab() => SelectedSettingsTabIndex = 3;

    [RelayCommand]
    private void SelectApiTab() => SelectedSettingsTabIndex = 4;

    [ObservableProperty]
    private int _selectedLanguageIndex;

    [ObservableProperty]
    private int _selectedThemeIndex;

    [ObservableProperty]
    private int _selectedAccentIndex;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UiScaleDisplay))]
    private int _uiScalePercent = 100;

    public string UiScaleDisplay => $"{Math.Clamp(UiScalePercent, 100, 300)}%";

    public event EventHandler<int>? UiScaleChanged;

    [ObservableProperty]
    private bool _startOnBoot;

    [ObservableProperty]
    private bool _notificationsEnabled = true;

    [ObservableProperty]
    private bool _notificationSoundEnabled = true;

    [ObservableProperty]
    private int _selectedNotificationModeIndex;

    private bool _isSyncingNotificationMode;

    [ObservableProperty]
    private int _selectedNotificationSoundIndex;

    [ObservableProperty]
    private bool _gmailAccountAlertsEnabled = true;

    [ObservableProperty]
    private bool _minimizeToTrayOnClose = true;

    [ObservableProperty]
    private bool _autoCheckUpdates = true;

    [ObservableProperty]
    private int _selectedUpdateFrequencyIndex;

    [ObservableProperty]
    private string _downloadDirectory = AppPaths.DefaultDownloadDirectory;

    [ObservableProperty]
    private bool _isAutostartSupported;

    [ObservableProperty]
    private bool _nautilusIntegrationEnabled = true;

    [ObservableProperty]
    private bool _dolphinIntegrationEnabled = true;

    [ObservableProperty]
    private bool _fileManagerBookmarksEnabled = true;

    [ObservableProperty]
    private bool _virtualDriveEnabled = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomVideoPlayerSelected))]
    private int _selectedVideoPlayerIndex;

    [ObservableProperty]
    private string _customVideoPlayerCommand = string.Empty;

    public bool IsCustomVideoPlayerSelected =>
        SelectedVideoPlayerIndex >= 0 &&
        SelectedVideoPlayerIndex < VideoPlayerOptions.Count &&
        string.Equals(
            VideoPlayerOptions[SelectedVideoPlayerIndex].Id,
            VideoPlayerLauncher.CustomPlayerId,
            StringComparison.OrdinalIgnoreCase);

    [ObservableProperty]
    private string _virtualDriveStatusText = string.Empty;

    [ObservableProperty]
    private bool _isVirtualDriveMounted;

    [ObservableProperty]
    private string _nautilusIntegrationStatusText = string.Empty;

    [ObservableProperty]
    private string _dolphinIntegrationStatusText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFileManagerFeedback))]
    private string _fileManagerFeedbackText = string.Empty;

    [ObservableProperty]
    private bool _isApplyingFileManagerIntegration;

    public bool HasFileManagerFeedback => !string.IsNullOrWhiteSpace(FileManagerFeedbackText);

    [ObservableProperty]
    private decimal? _syncIntervalSeconds = 120;

    [ObservableProperty]
    private bool _watchLocalChanges = true;

    [ObservableProperty]
    private bool _limitConcurrentTransfers = true;

    [ObservableProperty]
    private decimal? _maxConcurrentTransfers = 3;

    [ObservableProperty]
    private bool _limitTransferBandwidth;

    [ObservableProperty]
    private decimal? _maxTransferBandwidthKbps = 2048;

    public string BandwidthSummaryDisplay =>
        $"≈ {Math.Clamp((double)(MaxTransferBandwidthKbps ?? 2048) / 1024.0, 0.06, 100.0):0.0} MB/s";

    [ObservableProperty]
    private bool _embeddedApiEnabled = true;

    [ObservableProperty]
    private decimal? _embeddedApiPort = 5080;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGeneratePairingQr))]
    private bool _remoteControlEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGeneratePairingQr))]
    private string _remoteRelayUrl = string.Empty;

    [ObservableProperty]
    private string _remoteHostName = string.Empty;

    [ObservableProperty]
    private string _remoteConnectionStatusText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPairingQrCode))]
    [NotifyPropertyChangedFor(nameof(HasActivePairingUri))]
    [NotifyPropertyChangedFor(nameof(IsQrStageVisible))]
    [NotifyPropertyChangedFor(nameof(IsPinStageVisible))]
    [NotifyPropertyChangedFor(nameof(IsExpiredQrStageVisible))]
    private Bitmap? _pairingQrBitmap;

    [ObservableProperty]
    private Bitmap? _zoomedQrBitmap;

    [ObservableProperty]
    private bool _isQrZoomed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActivePairingUri))]
    [NotifyPropertyChangedFor(nameof(IsQrStageVisible))]
    [NotifyPropertyChangedFor(nameof(IsPinStageVisible))]
    [NotifyPropertyChangedFor(nameof(IsExpiredQrStageVisible))]
    private bool _isPairingQrExpired;

    private DateTimeOffset? _pairingQrExpiresAtUtc;
    private DispatcherTimer? _pairingExpiryTimer;

    [ObservableProperty]
    private bool _isRemoteConsentDialogOpen;

    [ObservableProperty]
    private bool _remoteControlConsentAccepted;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAccountDropZoneCard))]
    private bool _isAddAccountDropZoneOpen;

    [ObservableProperty]
    private string _stagedAccountJsonPath = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStagedAccountFile))]
    private string _stagedAccountFileName = string.Empty;

    [ObservableProperty]
    private string _stagedAccountFileSize = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConnectStagedAccount))]
    [NotifyPropertyChangedFor(nameof(DropZoneStrokeBrush))]
    private bool _isStagedAccountJsonValid;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DropZoneStrokeBrush))]
    private bool _isStagedAccountJsonError;

    [ObservableProperty]
    private string _stagedAccountValidationMessage = string.Empty;

    public bool ShowAccountDropZoneCard => IsAddAccountDropZoneOpen || !HasConnectedAccounts;
    public bool HasStagedAccountFile => !string.IsNullOrWhiteSpace(StagedAccountFileName);
    public bool CanConnectStagedAccount => IsStagedAccountJsonValid && !IsCredentialsBusy;
    public IBrush DropZoneStrokeBrush => IsCredentialsDragOver
        ? ThemeAccentService.ResolveThemeBrush("#A8C7FA", "#0B57D0")
        : IsStagedAccountJsonValid
            ? ThemeAccentService.ResolveThemeBrush("#6DD58C", "#146C2E")
            : IsStagedAccountJsonError
                ? ThemeAccentService.ResolveThemeBrush("#F28B82", "#B3261E")
                : ThemeAccentService.ResolveThemeBrush("#44474F", "#C4C6D0");

    [ObservableProperty]
    private bool _isPrivacyDetailsExpanded;

    [ObservableProperty]
    private bool _isApiEndpointsExpanded;

    [RelayCommand]
    private void ToggleApiEndpoints() => IsApiEndpointsExpanded = !IsApiEndpointsExpanded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPairingPinRevealed))]
    [NotifyPropertyChangedFor(nameof(IsQrStageVisible))]
    [NotifyPropertyChangedFor(nameof(IsPinStageVisible))]
    [NotifyPropertyChangedFor(nameof(IsExpiredQrStageVisible))]
    private bool _isPairingQrScanned;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsQrStageVisible))]
    [NotifyPropertyChangedFor(nameof(IsPinStageVisible))]
    [NotifyPropertyChangedFor(nameof(IsExpiredQrStageVisible))]
    private bool _isPairingScanTransitionVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPairingPinRevealed))]
    [NotifyPropertyChangedFor(nameof(IsQrStageVisible))]
    [NotifyPropertyChangedFor(nameof(IsPinStageVisible))]
    [NotifyPropertyChangedFor(nameof(IsExpiredQrStageVisible))]
    private bool _isManualPinRevealed;

    [ObservableProperty]
    private string _pairingScannedBannerText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsQrStageVisible))]
    [NotifyPropertyChangedFor(nameof(IsPinStageVisible))]
    [NotifyPropertyChangedFor(nameof(IsExpiredQrStageVisible))]
    private bool _isPairingSuccessBannerVisible;

    [ObservableProperty]
    private string _pairingSuccessBannerText = string.Empty;

    [ObservableProperty]
    private string _pairingQrHintText = string.Empty;

    [ObservableProperty]
    private string _currentPairingQrUri = string.Empty;

    [ObservableProperty]
    private string _currentExclusiveQrToken = string.Empty;

    [ObservableProperty]
    private string _verificationPinDisplay = string.Empty;

    [ObservableProperty]
    private bool _isPreviewPairingMode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRemotePairingFeedback))]
    private string _remotePairingFeedbackText = string.Empty;

    public bool HasPairingQrCode => PairingQrBitmap is not null;
    public bool HasActivePairingUri => HasPairingQrCode && !IsPairingQrExpired;
    public bool IsPairingPinRevealed => IsPairingQrScanned || IsManualPinRevealed;
    public bool IsQrStageVisible => HasPairingQrCode && !IsPairingQrExpired && !IsPairingScanTransitionVisible && !IsPairingPinRevealed && !IsPairingSuccessBannerVisible;
    public bool IsPinStageVisible => HasPairingQrCode && !IsPairingQrExpired && !IsPairingScanTransitionVisible && IsPairingPinRevealed && !IsPairingSuccessBannerVisible;
    public bool IsExpiredQrStageVisible => HasPairingQrCode && IsPairingQrExpired && !IsPairingSuccessBannerVisible;
    public bool HasRemotePairingFeedback => !string.IsNullOrWhiteSpace(RemotePairingFeedbackText);
    public bool HasPairedRemoteDevices => PairedRemoteDevices.Count > 0;
    public bool HasMultiplePairedRemoteDevices => PairedRemoteDevices.Count > 1;
    public bool CanGeneratePairingQr =>
        RemoteControlEnabled &&
        RemoteCrypto.TryNormalizeRelayUrls(RemoteCrypto.ResolveRelayUrl(RemoteRelayUrl), out _, out _, out _);
    public string DefaultHostNameWatermark => Environment.MachineName;
    public Action? OpenPhoneTabCallback { get; set; }

    [RelayCommand]
    private void OpenPhoneTab() => OpenPhoneTabCallback?.Invoke();

    [RelayCommand]
    private async Task AcceptRemoteConsentAsync()
    {
        RemoteControlConsentAccepted = true;
        IsRemoteConsentDialogOpen = false;
        _suppressAutoSave = true;
        RemoteControlEnabled = true;
        _suppressAutoSave = false;
        await SaveSettingsAsync();
    }

    [RelayCommand]
    private void CancelRemoteConsent()
    {
        IsRemoteConsentDialogOpen = false;
    }

    [RelayCommand]
    private void OpenRelayInfoUrl()
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("https://relay.tundralab.com.br/")
            {
                UseShellExecute = true
            };
            if (OperatingSystem.IsLinux())
            {
                psi = new System.Diagnostics.ProcessStartInfo("xdg-open")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("https://relay.tundralab.com.br/");
            }
            System.Diagnostics.Process.Start(psi);
        }
        catch
        {
        }
    }

    public ObservableCollection<RemotePairedDeviceItemViewModel> PairedRemoteDevices { get; } = [];

    [ObservableProperty]
    private bool _autoMemoryCleanupEnabled = true;

    [ObservableProperty]
    private decimal? _memoryCleanupIntervalMinutes = 5;

    [ObservableProperty]
    private string _memoryCleanerStatusText = string.Empty;

    [ObservableProperty]
    private bool _isCleaningMemory;

    [ObservableProperty]
    private int _selectedConflictPolicyIndex;

    [ObservableProperty]
    private string _ignorePatternsText = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddIgnorePatternCommand))]
    private string _newIgnorePatternText = string.Empty;

    public ObservableCollection<string> IgnorePatternItems { get; } = [];

    public bool HasIgnorePatterns => IgnorePatternItems.Count > 0;

    public bool CanAddIgnorePattern => !string.IsNullOrWhiteSpace(NewIgnorePatternText);

    private bool _isSyncingIgnorePatterns;

    [ObservableProperty]
    private string _apiEndpointStatus = string.Empty;

    [ObservableProperty]
    private string _credentialsPathDisplay = string.Empty;

    [ObservableProperty]
    private string _tokensPathDisplay = string.Empty;

    [ObservableProperty]
    private string _databasePathDisplay = string.Empty;

    [ObservableProperty]
    private string _autostartPathDisplay = string.Empty;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SaveButtonText))]
    [NotifyPropertyChangedFor(nameof(ShowDefaultSaveIcon))]
    private bool _isSaving;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SaveButtonText))]
    [NotifyPropertyChangedFor(nameof(ShowDefaultSaveIcon))]
    private bool _isSavedFeedback;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReloadButtonText))]
    private bool _isReloading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReloadButtonText))]
    private bool _isReloadedFeedback;

    public bool ShowDefaultSaveIcon => !IsSaving && !IsSavedFeedback;

    public string SaveButtonText =>
        IsSaving ? Loc.SavingButton :
        IsSavedFeedback ? Loc.SavedButton :
        Loc.SaveChangesButton;

    public string ReloadButtonText =>
        IsReloading ? Loc.ReloadingButton :
        IsReloadedFeedback ? Loc.ReloadedButton :
        Loc.ReloadButton;

    public string RepositoryUrl => MainWindowViewModel.RepositoryUrl;
    public Func<Uri, Task>? OpenExternalUriCallback { get; set; }
    public Func<string, Task>? CopyTextCallback { get; set; }
    public Func<string, Task>? OpenLocalFolderCallback { get; set; }
    public Func<Task<string?>>? PickDownloadDirectoryCallback { get; set; }
    public Func<Task<string?>>? PickCredentialsFileCallback { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasApiTokenFeedback))]
    private string _apiTokenFeedbackMessage = string.Empty;

    public bool HasApiTokenFeedback => !string.IsNullOrWhiteSpace(ApiTokenFeedbackMessage);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CredentialsStatusBadgeText))]
    [NotifyPropertyChangedFor(nameof(CredentialsSimpleBadgeText))]
    [NotifyPropertyChangedFor(nameof(CredentialsSimpleHintText))]
    [NotifyPropertyChangedFor(nameof(SelectOrReplaceJsonButtonText))]
    [NotifyPropertyChangedFor(nameof(CanRevokeCredentialsJson))]
    [NotifyPropertyChangedFor(nameof(CanConnectWithCurrentJsonInDropZone))]
    private bool _hasCredentialsJson;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CredentialsDropBorderBrush))]
    [NotifyPropertyChangedFor(nameof(DropZoneStrokeBrush))]
    private bool _isCredentialsDragOver;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasExpiredAccountAlert))]
    private string _expiredAccountAlertText = string.Empty;

    public bool HasExpiredAccountAlert => !string.IsNullOrWhiteSpace(ExpiredAccountAlertText);
    public string CredentialsSimpleBadgeText => HasCredentialsJson ? Loc.CredentialsConfiguredBadge : Loc.CredentialsPendingBadge;
    public string CredentialsSimpleHintText => HasCredentialsJson ? Loc.CredentialsSimpleHintReady : Loc.CredentialsSimpleHintMissing;
    public string SelectOrReplaceJsonButtonText => HasCredentialsJson ? Loc.CredentialsReplaceJsonButton : Loc.CredentialsSelectJsonButton;
    public IBrush CredentialsDropBorderBrush => IsCredentialsDragOver
        ? ThemeAccentService.ResolveThemeBrush("#A8C7FA", "#0B57D0")
        : ThemeAccentService.ResolveThemeBrush("#44474F", "#C4C6D0");

    [ObservableProperty]
    private string _credentialsJsonStatusText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCredentialsMetadata))]
    private string _credentialsMetadataText = string.Empty;

    public bool HasCredentialsMetadata => !string.IsNullOrWhiteSpace(CredentialsMetadataText);

    [ObservableProperty]
    private string _credentialsFilePathDisplay = AppPaths.CredentialsFilePath;

    [ObservableProperty]
    private string _accountsRootDirectoryDisplay = AppPaths.AccountsDirectory;

    [ObservableProperty]
    private bool _hasDetectedDownloadsJson;

    [ObservableProperty]
    private string _detectedDownloadsJsonPath = string.Empty;

    [ObservableProperty]
    private string _detectedDownloadsSummary = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCredentialsFeedback))]
    private string _credentialsFeedbackMessage = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CredentialsFeedbackBgBrush))]
    [NotifyPropertyChangedFor(nameof(CredentialsFeedbackBorderBrush))]
    [NotifyPropertyChangedFor(nameof(CredentialsFeedbackTextBrush))]
    private bool _isCredentialsFeedbackError;

    public bool HasCredentialsFeedback => !string.IsNullOrWhiteSpace(CredentialsFeedbackMessage);

    public IBrush CredentialsFeedbackBgBrush => IsCredentialsFeedbackError
        ? ThemeAccentService.ResolveThemeBrush("#4A1C20", "#FDE2DF")
        : ThemeAccentService.ResolveThemeBrush("#1B3927", "#D7F5DF");

    public IBrush CredentialsFeedbackBorderBrush => IsCredentialsFeedbackError
        ? ThemeAccentService.ResolveThemeBrush("#F28B82", "#BA1A1A")
        : ThemeAccentService.ResolveThemeBrush("#6DD58C", "#146C2E");

    public IBrush CredentialsFeedbackTextBrush => IsCredentialsFeedbackError
        ? ThemeAccentService.ResolveThemeBrush("#FFDAD6", "#5F1412")
        : ThemeAccentService.ResolveThemeBrush("#B8F3C8", "#073B17");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRevokeCredentialsJson))]
    [NotifyPropertyChangedFor(nameof(CanConnectWithCurrentJsonInDropZone))]
    private bool _isCredentialsBusy;

    [ObservableProperty]
    private bool _isAddAccountPromptVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingAccountRemoval))]
    [NotifyPropertyChangedFor(nameof(PendingRemoveAccountPromptText))]
    private string? _pendingRemoveAccountId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PendingRemoveAccountPromptText))]
    private string _pendingRemoveAccountEmail = string.Empty;

    [ObservableProperty]
    private bool _pendingRemoveDeleteFolders;

    public bool HasPendingAccountRemoval => !string.IsNullOrWhiteSpace(PendingRemoveAccountId);

    public string PendingRemoveAccountPromptText => string.IsNullOrWhiteSpace(PendingRemoveAccountEmail)
        ? Loc.Text("RemoveAccountPromptDefault")
        : Loc.Format("RemoveAccountPromptFmt", PendingRemoveAccountEmail);

    public string CredentialsStatusBadgeText => HasCredentialsJson
        ? Loc.Text("CredentialsActiveBadge")
        : Loc.Text("CredentialsMissingBadge");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConnectedAccounts))]
    [NotifyPropertyChangedFor(nameof(ShowAccountDropZoneCard))]
    [NotifyPropertyChangedFor(nameof(ConnectAccountSettingsButtonText))]
    [NotifyPropertyChangedFor(nameof(CanConnectWithCurrentJsonInDropZone))]
    private int _connectedAccountsCount;

    public bool HasConnectedAccounts => ConnectedAccountsCount > 0;
    public bool CanRevokeCredentialsJson => HasCredentialsJson && !IsCredentialsBusy;
    public string ConnectAccountSettingsButtonText => HasConnectedAccounts
        ? Loc.Text("AddAnotherAccountButton")
        : Loc.Text("ConnectAccountSimpleButton");
    public bool CanConnectWithCurrentJsonInDropZone => HasCredentialsJson && HasConnectedAccounts && !IsCredentialsBusy;

    public ObservableCollection<SettingsAccountItemViewModel> ConnectedAccounts { get; } = [];

    public IReadOnlyList<string> LanguageOptions { get; } =
    [
        "Português (Brasil)",
        "English (US)"
    ];

    public ObservableCollection<string> ThemeOptions { get; } = [];
    public ObservableCollection<string> AccentOptions { get; } = [];
    public ObservableCollection<string> ConflictPolicies { get; } = [];
    public ObservableCollection<string> UpdateFrequencies { get; } = [];
    public ObservableCollection<string> NotificationModeOptions { get; } = [];
    public ObservableCollection<string> NotificationSoundOptions { get; } = [];
    public ObservableCollection<VideoPlayerOption> VideoPlayerOptions { get; } = [];

    public SettingsViewModel(
        IAppSettingsService settingsService,
        IEmbeddedApiServer apiServer,
        IAutostartManager autostartManager,
        ILocalizationService localization,
        IDesktopNotificationService notificationService,
        IAuthCredentialManager authManager,
        IDriveSyncService syncService,
        MemoryCleanerService memoryCleaner,
        NotificationSoundService? soundService = null,
        IFileManagerIntegrationService? fileManagerIntegration = null,
        IVirtualDriveService? virtualDrive = null,
        IRemoteControlService? remoteControl = null)
    {
        _settingsService = settingsService;
        _apiServer = apiServer;
        _autostartManager = autostartManager;
        _notificationService = notificationService;
        _authManager = authManager;
        _syncService = syncService;
        _memoryCleaner = memoryCleaner;
        _soundService = soundService;
        _fileManagerIntegration = fileManagerIntegration;
        _virtualDrive = virtualDrive;
        _remoteControl = remoteControl;
        Loc = localization;

        IsAutostartSupported = _autostartManager.IsSupported;
        RebuildLocalizedLists();

        Loc.LanguageChanged += (_, _) =>
        {
            RebuildLocalizedLists();
            RefreshPathAndApiTexts();
            RefreshCredentialsAndAccounts();
            RefreshMemoryCleanerStatus();
            RefreshFileManagerIntegrationStatus();
            RefreshVirtualDriveStatus();
            RefreshRemoteControlState();
            OnPropertyChanged(nameof(SaveButtonText));
            OnPropertyChanged(nameof(ReloadButtonText));
            OnPropertyChanged(nameof(ConnectAccountSettingsButtonText));
            OnPropertyChanged(nameof(CredentialsSimpleBadgeText));
            OnPropertyChanged(nameof(CredentialsSimpleHintText));
            OnPropertyChanged(nameof(SelectOrReplaceJsonButtonText));
        };

        _syncService.AccountsListChanged += (_, _) => Dispatcher.UIThread.Post(RefreshCredentialsAndAccounts);
        _syncService.AccountChanged += (_, _) => Dispatcher.UIThread.Post(RefreshCredentialsAndAccounts);
        _memoryCleaner.CleanupCompleted += (_, _) => Dispatcher.UIThread.Post(RefreshMemoryCleanerStatus);
        if (_virtualDrive is not null)
        {
            _virtualDrive.StateChanged += (_, _) => Dispatcher.UIThread.Post(RefreshVirtualDriveStatus);
        }
        if (_remoteControl is not null)
        {
            _remoteControl.StateChanged += (_, _) => Dispatcher.UIThread.Post(RefreshRemoteControlState);
            _remoteControl.DevicesChanged += (_, _) => Dispatcher.UIThread.Post(RefreshRemoteControlState);
            _remoteControl.PairingQrScanned += (_, deviceName) => Dispatcher.UIThread.Post(() => OnRemoteQrScanned(deviceName));
            _remoteControl.PairingCompleted += (_, deviceName) => Dispatcher.UIThread.Post(() => OnRemotePairingCompleted(deviceName));
        }
        _settingsService.SettingsChanged += (_, updated) =>
        {
            if (_suppressAutoSave)
            {
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                SyncVideoPlayerSelectionFromSettings(updated);
                SyncNotificationModeFromSettings(updated);
            });
        };
        ThemeAccentService.ThemeChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(CredentialsFeedbackBgBrush));
            OnPropertyChanged(nameof(CredentialsFeedbackBorderBrush));
            OnPropertyChanged(nameof(CredentialsFeedbackTextBrush));
            OnPropertyChanged(nameof(CredentialsDropBorderBrush));
            Dispatcher.UIThread.Post(RefreshCredentialsAndAccounts);
        };

        LoadFromCurrent();
    }

    partial void OnSelectedLanguageIndexChanged(int value)
    {
        var code = value == 1 ? "en-US" : "pt-BR";
        Loc.SetLanguage(code);
        ScheduleAutoSave(180);
    }

    partial void OnSelectedThemeIndexChanged(int value)
    {
        ThemeAccentService.ApplyTheme(
            ThemeAccentService.GetThemeIdByIndex(value),
            ThemeAccentService.GetAccentIdByIndex(SelectedAccentIndex));
        ScheduleAutoSave(180);
    }

    partial void OnSelectedAccentIndexChanged(int value)
    {
        ThemeAccentService.ApplyTheme(
            ThemeAccentService.GetThemeIdByIndex(SelectedThemeIndex),
            ThemeAccentService.GetAccentIdByIndex(value));
        ScheduleAutoSave(180);
    }

    partial void OnUiScalePercentChanged(int value)
    {
        var clamped = Math.Clamp(value, 100, 300);
        if (clamped != value)
        {
            UiScalePercent = clamped;
            return;
        }

        UiScaleChanged?.Invoke(this, clamped);
        ScheduleAutoSave(300);
    }

    partial void OnStartOnBootChanged(bool value) => ScheduleAutoSave(180);

    partial void OnNotificationsEnabledChanged(bool value)
    {
        SyncNotificationModeIndexFromBooleans(value, NotificationSoundEnabled);
        ScheduleAutoSave(180);
    }

    partial void OnNotificationSoundEnabledChanged(bool value)
    {
        SyncNotificationModeIndexFromBooleans(NotificationsEnabled, value);
        ScheduleAutoSave(180);
    }

    partial void OnSelectedNotificationModeIndexChanged(int value)
    {
        if (_isSyncingNotificationMode)
        {
            return;
        }

        _isSyncingNotificationMode = true;
        try
        {
            switch (value)
            {
                case 0:
                    NotificationsEnabled = true;
                    NotificationSoundEnabled = true;
                    break;
                case 1:
                    NotificationsEnabled = true;
                    NotificationSoundEnabled = false;
                    break;
                default:
                    NotificationsEnabled = false;
                    break;
            }
        }
        finally
        {
            _isSyncingNotificationMode = false;
        }
        ScheduleAutoSave(180);
    }

    private void SyncNotificationModeIndexFromBooleans(bool notificationsEnabled, bool soundEnabled)
    {
        if (_isSyncingNotificationMode)
        {
            return;
        }

        _isSyncingNotificationMode = true;
        try
        {
            SelectedNotificationModeIndex = !notificationsEnabled
                ? 2
                : soundEnabled
                    ? 0
                    : 1;
        }
        finally
        {
            _isSyncingNotificationMode = false;
        }
    }

    private void SyncNotificationModeFromSettings(AppSettings settings)
    {
        if (NotificationsEnabled == settings.NotificationsEnabled &&
            NotificationSoundEnabled == settings.NotificationSoundEnabled)
        {
            return;
        }

        var previousSuppress = _suppressAutoSave;
        _suppressAutoSave = true;
        try
        {
            NotificationsEnabled = settings.NotificationsEnabled;
            NotificationSoundEnabled = settings.NotificationSoundEnabled;
            SyncNotificationModeIndexFromBooleans(settings.NotificationsEnabled, settings.NotificationSoundEnabled);
        }
        finally
        {
            _suppressAutoSave = previousSuppress;
        }
    }
    partial void OnSelectedNotificationSoundIndexChanged(int value) => ScheduleAutoSave(180);
    partial void OnGmailAccountAlertsEnabledChanged(bool value) => ScheduleAutoSave(180);
    partial void OnMinimizeToTrayOnCloseChanged(bool value) => ScheduleAutoSave(180);
    partial void OnAutoCheckUpdatesChanged(bool value) => ScheduleAutoSave(180);
    partial void OnSelectedUpdateFrequencyIndexChanged(int value) => ScheduleAutoSave(180);
    partial void OnNautilusIntegrationEnabledChanged(bool value)
    {
        RefreshFileManagerIntegrationStatus();
        ScheduleAutoSave(180);
    }

    partial void OnDolphinIntegrationEnabledChanged(bool value)
    {
        RefreshFileManagerIntegrationStatus();
        ScheduleAutoSave(180);
    }

    partial void OnFileManagerBookmarksEnabledChanged(bool value) => ScheduleAutoSave(180);
    partial void OnVirtualDriveEnabledChanged(bool value)
    {
        RefreshVirtualDriveStatus();
        ScheduleAutoSave(180);
    }
    partial void OnSelectedVideoPlayerIndexChanged(int value) => ScheduleAutoSave(180);
    partial void OnCustomVideoPlayerCommandChanged(string value) => ScheduleAutoSave(450);
    partial void OnDownloadDirectoryChanged(string value) => ScheduleAutoSave(450);
    partial void OnSyncIntervalSecondsChanged(decimal? value) => ScheduleAutoSave(450);
    partial void OnWatchLocalChangesChanged(bool value) => ScheduleAutoSave(180);
    partial void OnLimitConcurrentTransfersChanged(bool value) => ScheduleAutoSave(180);
    partial void OnMaxConcurrentTransfersChanged(decimal? value) => ScheduleAutoSave(350);
    partial void OnLimitTransferBandwidthChanged(bool value) => ScheduleAutoSave(180);
    partial void OnMaxTransferBandwidthKbpsChanged(decimal? value)
    {
        OnPropertyChanged(nameof(BandwidthSummaryDisplay));
        ScheduleAutoSave(350);
    }
    partial void OnEmbeddedApiEnabledChanged(bool value) => ScheduleAutoSave(180);
    partial void OnEmbeddedApiPortChanged(decimal? value) => ScheduleAutoSave(450);
    partial void OnRemoteControlEnabledChanged(bool value)
    {
        if (value && !_suppressAutoSave && !RemoteControlConsentAccepted)
        {
            _suppressAutoSave = true;
            RemoteControlEnabled = false;
            _suppressAutoSave = false;
            IsRemoteConsentDialogOpen = true;
            return;
        }

        if (!value)
        {
            ClearPairingQrVisuals();
        }
        ScheduleAutoSave(180);
    }
    partial void OnRemoteRelayUrlChanged(string value) => ScheduleAutoSave(450);
    partial void OnRemoteHostNameChanged(string value) => ScheduleAutoSave(450);
    partial void OnAutoMemoryCleanupEnabledChanged(bool value) => ScheduleAutoSave(180);
    partial void OnMemoryCleanupIntervalMinutesChanged(decimal? value) => ScheduleAutoSave(350);
    partial void OnSelectedConflictPolicyIndexChanged(int value) => ScheduleAutoSave(180);
    partial void OnIgnorePatternsTextChanged(string value)
    {
        if (!_isSyncingIgnorePatterns)
        {
            SyncIgnorePatternItemsFromText(value);
        }

        ScheduleAutoSave(300);
    }

    [RelayCommand(CanExecute = nameof(CanAddIgnorePattern))]
    private void AddIgnorePattern()
    {
        var entries = (NewIgnorePatternText ?? string.Empty)
            .Split(['\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static item => !string.IsNullOrWhiteSpace(item))
            .ToList();

        if (entries.Count == 0)
        {
            return;
        }

        var addedAny = false;
        foreach (var entry in entries)
        {
            if (IgnorePatternItems.Any(existing => string.Equals(existing, entry, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            IgnorePatternItems.Add(entry);
            addedAny = true;
        }

        NewIgnorePatternText = string.Empty;
        if (addedAny)
        {
            CommitIgnorePatternItemsToText();
        }
    }

    [RelayCommand]
    private void RemoveIgnorePattern(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return;
        }

        var existing = IgnorePatternItems.FirstOrDefault(
            item => string.Equals(item, pattern, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            return;
        }

        IgnorePatternItems.Remove(existing);
        CommitIgnorePatternItemsToText();
    }

    private void SyncIgnorePatternItemsFromText(string? rawText)
    {
        var parsed = (rawText ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        IgnorePatternItems.Clear();
        foreach (var item in parsed)
        {
            IgnorePatternItems.Add(item);
        }

        OnPropertyChanged(nameof(HasIgnorePatterns));
    }

    private void CommitIgnorePatternItemsToText()
    {
        OnPropertyChanged(nameof(HasIgnorePatterns));
        _isSyncingIgnorePatterns = true;
        try
        {
            IgnorePatternsText = string.Join(Environment.NewLine, IgnorePatternItems);
        }
        finally
        {
            _isSyncingIgnorePatterns = false;
        }
    }

    private void ScheduleAutoSave(int delayMs)
    {
        if (_suppressAutoSave)
        {
            return;
        }

        _autoSaveCts?.Cancel();
        _autoSaveCts?.Dispose();
        _autoSaveCts = new CancellationTokenSource();
        var token = _autoSaveCts.Token;
        _ = RunDebouncedAutoSaveAsync(delayMs, token);
    }

    private async Task RunDebouncedAutoSaveAsync(int delayMs, CancellationToken token)
    {
        try
        {
            await Task.Delay(delayMs, token);
            if (!token.IsCancellationRequested)
            {
                await Dispatcher.UIThread.InvokeAsync(SaveSettingsAsync);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task PersistUiScaleAsync(int scalePercent)
    {
        try
        {
            var current = _settingsService.Current;
            current.UiScalePercent = scalePercent;
            await _settingsService.SaveAsync(current);
        }
        catch
        {
        }
    }

    [RelayCommand]
    private void ResetUiScale()
    {
        UiScalePercent = 100;
        _ = PersistUiScaleAsync(100);
    }

    public void AdjustUiScale(int delta, bool persistImmediately = true)
    {
        var clamped = Math.Clamp(UiScalePercent + delta, 100, 300);
        UiScalePercent = clamped;
        if (persistImmediately)
        {
            _ = PersistUiScaleAsync(clamped);
        }
    }

    public void LoadFromCurrent()
    {
        _suppressAutoSave = true;
        try
        {
            var current = _settingsService.Current;
            SelectedLanguageIndex = string.Equals(current.Language, "en-US", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            SelectedThemeIndex = ThemeAccentService.GetThemeIndex(current.UiTheme);
            SelectedAccentIndex = ThemeAccentService.GetAccentIndex(current.UiAccent);
            ThemeAccentService.ApplyTheme(current.UiTheme, current.UiAccent);
            UiScalePercent = Math.Clamp(current.UiScalePercent, 100, 300);
            StartOnBoot = current.StartOnBoot || _autostartManager.IsEnabled();
            NotificationsEnabled = current.NotificationsEnabled;
            NotificationSoundEnabled = current.NotificationSoundEnabled;
            SyncNotificationModeIndexFromBooleans(current.NotificationsEnabled, current.NotificationSoundEnabled);
            SelectedNotificationSoundIndex = NotificationSoundService.GetPresetIndex(current.NotificationSoundTone);
            GmailAccountAlertsEnabled = current.GmailAccountAlertsEnabled;
            MinimizeToTrayOnClose = current.MinimizeToTrayOnClose;
            AutoCheckUpdates = current.AutoCheckUpdates;
            NautilusIntegrationEnabled = current.NautilusIntegrationEnabled;
            DolphinIntegrationEnabled = current.DolphinIntegrationEnabled;
            FileManagerBookmarksEnabled = current.FileManagerBookmarksEnabled;
            VirtualDriveEnabled = current.VirtualDriveEnabled;
            SelectedVideoPlayerIndex = FindVideoPlayerOptionIndex(
                VideoPlayerLauncher.NormalizePlayerId(current.PreferredVideoPlayer));
            CustomVideoPlayerCommand = current.CustomVideoPlayerCommand ?? string.Empty;
            OnPropertyChanged(nameof(IsCustomVideoPlayerSelected));
            SelectedUpdateFrequencyIndex = current.UpdateCheckIntervalDays switch
            {
                0 => 3,
                7 => 2,
                15 => 1,
                _ => 0
            };
            DownloadDirectory = string.IsNullOrWhiteSpace(current.DownloadDirectory)
                ? AppPaths.DefaultDownloadDirectory
                : current.DownloadDirectory;
            SyncIntervalSeconds = current.SyncIntervalSeconds;
            WatchLocalChanges = current.WatchLocalChanges;
            LimitConcurrentTransfers = current.LimitConcurrentTransfers;
            MaxConcurrentTransfers = Math.Clamp(
                current.MaxConcurrentTransfers,
                AppSettings.MinConcurrentTransfers,
                AppSettings.MaxConcurrentTransfersCap);
            LimitTransferBandwidth = current.LimitTransferBandwidth;
            MaxTransferBandwidthKbps = Math.Clamp(current.MaxTransferBandwidthKbps, 64, 102400);
            EmbeddedApiEnabled = current.EmbeddedApiEnabled;
            EmbeddedApiPort = current.EmbeddedApiPort;
            RemoteControlEnabled = current.RemoteControlEnabled;
            RemoteControlConsentAccepted = current.RemoteControlConsentAccepted;
            RemoteRelayUrl = current.RemoteRelayUrl ?? string.Empty;
            RemoteHostName = current.RemoteHostName ?? string.Empty;
            AutoMemoryCleanupEnabled = current.AutoMemoryCleanupEnabled;
            MemoryCleanupIntervalMinutes = Math.Clamp(current.MemoryCleanupIntervalMinutes, 1, 60);
            SelectedConflictPolicyIndex = (int)current.ConflictPolicy;
            IgnorePatternsText = string.Join(Environment.NewLine, current.IgnorePatterns);
            SyncIgnorePatternItemsFromText(IgnorePatternsText);

            RefreshPathAndApiTexts();
            RefreshCredentialsAndAccounts();
            RefreshMemoryCleanerStatus();
            RefreshFileManagerIntegrationStatus();
            RefreshVirtualDriveStatus();
            RefreshRemoteControlState();
        }
        finally
        {
            _suppressAutoSave = false;
        }
    }

    private void RefreshMemoryCleanerStatus()
    {
        var currentMb = MemoryCleanerService.GetCurrentProcessPrivateMemoryBytes() / 1_000_000.0;
        if (_memoryCleaner.LastCleanedAtUtc.HasValue)
        {
            var freedMb = _memoryCleaner.LastFreedBytes / 1_000_000.0;
            MemoryCleanerStatusText = Loc.Format("MemoryStatusCleanedFmt", currentMb, freedMb);
        }
        else
        {
            MemoryCleanerStatusText = Loc.Format("MemoryStatusCurrentFmt", currentMb);
        }
    }

    [RelayCommand]
    private async Task CleanMemoryNowAsync()
    {
        if (IsCleaningMemory)
        {
            return;
        }

        IsCleaningMemory = true;
        try
        {
            var result = await _memoryCleaner.CleanNowAsync(forceReleaseMedia: true);
            var afterMb = result.AfterBytes / 1_000_000.0;
            var freedMb = result.FreedBytes / 1_000_000.0;
            MemoryCleanerStatusText = Loc.Format("MemoryStatusCleanedFmt", afterMb, freedMb);
        }
        finally
        {
            IsCleaningMemory = false;
        }
    }

    private void RebuildLocalizedLists()
    {
        var savedThemeIndex = Math.Max(0, SelectedThemeIndex);
        ThemeOptions.Clear();
        ThemeOptions.Add(Loc.Text("UiThemeDarkOption"));
        ThemeOptions.Add(Loc.Text("UiThemeLightOption"));
        ThemeOptions.Add(Loc.Text("UiThemeSystemOption"));
        SelectedThemeIndex = Math.Clamp(savedThemeIndex, 0, ThemeOptions.Count - 1);

        var savedAccentIndex = Math.Max(0, SelectedAccentIndex);
        AccentOptions.Clear();
        AccentOptions.Add(Loc.Text("UiAccentBlueOption"));
        AccentOptions.Add(Loc.Text("UiAccentEmeraldOption"));
        AccentOptions.Add(Loc.Text("UiAccentPurpleOption"));
        AccentOptions.Add(Loc.Text("UiAccentAmberOption"));
        AccentOptions.Add(Loc.Text("UiAccentRoseOption"));
        AccentOptions.Add(Loc.Text("UiAccentCyanOption"));
        AccentOptions.Add(Loc.Text("UiAccentSystemOption"));
        SelectedAccentIndex = Math.Clamp(savedAccentIndex, 0, AccentOptions.Count - 1);

        var savedIndex = Math.Max(0, SelectedConflictPolicyIndex);
        ConflictPolicies.Clear();
        ConflictPolicies.Add(Loc.Text("ConflictKeepNewest"));
        ConflictPolicies.Add(Loc.Text("ConflictPreferLocal"));
        ConflictPolicies.Add(Loc.Text("ConflictPreferRemote"));
        ConflictPolicies.Add(Loc.Text("ConflictRenameCopy"));
        ConflictPolicies.Add(Loc.Text("ConflictAskBeforeOverwrite"));
        SelectedConflictPolicyIndex = Math.Clamp(savedIndex, 0, ConflictPolicies.Count - 1);

        var savedFreqIndex = Math.Max(0, SelectedUpdateFrequencyIndex);
        UpdateFrequencies.Clear();
        UpdateFrequencies.Add(Loc.Text("UpdateFrequencyMonthly"));
        UpdateFrequencies.Add(Loc.Text("UpdateFrequencyBiweekly"));
        UpdateFrequencies.Add(Loc.Text("UpdateFrequencyWeekly"));
        UpdateFrequencies.Add(Loc.Text("UpdateFrequencyOnStartup"));
        SelectedUpdateFrequencyIndex = Math.Clamp(savedFreqIndex, 0, UpdateFrequencies.Count - 1);

        var savedNotifModeIndex = Math.Max(0, SelectedNotificationModeIndex);
        NotificationModeOptions.Clear();
        NotificationModeOptions.Add(Loc.Text("NotificationModeAllOption"));
        NotificationModeOptions.Add(Loc.Text("NotificationModeMuteSoundOption"));
        NotificationModeOptions.Add(Loc.Text("NotificationModeMuteAllOption"));
        SyncNotificationModeIndexFromBooleans(NotificationsEnabled, NotificationSoundEnabled);
        if (NotificationModeOptions.Count > 0 && SelectedNotificationModeIndex < 0)
        {
            SelectedNotificationModeIndex = Math.Clamp(savedNotifModeIndex, 0, NotificationModeOptions.Count - 1);
        }

        var savedToneIndex = Math.Max(0, SelectedNotificationSoundIndex);
        NotificationSoundOptions.Clear();
        foreach (var preset in NotificationSoundService.Presets)
        {
            NotificationSoundOptions.Add(Loc.Text(preset.LabelKey));
        }
        SelectedNotificationSoundIndex = Math.Clamp(savedToneIndex, 0, Math.Max(0, NotificationSoundOptions.Count - 1));

        var savedPlayerId = SelectedVideoPlayerIndex >= 0 && SelectedVideoPlayerIndex < VideoPlayerOptions.Count
            ? VideoPlayerOptions[SelectedVideoPlayerIndex].Id
            : VideoPlayerLauncher.NormalizePlayerId(_settingsService.Current.PreferredVideoPlayer);
        var previousSuppress = _suppressAutoSave;
        _suppressAutoSave = true;
        try
        {
            VideoPlayerOptions.Clear();
            foreach (var option in VideoPlayerLauncher.DetectAvailablePlayers(
                         Loc.Text("VideoPlayerAutoOption"),
                         Loc.Text("VideoPlayerSystemOption"),
                         Loc.Text("VideoPlayerCustomOption")))
            {
                VideoPlayerOptions.Add(option);
            }

            SelectedVideoPlayerIndex = FindVideoPlayerOptionIndex(savedPlayerId);
            OnPropertyChanged(nameof(IsCustomVideoPlayerSelected));
        }
        finally
        {
            _suppressAutoSave = previousSuppress;
        }
    }

    private int FindVideoPlayerOptionIndex(string playerId)
    {
        for (var i = 0; i < VideoPlayerOptions.Count; i++)
        {
            if (string.Equals(VideoPlayerOptions[i].Id, playerId, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return 0;
    }

    private string GetSelectedVideoPlayerId()
    {
        return SelectedVideoPlayerIndex >= 0 && SelectedVideoPlayerIndex < VideoPlayerOptions.Count
            ? VideoPlayerOptions[SelectedVideoPlayerIndex].Id
            : VideoPlayerLauncher.AutoPlayerId;
    }

    private void SyncVideoPlayerSelectionFromSettings(AppSettings? settings = null)
    {
        var source = settings ?? _settingsService.Current;
        var preferredId = VideoPlayerLauncher.NormalizePlayerId(source.PreferredVideoPlayer);
        var targetIndex = FindVideoPlayerOptionIndex(preferredId);
        var targetCustomCommand = source.CustomVideoPlayerCommand ?? string.Empty;

        if (targetIndex == SelectedVideoPlayerIndex &&
            string.Equals(CustomVideoPlayerCommand, targetCustomCommand, StringComparison.Ordinal))
        {
            return;
        }

        var previousSuppress = _suppressAutoSave;
        _suppressAutoSave = true;
        try
        {
            SelectedVideoPlayerIndex = targetIndex;
            CustomVideoPlayerCommand = targetCustomCommand;
            OnPropertyChanged(nameof(IsCustomVideoPlayerSelected));
        }
        finally
        {
            _suppressAutoSave = previousSuppress;
        }
    }

    private void RefreshPathAndApiTexts()
    {
        ApiEndpointStatus = _apiServer.IsRunning
            ? Loc.Format("ApiStatusActiveFmt", _apiServer.BoundAddress)
            : string.IsNullOrWhiteSpace(_apiServer.LastError)
                ? Loc.Text("ApiStatusInactive")
                : Loc.Format("ApiStatusErrorFmt", _apiServer.LastError);

        CredentialsPathDisplay = Loc.Format("PathCredsFmt", AppPaths.CredentialsFilePath);
        TokensPathDisplay = Loc.Format("PathTokensFmt", AppPaths.TokensDirectory);
        DatabasePathDisplay = Loc.Format("PathDbFmt", AppPaths.DatabaseFilePath);
        AutostartPathDisplay = Loc.Format("PathAutostartFmt", _autostartManager.DesktopEntryPath);
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        _autoSaveCts?.Cancel();
        _saveFeedbackCts?.Cancel();
        _saveFeedbackCts?.Dispose();
        _saveFeedbackCts = new CancellationTokenSource();
        var token = _saveFeedbackCts.Token;

        IsSavedFeedback = false;
        IsSaving = true;

        try
        {
            var patterns = IgnorePatternsText
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var portValue = (int)(EmbeddedApiPort ?? 5080);
            var intervalValue = (int)(SyncIntervalSeconds ?? 120);
            var languageCode = SelectedLanguageIndex == 1 ? "en-US" : "pt-BR";

            var updateIntervalDays = SelectedUpdateFrequencyIndex switch
            {
                3 => 0,
                2 => 7,
                1 => 15,
                _ => 30
            };

            var updated = new AppSettings
            {
                Language = languageCode,
                UiTheme = ThemeAccentService.GetThemeIdByIndex(SelectedThemeIndex),
                UiAccent = ThemeAccentService.GetAccentIdByIndex(SelectedAccentIndex),
                ActiveAccountId = _settingsService.Current.ActiveAccountId,
                UiScalePercent = Math.Clamp(UiScalePercent, 100, 300),
                StartOnBoot = StartOnBoot,
                NotificationsEnabled = NotificationsEnabled,
                NotificationSoundEnabled = NotificationSoundEnabled,
                NotificationSoundTone = NotificationSoundService.GetPresetIdByIndex(SelectedNotificationSoundIndex),
                GmailAccountAlertsEnabled = GmailAccountAlertsEnabled,
                MailerWebhookUrl = _settingsService.Current.MailerWebhookUrl,
                AcceptedLegalVersion = _settingsService.Current.AcceptedLegalVersion,
                FolderAppearances = new Dictionary<string, FolderAppearanceOverride>(_settingsService.Current.FolderAppearances, StringComparer.Ordinal),
                FavoriteKeys = [.. _settingsService.Current.FavoriteKeys],
                MinimizeToTrayOnClose = MinimizeToTrayOnClose,
                AutoCheckUpdates = AutoCheckUpdates,
                UpdateCheckIntervalDays = updateIntervalDays,
                LastUpdateCheckUtc = _settingsService.Current.LastUpdateCheckUtc,
                NautilusIntegrationEnabled = NautilusIntegrationEnabled,
                DolphinIntegrationEnabled = DolphinIntegrationEnabled,
                FileManagerBookmarksEnabled = FileManagerBookmarksEnabled,
                VirtualDriveEnabled = VirtualDriveEnabled,
                VirtualDriveMountPath = string.IsNullOrWhiteSpace(_settingsService.Current.VirtualDriveMountPath)
                    ? AppPaths.DefaultVirtualDrivePath
                    : _settingsService.Current.VirtualDriveMountPath,
                PreferredVideoPlayer = GetSelectedVideoPlayerId(),
                CustomVideoPlayerCommand = (CustomVideoPlayerCommand ?? string.Empty).Trim(),
                DownloadDirectory = string.IsNullOrWhiteSpace(DownloadDirectory)
                    ? AppPaths.DefaultDownloadDirectory
                    : Path.GetFullPath(DownloadDirectory.Trim()),
                SyncIntervalSeconds = Math.Clamp(intervalValue, 30, 86400),
                WatchLocalChanges = WatchLocalChanges,
                LimitConcurrentTransfers = LimitConcurrentTransfers,
                MaxConcurrentTransfers = Math.Clamp(
                    (int)(MaxConcurrentTransfers ?? 3),
                    AppSettings.MinConcurrentTransfers,
                    AppSettings.MaxConcurrentTransfersCap),
                LimitTransferBandwidth = LimitTransferBandwidth,
                MaxTransferBandwidthKbps = Math.Clamp((int)(MaxTransferBandwidthKbps ?? 2048), 64, 102400),
                EmbeddedApiEnabled = EmbeddedApiEnabled,
                EmbeddedApiPort = portValue is >= 1024 and <= 65535 ? portValue : 5080,
                RemoteControlEnabled = RemoteControlEnabled,
                RemoteControlConsentAccepted = RemoteControlConsentAccepted,
                RemoteRelayUrl = (RemoteRelayUrl ?? string.Empty).Trim(),
                RemoteHostName = (RemoteHostName ?? string.Empty).Trim(),
                AutoMemoryCleanupEnabled = AutoMemoryCleanupEnabled,
                MemoryCleanupIntervalMinutes = Math.Clamp((int)(MemoryCleanupIntervalMinutes ?? 5), 1, 60),
                ConflictPolicy = (ConflictResolutionPolicy)Math.Clamp(SelectedConflictPolicyIndex, 0, 4),
                IgnorePatterns = patterns
            };

            _autostartManager.SetEnabled(StartOnBoot);
            await _settingsService.SaveAsync(updated);
            _memoryCleaner.NotifySettingsUpdated();
            Loc.SetLanguage(languageCode);
            await ApplyFileManagerIntegrationInternalAsync(showFeedback: false);

            // Brief pause so the spinning indicator is clearly perceived before switching to "Saved!".
            await Task.Delay(320, token);
            IsSaving = false;
            IsSavedFeedback = true;
            StatusMessage = string.Empty;
            _ = ClearSaveFeedbackLaterAsync(token);
        }
        catch (OperationCanceledException)
        {
            IsSaving = false;
        }
    }

    private async Task ClearSaveFeedbackLaterAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(2000, token);
            IsSavedFeedback = false;
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private async Task ReloadSettingsAsync()
    {
        _reloadFeedbackCts?.Cancel();
        _reloadFeedbackCts?.Dispose();
        _reloadFeedbackCts = new CancellationTokenSource();
        var token = _reloadFeedbackCts.Token;

        IsReloadedFeedback = false;
        IsReloading = true;

        try
        {
            await _settingsService.LoadAsync();
            LoadFromCurrent();

            await Task.Delay(420, token);
            IsReloading = false;
            IsReloadedFeedback = true;
            StatusMessage = string.Empty;
            _ = ClearReloadFeedbackLaterAsync(token);
        }
        catch (OperationCanceledException)
        {
            IsReloading = false;
        }
    }

    private async Task ClearReloadFeedbackLaterAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(1800, token);
            IsReloadedFeedback = false;
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private async Task BrowseDownloadDirectoryAsync()
    {
        if (PickDownloadDirectoryCallback is null)
        {
            return;
        }

        var selected = await PickDownloadDirectoryCallback.Invoke();
        if (!string.IsNullOrWhiteSpace(selected))
        {
            DownloadDirectory = selected;
        }
    }

    [RelayCommand]
    private async Task TestNotificationAsync()
    {
        await _notificationService.NotifyAsync(
            Loc.Text("TestNotificationTitle"),
            Loc.Text("TestNotificationBody"),
            NotificationUrgency.Normal,
            bypassThrottle: true);
    }

    [RelayCommand]
    private async Task PreviewNotificationSoundAsync()
    {
        if (_soundService is null)
        {
            return;
        }

        var toneId = NotificationSoundService.GetPresetIdByIndex(SelectedNotificationSoundIndex);
        await _soundService.PlayToneAsync(toneId, isError: false, bypassDebounce: true);
    }

    private static string? ResolveLocalDocsPath(params string[] segments)
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            for (var depth = 0; depth < 6 && dir is not null; depth++, dir = dir.Parent)
            {
                var candidate = Path.Combine(new[] { dir.FullName }.Concat(segments).ToArray());
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }
}
