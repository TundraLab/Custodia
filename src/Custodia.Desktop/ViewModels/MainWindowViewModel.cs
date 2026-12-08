using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TundraDrive.Api;
using TundraDrive.Core.Configuration;
using TundraDrive.Core.Models;
using TundraDrive.Core.Remote;
using TundraDrive.Core.Sync;
using TundraDrive.Core.Updates;
using TundraDrive.Desktop.Converters;
using TundraDrive.Desktop.Localization;
using TundraDrive.Desktop.Services;

namespace TundraDrive.Desktop.ViewModels;

public sealed partial class MainWindowViewModel : ViewModelBase, IDisposable
{
    public const string RepositoryUrl = "https://github.com/TundraLab/Custodia";
    public const string PrivacyPolicyUrl = RepositoryUrl + "/blob/main/PRIVACY.md";
    public const string TermsOfUseUrl = RepositoryUrl + "/blob/main/TERMS.md";
    public const string GoogleApiUserDataPolicyUrl = "https://developers.google.com/terms/api-services-user-data-policy";

    private readonly IDriveSyncService _syncService;
    private readonly IEmbeddedApiServer _apiServer;
    private readonly IAppSettingsService _settingsService;
    private readonly IAutostartManager _autostartManager;
    private readonly IDesktopNotificationService _notificationService;
    private readonly IRemoteControlService? _remoteControl;

    public ILocalizationService Loc { get; }

    [ObservableProperty]
    private int _selectedNavigationIndex = 1;

    [ObservableProperty]
    private ViewModelBase _currentViewModel;

    [ObservableProperty]
    private string _sidebarAccountText = string.Empty;

    [ObservableProperty]
    private string _sidebarSyncStatusText = string.Empty;

