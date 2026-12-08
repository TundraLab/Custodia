using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TundraDrive.Core.Configuration;
using TundraDrive.Core.Remote;
using TundraDrive.Core.Sync;
using TundraDrive.Desktop.Localization;
using TundraDrive.Desktop.Services;

namespace TundraDrive.Desktop.ViewModels;

public sealed class PhoneDeviceCardItemViewModel
{
    public PhoneDeviceCardItemViewModel(
        string deviceId,
        string deviceName,
        string deviceKindLabel,
        bool isTablet,
        string pairedAtText,
        string lastSeenText,
        string revokeLabel,
        IAsyncRelayCommand revokeCommand)
    {
        DeviceId = deviceId;
        DeviceName = deviceName;
        DeviceKindLabel = deviceKindLabel;
        IsTablet = isTablet;
        PairedAtText = pairedAtText;
        LastSeenText = lastSeenText;
        RevokeLabel = revokeLabel;
        RevokeCommand = revokeCommand;
    }

    public string DeviceId { get; }
    public string DeviceName { get; }
    public string DeviceKindLabel { get; }
    public bool IsTablet { get; }
    public string PairedAtText { get; }
    public string LastSeenText { get; }
    public bool HasLastSeen => !string.IsNullOrWhiteSpace(LastSeenText);
    public string DeviceMetaLine => string.IsNullOrWhiteSpace(DeviceKindLabel)
        ? PairedAtText
        : $"{DeviceKindLabel} · {PairedAtText}";
    public string RevokeLabel { get; }
    public IAsyncRelayCommand RevokeCommand { get; }
}

public sealed partial class PhoneLinkViewModel : ViewModelBase, IDisposable
{
    private readonly IRemoteControlService _remoteControl;
    private readonly IDriveSyncService _syncService;
    private readonly IAppSettingsService _settingsService;

    public ILocalizationService Loc { get; }
    public Action? OpenPairingSettingsCallback { get; set; }
    public Action? OpenAccountsCallback { get; set; }
    public Action? OpenSyncFoldersCallback { get; set; }
    public Action? OpenTransfersCallback { get; set; }

    public ObservableCollection<PhoneDeviceCardItemViewModel> PairedDevices { get; } = [];

    [ObservableProperty]
    private string _connectionStatusText = string.Empty;

    [ObservableProperty]
    private bool _isBridgeConnected;

    [ObservableProperty]
    private string _pcIdentityText = string.Empty;

    [ObservableProperty]
    private string _accountEmailSummary = string.Empty;

    [ObservableProperty]
    private string _accountQuotaSummary = string.Empty;

    [ObservableProperty]
    private string _foldersCountSummary = string.Empty;

    [ObservableProperty]
    private string _foldersLiveStateSummary = string.Empty;

    [ObservableProperty]
    private string _transfersCountSummary = string.Empty;

