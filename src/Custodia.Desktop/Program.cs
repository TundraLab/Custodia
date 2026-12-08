using System.Runtime.InteropServices;
using Avalonia;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TundraDrive.Api;
using TundraDrive.Core.Configuration;
using TundraDrive.Core.Drive;
using TundraDrive.Core.Integration;
using TundraDrive.Core.Notifications;
using TundraDrive.Core.Persistence;
using TundraDrive.Core.Remote;
using TundraDrive.Core.Security;
using TundraDrive.Core.Sync;
using TundraDrive.Core.Updates;
using TundraDrive.Core.VirtualDrive;
using TundraDrive.Desktop.Localization;
using TundraDrive.Desktop.Services;
using TundraDrive.Desktop.ViewModels;

namespace TundraDrive.Desktop;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        ConfigureLinuxProcessIdentity("Custodia");

        if (ShellCliArguments.TryParseShellStatus(args, out var statusPath))
        {
            var json = FileManagerIpcClient.TryQueryStatusAsync(statusPath).GetAwaiter().GetResult();
            Console.WriteLine(string.IsNullOrWhiteSpace(json)
                ? """{"ok":false,"error":"not_running"}"""
                : json);
            return;
        }

        FileManagerActionRequest? pendingShellAction = null;
        if (ShellCliArguments.TryParseShellAction(args, out var shellAction, out var shellPaths))
        {
            var (connected, _) = FileManagerIpcClient.TrySendActionAsync(shellAction, shellPaths).GetAwaiter().GetResult();
            if (connected)
            {
                return;
            }

            pendingShellAction = new FileManagerActionRequest(shellAction, shellPaths);
        }

        var isInstallerMode = args.Any(a =>
            string.Equals(a, "--installer", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "--install", StringComparison.OrdinalIgnoreCase));

        SingleInstanceGuard? singleInstanceGuard = null;
        if (!isInstallerMode)
        {
            var singleInstanceResult = SingleInstanceGuard.TryAcquireOrActivate();
            if (!singleInstanceResult.IsPrimary)
            {
                return;
            }

            singleInstanceGuard = singleInstanceResult.Guard;
        }

        using var guardToDispose = singleInstanceGuard;

        var services = ConfigureServices();

        var connectionFactory = services.GetRequiredService<SqliteConnectionFactory>();
        DatabaseInitializer.InitializeAsync(connectionFactory).GetAwaiter().GetResult();

        BuildAvaloniaApp(services, singleInstanceGuard, pendingShellAction)
            .StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp(null, null, null);

    public static AppBuilder BuildAvaloniaApp(
        IServiceProvider? services,
        SingleInstanceGuard? singleInstanceGuard = null,
        FileManagerActionRequest? pendingShellAction = null) =>
        AppBuilder.Configure(() => new App
            {
                Services = services,
                SingleInstance = singleInstanceGuard,
                PendingShellAction = pendingShellAction
            })
            .UsePlatformDetect()
            .With(new SkiaOptions
            {
                MaxGpuResourceSizeBytes = 128 * 1024 * 1024
            })
            .With(new X11PlatformOptions
            {
                WmClass = "Custodia",
                UseDBusMenu = true,
                UseDBusFilePicker = true
            })
            .WithInterFont()
            .LogToTrace();

    private static void ConfigureLinuxProcessIdentity(string processName)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        try
        {
            // PR_SET_NAME updates /proc/<pid>/comm so Linux system monitors display "Custodia".
            const int prSetName = 15;
            prctl(prSetName, processName, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
            // Non-fatal if libc cannot be invoked.
        }
    }

    [DllImport("libc.so.6", EntryPoint = "prctl", CharSet = CharSet.Ansi)]
    private static extern int prctl(int option, string arg2, IntPtr arg3, IntPtr arg4, IntPtr arg5);

    private static ServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();

        services.AddLogging(builder =>
        {
            builder.AddConsole();
            builder.SetMinimumLevel(LogLevel.Information);
        });

        services.AddSingleton<IAppSettingsService, JsonAppSettingsService>();
        services.AddSingleton<IAutostartManager, LinuxAutostartManager>();
        services.AddSingleton<IAuthCredentialManager, AuthCredentialManager>();
        services.AddSingleton<ILocalizationService, LocalizationService>();
        services.AddSingleton<NotificationSoundService>();
        services.AddSingleton<IDesktopNotificationService, LinuxNotificationService>();
        services.AddSingleton<FilePreviewService>();
        services.AddSingleton<MemoryCleanerService>();
        services.AddSingleton<IAppUpdateService, GitHubAppUpdateService>();

        services.AddSingleton<SqliteConnectionFactory>();
        services.AddSingleton<ISyncStateRepository, SqliteSyncStateRepository>();

        services.AddSingleton<IGoogleDriveClient, GoogleDriveClient>();
        services.AddSingleton<ITundraMailerClient, AppsScriptMailerClient>();
        services.AddSingleton<LocalFolderWatcherService>();
        services.AddSingleton<IDriveSyncService, DriveSyncService>();

        services.AddSingleton<IEmbeddedApiServer, EmbeddedApiServer>();
        services.AddSingleton<IRemoteDeviceStore, JsonRemoteDeviceStore>();
        services.AddSingleton<RemoteCommandDispatcher>();
        services.AddSingleton<IRemoteControlService, RemoteControlClientService>();
        services.AddSingleton<IVirtualDriveService, LinuxVirtualDriveService>();
        services.AddSingleton<FileManagerStatusResolver>();
        services.AddSingleton<IFileManagerIntegrationService, LinuxFileManagerIntegrationService>();
        services.AddSingleton<FileManagerActionHandler>();
        services.AddSingleton<FileManagerIpcServer>();

        services.AddSingleton<AccountsViewModel>();
        services.AddSingleton<FileHubViewModel>();
        services.AddSingleton<RemoteBrowserViewModel>();
        services.AddSingleton<SyncFoldersViewModel>();
        services.AddSingleton<TransferQueueViewModel>();
        services.AddSingleton<ActivityLogsViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<PhoneLinkViewModel>();
        services.AddSingleton<AboutViewModel>();
        services.AddSingleton<MainWindowViewModel>();

        return services.BuildServiceProvider();
    }
}