    [ObservableProperty]
    private bool _isSidebarCompact;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSidebarGenericSyncing))]
    [NotifyPropertyChangedFor(nameof(IsSidebarUploading))]
    [NotifyPropertyChangedFor(nameof(IsSidebarDownloading))]
    [NotifyPropertyChangedFor(nameof(IsSidebarDeleting))]
    [NotifyPropertyChangedFor(nameof(IsSidebarError))]
    [NotifyPropertyChangedFor(nameof(SidebarSyncAccentBrush))]
    private bool _isSyncActive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSidebarGenericSyncing))]
    [NotifyPropertyChangedFor(nameof(IsSidebarUploading))]
    [NotifyPropertyChangedFor(nameof(IsSidebarDownloading))]
    [NotifyPropertyChangedFor(nameof(IsSidebarDeleting))]
    [NotifyPropertyChangedFor(nameof(IsSidebarError))]
    [NotifyPropertyChangedFor(nameof(SidebarSyncAccentBrush))]
    private TransferDirection? _activeSidebarDirection;

    public bool IsSidebarUploading => IsSyncActive && ActiveSidebarDirection == TransferDirection.Upload;
    public bool IsSidebarDownloading => IsSyncActive && ActiveSidebarDirection == TransferDirection.Download;
    public bool IsSidebarDeleting => IsSyncActive && ActiveSidebarDirection == TransferDirection.Delete;
    public bool IsSidebarError => !IsSyncActive && Environment.TickCount64 < _heldSidebarErrorUntilMs;
    public bool IsSidebarGenericSyncing => IsSyncActive && ActiveSidebarDirection is null;

    public IBrush SidebarSyncAccentBrush => ActiveSidebarDirection switch
    {
        TransferDirection.Download => ThemeAccentService.ResolveThemeBrush("#6DD58C", "#146C2E"),
        TransferDirection.Delete => ThemeAccentService.ResolveThemeBrush("#F28B82", "#B3261E"),
        _ => ThemeAccentService.ResolveThemeBrush("#A8C7FA", "#0B57D0")
    };

    private bool? _lastKnownOnline;
    private string? _lastStorageAlertAccountKey;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAccountAvatar))]
    private Bitmap? _accountAvatarBitmap;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UiScaleFactor))]
    private int _uiScalePercent = 100;

    [ObservableProperty]
    private bool _isUpdateBannerVisible;

    [ObservableProperty]
    private string _updateBannerText = string.Empty;

    [ObservableProperty]
    private bool _isLegalConsentVisible;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AcceptLegalConsentCommand))]
    private bool _legalTermsAccepted;

    [ObservableProperty]
    private bool _legalLifecycleEmailOptIn = true;

    [ObservableProperty]
    private bool _isPhoneTabVisible;

    private bool _updateNotificationSent;
    private CancellationTokenSource? _updateScheduleCts;

    public bool HasAccountAvatar => AccountAvatarBitmap is not null;
    public double UiScaleFactor => Math.Clamp(UiScalePercent, 100, 300) / 100.0;

    private bool _userPinnedCompact;

    public double SidebarWidth => IsSidebarCompact ? 60.0 : 254.0;

    public Func<Uri, Task>? OpenExternalUriCallback { get; set; }

    public AccountsViewModel AccountsVm { get; }
    public FileHubViewModel FileHubVm { get; }
    public SyncFoldersViewModel SyncFoldersVm { get; }
    public TransferQueueViewModel TransferQueueVm { get; }
    public ActivityLogsViewModel ActivityLogsVm { get; }
    public SettingsViewModel SettingsVm { get; }
    public PhoneLinkViewModel? PhoneLinkVm { get; }
    public AboutViewModel AboutVm { get; }

    public MainWindowViewModel(
        IDriveSyncService syncService,
        IEmbeddedApiServer apiServer,
        IAppSettingsService settingsService,
        IAutostartManager autostartManager,
        ILocalizationService localization,
        IDesktopNotificationService notificationService,
        AccountsViewModel accountsVm,
        FileHubViewModel fileHubVm,
        SyncFoldersViewModel syncFoldersVm,
        TransferQueueViewModel transferQueueVm,
        ActivityLogsViewModel activityLogsVm,
        SettingsViewModel settingsVm,
        AboutViewModel aboutVm,
        PhoneLinkViewModel? phoneLinkVm = null,
        IRemoteControlService? remoteControl = null)
    {
        _syncService = syncService;
        _apiServer = apiServer;
        _settingsService = settingsService;
        _autostartManager = autostartManager;
        _notificationService = notificationService;
        _remoteControl = remoteControl;
        Loc = localization;

        AccountsVm = accountsVm;
        FileHubVm = fileHubVm;
        SyncFoldersVm = syncFoldersVm;
        TransferQueueVm = transferQueueVm;
        ActivityLogsVm = activityLogsVm;
        SettingsVm = settingsVm;
        PhoneLinkVm = phoneLinkVm;
        AboutVm = aboutVm;

        _currentViewModel = SyncFoldersVm;

        _syncService.AccountChanged += OnAccountChanged;
        ThemeAccentService.ThemeChanged += (_, _) =>
            Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(SidebarSyncAccentBrush)));
        _syncService.SyncFoldersChanged += OnSyncFoldersChanged;
        _syncService.TransferUpdated += OnTransferUpdated;
        _syncService.ActivityLogged += OnActivityLogged;
        _syncService.ConnectivityChanged += OnConnectivityChanged;
        _syncService.SyncBatchNotification += OnSyncBatchNotification;
        _syncService.ConflictResolver = ResolveConflictInteractivelyAsync;
        Loc.LanguageChanged += (_, _) => UpdateAccountSummary(_syncService.CurrentAccount);
        SettingsVm.UiScaleChanged += (_, scale) => UiScalePercent = scale;
        SettingsVm.OpenPhoneTabCallback = OpenPhoneTab;
        if (PhoneLinkVm is not null)
        {
            PhoneLinkVm.OpenPairingSettingsCallback = OpenRemoteSettings;
            PhoneLinkVm.OpenAccountsCallback = () =>
            {
                SettingsVm.SelectedSettingsTabIndex = 1;
                SelectedNavigationIndex = 4;
            };
            PhoneLinkVm.OpenSyncFoldersCallback = () => SelectedNavigationIndex = 1;
            PhoneLinkVm.OpenTransfersCallback = () => SelectedNavigationIndex = 2;
        }
        if (_remoteControl is not null)
        {
            _remoteControl.DevicesChanged += OnRemoteDevicesChanged;
            _remoteControl.StateChanged += OnRemoteDevicesChanged;
        }
        _settingsService.SettingsChanged += OnSettingsChanged;
        UiScalePercent = Math.Clamp(_settingsService.Current.UiScalePercent, 100, 300);
        AboutVm.ReviewLegalTermsCallback = ShowLegalConsentNotice;

        UpdateAccountSummary(_syncService.CurrentAccount);
        RefreshPhoneTabVisibility();
    }

    partial void OnIsSidebarCompactChanged(bool value)
    {
        OnPropertyChanged(nameof(SidebarWidth));
    }

    partial void OnSelectedNavigationIndexChanged(int value)
    {
        CurrentViewModel = value switch
        {
            0 => FileHubVm,
            1 => SyncFoldersVm,
            2 => TransferQueueVm,
            3 => ActivityLogsVm,
            4 => SettingsVm,
            5 => AboutVm,
            6 => (ViewModelBase?)PhoneLinkVm ?? SettingsVm,
            _ => SyncFoldersVm
        };

        if (value == 0)
        {
            _ = FileHubVm.RefreshAsync();
        }
        else
        {
            FileHubVm.ReleaseHeavyMediaResources();
            if (value == 3)
            {
                _ = ActivityLogsVm.RefreshLogsAsync();
            }
            else if (value == 4)
            {
                SettingsVm.LoadFromCurrent();
            }
            else if (value == 5)
            {
                AboutVm.RefreshLastCheckSummary();
                AboutVm.RefreshUpdateScheduleSummary();
            }
            else if (value == 6)
            {
                PhoneLinkVm?.Refresh();
            }
            else if (value == 6)
            {
                PhoneLinkVm?.Refresh();
            }
        }
    }

    [RelayCommand]
    private void OpenPhoneTab()
    {
        if (!IsPhoneTabVisible || PhoneLinkVm is null)
        {
            OpenRemoteSettings();
            return;
        }

        SelectedNavigationIndex = 6;
    }

    [RelayCommand]
    private void OpenRemoteSettings()
    {
        SettingsVm.SelectedSettingsTabIndex = 3;
        SelectedNavigationIndex = 4;
    }

    private void OnRemoteDevicesChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(RefreshPhoneTabVisibility);
    }

    private void OnSettingsChanged(object? sender, Core.Models.AppSettings e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            RefreshPhoneTabVisibility();
            if (!string.IsNullOrWhiteSpace(e.Language))
            {
                Loc.SetLanguage(e.Language);
            }
            Services.ThemeAccentService.ApplyTheme(e.UiTheme, e.UiAccent);
        });
    }

    private void RefreshPhoneTabVisibility()
    {
        var isFeatureAccepted = _settingsService.Current.RemoteControlEnabled &&
                                _settingsService.Current.RemoteControlConsentAccepted &&
                                PhoneLinkVm is not null;
        IsPhoneTabVisible = isFeatureAccepted;
        if (!isFeatureAccepted && SelectedNavigationIndex == 6)
        {
            SelectedNavigationIndex = 4;
        }
    }

    public void FocusPathInApp(string? localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath))
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            var normalized = Path.GetFullPath(localPath.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var matchedFolder = SyncFoldersVm.Folders.FirstOrDefault(f =>
            {
                var folderPath = Path.GetFullPath(f.LocalPath)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var prefix = folderPath == "/" ? "/" : folderPath + Path.DirectorySeparatorChar;
                return string.Equals(normalized, folderPath, StringComparison.Ordinal) ||
                       normalized.StartsWith(prefix, StringComparison.Ordinal);
            });

            if (matchedFolder is not null)
            {
                SyncFoldersVm.SelectedFolder = matchedFolder;
            }
        });
    }

    [RelayCommand]
    private void OpenTrashFromSidebar()
    {
        SelectedNavigationIndex = 0;
        FileHubVm.SelectedSourceFilterIndex = 2;
    }

    [RelayCommand]
    private void OpenAccountSettings()
    {
        SettingsVm.SelectedSettingsTabIndex = 1;
        SelectedNavigationIndex = 4;
    }

    [RelayCommand]
    private void OpenUpdatesFromBanner()
    {
        SelectedNavigationIndex = 5;
        IsUpdateBannerVisible = false;
    }

    [RelayCommand]
    private void DismissUpdateBanner()
    {
        IsUpdateBannerVisible = false;
    }

    [RelayCommand]
    private void ToggleSidebarCompact()
    {
        _userPinnedCompact = !IsSidebarCompact;
        IsSidebarCompact = _userPinnedCompact;
    }

    public void UpdateResponsiveLayout(double windowWidth)
    {
        if (_userPinnedCompact)
        {
            return;
        }

        IsSidebarCompact = windowWidth < 820;
    }

    [RelayCommand]
    private async Task OpenRepositoryAsync()
    {
        if (OpenExternalUriCallback is not null)
        {
            await OpenExternalUriCallback.Invoke(new Uri(RepositoryUrl));
        }
    }

    private bool CanAcceptLegalConsent => LegalTermsAccepted;

    [RelayCommand(CanExecute = nameof(CanAcceptLegalConsent))]
    public async Task AcceptLegalConsentAsync()
    {
        if (!LegalTermsAccepted)
        {
            return;
        }

        var current = _settingsService.Current;
        current.AcceptedLegalVersion = AppVersionInfo.CurrentLegalVersion;
        current.GmailAccountAlertsEnabled = LegalLifecycleEmailOptIn;
        await _settingsService.SaveAsync(current);
        SettingsVm.LoadFromCurrent();
        IsLegalConsentVisible = false;
    }

    public void ShowLegalConsentNotice()
    {
        var current = _settingsService.Current;
        LegalLifecycleEmailOptIn = current.GmailAccountAlertsEnabled;
        LegalTermsAccepted = string.Equals(
            current.AcceptedLegalVersion,
            AppVersionInfo.CurrentLegalVersion,
            StringComparison.Ordinal);
        IsLegalConsentVisible = true;
    }

    [RelayCommand]
    private async Task OpenPrivacyPolicyAsync()
    {
        if (OpenExternalUriCallback is not null)
        {
            await OpenExternalUriCallback.Invoke(ResolveLegalDocumentUri("PRIVACY.md", PrivacyPolicyUrl));
        }
    }

    [RelayCommand]
    private async Task OpenTermsOfUseAsync()
    {
        if (OpenExternalUriCallback is not null)
        {
            await OpenExternalUriCallback.Invoke(ResolveLegalDocumentUri("TERMS.md", TermsOfUseUrl));
        }
    }

    [RelayCommand]
    private async Task OpenGoogleApiPolicyAsync()
    {
        if (OpenExternalUriCallback is not null)
        {
            await OpenExternalUriCallback.Invoke(new Uri(GoogleApiUserDataPolicyUrl));
        }
    }

    internal void SyncLegalConsentState(AppSettings settings)
    {
        var acceptedCurrent = string.Equals(
            settings.AcceptedLegalVersion,
            AppVersionInfo.CurrentLegalVersion,
            StringComparison.Ordinal);

        LegalLifecycleEmailOptIn = settings.GmailAccountAlertsEnabled;
        LegalTermsAccepted = acceptedCurrent;
        IsLegalConsentVisible = !acceptedCurrent;
    }

    internal static Uri ResolveLegalDocumentUri(string fileName, string fallbackUrl)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 6 && dir is not null; depth++)
        {
            var candidate = Path.Combine(dir.FullName, fileName);
            if (File.Exists(candidate))
            {
                return new Uri(candidate);
            }

            dir = dir.Parent;
        }

        return new Uri(fallbackUrl);
    }

    public async Task TriggerSyncFromTrayAsync()
    {
        await _syncService.TriggerSyncAllAsync();
    }

    public async Task TogglePauseAllFromTrayAsync()
    {
        var folders = await _syncService.GetSyncFoldersAsync();
        var anyActive = folders.Any(f => !f.IsPaused);
        foreach (var folder in folders)
        {
            await _syncService.SetFolderPausedAsync(folder.Id, anyActive);
        }
    }

    public string GetTrayAccountLine() =>
        Loc.Format("TrayAccountFmt", SidebarAccountText);

    public TrayVisualState GetTrayVisualState()
    {
        if (IsSidebarError)
        {
            return TrayVisualState.Error;
        }

        if (!IsSyncActive)
        {
            return TrayVisualState.Idle;
        }

        return ActiveSidebarDirection switch
        {
            TransferDirection.Upload => TrayVisualState.Uploading,
            TransferDirection.Download => TrayVisualState.Downloading,
            TransferDirection.Delete => TrayVisualState.Deleting,
            _ => TrayVisualState.Syncing
        };
    }

    public string GetTrayStatusLine()
    {
        var prefix = !_syncService.CurrentAccount.IsConnected
            ? "○ "
            : !_syncService.IsOnline
                ? "⊘ "
                : GetTrayVisualState() switch
                {
                    TrayVisualState.Uploading => "↑ ",
                    TrayVisualState.Downloading => "↓ ",
                    TrayVisualState.Deleting => "✕ ",
                    TrayVisualState.Syncing => "↻ ",
                    TrayVisualState.Error => "⚠ ",
                    _ => "✓ "
                };

        return Loc.Format("TrayStatusFmt", prefix + SidebarSyncStatusText);
    }

    public string GetTrayStorageLine()
    {
        var account = _syncService.CurrentAccount;
        if (!account.IsConnected)
        {
            return Loc.Text("TrayStorageDisconnected");
        }

        var used = UiConverters.FormatBytes(account.Quota.UsageBytes);
        var limit = account.Quota.LimitBytes > 0
            ? UiConverters.FormatBytes(account.Quota.LimitBytes)
            : Loc.Text("Unlimited");
        return Loc.Format("TrayStorageFmt", used, limit, account.Quota.UsagePercentage);
    }

    public string GetTrayFoldersTransfersLine()
    {
        var activeFolders = SyncFoldersVm.Folders.Count(f => !f.IsPaused);
        var activeTransfers = TransferQueueVm.ActiveCount;
        return Loc.Format("TrayFoldersTransfersFmt", activeFolders, activeTransfers);
    }

    public bool HasAnyActiveSyncFolder() => SyncFoldersVm.Folders.Any(f => !f.IsPaused);

    public string GetDownloadDirectory()
    {
        var dir = _settingsService.Current.DownloadDirectory;
        return string.IsNullOrWhiteSpace(dir) ? AppPaths.DefaultDownloadDirectory : dir;
    }

    public (bool NotificationsEnabled, bool SoundEnabled) GetNotificationMode() =>
        (_settingsService.Current.NotificationsEnabled, _settingsService.Current.NotificationSoundEnabled);

    public async Task SetNotificationModeFromTrayAsync(bool notificationsEnabled, bool soundEnabled)
    {
        var current = _settingsService.Current;
        var updated = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(
            System.Text.Json.JsonSerializer.Serialize(current)) ?? new AppSettings();
        updated.NotificationsEnabled = notificationsEnabled;
        updated.NotificationSoundEnabled = soundEnabled;

        await _settingsService.SaveAsync(updated);
        TraySummaryChanged?.Invoke(this, EventArgs.Empty);
    }

    public event EventHandler? TraySummaryChanged;

    public async Task InitializeAsync()
    {
        try
        {
            await _syncService.InitializeAsync();
        }
        catch
        {
            // Keep UI initialization alive even if early boot storage/network is still settling
        }

        _lastKnownOnline = _syncService.IsOnline;

        try
        {
            await _apiServer.StartAsync();
        }
        catch
        {
        }

        var settings = _settingsService.Current;
        if (settings.StartOnBoot)
        {
            _autostartManager.SetEnabled(true);
        }

        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            Loc.SetLanguage(settings.Language);
            UiScalePercent = Math.Clamp(settings.UiScalePercent, 100, 300);
            UpdateAccountSummary(_syncService.CurrentAccount);
            await SyncFoldersVm.RefreshFoldersAsync();
            if (SelectedNavigationIndex == 0)
            {
                await FileHubVm.RefreshAsync();
            }
            await ActivityLogsVm.RefreshLogsAsync();
            SettingsVm.LoadFromCurrent();
            SyncLegalConsentState(settings);
        });

        StartScheduledUpdateChecker();
    }

    private void StartScheduledUpdateChecker()
    {
        _updateScheduleCts?.Cancel();
        _updateScheduleCts?.Dispose();
        _updateScheduleCts = new CancellationTokenSource();
        var token = _updateScheduleCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(3000, token);
                if (UpdateSchedulePolicy.IsCheckDue(_settingsService.Current, DateTimeOffset.UtcNow))
                {
                    await RunScheduledUpdateCheckOnceAsync();
                }

                using var timer = new PeriodicTimer(TimeSpan.FromHours(6));
                while (await timer.WaitForNextTickAsync(token))
                {
                    if (UpdateSchedulePolicy.IsCheckDue(_settingsService.Current, DateTimeOffset.UtcNow))
                    {
                        await RunScheduledUpdateCheckOnceAsync();
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                // Scheduled update check should never interrupt sync operation.
            }
        }, CancellationToken.None);
    }

    private async Task RunScheduledUpdateCheckOnceAsync()
    {
        try
        {
            var result = await AboutVm.CheckForUpdatesQuietlyAsync();
            if (result is { IsUpdateAvailable: true })
            {
                Dispatcher.UIThread.Post(() =>
                {
                    UpdateBannerText = Loc.Format("UpdateBannerTitleFmt", result.LatestVersion);
                    IsUpdateBannerVisible = true;
                });

                if (!_updateNotificationSent && _settingsService.Current.NotificationsEnabled)
                {
                    _updateNotificationSent = true;
                    await _notificationService.NotifyAsync(
                        Loc.Format("UpdateNotifyTitleFmt", result.LatestVersion),
                        Loc.Text("UpdateNotifyBody"));
                }
            }
        }
        catch
        {
        }
    }

    private void OnAccountChanged(object? sender, DriveAccount account)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            UpdateAccountSummary(account);
            await SyncFoldersVm.RefreshFoldersAsync();
            if (account.IsConnected)
            {
                if (SelectedNavigationIndex == 0)
                {
                    await FileHubVm.RefreshAsync();
                }
                if (SyncFoldersVm.IsRemoteBrowserActive)
                {
                    await SyncFoldersVm.RemoteBrowser.LoadCurrentFolderAsync();
                }
            }
            else
            {
                FileHubVm.ClearWhenDisconnected();
                FileHubVm.SelectedSourceFilterIndex = 1;
                SyncFoldersVm.RemoteBrowser.ClearWhenDisconnected();
            }
        });
    }

    private void OnConnectivityChanged(object? sender, bool isOnline)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            var previousOnline = _lastKnownOnline;
            _lastKnownOnline = isOnline;

            UpdateAccountSummary(_syncService.CurrentAccount);
            if (!isOnline)
            {
                if (previousOnline != false && _syncService.CurrentAccount.IsConnected)
                {
                    _ = _notificationService.NotifyAsync(
                        Loc.Text("NotifyOfflineTitle"),
                        Loc.Text("NotifyOfflineBody"),
                        NotificationUrgency.Normal,
                        bypassThrottle: true);
                }

                FileHubVm.SelectedSourceFilterIndex = 1;
                await FileHubVm.RefreshAsync();
                SyncFoldersVm.RemoteBrowser.ClearWhenOffline();
            }
            else if (_syncService.CurrentAccount.IsConnected)
            {
                if (previousOnline == false)
                {
                    _ = _notificationService.NotifyAsync(
                        Loc.Text("NotifyOnlineTitle"),
                        Loc.Text("NotifyOnlineBody"),
                        NotificationUrgency.Normal,
                        bypassThrottle: true);
                }

                if (SelectedNavigationIndex == 0)
                {
                    await FileHubVm.RefreshAsync();
                }
                if (SyncFoldersVm.IsRemoteBrowserActive)
                {
                    await SyncFoldersVm.RemoteBrowser.LoadCurrentFolderAsync();
                }
            }
        });
    }

    private void OnSyncFoldersChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            await SyncFoldersVm.RefreshFoldersAsync();
            RefreshSidebarSyncState("SidebarMonitoring");

            if (!_syncService.IsSyncRunning && SelectedNavigationIndex == 0)
            {
                await FileHubVm.RefreshAsync();
            }
            TraySummaryChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (TransferStatus Status, long LastTickMs)> _lastUiStatusById = new();
    private TransferDirection? _heldSidebarDirection;
    private long _sidebarHoldUntilMs;
    private long _sidebarHoldVersion;
    private long _heldSidebarErrorUntilMs;
    private long _sidebarErrorHoldVersion;

    private void OnTransferUpdated(object? sender, TransferQueueItem item)
    {
        var nowMs = Environment.TickCount64;
        var hasPrev = _lastUiStatusById.TryGetValue(item.Id, out var prev);
        var isRepeatedProgressTick = item.Status == TransferStatus.InProgress
            && hasPrev
            && prev.Status == TransferStatus.InProgress
            && nowMs - prev.LastTickMs < 100;

        if (isRepeatedProgressTick)
        {
            return;
        }

        if (_lastUiStatusById.Count > 500)
        {
            _lastUiStatusById.Clear();
        }

        _lastUiStatusById[item.Id] = (item.Status, item.Status == TransferStatus.InProgress ? nowMs : prev.LastTickMs);

        var isActiveTransfer = item.Status is TransferStatus.Queued or TransferStatus.InProgress;
        var isProgressTickOnly = hasPrev && prev.Status == TransferStatus.InProgress && item.Status == TransferStatus.InProgress;

        Dispatcher.UIThread.Post(() =>
        {
            var prevActive = TransferQueueVm.ActiveCount;
            var prevDirection = TransferQueueVm.ActiveDirection;
            var prevStatusText = SidebarSyncStatusText;

            if (isActiveTransfer)
            {
                var uiNowMs = Environment.TickCount64;
                var shouldScheduleHold = _heldSidebarErrorUntilMs != 0
                    || _heldSidebarDirection != item.Direction
                    || (_sidebarHoldUntilMs - uiNowMs) < 500;
                _heldSidebarErrorUntilMs = 0;
                _heldSidebarDirection = item.Direction;
                _sidebarHoldUntilMs = uiNowMs + 1200;
                if (shouldScheduleHold)
                {
                    var version = ++_sidebarHoldVersion;
                    _ = ReleaseSidebarDirectionHoldAsync(version, 1250);
                }
            }
            else if (item.Status == TransferStatus.Failed)
            {
                _heldSidebarErrorUntilMs = Environment.TickCount64 + 6000;
                var errVersion = ++_sidebarErrorHoldVersion;
                _ = ReleaseSidebarErrorHoldAsync(errVersion, 6050);
            }

            TransferQueueVm.UpsertTransfer(item);
            if (!isProgressTickOnly || prevActive != TransferQueueVm.ActiveCount || prevDirection != TransferQueueVm.ActiveDirection)
            {
                RefreshSidebarSyncState("SidebarMonitoring");
                if (prevActive != TransferQueueVm.ActiveCount
                    || prevDirection != TransferQueueVm.ActiveDirection
                    || !string.Equals(prevStatusText, SidebarSyncStatusText, StringComparison.Ordinal)
                    || item.Status == TransferStatus.Failed)
                {
                    TraySummaryChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        });
    }

    private async Task ReleaseSidebarErrorHoldAsync(long version, int delayMs)
    {
        await Task.Delay(delayMs);
        Dispatcher.UIThread.Post(() =>
        {
            if (version != _sidebarErrorHoldVersion)
            {
                return;
            }

            _heldSidebarErrorUntilMs = 0;
            RefreshSidebarSyncState("SidebarMonitoring");
            TraySummaryChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    private async Task ReleaseSidebarDirectionHoldAsync(long version, int delayMs)
    {
        await Task.Delay(delayMs);
        Dispatcher.UIThread.Post(() =>
        {
            if (version != _sidebarHoldVersion)
            {
                return;
            }

            _heldSidebarDirection = null;
            RefreshSidebarSyncState("SidebarMonitoring");
            TraySummaryChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    private void OnActivityLogged(object? sender, SyncActivityLog log)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ActivityLogsVm.PrependLiveLog(log);
            if (log.Action is "SyncCompleted" or "InitialFolderSyncCompleted" or "SyncError" or "UploadFailed" or "DownloadFailed" or "FolderPaused" or "FolderResumed")
            {
                RefreshSidebarSyncState("SidebarMonitoring");
                TraySummaryChanged?.Invoke(this, EventArgs.Empty);
            }
        });
        _ = DispatchNotificationForLogAsync(log);
    }

    private void OnSyncBatchNotification(object? sender, SyncBatchNotificationEventArgs args)
    {
        _ = DispatchSyncBatchNotificationAsync(args);
    }

    internal Task DispatchSyncBatchNotificationAsync(SyncBatchNotificationEventArgs args)
    {
        var currentAccount = _syncService?.CurrentAccount;
        if (!string.IsNullOrWhiteSpace(args.AccountId) &&
            !string.IsNullOrWhiteSpace(currentAccount?.Id) &&
            !string.Equals(args.AccountId, currentAccount.Id, StringComparison.Ordinal))
        {
            return Task.CompletedTask;
        }

        if (args.IsStart)
        {
            var startBody = !string.IsNullOrWhiteSpace(args.PrimaryFolderName)
                ? Loc.Format("NotifySyncStartedFolderFmt", args.PrimaryFolderName)
                : Loc.Text("NotifySyncStartedAllBody");
            return _notificationService.NotifyAsync(
                Loc.Text("NotifySyncStartedTitle"),
                ScopeNotificationBodyToActiveAccount(startBody, args.AccountEmail),
                NotificationUrgency.Low,
                bypassThrottle: true,
                targetPath: args.TargetPath);
        }

        if (args.ErrorCount > 0)
        {
            var errorBody = args.TotalChanges > 0
                ? Loc.Format("NotifySyncSummaryChangesAndErrorsFmt", args.TotalChanges, args.ErrorCount)
                : Loc.Format("NotifySyncSummaryErrorsOnlyFmt", args.ErrorCount);
            return _notificationService.NotifyAsync(
                Loc.Text("NotifySyncCompletedWithErrorsTitle"),
                ScopeNotificationBodyToActiveAccount(errorBody, args.AccountEmail),
                NotificationUrgency.Critical,
                bypassThrottle: true,
                targetPath: args.TargetPath);
        }

        if (args.TotalChanges > 0)
        {
            var doneTitle = args.IsInitialSync
                ? Loc.Text("NotifyInitialFolderSyncTitle")
                : Loc.Text("NotifyFileSyncedTitle");
            var doneBody = args.ConflictCount > 0
                ? Loc.Format("NotifySyncSummaryChangesAndConflictsFmt", args.TotalChanges, args.ConflictCount)
                : Loc.Format("NotifySyncSummaryChangesFmt", args.TotalChanges);
            return _notificationService.NotifyAsync(
                doneTitle,
                ScopeNotificationBodyToActiveAccount(doneBody, args.AccountEmail),
                NotificationUrgency.Normal,
                bypassThrottle: true,
                targetPath: args.TargetPath);
        }

        return _notificationService.NotifyAsync(
            Loc.Text("NotifyFileSyncedTitle"),
            ScopeNotificationBodyToActiveAccount(Loc.Text("NotifySyncSummaryNoChanges"), args.AccountEmail),
            NotificationUrgency.Low,
            bypassThrottle: true,
            targetPath: args.TargetPath);
    }

    private string ScopeNotificationBodyToActiveAccount(string body, string? explicitAccountEmail = null)
    {
        var connectedCount = _syncService?.SavedAccounts?.Count(a => a is { IsConnected: true }) ?? 0;
        if (connectedCount <= 1)
        {
            return body;
        }

        var email = !string.IsNullOrWhiteSpace(explicitAccountEmail)
            ? explicitAccountEmail
            : _syncService?.CurrentAccount?.EmailAddress;
        return string.IsNullOrWhiteSpace(email)
            ? body
            : $"{email}: {body}";
    }

    internal Task DispatchNotificationForLogAsync(SyncActivityLog log)
    {
        var body = ActivityLogItemViewModel.FormatLocalizedMessage(log, Loc);
        var scopedBody = ScopeNotificationBodyToActiveAccount(body);

        return log.Action switch
        {
            "AccountConnect" => _notificationService.NotifyAsync(
                Loc.Text("NotifyConnectedTitle"),
                body,
                NotificationUrgency.Normal,
                bypassThrottle: true),
            "AccountSwitch" => _notificationService.NotifyAsync(
                Loc.Text("NotifyAccountSwitchedTitle"),
                body,
                NotificationUrgency.Normal,
                bypassThrottle: true),
            "AccountDisconnect" => _notificationService.NotifyAsync(
                Loc.Text("NotifyAccountDisconnectedTitle"),
                body,
                NotificationUrgency.Normal,
                bypassThrottle: true),
            "CredentialsRevoked" or "CredentialsJsonRevoked" => _notificationService.NotifyAsync(
                Loc.Text("NotifyCredentialsRevokedTitle"),
                body,
                NotificationUrgency.Critical,
                bypassThrottle: true),
            "FolderMapped" => _notificationService.NotifyAsync(
                Loc.Text("NotifyFolderMappedTitle"),
                scopedBody,
                NotificationUrgency.Normal,
                bypassThrottle: true,
                targetPath: log.TargetPath),
            "FolderUnmapped" => _notificationService.NotifyAsync(
                Loc.Text("NotifyFolderUnmappedTitle"),
                scopedBody,
                NotificationUrgency.Normal,
                bypassThrottle: true,
                targetPath: log.TargetPath),
            "ModeChanged" => _notificationService.NotifyAsync(
                Loc.Text("NotifyModeChangedTitle"),
                scopedBody,
                NotificationUrgency.Normal,
                bypassThrottle: true,
                targetPath: log.TargetPath),
            "FolderPaused" => _notificationService.NotifyAsync(
                Loc.Text("NotifyFolderPausedTitle"),
                scopedBody,
                NotificationUrgency.Normal,
                bypassThrottle: true,
                targetPath: log.TargetPath),
            "FolderResumed" => _notificationService.NotifyAsync(
                Loc.Text("NotifyFolderResumedTitle"),
                scopedBody,
                NotificationUrgency.Normal,
                bypassThrottle: true,
                targetPath: log.TargetPath),
            "ApiUpload" => _notificationService.NotifyAsync(
                Loc.Text("NotifyUploadedTitle"),
                scopedBody,
                NotificationUrgency.Low,
                targetPath: log.TargetPath),
            "RemoteTrashed" when string.IsNullOrWhiteSpace(log.SyncFolderId) => _notificationService.NotifyAsync(
                Loc.Text("NotifyRemoteTrashedTitle"),
                scopedBody,
                NotificationUrgency.Normal),
            "RemoteRestored" => _notificationService.NotifyAsync(
                Loc.Text("NotifyRestoredTitle"),
                scopedBody,
                NotificationUrgency.Normal,
                bypassThrottle: true),
            "RemoteDeletedPermanent" => _notificationService.NotifyAsync(
                Loc.Text("NotifyDeletedPermanentTitle"),
                scopedBody,
                NotificationUrgency.Normal,
                bypassThrottle: true),
            "TrashEmptied" => _notificationService.NotifyAsync(
                Loc.Text("NotifyTrashEmptiedTitle"),
                scopedBody,
                NotificationUrgency.Normal,
                bypassThrottle: true),
            "ManualDownload" => _notificationService.NotifyAsync(
                Loc.Text("NotifyDownloadedTitle"),
                scopedBody,
                NotificationUrgency.Normal,
                targetPath: log.TargetPath),
            "ManualDownloadFailed" => _notificationService.NotifyAsync(
                Loc.Text("NotifyDownloadFailedTitle"),
                scopedBody,
                NotificationUrgency.Critical,
                bypassThrottle: true),
            "ApiUploadFailed" => _notificationService.NotifyAsync(
                Loc.Text("NotifySyncErrorTitle"),
                scopedBody,
                NotificationUrgency.Critical,
                bypassThrottle: true),
            "SyncError" when string.IsNullOrWhiteSpace(log.SyncFolderId) => _notificationService.NotifyAsync(
                Loc.Text("NotifySyncErrorTitle"),
                scopedBody,
                NotificationUrgency.Critical,
                bypassThrottle: true),
            // Per-item and per-folder sync events stay in Activity Logs; desktop toasts only fire for the full sync batch.
            "SyncStarted" or "SyncCompleted" or "InitialFolderSyncCompleted"
                or "Uploaded" or "Downloaded" or "LocalTrashed" or "RemoteTrashed"
                or "ConflictRenamed" or "UploadFailed" or "DownloadFailed" or "SyncError" => Task.CompletedTask,
            _ => Task.CompletedTask
        };
    }

    private void RefreshSidebarSyncState(string idleKey = "SidebarReady")
    {
        var account = _syncService.CurrentAccount;
        var hasActiveWork = _syncService.IsSyncRunning || TransferQueueVm.ActiveCount > 0;
        if (!hasActiveWork)
        {
            _heldSidebarDirection = null;
            _sidebarHoldUntilMs = 0;
        }

        var activeDirection = TransferQueueVm.ActiveDirection;
        var heldDirection = hasActiveWork
            && activeDirection is null
            && _heldSidebarDirection is not null
            && Environment.TickCount64 < _sidebarHoldUntilMs
            ? _heldSidebarDirection
            : null;
        var effectiveDirection = hasActiveWork ? (activeDirection ?? heldDirection) : null;

        IsSyncActive = hasActiveWork;
        ActiveSidebarDirection = effectiveDirection;
        OnPropertyChanged(nameof(IsSidebarError));

        if (!account.IsConnected)
        {
            SidebarSyncStatusText = Loc.Text("SidebarWaitingAuth");
            return;
        }

        if (!_syncService.IsOnline)
        {
            SidebarSyncStatusText = Loc.Text("SidebarOffline");
            return;
        }

        if (IsSyncActive)
        {
            SidebarSyncStatusText = effectiveDirection switch
            {
                TransferDirection.Upload => Loc.Text("SidebarUploading"),
                TransferDirection.Download => Loc.Text("SidebarDownloading"),
                TransferDirection.Delete => Loc.Text("SidebarDeleting"),
                _ => Loc.Text("SidebarSyncing")
            };
            return;
        }

        if (IsSidebarError)
        {
            SidebarSyncStatusText = Loc.Text("SidebarError");
            return;
        }

        SidebarSyncStatusText = Loc.Text(idleKey);
    }

    private void UpdateAccountSummary(DriveAccount account)
    {
        AccountsVm.ApplyAccount(account);
        FileHubVm.ApplyAccount(account);
        SyncFoldersVm.ApplyAccount(account);
        SidebarAccountText = account.IsConnected
            ? account.EmailAddress
            : Loc.Text("SidebarDisconnected");

        if (account.IsConnected && !string.IsNullOrWhiteSpace(account.PhotoUrl))
        {
            _ = LoadSidebarAvatarAsync(account.PhotoUrl);
        }
        else if (!account.IsConnected)
        {
            AccountAvatarBitmap = null;
        }
        RefreshSidebarSyncState("SidebarReady");

        if (account.IsConnected && account.Quota.LimitBytes > 0 && account.Quota.UsagePercentage >= 80.0)
        {
            var isFull = account.Quota.UsageBytes >= account.Quota.LimitBytes || account.Quota.UsagePercentage >= 99.5;
            var storageKey = $"{account.Id}:{(isFull ? "full" : "warn")}";
            if (!string.Equals(_lastStorageAlertAccountKey, storageKey, StringComparison.Ordinal))
            {
                _lastStorageAlertAccountKey = storageKey;
                var alertBody = isFull
                    ? Loc.Format("StorageFullFmt", account.Quota.UsagePercentage)
                    : Loc.Format("StorageWarningFmt", account.Quota.UsagePercentage);
                _ = _notificationService.NotifyAsync(
                    Loc.Text("StorageLabel"),
                    ScopeNotificationBodyToActiveAccount(alertBody, account.EmailAddress),
                    isFull ? NotificationUrgency.Critical : NotificationUrgency.Normal,
                    bypassThrottle: true);
            }
        }
        else if (!account.IsConnected)
        {
            _lastStorageAlertAccountKey = null;
        }

        TraySummaryChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task LoadSidebarAvatarAsync(string photoUrl)
    {
        var bmp = await AvatarLoader.LoadAsync(photoUrl);
        if (bmp is not null)
        {
            Dispatcher.UIThread.Post(() => AccountAvatarBitmap = bmp);
        }
    }

    public void Dispose()
    {
        _syncService.AccountChanged -= OnAccountChanged;
        _syncService.SyncFoldersChanged -= OnSyncFoldersChanged;
        _syncService.TransferUpdated -= OnTransferUpdated;
        _syncService.ActivityLogged -= OnActivityLogged;
        _syncService.ConnectivityChanged -= OnConnectivityChanged;
        _syncService.SyncBatchNotification -= OnSyncBatchNotification;
        if (_syncService.ConflictResolver is not null)
        {
            _syncService.ConflictResolver = null;
        }
        CancelPendingConflictPromptOnDispose();
        if (_remoteControl is not null)
        {
            _remoteControl.DevicesChanged -= OnRemoteDevicesChanged;
            _remoteControl.StateChanged -= OnRemoteDevicesChanged;
        }
        _updateScheduleCts?.Cancel();
        _updateScheduleCts?.Dispose();
        PhoneLinkVm?.Dispose();
        FileHubVm.Dispose();
    }
}
