using System.Collections.Concurrent;
using System.Net.NetworkInformation;
using Microsoft.Extensions.Logging;
using TundraDrive.Core.Configuration;
using TundraDrive.Core.Drive;
using TundraDrive.Core.Models;
using TundraDrive.Core.Notifications;
using TundraDrive.Core.Persistence;
using TundraDrive.Core.Security;

namespace TundraDrive.Core.Sync;

public sealed partial class DriveSyncService : IDriveSyncService, IDisposable
{
    private readonly IGoogleDriveClient _driveClient;
    private readonly ISyncStateRepository _repository;
    private readonly IAppSettingsService _settingsService;
    private readonly IAuthCredentialManager _authManager;
    private readonly LocalFolderWatcherService _watcherService;
    private readonly ILogger<DriveSyncService> _logger;
    private readonly ITundraMailerClient? _mailerClient;
    private readonly Func<CancellationToken, Task<bool>>? _connectivityProbe;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _folderLocks = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _folderSyncCancellations = new();
    private readonly ConcurrentDictionary<string, TransferQueueItem> _transfers = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _transferCancellations = new();
    private readonly ConcurrentDictionary<string, byte> _pendingInitialSyncFolders = new();
    private readonly object _suppressionLock = new();
    private readonly Dictionary<string, int> _suppressedWatcherCounts = new(StringComparer.Ordinal);
    private readonly object _downloadPathLock = new();
    private readonly HashSet<string> _reservedDownloadPaths = new(StringComparer.Ordinal);
    private readonly object _syncBatchLock = new();
    private readonly SemaphoreSlim _conflictPromptGate = new(1, 1);
    private SyncConflictResolutionChoice? _batchStickyConflictChoice;
    private readonly TransferBandwidthLimiter _bandwidthLimiter = new();

    private PeriodicTimer? _periodicTimer;
    private CancellationTokenSource? _lifecycleCts;
    private int _activeSyncCount;
    private int _batchActiveOwners;
    private bool _batchStartNotified;
    private bool _batchExplicitTrigger;
    private bool _batchMultipleFolders;
    private int _batchChangesCount;
    private int _batchErrorCount;
    private int _batchConflictCount;
    private int _batchFoldersCompleted;
    private bool _batchHasInitialSync;
    private string? _batchTargetPath;
    private string? _batchPrimaryFolderName;
    private string? _batchAccountId;
    private string? _batchAccountEmail;
    private int _prunedCompletedCount;
    private int _prunedFailedCount;
    private int _prunedCancelledCount;
    private int _isOnlineFlag = 1;
    private int _probeInFlight;
    private static readonly HttpClient ConnectivityProbeClient = new()
    {
        Timeout = TimeSpan.FromSeconds(3)
    };

    public DriveSyncService(
        IGoogleDriveClient driveClient,
        ISyncStateRepository repository,
        IAppSettingsService settingsService,
        IAuthCredentialManager authManager,
        LocalFolderWatcherService watcherService,
        ILogger<DriveSyncService> logger,
        ITundraMailerClient? mailerClient = null,
        Func<CancellationToken, Task<bool>>? connectivityProbe = null)
    {
        _driveClient = driveClient;
        _repository = repository;
        _settingsService = settingsService;
        _authManager = authManager;
        _watcherService = watcherService;
        _logger = logger;
        _mailerClient = mailerClient;
        _connectivityProbe = connectivityProbe;

        _isOnlineFlag = connectivityProbe is not null || NetworkInterface.GetIsNetworkAvailable() ? 1 : 0;
        _watcherService.FolderChangeDetected += OnLocalFolderChangedAsync;
        _settingsService.SettingsChanged += OnSettingsChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
    }

    public DriveAccount CurrentAccount { get; private set; } = new() { IsConnected = false };
    public IReadOnlyList<DriveAccount> SavedAccounts { get; private set; } = [];
    public bool IsSyncRunning => Volatile.Read(ref _activeSyncCount) > 0;
    public bool IsOnline => Volatile.Read(ref _isOnlineFlag) == 1;

    public event EventHandler<DriveAccount>? AccountChanged;
    public event EventHandler? AccountsListChanged;
    public event EventHandler? SyncFoldersChanged;
    public event EventHandler<TransferQueueItem>? TransferUpdated;
    public event EventHandler<SyncActivityLog>? ActivityLogged;
    public event EventHandler<bool>? ConnectivityChanged;
    public event EventHandler<SyncBatchNotificationEventArgs>? SyncBatchNotification;
    public Func<SyncConflictRequest, CancellationToken, Task<SyncConflictDecision>>? ConflictResolver { get; set; }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _settingsService.LoadAsync(cancellationToken);
        await ProbeConnectivityAsync(cancellationToken);

