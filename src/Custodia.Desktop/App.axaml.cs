using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Microsoft.Extensions.DependencyInjection;
using TundraDrive.Api;
using TundraDrive.Core.Configuration;
using TundraDrive.Core.Integration;
using TundraDrive.Core.Remote;
using TundraDrive.Core.Sync;
using TundraDrive.Core.Updates;
using TundraDrive.Core.VirtualDrive;
using TundraDrive.Desktop.Localization;
using TundraDrive.Desktop.Services;
using TundraDrive.Desktop.ViewModels;
using TundraDrive.Desktop.Views;

namespace TundraDrive.Desktop;

public partial class App : Application
{
    public IServiceProvider? Services { get; set; }
    public SingleInstanceGuard? SingleInstance { get; set; }
    public FileManagerActionRequest? PendingShellAction { get; set; }

    private TrayIcon? _trayIcon;
    private TrayIconAnimator? _trayIconAnimator;
    private EventHandler<string>? _trayLanguageChangedHandler;
    private EventHandler? _traySummaryChangedHandler;
    private bool _isExplicitExit;
    private int _trayRecoveryInProgress;
    private int _shutdownRequested;
    private readonly CancellationTokenSource _appLifetimeCts = new();

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && Services is not null)
        {
            var isInstallerMode = desktop.Args?.Any(a =>
                string.Equals(a, "--installer", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--install", StringComparison.OrdinalIgnoreCase)) == true;

            if (isInstallerMode)
            {
                var loc = Services.GetRequiredService<ILocalizationService>();
                var updater = Services.GetRequiredService<IAppUpdateService>();
                var appSettings = Services.GetRequiredService<IAppSettingsService>();
                loc.SetLanguage(appSettings.Current.Language);
                ThemeAccentService.ApplyTheme(appSettings.Current.UiTheme, appSettings.Current.UiAccent);

                var installerVm = new InstallerViewModel(updater, loc);
                var installerWindow = new InstallerWindow { DataContext = installerVm };
                installerVm.OpenExternalUriCallback = uri =>
                    installerWindow.Launcher.LaunchUriAsync(uri);
                installerVm.RequestCloseCallback = () => Avalonia.Threading.Dispatcher.UIThread.Post(() => installerWindow.Close());
                installerWindow.Closed += (_, _) => installerVm.Dispose();
                desktop.MainWindow = installerWindow;
                base.OnFrameworkInitializationCompleted();
                return;
            }

            LinuxDesktopIntegrationHelper.InstallDesktopAssets();

            var mainVm = Services.GetRequiredService<MainWindowViewModel>();
            var settingsService = Services.GetRequiredService<IAppSettingsService>();
            ThemeAccentService.ApplyTheme(settingsService.Current.UiTheme, settingsService.Current.UiAccent);
            var memoryCleaner = Services.GetRequiredService<MemoryCleanerService>();
            var mainWindow = new MainWindow
            {
                DataContext = mainVm
            };

            memoryCleaner.ReleaseUiCachesCallback = async forceRelease =>
            {
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (forceRelease ||
                        !mainWindow.IsVisible ||
                        mainWindow.WindowState == WindowState.Minimized ||
                        mainVm.SelectedNavigationIndex != 0)
                    {
                        mainVm.FileHubVm.ReleaseHeavyMediaResources();
                    }
                });
            };

            mainVm.SyncFoldersVm.PickLocalFolderCallback = async () =>
            {
                var result = await mainWindow.StorageProvider.OpenFolderPickerAsync(
                    new Avalonia.Platform.Storage.FolderPickerOpenOptions
                    {
                        Title = mainVm.Loc.Text("MapLocalFolderButton"),
                        AllowMultiple = false
                    });

                return result.FirstOrDefault()?.Path.LocalPath;
            };

            mainVm.SyncFoldersVm.PickLocalFoldersCallback = async () =>
            {
                var result = await mainWindow.StorageProvider.OpenFolderPickerAsync(
                    new Avalonia.Platform.Storage.FolderPickerOpenOptions
                    {
                        Title = mainVm.Loc.Text("MapMultipleFoldersTitle"),
                        AllowMultiple = true
                    });

                return result
                    .Select(f => f.Path.LocalPath)
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .ToArray();
            };

            mainVm.AccountsVm.PickCredentialsFileCallback = async () =>
            {
                var result = await mainWindow.StorageProvider.OpenFilePickerAsync(
                    new Avalonia.Platform.Storage.FilePickerOpenOptions
                    {
                        Title = mainVm.Loc.Text("ImportCredentialsButton"),
                        AllowMultiple = false,
                        FileTypeFilter =
                        [
                            new Avalonia.Platform.Storage.FilePickerFileType("JSON")
                            {
                                Patterns = ["*.json"]
                            }
                        ]
                    });

                return result.FirstOrDefault()?.Path.LocalPath;
            };
            mainVm.SettingsVm.PickCredentialsFileCallback = mainVm.AccountsVm.PickCredentialsFileCallback;

            mainVm.FileHubVm.PickLocalFileForUploadCallback = async () =>
            {
                var result = await mainWindow.StorageProvider.OpenFilePickerAsync(
                    new Avalonia.Platform.Storage.FilePickerOpenOptions
                    {
                        Title = mainVm.Loc.Text("UploadFileButton"),
                        AllowMultiple = true
                    });

                return result
                    .Select(f => f.TryGetLocalPath() ?? f.Path.LocalPath)
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .ToList();
            };

            mainVm.FileHubVm.PickSaveFileCallback = async suggestedName =>
            {
                var file = await mainWindow.StorageProvider.SaveFilePickerAsync(
                    new Avalonia.Platform.Storage.FilePickerSaveOptions
                    {
                        Title = mainVm.Loc.Text("SaveAsDialogTitle"),
                        SuggestedFileName = suggestedName
                    });
                return file?.TryGetLocalPath() ?? file?.Path.LocalPath;
            };

            mainVm.FileHubVm.PickDownloadFolderCallback = async () =>
            {
                var folders = await mainWindow.StorageProvider.OpenFolderPickerAsync(
                    new Avalonia.Platform.Storage.FolderPickerOpenOptions
                    {
                        Title = mainVm.Loc.Text("ChooseDownloadFolderTitle"),
                        AllowMultiple = false
                    });
                return folders.FirstOrDefault()?.TryGetLocalPath() ?? folders.FirstOrDefault()?.Path.LocalPath;
            };

            static void ClearAppImageEnv(System.Diagnostics.ProcessStartInfo psi)
            {
                if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("APPIMAGE")) ||
                    !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("APPDIR")))
                {
                    psi.Environment.Remove("LD_LIBRARY_PATH");
                    psi.Environment.Remove("LD_PRELOAD");
                    psi.Environment.Remove("APPDIR");
                    psi.Environment.Remove("GIO_EXTRA_MODULES");
                    psi.Environment.Remove("GTK_PATH");
                    psi.Environment.Remove("QT_PLUGIN_PATH");
                }
            }

            static bool TryLaunchWithXdgOpen(string target)
            {
                if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(target))
                {
                    return false;
                }

                foreach (var tool in new[] { ("gio", "open"), ("xdg-open", (string?)null) })
                {
                    try
                    {
                        var psi = new System.Diagnostics.ProcessStartInfo(tool.Item1)
                        {
                            UseShellExecute = false,
                            CreateNoWindow = true
                        };
                        ClearAppImageEnv(psi);
                        if (!string.IsNullOrEmpty(tool.Item2))
                        {
                            psi.ArgumentList.Add(tool.Item2);
                        }
                        psi.ArgumentList.Add(target);
                        using var proc = System.Diagnostics.Process.Start(psi);
                        if (proc is not null)
                        {
                            return true;
                        }
                    }
                    catch
                    {
                    }
                }

                return false;
            }

            mainVm.FileHubVm.OpenLocalFileCallback = async localPath =>
            {
                if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
                {
                    return;
                }

                if (FilePreviewService.IsVideoFile(localPath, null))
                {
                    var currentSettings = settingsService.Current;
                    var launchResult = await Task.Run(() => VideoPlayerLauncher.TryLaunchVideo(
                        localPath,
                        currentSettings.PreferredVideoPlayer,
                        currentSettings.CustomVideoPlayerCommand,
                        out var launchError)
                        ? (Launched: true, Error: (string?)null)
                        : (Launched: false, Error: launchError));

                    if (!launchResult.Launched)
                    {
                        mainVm.FileHubVm.StatusSummary = mainVm.Loc.Format(
                            "VideoPlayerLaunchErrorFmt",
                            launchResult.Error ?? "unknown");
                    }

                    return;
                }

                if (OperatingSystem.IsLinux())
                {
                    var launched = await Task.Run(() => VideoPlayerLauncher.TryLaunchSystemDefault(localPath));
                    if (launched)
                    {
                        return;
                    }
                }
                else if (TryLaunchWithXdgOpen(localPath))
                {
                    return;
                }

                var storageFile = await mainWindow.StorageProvider.TryGetFileFromPathAsync(new Uri(localPath));
                if (storageFile is not null)
                {
                    await mainWindow.Launcher.LaunchFileAsync(storageFile);
                }
            };

            mainVm.SettingsVm.PickDownloadDirectoryCallback = async () =>
            {
                var result = await mainWindow.StorageProvider.OpenFolderPickerAsync(
                    new Avalonia.Platform.Storage.FolderPickerOpenOptions
                    {
                        Title = mainVm.Loc.Text("DownloadDirectoryLabel"),
                        AllowMultiple = false
                    });

                return result.FirstOrDefault()?.Path.LocalPath;
            };

            Task OpenExternalUriAsync(Uri uri) =>
                TryLaunchWithXdgOpen(uri.AbsoluteUri)
                    ? Task.CompletedTask
                    : Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => mainWindow.Launcher.LaunchUriAsync(uri));
            mainVm.OpenExternalUriCallback = OpenExternalUriAsync;
            mainVm.AccountsVm.OpenExternalUriCallback = OpenExternalUriAsync;
            mainVm.FileHubVm.OpenExternalUriCallback = OpenExternalUriAsync;
            mainVm.SyncFoldersVm.OpenExternalUriCallback = OpenExternalUriAsync;
            mainVm.SyncFoldersVm.RemoteBrowser.OpenExternalUriCallback = OpenExternalUriAsync;
            IVirtualDriveService? virtualDriveServiceForShutdown = null;

            void ForceCleanupAndExit()
            {
                try
                {
                    if (virtualDriveServiceForShutdown is IDisposable disposableVirtualDrive)
                    {
                        disposableVirtualDrive.Dispose();
                    }
                }
                catch
                {
                }

                try
                {
                    SingleInstance?.Dispose();
                }
                catch
                {
                }

                Environment.Exit(0);
            }

            void RequestCleanShutdown()
            {
                var alreadyRequested = Interlocked.Exchange(ref _shutdownRequested, 1) != 0;
                if (alreadyRequested)
                {
                    _ = Task.Run(ForceCleanupAndExit);
                    return;
                }

                _ = Task.Run(async () =>
                {
                    await Task.Delay(4000);
                    ForceCleanupAndExit();
                });

                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    _isExplicitExit = true;
                    desktop.Shutdown();
                });
            }

            mainVm.SettingsVm.OpenExternalUriCallback = OpenExternalUriAsync;
            mainVm.AboutVm.OpenExternalUriCallback = OpenExternalUriAsync;
            mainVm.AboutVm.RequestAppShutdownCallback = RequestCleanShutdown;
            mainVm.AboutVm.OpenInstallerWindowCallback = checkResult =>
            {
                var updater = Services.GetRequiredService<IAppUpdateService>();
                var installerVm = new InstallerViewModel(updater, mainVm.Loc, checkResult);
                var installerWindow = new InstallerWindow { DataContext = installerVm };
                installerVm.OpenExternalUriCallback = OpenExternalUriAsync;
                installerVm.RequestCloseCallback = () => Avalonia.Threading.Dispatcher.UIThread.Post(() => installerWindow.Close());
                installerVm.RequestShutdownForUpdateCallback = RequestCleanShutdown;
                installerWindow.Closed += (_, _) => installerVm.Dispose();
                return installerWindow.ShowDialog(mainWindow);
            };

            async Task CopyTextResilientAsync(string text)
            {
                if (string.IsNullOrEmpty(text))
                {
                    return;
                }

                try
                {
                    await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        if (mainWindow.Clipboard is not null)
                        {
                            await mainWindow.Clipboard.SetTextAsync(text);
                        }
                    });
                }
                catch
                {
                }

                if (OperatingSystem.IsLinux())
                {
                    await TryCopyViaLinuxClipboardToolAsync(text);
                }
            }

            mainVm.AccountsVm.CopyTextCallback = CopyTextResilientAsync;
            mainVm.FileHubVm.CopyTextCallback = CopyTextResilientAsync;
            mainVm.SyncFoldersVm.RemoteBrowser.CopyTextCallback = CopyTextResilientAsync;
            mainVm.TransferQueueVm.CopyTextCallback = CopyTextResilientAsync;
            mainVm.ActivityLogsVm.CopyTextCallback = CopyTextResilientAsync;
            mainVm.AboutVm.CopyTextCallback = CopyTextResilientAsync;
            mainVm.SettingsVm.CopyTextCallback = CopyTextResilientAsync;

            async Task OpenLocalFolderAsync(string path)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    return;
                }

                var targetDir = Directory.Exists(path)
                    ? path
                    : File.Exists(path)
                        ? Path.GetDirectoryName(path)
                        : null;

                if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
                {
                    return;
                }

                if (TryLaunchWithXdgOpen(targetDir))
                {
                    return;
                }

                var folder = await mainWindow.StorageProvider.TryGetFolderFromPathAsync(new Uri(targetDir));
                if (folder is not null)
                {
                    await mainWindow.Launcher.LaunchFileAsync(folder);
                }
            }

            mainVm.SyncFoldersVm.OpenLocalFolderCallback = OpenLocalFolderAsync;
            mainVm.TransferQueueVm.OpenLocalFolderCallback = OpenLocalFolderAsync;
            mainVm.ActivityLogsVm.OpenLocalFolderCallback = OpenLocalFolderAsync;
            mainVm.SettingsVm.OpenLocalFolderCallback = OpenLocalFolderAsync;

            mainWindow.Closing += (_, e) =>
            {
                if (_isExplicitExit)
                {
                    return;
                }

                if (settingsService.Current.MinimizeToTrayOnClose)
                {
                    e.Cancel = true;
                    mainWindow.Hide();
                    _ = memoryCleaner.CleanNowAsync(forceReleaseMedia: true);
                }
                else
                {
                    _isExplicitExit = true;
                    desktop.Shutdown();
                }
            };

            void OnUiThreadUnhandledException(object sender, Avalonia.Threading.DispatcherUnhandledExceptionEventArgs e)
            {
                if (!IsRecoverableTrayDbusException(e.Exception))
                {
                    return;
                }

                e.Handled = true;
                ScheduleTrayIconRecovery(desktop, mainWindow, mainVm);
            }

            Avalonia.Threading.Dispatcher.UIThread.UnhandledException += OnUiThreadUnhandledException;
            _ = InitializeTrayIconWhenReadyAsync(desktop, mainWindow, mainVm);

            IDisposable? sigTermRegistration = null;
            IDisposable? sigIntRegistration = null;
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                sigTermRegistration = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
                {
                    ctx.Cancel = true;
                    RequestCleanShutdown();
                });
                sigIntRegistration = PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx =>
                {
                    ctx.Cancel = true;
                    RequestCleanShutdown();
                });
            }

            if (SingleInstance is not null)
            {
                SingleInstance.ActivationRequested += (_, _) => ShowOrRestoreWindow(mainWindow, mainVm);
                SingleInstance.ShutdownRequested += (_, _) => RequestCleanShutdown();
            }

            var virtualDriveService = Services.GetRequiredService<IVirtualDriveService>();
            virtualDriveServiceForShutdown = virtualDriveService;
            var remoteControlService = Services.GetRequiredService<IRemoteControlService>();
            var fileManagerIntegration = Services.GetRequiredService<IFileManagerIntegrationService>();
            var fileManagerActionHandler = Services.GetRequiredService<FileManagerActionHandler>();
            var fileManagerIpcServer = Services.GetRequiredService<FileManagerIpcServer>();
            fileManagerActionHandler.OpenExternalUriCallback = OpenExternalUriAsync;
            fileManagerActionHandler.CopyTextCallback = CopyTextResilientAsync;
            fileManagerActionHandler.ShowWindowCallback = tab => ShowOrRestoreWindow(mainWindow, mainVm, tab);
            fileManagerActionHandler.FocusPathInAppCallback = path => mainVm.FocusPathInApp(path);
            fileManagerActionHandler.OpenAccountSettingsCallback = () =>
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() => mainVm.OpenAccountSettingsCommand.Execute(null));
                ShowOrRestoreWindow(mainWindow, mainVm, 4);
            };

            desktop.MainWindow = mainWindow;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            desktop.Exit += async (_, _) =>
            {
                _appLifetimeCts.Cancel();
                Avalonia.Threading.Dispatcher.UIThread.UnhandledException -= OnUiThreadUnhandledException;
                sigTermRegistration?.Dispose();
                sigIntRegistration?.Dispose();
                DisposeCurrentTrayIcon(mainVm);
                SingleInstance?.Dispose();
                fileManagerIpcServer.Dispose();
                Services.GetRequiredService<FileManagerStatusResolver>().Dispose();
                if (fileManagerIntegration is IDisposable disposableFmIntegration)
                {
                    disposableFmIntegration.Dispose();
                }
                if (virtualDriveService is IDisposable disposableVirtualDrive)
                {
                    disposableVirtualDrive.Dispose();
                }
                memoryCleaner.Dispose();
                Services.GetRequiredService<FilePreviewService>().Dispose();
                remoteControlService.Dispose();
                var apiServer = Services.GetRequiredService<IEmbeddedApiServer>();
                await apiServer.StopAsync();
                mainVm.Dispose();
                if (Services.GetRequiredService<IDriveSyncService>() is IDisposable disposableSync)
                {
                    disposableSync.Dispose();
                }
                if (Services.GetRequiredService<IDesktopNotificationService>() is IDisposable disposableNotifications)
                {
                    disposableNotifications.Dispose();
                }
                _appLifetimeCts.Dispose();
            };

            memoryCleaner.Start();
            fileManagerIpcServer.Start(fileManagerActionHandler.ExecuteAsync);
            _ = InitializeApplicationAndShellAsync(
                mainVm,
                virtualDriveService,
                remoteControlService,
                fileManagerIntegration,
                fileManagerActionHandler,
                _appLifetimeCts.Token);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private async Task InitializeApplicationAndShellAsync(
        MainWindowViewModel mainVm,
        IVirtualDriveService virtualDriveService,
        IRemoteControlService remoteControlService,
        IFileManagerIntegrationService fileManagerIntegration,
        FileManagerActionHandler fileManagerActionHandler,
        CancellationToken cancellationToken)
    {
        try
        {
            await mainVm.InitializeAsync();
        }
        catch
        {
        }

        try
        {
            await remoteControlService.StartOrRefreshAsync(cancellationToken);
        }
        catch
        {
        }

        try
        {
            await virtualDriveService.StartOrRefreshAsync(cancellationToken);
        }
        catch
        {
        }

        try
        {
            await fileManagerIntegration.ApplyIntegrationAsync(cancellationToken);
        }
        catch
        {
        }

        var pendingAction = PendingShellAction;
        PendingShellAction = null;
        if (pendingAction is not null && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                await fileManagerActionHandler.ExecuteAsync(pendingAction, cancellationToken);
            }
            catch
            {
            }
        }
    }

    private static async Task TryCopyViaLinuxClipboardToolAsync(string text)
    {
        var waylandDisplay = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
        if (!string.IsNullOrWhiteSpace(waylandDisplay))
        {
            if (await TryPipeClipboardToolAsync("wl-copy", text))
            {
                return;
            }
        }

        var xDisplay = Environment.GetEnvironmentVariable("DISPLAY");
        if (!string.IsNullOrWhiteSpace(xDisplay))
        {
            if (await TryPipeClipboardToolAsync("xsel", text, "--clipboard", "--input"))
            {
                return;
            }

            await TryPipeClipboardToolAsync("xclip", text, "-selection", "clipboard");
        }
    }

    private static async Task<bool> TryPipeClipboardToolAsync(
        string executable,
        string text,
        params string[] arguments)
    {
        try
        {
            var psi = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true
            };
            foreach (var arg in arguments)
            {
                psi.ArgumentList.Add(arg);
            }

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return false;
            }

            await proc.StandardInput.WriteAsync(text);
            proc.StandardInput.Close();

            using var waitCts = new CancellationTokenSource(800);
            await proc.WaitForExitAsync(waitCts.Token);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsRecoverableTrayDbusException(Exception? ex)
    {
        if (ex is null)
        {
            return false;
        }

        if (ex is Tmds.DBus.Protocol.DBusException)
        {
            return true;
        }

        var text = ex.ToString();
        return text.Contains("DBusTrayIconImpl", StringComparison.Ordinal) ||
               text.Contains("StatusNotifier", StringComparison.Ordinal);
    }

    private async Task InitializeTrayIconWhenReadyAsync(
        IClassicDesktopStyleApplicationLifetime desktop,
        MainWindow mainWindow,
        MainWindowViewModel mainVm)
    {
        try
        {
            await LinuxDesktopIntegrationHelper.WaitForStatusNotifierWatcherReadyAsync(_appLifetimeCts.Token);
            if (_isExplicitExit || _appLifetimeCts.IsCancellationRequested)
            {
                return;
            }

            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_isExplicitExit || _appLifetimeCts.IsCancellationRequested)
                {
                    return;
                }

                ConfigureTrayIcon(desktop, mainWindow, mainVm);
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            ScheduleTrayIconRecovery(desktop, mainWindow, mainVm);
        }
    }

    private void ScheduleTrayIconRecovery(
        IClassicDesktopStyleApplicationLifetime desktop,
        MainWindow mainWindow,
        MainWindowViewModel mainVm)
    {
        if (_isExplicitExit || Interlocked.CompareExchange(ref _trayRecoveryInProgress, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => DisposeCurrentTrayIcon(mainVm));
                await Task.Delay(4000, _appLifetimeCts.Token);
                await LinuxDesktopIntegrationHelper.WaitForStatusNotifierWatcherReadyAsync(_appLifetimeCts.Token);

                if (_isExplicitExit || _appLifetimeCts.IsCancellationRequested)
                {
                    return;
                }

                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_isExplicitExit || _appLifetimeCts.IsCancellationRequested)
                    {
                        return;
                    }

                    ConfigureTrayIcon(desktop, mainWindow, mainVm);
                });
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref _trayRecoveryInProgress, 0);
            }
        });
    }

    private void DisposeCurrentTrayIcon(MainWindowViewModel mainVm)
    {
        if (_trayLanguageChangedHandler is not null)
        {
            mainVm.Loc.LanguageChanged -= _trayLanguageChangedHandler;
            _trayLanguageChangedHandler = null;
        }

        if (_traySummaryChangedHandler is not null)
        {
            mainVm.TraySummaryChanged -= _traySummaryChangedHandler;
            _traySummaryChangedHandler = null;
        }

        if (_trayIconAnimator is not null)
        {
            _trayIconAnimator.Dispose();
            _trayIconAnimator = null;
        }

        if (_trayIcon is not null)
        {
            try
            {
                TrayIcon.SetIcons(this, []);
            }
            catch
            {
            }

            try
            {
                _trayIcon.Dispose();
            }
            catch
            {
            }

            _trayIcon = null;
        }
    }

    private static void ShowOrRestoreWindow(
        MainWindow mainWindow,
        MainWindowViewModel mainVm,
        int? navigateToTab = null)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (navigateToTab.HasValue)
            {
                mainVm.SelectedNavigationIndex = navigateToTab.Value;
            }

            var wasHidden = !mainWindow.IsVisible;
            if (wasHidden)
            {
                mainWindow.Show();
            }

            if (mainWindow.WindowState == WindowState.Minimized)
            {
                mainWindow.WindowState = WindowState.Normal;
            }

            if (OperatingSystem.IsLinux() && !mainWindow.Topmost)
            {
                mainWindow.Topmost = true;
                mainWindow.Activate();
                mainWindow.Topmost = false;
            }
            else
            {
                mainWindow.Activate();
            }
        });
    }

    private void ConfigureTrayIcon(
        IClassicDesktopStyleApplicationLifetime desktop,
        MainWindow mainWindow,
        MainWindowViewModel mainVm)
    {
        DisposeCurrentTrayIcon(mainVm);

        void ShowWindow(int? navigateToTab = null) =>
            ShowOrRestoreWindow(mainWindow, mainVm, navigateToTab);

        var accountInfoItem = new NativeMenuItem(mainVm.GetTrayAccountLine()) { IsEnabled = false };
        var statusInfoItem = new NativeMenuItem(mainVm.GetTrayStatusLine()) { IsEnabled = false };
        var storageInfoItem = new NativeMenuItem(mainVm.GetTrayStorageLine()) { IsEnabled = false };
        var foldersTransfersItem = new NativeMenuItem(mainVm.GetTrayFoldersTransfersLine()) { IsEnabled = false };

        var openItem = new NativeMenuItem(mainVm.Loc.Text("TrayOpen"));
        openItem.Click += (_, _) => ShowWindow();

        var openHubItem = new NativeMenuItem(mainVm.Loc.Text("TrayOpenFileHub"));
        openHubItem.Click += (_, _) => ShowWindow(0);

        var syncItem = new NativeMenuItem(mainVm.Loc.Text("TraySyncNow"));
        syncItem.Click += async (_, _) => await mainVm.TriggerSyncFromTrayAsync();

        var pauseResumeItem = new NativeMenuItem(
            mainVm.HasAnyActiveSyncFolder() ? mainVm.Loc.Text("TrayPauseAll") : mainVm.Loc.Text("TrayResumeAll"));
        pauseResumeItem.Click += async (_, _) => await mainVm.TogglePauseAllFromTrayAsync();

        var openDownloadsItem = new NativeMenuItem(mainVm.Loc.Text("TrayOpenDownloads"));
        openDownloadsItem.Click += async (_, _) =>
        {
            var dir = mainVm.GetDownloadDirectory();
            Directory.CreateDirectory(dir);
            var folder = await mainWindow.StorageProvider.TryGetFolderFromPathAsync(new Uri(dir));
            if (folder is not null)
            {
                await mainWindow.Launcher.LaunchFileAsync(folder);
            }
        };

        var notifAllItem = new NativeMenuItem(mainVm.Loc.Text("TrayNotifAll"));
        notifAllItem.Click += async (_, _) => await mainVm.SetNotificationModeFromTrayAsync(true, true);

        var notifMuteSoundItem = new NativeMenuItem(mainVm.Loc.Text("TrayNotifMuteSound"));
        notifMuteSoundItem.Click += async (_, _) => await mainVm.SetNotificationModeFromTrayAsync(true, false);

        var notifMuteAllItem = new NativeMenuItem(mainVm.Loc.Text("TrayNotifMuteAll"));
        notifMuteAllItem.Click += async (_, _) => await mainVm.SetNotificationModeFromTrayAsync(false, false);

        var notificationsMenu = new NativeMenu();
        notificationsMenu.Items.Add(notifAllItem);
        notificationsMenu.Items.Add(notifMuteSoundItem);
        notificationsMenu.Items.Add(notifMuteAllItem);

        var notificationsRootItem = new NativeMenuItem(mainVm.Loc.Text("TrayNotificationsMenu"))
        {
            Menu = notificationsMenu
        };

        var settingsItem = new NativeMenuItem(mainVm.Loc.Text("TraySettings"));
        settingsItem.Click += (_, _) => ShowWindow(4);

        var exitItem = new NativeMenuItem(mainVm.Loc.Text("TrayExit"));
        exitItem.Click += (_, _) =>
        {
            _isExplicitExit = true;
            desktop.Shutdown();
        };

        var menu = new NativeMenu();
        menu.Items.Add(accountInfoItem);
        menu.Items.Add(statusInfoItem);
        menu.Items.Add(storageInfoItem);
        menu.Items.Add(foldersTransfersItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(openItem);
        menu.Items.Add(openHubItem);
        menu.Items.Add(syncItem);
        menu.Items.Add(pauseResumeItem);
        menu.Items.Add(openDownloadsItem);
        menu.Items.Add(notificationsRootItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(settingsItem);
        menu.Items.Add(exitItem);

        using var iconStream = AssetLoader.Open(new Uri("avares://Custodia/Assets/custodia-tray.png"));
        _trayIcon = new TrayIcon
        {
            Icon = new WindowIcon(iconStream),
            ToolTipText = $"Custódia v{AppVersionInfo.CurrentVersion}",
            Menu = menu,
            IsVisible = true
        };
        _trayIconAnimator = new TrayIconAnimator(_trayIcon);

        _trayIcon.Clicked += (_, _) =>
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (mainWindow.IsVisible &&
                    mainWindow.WindowState != WindowState.Minimized &&
                    mainWindow.IsActive)
                {
                    mainWindow.Hide();
                }
                else
                {
                    ShowWindow();
                }
            });
        };

        static void SetHeaderIfChanged(NativeMenuItem item, string value)
        {
            if (!string.Equals(item.Header, value, StringComparison.Ordinal))
            {
                item.Header = value;
            }
        }

        void RefreshTrayMenuTexts()
        {
            SetHeaderIfChanged(accountInfoItem, mainVm.GetTrayAccountLine());
            SetHeaderIfChanged(statusInfoItem, mainVm.GetTrayStatusLine());
            SetHeaderIfChanged(storageInfoItem, mainVm.GetTrayStorageLine());
            SetHeaderIfChanged(foldersTransfersItem, mainVm.GetTrayFoldersTransfersLine());
            SetHeaderIfChanged(openItem, mainVm.Loc.Text("TrayOpen"));
            SetHeaderIfChanged(openHubItem, mainVm.Loc.Text("TrayOpenFileHub"));
            SetHeaderIfChanged(syncItem, mainVm.Loc.Text("TraySyncNow"));
            SetHeaderIfChanged(pauseResumeItem, mainVm.HasAnyActiveSyncFolder()
                ? mainVm.Loc.Text("TrayPauseAll")
                : mainVm.Loc.Text("TrayResumeAll"));
            SetHeaderIfChanged(openDownloadsItem, mainVm.Loc.Text("TrayOpenDownloads"));
            var (notifEnabled, soundEnabled) = mainVm.GetNotificationMode();
            SetHeaderIfChanged(notificationsRootItem, mainVm.Loc.Text("TrayNotificationsMenu"));
            SetHeaderIfChanged(notifAllItem, (notifEnabled && soundEnabled ? "✓ " : string.Empty) + mainVm.Loc.Text("TrayNotifAll"));
            SetHeaderIfChanged(notifMuteSoundItem, (notifEnabled && !soundEnabled ? "✓ " : string.Empty) + mainVm.Loc.Text("TrayNotifMuteSound"));
            SetHeaderIfChanged(notifMuteAllItem, (!notifEnabled ? "✓ " : string.Empty) + mainVm.Loc.Text("TrayNotifMuteAll"));
            SetHeaderIfChanged(settingsItem, mainVm.Loc.Text("TraySettings"));
            SetHeaderIfChanged(exitItem, mainVm.Loc.Text("TrayExit"));
            _trayIconAnimator?.SetState(mainVm.GetTrayVisualState());
        }

        // Coalesce rapid menu text refreshes on a trailing timer while flushing state transitions immediately so tray status never freezes.
        var lastMenuSyncUtc = DateTimeOffset.MinValue;
        var lastVisualState = mainVm.GetTrayVisualState();
        var pendingMenuRefreshTimer = new Avalonia.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        pendingMenuRefreshTimer.Tick += (_, _) =>
        {
            pendingMenuRefreshTimer.Stop();
            lastMenuSyncUtc = DateTimeOffset.UtcNow;
            lastVisualState = mainVm.GetTrayVisualState();
            RefreshTrayMenuTexts();
        };

        menu.NeedsUpdate += (_, _) =>
        {
            pendingMenuRefreshTimer.Stop();
            lastMenuSyncUtc = DateTimeOffset.UtcNow;
            lastVisualState = mainVm.GetTrayVisualState();
            RefreshTrayMenuTexts();
        };
        _trayLanguageChangedHandler = (_, _) =>
        {
            pendingMenuRefreshTimer.Stop();
            lastMenuSyncUtc = DateTimeOffset.UtcNow;
            lastVisualState = mainVm.GetTrayVisualState();
            RefreshTrayMenuTexts();
        };
        _traySummaryChangedHandler = (_, _) =>
        {
            var nextState = mainVm.GetTrayVisualState();
            _trayIconAnimator?.SetState(nextState);
            var now = DateTimeOffset.UtcNow;
            if (nextState != lastVisualState || (now - lastMenuSyncUtc).TotalMilliseconds >= 250)
            {
                pendingMenuRefreshTimer.Stop();
                lastMenuSyncUtc = now;
                lastVisualState = nextState;
                RefreshTrayMenuTexts();
            }
            else if (!pendingMenuRefreshTimer.IsEnabled)
            {
                pendingMenuRefreshTimer.Start();
            }
        };
        mainVm.Loc.LanguageChanged += _trayLanguageChangedHandler;
        mainVm.TraySummaryChanged += _traySummaryChangedHandler;

        RefreshTrayMenuTexts();
        TrayIcon.SetIcons(this, [_trayIcon]);
    }
}