    [ObservableProperty]
    private string _transfersDetailSummary = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPairedDevices))]
    [NotifyPropertyChangedFor(nameof(HasMultiplePairedDevices))]
    private int _pairedDeviceCount;

    public bool HasPairedDevices => PairedDeviceCount > 0;
    public bool HasMultiplePairedDevices => PairedDeviceCount > 1;

    public IBrush StatusDotBrush => IsBridgeConnected
        ? ThemeAccentService.ResolveThemeBrush("#6DD58C", "#146C2E")
        : ThemeAccentService.ResolveThemeBrush("#9296A4", "#74777F");

    public IBrush StatusBadgeBgBrush => IsBridgeConnected
        ? ThemeAccentService.ResolveThemeBrush("#1B3927", "#D7F5DF")
        : ThemeAccentService.ResolveThemeBrush("#282A2F", "#E4E8F0");

    public IBrush StatusBadgeFgBrush => IsBridgeConnected
        ? ThemeAccentService.ResolveThemeBrush("#6DD58C", "#146C2E")
        : ThemeAccentService.ResolveThemeBrush("#C4C6D0", "#44474F");

    public PhoneLinkViewModel(
        IRemoteControlService remoteControl,
        IDriveSyncService syncService,
        IAppSettingsService settingsService,
        ILocalizationService localization)
    {
        _remoteControl = remoteControl;
        _syncService = syncService;
        _settingsService = settingsService;
        Loc = localization;

        _remoteControl.StateChanged += OnRemoteChanged;
        _remoteControl.DevicesChanged += OnRemoteChanged;
        _syncService.AccountChanged += OnSyncChanged;
        _syncService.SyncFoldersChanged += OnSyncEmptyChanged;
        _syncService.TransferUpdated += OnTransferChanged;
        _syncService.SyncBatchNotification += OnSyncBatchChanged;
        _syncService.ConnectivityChanged += OnConnectivityChanged;
        _settingsService.SettingsChanged += OnSettingsChanged;
        Loc.LanguageChanged += OnLanguageChanged;
        ThemeAccentService.ThemeChanged += OnThemeChanged;

        Refresh();
    }

    public void Refresh()
    {
        var state = _remoteControl.State;
        IsBridgeConnected = state == RemoteConnectionState.Connected;
        OnPropertyChanged(nameof(StatusDotBrush));
        OnPropertyChanged(nameof(StatusBadgeBgBrush));
        OnPropertyChanged(nameof(StatusBadgeFgBrush));

        ConnectionStatusText = state switch
        {
            RemoteConnectionState.Connected => Loc.Text("RemoteStatusConnected"),
            RemoteConnectionState.Connecting => Loc.Text("RemoteStatusConnecting"),
            RemoteConnectionState.Reconnecting => Loc.Format("RemoteStatusReconnectingFmt", _remoteControl.LastError ?? string.Empty),
            RemoteConnectionState.Error => Loc.Format("RemoteStatusErrorFmt", _remoteControl.LastError ?? string.Empty),
            _ => Loc.Text("RemoteStatusDisabled")
        };

        var configuredHost = _settingsService.Current.RemoteHostName;
        var effectiveHost = string.IsNullOrWhiteSpace(configuredHost) ? Environment.MachineName : configuredHost.Trim();
        PcIdentityText = Loc.Format("PhoneLinkPcIdentityFmt", effectiveHost);

        RefreshSummaryOnly();

        PairedDevices.Clear();
        foreach (var device in _remoteControl.PairedDevices)
        {
            var isTablet = RemotePairedDeviceItemViewModel.DetectIsTablet(device.DeviceName);
            var kindLabel = isTablet ? Loc.Text("PhoneLinkDeviceKindTablet") : Loc.Text("PhoneLinkDeviceKindPhone");
            var pairedLocal = device.PairedAtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
            var lastSeenText = device.LastSeenAtUtc.HasValue
                ? Loc.Format("PhoneLinkLastSeenFmt", Loc.FormatRelativeTimestamp(device.LastSeenAtUtc))
                : string.Empty;

            PairedDevices.Add(new PhoneDeviceCardItemViewModel(
                device.DeviceId,
                device.DeviceName,
                kindLabel,
                isTablet,
                Loc.Format("PairedDeviceMetaFmt", pairedLocal),
                lastSeenText,
                Loc.Text("RevokeDeviceButton"),
                new AsyncRelayCommand(() => RevokeDeviceAsync(device.DeviceId))));
        }

        PairedDeviceCount = PairedDevices.Count;
        _ = RefreshFolderCountAsync();
    }

    private void RefreshSummaryOnly()
    {
        var account = _syncService.CurrentAccount;
        AccountEmailSummary = account.IsConnected &&
                              !string.IsNullOrWhiteSpace(account.EmailAddress)
            ? account.EmailAddress
            : Loc.Text("NoAccountConnected");

        AccountQuotaSummary = account.IsConnected && account.Quota.LimitBytes > 0
            ? $"{FormatStorageCompact(account.Quota.UsageBytes)} / {FormatStorageCompact(account.Quota.LimitBytes)}"
            : (Loc.IsEnglish ? "Google Drive" : "Google Drive");

        FoldersLiveStateSummary = _syncService.IsSyncRunning
            ? (Loc.IsEnglish ? "Syncing now" : "Sincronizando agora")
            : (_syncService.IsOnline
                ? (Loc.IsEnglish ? "Up to date" : "Tudo atualizado")
                : (Loc.IsEnglish ? "Offline" : "Sem internet"));

        var stats = _syncService.GetTransferQueueStats();
        var recentCount = _syncService.GetTransferQueueSnapshot().Count;
        if (stats.ActiveCount > 0)
        {
            TransfersCountSummary = Loc.Format("PhoneLinkTransfersCountFmt", stats.ActiveCount);
            TransfersDetailSummary = Loc.IsEnglish
                ? $"{recentCount} in recent activity"
                : $"{recentCount} na atividade recente";
        }
        else if (recentCount > 0)
        {
            TransfersCountSummary = Loc.IsEnglish
                ? $"{recentCount} recent item(s)"
                : $"{recentCount} item(ns) recente(s)";
            TransfersDetailSummary = stats.FailedCount > 0
                ? (Loc.IsEnglish ? $"{stats.CompletedCount} done · {stats.FailedCount} failed" : $"{stats.CompletedCount} concluídas · {stats.FailedCount} com erro")
                : (Loc.IsEnglish ? "All completed" : "Tudo concluído");
        }
        else
        {
            TransfersCountSummary = Loc.Format("PhoneLinkTransfersCountFmt", 0);
            TransfersDetailSummary = Loc.IsEnglish ? "No recent activity" : "Nenhuma atividade recente";
        }
    }

    private static string FormatStorageCompact(long bytes)
    {
        if (bytes < 1024L) return $"{bytes} B";
        var kb = bytes / 1024.0;
        if (kb < 1024.0) return $"{kb:0.#} KB";
        var mb = kb / 1024.0;
        if (mb < 1024.0) return $"{mb:0.#} MB";
        var gb = mb / 1024.0;
        if (gb < 1024.0) return $"{gb:0.##} GB";
        var tb = gb / 1024.0;
        return Math.Abs(tb - Math.Round(tb)) < 0.01 ? $"{Math.Round(tb):0} TB" : $"{tb:0.##} TB";
    }

    private async Task RefreshFolderCountAsync()
    {
        try
        {
            var folders = await _syncService.GetSyncFoldersAsync();
            Dispatcher.UIThread.Post(() =>
                FoldersCountSummary = Loc.Format("PhoneLinkFoldersCountFmt", folders.Count));
        }
        catch
        {
        }
    }

    [RelayCommand]
    private void OpenPairingSettings() => OpenPairingSettingsCallback?.Invoke();

    [RelayCommand]
    private void OpenAccountsSection() => OpenAccountsCallback?.Invoke();

    [RelayCommand]
    private void OpenSyncFoldersSection() => OpenSyncFoldersCallback?.Invoke();

    [RelayCommand]
    private void OpenTransfersSection() => OpenTransfersCallback?.Invoke();

    [RelayCommand]
    private void OpenRelayInfo()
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

    [RelayCommand]
    private async Task RevokeAllDevicesAsync()
    {
        await _remoteControl.RevokeAllDevicesAsync();
        Refresh();
    }

    private async Task RevokeDeviceAsync(string deviceId)
    {
        await _remoteControl.RevokeDeviceAsync(deviceId);
        Refresh();
    }

    private void OnRemoteChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(Refresh);
    private void OnSyncChanged(object? sender, Core.Models.DriveAccount e) => Dispatcher.UIThread.Post(RefreshSummaryOnly);
    private void OnSyncEmptyChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        RefreshSummaryOnly();
        _ = RefreshFolderCountAsync();
    });
    private void OnTransferChanged(object? sender, Core.Models.TransferQueueItem e) => Dispatcher.UIThread.Post(RefreshSummaryOnly);
    private void OnSyncBatchChanged(object? sender, SyncBatchNotificationEventArgs e) => Dispatcher.UIThread.Post(RefreshSummaryOnly);
    private void OnConnectivityChanged(object? sender, bool e) => Dispatcher.UIThread.Post(RefreshSummaryOnly);
    private void OnSettingsChanged(object? sender, Core.Models.AppSettings e) => Dispatcher.UIThread.Post(Refresh);
    private void OnLanguageChanged(object? sender, string e) => Dispatcher.UIThread.Post(Refresh);
    private void OnThemeChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(Refresh);

    public void Dispose()
    {
        _remoteControl.StateChanged -= OnRemoteChanged;
        _remoteControl.DevicesChanged -= OnRemoteChanged;
        _syncService.AccountChanged -= OnSyncChanged;
        _syncService.SyncFoldersChanged -= OnSyncEmptyChanged;
        _syncService.TransferUpdated -= OnTransferChanged;
        _syncService.SyncBatchNotification -= OnSyncBatchChanged;
        _syncService.ConnectivityChanged -= OnConnectivityChanged;
        _settingsService.SettingsChanged -= OnSettingsChanged;
        Loc.LanguageChanged -= OnLanguageChanged;
        ThemeAccentService.ThemeChanged -= OnThemeChanged;
    }
}