        SavedAccounts = await _repository.GetAllAccountsAsync(cancellationToken);
        foreach (var savedAcc in SavedAccounts.Where(a => a.IsConnected))
        {
            await _authManager.OrganizeAccountDirectoryAsync(savedAcc.Id, savedAcc.EmailAddress, savedAcc.DisplayName, cancellationToken);
        }

        var targetAccountId = string.IsNullOrWhiteSpace(_settingsService.Current.ActiveAccountId)
            ? "default"
            : _settingsService.Current.ActiveAccountId;

        var candidateIds = new List<string> { targetAccountId };
        foreach (var saved in SavedAccounts)
        {
            if (!candidateIds.Contains(saved.Id, StringComparer.Ordinal))
            {
                candidateIds.Add(saved.Id);
            }
        }

        DriveAccount? restored = null;
        foreach (var candidateId in candidateIds)
        {
            restored = await _driveClient.TryRestoreSessionAsync(candidateId, cancellationToken);
            if (restored is not null)
            {
                break;
            }
        }

        if (restored is not null)
        {
            var cached = SavedAccounts.FirstOrDefault(a =>
                string.Equals(a.Id, restored.Id, StringComparison.Ordinal));
            if (cached is not null && string.IsNullOrWhiteSpace(restored.EmailAddress))
            {
                restored.DisplayName = string.IsNullOrWhiteSpace(cached.DisplayName)
                    ? restored.DisplayName
                    : cached.DisplayName;
                restored.EmailAddress = cached.EmailAddress;
                restored.PhotoUrl = cached.PhotoUrl;
                restored.Quota = cached.Quota;
            }

            CurrentAccount = restored;
            await _authManager.OrganizeAccountDirectoryAsync(restored.Id, restored.EmailAddress, restored.DisplayName, cancellationToken);
            await _repository.UpsertAccountAsync(restored, cancellationToken);
            await PersistActiveAccountIdAsync(restored.Id, cancellationToken);
            SavedAccounts = await _repository.GetAllAccountsAsync(cancellationToken);

            var folders = await RestoreAndSyncAccountFoldersAsync(restored, cancellationToken);
            foreach (var folder in folders)
            {
                if (folder.State == FolderSyncState.Syncing)
                {
                    folder.State = folder.IsPaused ? FolderSyncState.Paused : FolderSyncState.Idle;
                    await _repository.UpsertSyncFolderAsync(folder, cancellationToken);
                }
            }

            _watcherService.UpdateWatchers(folders);
            AccountsListChanged?.Invoke(this, EventArgs.Empty);
            AccountChanged?.Invoke(this, restored);
            SyncFoldersChanged?.Invoke(this, EventArgs.Empty);

            await LogAsync(ActivitySeverity.Success, "AuthRestore",
                $"Sessão restaurada para {restored.EmailAddress}.", null, null, cancellationToken);
        }
        else
        {
            if (SavedAccounts.Count > 0)
            {
                foreach (var saved in SavedAccounts)
                {
                    saved.IsConnected = false;
                }
            }

            CurrentAccount = new DriveAccount { Id = targetAccountId, IsConnected = false };
            _watcherService.UpdateWatchers([]);
            AccountsListChanged?.Invoke(this, EventArgs.Empty);
            AccountChanged?.Invoke(this, CurrentAccount);
            SyncFoldersChanged?.Invoke(this, EventArgs.Empty);
        }

        StartBackgroundTimer();
    }

    public async Task<DriveAccount> ConnectAccountAsync(
        bool addNewAccount = false,
        string? customCredentialsJsonPath = null,
        CancellationToken cancellationToken = default)
    {
        var existingAccounts = await _repository.GetAllAccountsAsync(cancellationToken);
        var candidateKey = !addNewAccount && existingAccounts.Count == 0 && !await _authManager.HasStoredTokenAsync("default")
            ? "default"
            : $"acc_{Guid.NewGuid():N}"[..16];

        var hasCustomJson = !string.IsNullOrWhiteSpace(customCredentialsJsonPath);
        if (hasCustomJson)
        {
            await _authManager.ImportCredentialsFileAsync(customCredentialsJsonPath!, candidateKey, cancellationToken: cancellationToken);
        }

        DriveAccount account;
        try
        {
            account = await _driveClient.ConnectInteractiveAsync(candidateKey, cancellationToken);
        }
        catch
        {
            if (hasCustomJson)
            {
                _authManager.DeleteAccountCredentialsFile(candidateKey);
            }
            throw;
        }

        var duplicate = existingAccounts.FirstOrDefault(a =>
            !string.Equals(a.Id, candidateKey, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(a.EmailAddress) &&
            string.Equals(a.EmailAddress, account.EmailAddress, StringComparison.OrdinalIgnoreCase));

        if (duplicate is not null)
        {
            if (hasCustomJson)
            {
                await _authManager.CopyCredentialsAsync(candidateKey, duplicate.Id, account.EmailAddress, cancellationToken);
                _authManager.DeleteAccountCredentialsFile(candidateKey);
            }
            await _authManager.CopyTokenAsync(candidateKey, duplicate.Id, cancellationToken);
            await _authManager.DeleteLocalTokenAsync(candidateKey, cancellationToken);
            account.Id = duplicate.Id;
            await _driveClient.SwitchSessionAsync(duplicate.Id, cancellationToken);
        }

        await _authManager.OrganizeAccountDirectoryAsync(account.Id, account.EmailAddress, account.DisplayName, cancellationToken);

        CancelAllActiveOperations();
        ResetTransferQueueForAccountSwitch();

        CurrentAccount = account;
        await _repository.UpsertAccountAsync(account, cancellationToken);
        await PersistActiveAccountIdAsync(account.Id, cancellationToken);
        SavedAccounts = await _repository.GetAllAccountsAsync(cancellationToken);

        var folders = await RestoreAndSyncAccountFoldersAsync(account, cancellationToken);
        _watcherService.UpdateWatchers(folders);

        AccountsListChanged?.Invoke(this, EventArgs.Empty);
        AccountChanged?.Invoke(this, account);
        SyncFoldersChanged?.Invoke(this, EventArgs.Empty);

        await LogAsync(ActivitySeverity.Success, "AccountConnect",
            $"Conta Google conectada: {account.EmailAddress}.", null, null, cancellationToken);

        if (_settingsService.Current.GmailAccountAlertsEnabled &&
            !string.IsNullOrWhiteSpace(account.EmailAddress))
        {
            _ = TrySendLifecycleEmailAsync(account.EmailAddress, account.DisplayName, isConnected: true);
        }

        if (folders.Any(f => !f.IsPaused))
        {
            _ = Task.Run(() => TriggerSyncAllAsync(), CancellationToken.None);
        }
        return account;
    }

    public async Task<DriveAccount> ReconnectAccountAsync(
        string accountId,
        string? customCredentialsJsonPath = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(accountId))
        {
            return await ConnectAccountAsync(addNewAccount: false, customCredentialsJsonPath, cancellationToken);
        }

        var existing = (await _repository.GetAllAccountsAsync(cancellationToken))
            .FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
        var knownEmail = existing?.EmailAddress;

        if (!string.IsNullOrWhiteSpace(customCredentialsJsonPath))
        {
            await _authManager.ImportCredentialsFileAsync(customCredentialsJsonPath, accountId, knownEmail, cancellationToken);
        }

        await _authManager.DeleteLocalTokenAsync(accountId, cancellationToken);
        var account = await _driveClient.ConnectInteractiveAsync(accountId, cancellationToken);
        account.Id = accountId;

        await _authManager.OrganizeAccountDirectoryAsync(account.Id, account.EmailAddress, account.DisplayName, cancellationToken);
        CancelAllActiveOperations();
        ResetTransferQueueForAccountSwitch();

        CurrentAccount = account;
        await _repository.UpsertAccountAsync(account, cancellationToken);
        await PersistActiveAccountIdAsync(account.Id, cancellationToken);
        SavedAccounts = await _repository.GetAllAccountsAsync(cancellationToken);

        var folders = await RestoreAndSyncAccountFoldersAsync(account, cancellationToken);
        _watcherService.UpdateWatchers(folders);

        AccountsListChanged?.Invoke(this, EventArgs.Empty);
        AccountChanged?.Invoke(this, account);
        SyncFoldersChanged?.Invoke(this, EventArgs.Empty);

        await LogAsync(ActivitySeverity.Success, "AccountConnect",
            $"Conta Google reconectada: {account.EmailAddress}.", null, null, cancellationToken);

        if (_settingsService.Current.GmailAccountAlertsEnabled &&
            !string.IsNullOrWhiteSpace(account.EmailAddress))
        {
            _ = TrySendLifecycleEmailAsync(account.EmailAddress, account.DisplayName, isConnected: true);
        }

        if (folders.Any(f => !f.IsPaused))
        {
            _ = Task.Run(() => TriggerSyncAllAsync(), CancellationToken.None);
        }

        return account;
    }

    public async Task<DriveAccount?> SwitchAccountAsync(
        string accountId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(accountId))
        {
            return null;
        }

        if (_driveClient.IsConnected && string.Equals(CurrentAccount.Id, accountId, StringComparison.Ordinal))
        {
            return await RefreshAccountInfoAsync(cancellationToken);
        }

        CancelAllActiveOperations();
        ResetTransferQueueForAccountSwitch();
        _watcherService.UpdateWatchers([]);

        var restored = await _driveClient.SwitchSessionAsync(accountId, cancellationToken)
            ?? await _driveClient.ConnectInteractiveAsync(accountId, cancellationToken);

        CurrentAccount = restored;
        await _authManager.OrganizeAccountDirectoryAsync(restored.Id, restored.EmailAddress, restored.DisplayName, cancellationToken);
        await _repository.UpsertAccountAsync(restored, cancellationToken);
        await PersistActiveAccountIdAsync(restored.Id, cancellationToken);
        SavedAccounts = await _repository.GetAllAccountsAsync(cancellationToken);

        var folders = await RestoreAndSyncAccountFoldersAsync(restored, cancellationToken);
        _watcherService.UpdateWatchers(folders);

        AccountsListChanged?.Invoke(this, EventArgs.Empty);
        AccountChanged?.Invoke(this, restored);
        SyncFoldersChanged?.Invoke(this, EventArgs.Empty);

        await LogAsync(ActivitySeverity.Success, "AccountSwitch",
            $"Conta ativa alternada para {restored.EmailAddress}.", null, null, cancellationToken);

        return restored;
    }

    public async Task DisconnectAccountAsync(
        string? accountId = null,
        bool deleteFolderConfiguration = false,
        CancellationToken cancellationToken = default)
    {
        var targetId = string.IsNullOrWhiteSpace(accountId) ? CurrentAccount.Id : accountId;
        var isDisconnectingActive = string.Equals(targetId, CurrentAccount.Id, StringComparison.Ordinal);
        var savedList = await _repository.GetAllAccountsAsync(cancellationToken);
        var targetAccount = savedList.FirstOrDefault(a => string.Equals(a.Id, targetId, StringComparison.Ordinal));
        var disconnectedEmail = targetAccount?.EmailAddress ?? (isDisconnectingActive ? CurrentAccount.EmailAddress : string.Empty);

        if (isDisconnectingActive)
        {
            CancelAllActiveOperations();
            _watcherService.UpdateWatchers([]);
        }

        if (_settingsService.Current.GmailAccountAlertsEnabled &&
            !string.IsNullOrWhiteSpace(disconnectedEmail))
        {
            var disconnectedName = targetAccount?.DisplayName ?? (isDisconnectingActive ? CurrentAccount.DisplayName : disconnectedEmail);
            await TrySendLifecycleEmailAsync(disconnectedEmail, disconnectedName, isConnected: false, cancellationToken);
        }

        await _driveClient.DisconnectAsync(targetId, cancellationToken);
        await _authManager.RevokeAndClearAsync(targetId, disconnectedEmail, purgeFolderConfig: deleteFolderConfiguration, cancellationToken);
        if (deleteFolderConfiguration)
        {
            var accountFolders = await _repository.GetSyncFoldersByAccountAsync(targetId, cancellationToken);
            foreach (var af in accountFolders)
            {
                if (_folderSyncCancellations.TryGetValue(af.Id, out var folderCts))
                {
                    folderCts.Cancel();
                }

                var folderLock = _folderLocks.GetOrAdd(af.Id, _ => new SemaphoreSlim(1, 1));
                await folderLock.WaitAsync(cancellationToken);
                folderLock.Release();
            }

            await _repository.DeleteSyncFoldersByAccountAsync(targetId, disconnectedEmail, cancellationToken);
        }
        await _repository.DeleteAccountAsync(targetId, cancellationToken);

        SavedAccounts = await _repository.GetAllAccountsAsync(cancellationToken);

        if (isDisconnectingActive)
        {
            DriveAccount? fallbackAccount = null;
            foreach (var candidate in SavedAccounts)
            {
                if (candidate.IsConnected && await _authManager.HasStoredTokenAsync(candidate.Id))
                {
                    fallbackAccount = await _driveClient.TryRestoreSessionAsync(candidate.Id, cancellationToken);
                    if (fallbackAccount is not null)
                    {
                        break;
                    }
                }
            }

            if (fallbackAccount is not null)
            {
                CurrentAccount = fallbackAccount;
                await _authManager.OrganizeAccountDirectoryAsync(fallbackAccount.Id, fallbackAccount.EmailAddress, fallbackAccount.DisplayName, cancellationToken);
                await _repository.UpsertAccountAsync(fallbackAccount, cancellationToken);
                await PersistActiveAccountIdAsync(fallbackAccount.Id, cancellationToken);
                var fallbackFolders = await _repository.GetSyncFoldersByAccountAsync(fallbackAccount.Id, cancellationToken);
                _watcherService.UpdateWatchers(fallbackFolders);
            }
            else
            {
                CurrentAccount = new DriveAccount
                {
                    Id = "default",
                    IsConnected = false
                };
                await PersistActiveAccountIdAsync("default", cancellationToken);
            }
        }

        SavedAccounts = await _repository.GetAllAccountsAsync(cancellationToken);
        AccountsListChanged?.Invoke(this, EventArgs.Empty);
        if (isDisconnectingActive)
        {
            AccountChanged?.Invoke(this, CurrentAccount);
            SyncFoldersChanged?.Invoke(this, EventArgs.Empty);
        }

        await LogAsync(ActivitySeverity.Info, "AccountDisconnect",
            string.IsNullOrWhiteSpace(disconnectedEmail)
                ? "Conta Google desconectada e tokens locais removidos."
                : $"Conta Google desconectada ({disconnectedEmail}) e tokens locais removidos.",
            null, null, cancellationToken);
    }

    public async Task RevokeAllAccountsAndCredentialsAsync(CancellationToken cancellationToken = default)
    {
        CancelAllActiveOperations();
        ResetTransferQueueForAccountSwitch();
        _watcherService.UpdateWatchers([]);

        var accounts = await _repository.GetAllAccountsAsync(cancellationToken);
        foreach (var account in accounts)
        {
            await _driveClient.DisconnectAsync(account.Id, cancellationToken);
            await _repository.DeleteAccountAsync(account.Id, cancellationToken);
        }

        if (_driveClient.IsConnected)
        {
            await _driveClient.DisconnectAsync(null, cancellationToken);
        }

        await _authManager.ClearAllLocalTokensAsync(cancellationToken);
        _authManager.DeleteCredentialsFile();

        CurrentAccount = new DriveAccount
        {
            Id = "default",
            IsConnected = false
        };
        await PersistActiveAccountIdAsync("default", cancellationToken);
        SavedAccounts = [];

        AccountsListChanged?.Invoke(this, EventArgs.Empty);
        AccountChanged?.Invoke(this, CurrentAccount);
        SyncFoldersChanged?.Invoke(this, EventArgs.Empty);

        await LogAsync(ActivitySeverity.Warning, "CredentialsRevoked",
            "Arquivo credentials.json e todos os dados/tokens de conta foram revogados.",
            null, _authManager.CredentialsFilePath, cancellationToken);
    }

    public async Task RevokeCredentialsFileAsync(CancellationToken cancellationToken = default)
    {
        _authManager.DeleteCredentialsFile();
        AccountsListChanged?.Invoke(this, EventArgs.Empty);

        await LogAsync(ActivitySeverity.Warning, "CredentialsJsonRevoked",
            "Arquivo credentials.json removido individualmente (contas conectadas preservadas).",
            null, _authManager.CredentialsFilePath, cancellationToken);
    }

    public async Task<DriveAccount?> RefreshAccountInfoAsync(CancellationToken cancellationToken = default)
    {
        if (!_driveClient.IsConnected)
        {
            return null;
        }

        var updated = await _driveClient.GetAccountInfoAsync(cancellationToken);
        CurrentAccount = updated;
        await _repository.UpsertAccountAsync(updated, cancellationToken);
        SavedAccounts = await _repository.GetAllAccountsAsync(cancellationToken);
        AccountsListChanged?.Invoke(this, EventArgs.Empty);
        AccountChanged?.Invoke(this, updated);
        return updated;
    }

    public Task<IReadOnlyList<LocalSyncFolder>> GetSyncFoldersAsync(CancellationToken cancellationToken = default) =>
        _driveClient.IsConnected
            ? _repository.GetSyncFoldersByAccountAsync(CurrentAccount.Id, cancellationToken)
            : Task.FromResult<IReadOnlyList<LocalSyncFolder>>([]);

    private void CancelAllActiveOperations()
    {
        foreach (var cts in _folderSyncCancellations.Values)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
            }
        }

        foreach (var cts in _transferCancellations.Values)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
            }
        }
    }

    private void ResetTransferQueueForAccountSwitch()
    {
        _transfers.Clear();
        Interlocked.Exchange(ref _prunedCompletedCount, 0);
        Interlocked.Exchange(ref _prunedFailedCount, 0);
        Interlocked.Exchange(ref _prunedCancelledCount, 0);
    }

    private TransferQueueItem CreateTransferItem(
        string syncFolderId,
        string fileName,
        string relativePath,
        string localPath,
        string? remoteFileId,
        TransferDirection direction,
        long totalBytes)
    {
        var item = new TransferQueueItem
        {
            SyncFolderId = syncFolderId,
            FileName = fileName,
            RelativePath = relativePath,
            LocalPath = localPath,
            RemoteFileId = remoteFileId,
            Direction = direction,
            Status = TransferStatus.Queued,
            TotalBytes = totalBytes,
            TransferredBytes = 0,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };
        _transfers[item.Id] = item;
        PruneOldCompletedTransfers();
        PublishTransfer(item);
        return item;
    }

    private void PruneOldCompletedTransfers()
    {
        const int maxRetained = 2000;
        if (_transfers.Count <= maxRetained)
        {
            return;
        }

        var overflow = _transfers.Count - maxRetained;
        var candidates = _transfers.Values
            .Where(t => t.Status is TransferStatus.Completed or TransferStatus.Cancelled or TransferStatus.Failed)
            .OrderBy(t => t.CreatedAtUtc)
            .Take(overflow)
            .ToList();

        foreach (var item in candidates)
        {
            if (_transfers.TryRemove(item.Id, out var removed))
            {
                switch (removed.Status)
                {
                    case TransferStatus.Completed:
                        Interlocked.Increment(ref _prunedCompletedCount);
                        break;
                    case TransferStatus.Failed:
                        Interlocked.Increment(ref _prunedFailedCount);
                        break;
                    case TransferStatus.Cancelled:
                        Interlocked.Increment(ref _prunedCancelledCount);
                        break;
                }
            }
        }
    }

    private async Task TrySendLifecycleEmailAsync(
        string recipientEmail,
        string? recipientName,
        bool isConnected,
        CancellationToken cancellationToken = default)
    {
        if (_mailerClient is null)
        {
            return;
        }

        try
        {
            var language = _settingsService.Current.Language;
            var actionText = isConnected ? "boas-vindas (conectada)" : "revogação (desconectada)";
            var sent = await _mailerClient.TrySendLifecycleEmailAsync(
                recipientEmail,
                recipientName,
                isConnected,
                language,
                cancellationToken);

            if (sent)
            {
                await LogAsync(ActivitySeverity.Info, "GmailAlertSent",
                    $"E-mail oficial ({AppsScriptMailerClient.OfficialSenderEmail}) enviado para {recipientEmail} ({actionText}).",
                    null, recipientEmail, CancellationToken.None);
            }
            else
            {
                await LogAsync(ActivitySeverity.Info, "GmailAlertSkipped",
                    $"E-mail automático não enviado para {recipientEmail} (URL do Web App TundraLab não configurada ou sem rede).",
                    null, recipientEmail, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "TundraLab lifecycle email did not complete for '{Email}'.", recipientEmail);
        }
    }

    private void PublishTransfer(TransferQueueItem item)
    {
        if (item.Status is TransferStatus.Queued or TransferStatus.InProgress &&
            !string.IsNullOrWhiteSpace(item.SyncFolderId) &&
            item.SyncFolderId is not ("api-upload" or "manual-download"))
        {
            NotifyBatchWorkStartedIfNeeded(targetPath: Path.GetDirectoryName(item.LocalPath));
        }

        TransferUpdated?.Invoke(this, CloneTransfer(item));
    }

    private void BeginSyncBatchParticipant(bool explicitTrigger, string? folderName, string? targetPath)
    {
        SyncBatchNotificationEventArgs? startArgs = null;
        var currentAccount = CurrentAccount;
        lock (_syncBatchLock)
        {
            var isFirstOwner = _batchActiveOwners == 0;
            _batchActiveOwners++;

            if (isFirstOwner)
            {
                _batchStickyConflictChoice = null;
                _batchMultipleFolders = folderName is null;
                _batchPrimaryFolderName = folderName;
                _batchTargetPath = targetPath;
                _batchAccountId = currentAccount.Id;
                _batchAccountEmail = currentAccount.EmailAddress;
            }
            else if (!_batchMultipleFolders)
            {
                if (folderName is null ||
                    (!string.IsNullOrWhiteSpace(_batchPrimaryFolderName) &&
                     !string.Equals(_batchPrimaryFolderName, folderName, StringComparison.Ordinal)))
                {
                    _batchMultipleFolders = true;
                    _batchPrimaryFolderName = null;
                }
                else if (string.IsNullOrWhiteSpace(_batchPrimaryFolderName) && !string.IsNullOrWhiteSpace(folderName))
                {
                    _batchPrimaryFolderName = folderName;
                }

                _batchTargetPath ??= targetPath;
            }

            if (explicitTrigger)
            {
                _batchExplicitTrigger = true;
            }

            if (_batchExplicitTrigger && !_batchStartNotified &&
                string.Equals(_batchAccountId, CurrentAccount.Id, StringComparison.Ordinal))
            {
                _batchStartNotified = true;
                startArgs = new SyncBatchNotificationEventArgs(
                    IsStart: true,
                    TotalChanges: 0,
                    ErrorCount: 0,
                    ConflictCount: 0,
                    FoldersCompleted: 0,
                    IsInitialSync: false,
                    TargetPath: _batchTargetPath,
                    PrimaryFolderName: _batchMultipleFolders ? null : _batchPrimaryFolderName,
                    AccountId: _batchAccountId,
                    AccountEmail: _batchAccountEmail);
            }
        }

        if (startArgs is not null)
        {
            SyncBatchNotification?.Invoke(this, startArgs);
        }
    }

    private void NotifyBatchWorkStartedIfNeeded(string? folderName = null, string? targetPath = null)
    {
        SyncBatchNotificationEventArgs? startArgs = null;
        lock (_syncBatchLock)
        {
            if (_batchActiveOwners <= 0 || _batchStartNotified ||
                !string.Equals(_batchAccountId, CurrentAccount.Id, StringComparison.Ordinal))
            {
                return;
            }

            _batchStartNotified = true;
            _batchTargetPath ??= targetPath;
            if (!_batchMultipleFolders && string.IsNullOrWhiteSpace(_batchPrimaryFolderName) && !string.IsNullOrWhiteSpace(folderName))
            {
                _batchPrimaryFolderName = folderName;
            }

            startArgs = new SyncBatchNotificationEventArgs(
                IsStart: true,
                TotalChanges: 0,
                ErrorCount: 0,
                ConflictCount: 0,
                FoldersCompleted: 0,
                IsInitialSync: false,
                TargetPath: _batchTargetPath,
                PrimaryFolderName: _batchMultipleFolders ? null : _batchPrimaryFolderName,
                AccountId: _batchAccountId,
                AccountEmail: _batchAccountEmail);
        }

        SyncBatchNotification?.Invoke(this, startArgs);
    }

    private void RecordBatchFolderCompleted(int changesCount, bool isInitialSync, string? targetPath)
    {
        lock (_syncBatchLock)
        {
            _batchChangesCount += Math.Max(0, changesCount);
            _batchFoldersCompleted++;
            if (isInitialSync)
            {
                _batchHasInitialSync = true;
            }

            _batchTargetPath ??= targetPath;
        }
    }

    private void RecordBatchError(string? targetPath)
    {
        lock (_syncBatchLock)
        {
            _batchErrorCount++;
            _batchTargetPath ??= targetPath;
        }
    }

    private void RecordBatchConflict()
    {
        lock (_syncBatchLock)
        {
            _batchConflictCount++;
        }
    }

    private void EndSyncBatchParticipant()
    {
        SyncBatchNotificationEventArgs? endArgs = null;
        lock (_syncBatchLock)
        {
            _batchActiveOwners = Math.Max(0, _batchActiveOwners - 1);
            if (_batchActiveOwners > 0)
            {
                return;
            }

            var startNotified = _batchStartNotified;
            var totalChanges = _batchChangesCount;
            var errorCount = _batchErrorCount;
            var conflictCount = _batchConflictCount;
            var foldersCompleted = _batchFoldersCompleted;
            var hasInitialSync = _batchHasInitialSync;
            var targetPath = _batchTargetPath;
            var primaryFolderName = _batchMultipleFolders ? null : _batchPrimaryFolderName;
            var batchAccountId = _batchAccountId;
            var batchAccountEmail = _batchAccountEmail;

            _batchStartNotified = false;
            _batchExplicitTrigger = false;
            _batchMultipleFolders = false;
            _batchChangesCount = 0;
            _batchErrorCount = 0;
            _batchConflictCount = 0;
            _batchFoldersCompleted = 0;
            _batchHasInitialSync = false;
            _batchTargetPath = null;
            _batchPrimaryFolderName = null;
            _batchAccountId = null;
            _batchAccountEmail = null;
            _batchStickyConflictChoice = null;

            if ((startNotified || totalChanges > 0 || errorCount > 0 || hasInitialSync) &&
                string.Equals(batchAccountId, CurrentAccount.Id, StringComparison.Ordinal))
            {
                endArgs = new SyncBatchNotificationEventArgs(
                    IsStart: false,
                    TotalChanges: totalChanges,
                    ErrorCount: errorCount,
                    ConflictCount: conflictCount,
                    FoldersCompleted: foldersCompleted,
                    IsInitialSync: hasInitialSync,
                    TargetPath: targetPath,
                    PrimaryFolderName: primaryFolderName,
                    AccountId: batchAccountId,
                    AccountEmail: batchAccountEmail);
            }
        }

        if (endArgs is not null)
        {
            SyncBatchNotification?.Invoke(this, endArgs);
        }
    }

    private static TransferQueueItem CloneTransfer(TransferQueueItem item) => new()
    {
        Id = item.Id,
        SyncFolderId = item.SyncFolderId,
        FileName = item.FileName,
        RelativePath = item.RelativePath,
        LocalPath = item.LocalPath,
        RemoteFileId = item.RemoteFileId,
        Direction = item.Direction,
        Status = item.Status,
        TotalBytes = item.TotalBytes,
        TransferredBytes = item.TransferredBytes,
        ErrorMessage = item.ErrorMessage,
        CreatedAtUtc = item.CreatedAtUtc,
        CompletedAtUtc = item.CompletedAtUtc
    };

    private async Task LogAsync(
        ActivitySeverity severity,
        string action,
        string message,
        string? syncFolderId,
        string? targetPath,
        CancellationToken cancellationToken)
    {
        var log = new SyncActivityLog
        {
            SyncFolderId = syncFolderId,
            Severity = severity,
            Action = action,
            Message = message,
            TargetPath = targetPath,
            CreatedAtUtc = DateTimeOffset.UtcNow
        };

        try
        {
            log.Id = await _repository.AddActivityLogAsync(log, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist activity log.");
        }

        ActivityLogged?.Invoke(this, log);
    }

    private void SuppressWatcherForFolder(string folderId)
    {
        lock (_suppressionLock)
        {
            _suppressedWatcherCounts.TryGetValue(folderId, out var count);
            _suppressedWatcherCounts[folderId] = count + 1;
        }
    }

    private void ReleaseWatcherSuppressionDelayed(string folderId)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(1800);
            lock (_suppressionLock)
            {
                if (!_suppressedWatcherCounts.TryGetValue(folderId, out var count))
                {
                    return;
                }

                if (count <= 1)
                {
                    _suppressedWatcherCounts.Remove(folderId);
                }
                else
                {
                    _suppressedWatcherCounts[folderId] = count - 1;
                }
            }
        });
    }

    private async Task OnLocalFolderChangedAsync(string folderId)
    {
        lock (_suppressionLock)
        {
            if (_suppressedWatcherCounts.TryGetValue(folderId, out var count) && count > 0)
            {
                return;
            }
        }

        MarkFolderDirtyLocally(folderId);
        await TriggerFolderSyncInternalAsync(folderId, explicitTrigger: false, CancellationToken.None);
    }

    private void OnSettingsChanged(object? sender, AppSettings settings)
    {
        _ = Task.Run(async () =>
        {
            var folders = await GetSyncFoldersAsync();
            _watcherService.UpdateWatchers(folders);
            StartBackgroundTimer();
        });
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (!e.IsAvailable)
        {
            UpdateOnlineState(false);
        }

        _ = Task.Run(() => ProbeConnectivityAsync());
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(700);
            await ProbeConnectivityAsync();
        });
    }

    public void ReportNetworkFailure()
    {
        _ = Task.Run(() => ProbeConnectivityAsync());
    }

    public async Task<bool> ProbeConnectivityAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _probeInFlight, 1) == 1)
        {
            return IsOnline;
        }

        try
        {
            if (_connectivityProbe is not null)
            {
                var customReachable = await _connectivityProbe(cancellationToken);
                UpdateOnlineState(customReachable);
                return customReachable;
            }

            if (!NetworkInterface.GetIsNetworkAvailable())
            {
                UpdateOnlineState(false);
                return false;
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            using var req = new HttpRequestMessage(HttpMethod.Head, "https://www.googleapis.com/generate_204");
            using var resp = await ConnectivityProbeClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            var reachable = (int)resp.StatusCode is >= 200 and < 500;
            UpdateOnlineState(reachable);
            return reachable;
        }
        catch
        {
            UpdateOnlineState(false);
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _probeInFlight, 0);
        }
    }

    private void UpdateOnlineState(bool nextOnline)
    {
        var prev = Interlocked.Exchange(ref _isOnlineFlag, nextOnline ? 1 : 0) == 1;
        if (prev == nextOnline)
        {
            return;
        }

        if (!nextOnline)
        {
            CancelAllActiveOperations();
        }
        else if (_driveClient.IsConnected)
        {
            _ = Task.Run(() => RefreshAccountInfoAsync());
        }

        ConnectivityChanged?.Invoke(this, nextOnline);
    }

    private void StartBackgroundTimer()
    {
        _lifecycleCts?.Cancel();
        _lifecycleCts?.Dispose();
        _periodicTimer?.Dispose();

        _lifecycleCts = new CancellationTokenSource();
        var token = _lifecycleCts.Token;
        var intervalSeconds = Math.Max(30, _settingsService.Current.SyncIntervalSeconds);
        _periodicTimer = new PeriodicTimer(TimeSpan.FromSeconds(intervalSeconds));

        _ = Task.Run(async () =>
        {
            try
            {
                while (await _periodicTimer.WaitForNextTickAsync(token))
                {
                    if (_driveClient.IsConnected && IsOnline)
                    {
                        await TriggerSyncAllInternalAsync(explicitTrigger: false, token);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, CancellationToken.None);
    }

    public void Dispose()
    {
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        _watcherService.FolderChangeDetected -= OnLocalFolderChangedAsync;
        _settingsService.SettingsChanged -= OnSettingsChanged;
        _lifecycleCts?.Cancel();
        _lifecycleCts?.Dispose();
        _periodicTimer?.Dispose();
        _conflictPromptGate.Dispose();

        foreach (var lck in _folderLocks.Values)
        {
            lck.Dispose();
        }
    }

    private sealed record RemoteTreeSnapshot(
        Dictionary<string, RemoteDriveNode> FoldersByRelativePath,
        Dictionary<string, RemoteDriveNode> FilesByRelativePath);
}

internal static class DriveAccountExtensions
{
    public static DriveAccount WithDisconnectedFallback(this DriveAccount account) => new()
    {
        Id = account.Id,
        DisplayName = account.DisplayName,
        EmailAddress = account.EmailAddress,
        PhotoUrl = account.PhotoUrl,
        IsConnected = false,
        ConnectedAtUtc = account.ConnectedAtUtc,
        Quota = account.Quota
    };
}
