using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Avalonia.Platform;
using Microsoft.Extensions.Logging;
using TundraDrive.Core.Configuration;
using TundraDrive.Core.Integration;
using TundraDrive.Core.Models;
using TundraDrive.Core.Sync;
using TundraDrive.Core.VirtualDrive;
using TundraDrive.Desktop.Localization;

namespace TundraDrive.Desktop.Services;

public sealed record FileManagerIntegrationPaths(
    string EmblemsDirectory,
    string IconThemeRootDir,
    string NautilusUserExtensionsDir,
    string NautilusUserScriptsDir,
    string NautilusSystemExtensionPath,
    string KioUserServiceMenusDir,
    string KServices5UserMenusDir,
    string KioSystemServiceMenusDir,
    string KServices5SystemMenusDir,
    string GtkBookmarksPath,
    string DolphinPlacesPath,
    string BookmarksStatePath,
    IReadOnlyList<string> NautilusPythonExtensionSearchDirs,
    Func<string, bool>? BinaryExistsCheck = null,
    bool RunCacheTools = true,
    string? ExecCommandOverride = null)
{
    public static FileManagerIntegrationPaths CreateDefault()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localShare = Path.Combine(home, ".local", "share");
        var iconRoot = Path.Combine(localShare, "icons", "hicolor");

        return new FileManagerIntegrationPaths(
            EmblemsDirectory: Path.Combine(iconRoot, "scalable", "emblems"),
            IconThemeRootDir: iconRoot,
            NautilusUserExtensionsDir: Path.Combine(localShare, "nautilus-python", "extensions"),
            NautilusUserScriptsDir: Path.Combine(localShare, "nautilus", "scripts", "Custódia"),
            NautilusSystemExtensionPath: "/usr/share/nautilus-python/extensions/custodia_nautilus.py",
            KioUserServiceMenusDir: Path.Combine(localShare, "kio", "servicemenus"),
            KServices5UserMenusDir: Path.Combine(localShare, "kservices5", "ServiceMenus"),
            KioSystemServiceMenusDir: "/usr/share/kio/servicemenus",
            KServices5SystemMenusDir: "/usr/share/kservices5/ServiceMenus",
            GtkBookmarksPath: Path.Combine(home, ".config", "gtk-3.0", "bookmarks"),
            DolphinPlacesPath: Path.Combine(localShare, "user-places.xbel"),
            BookmarksStatePath: Path.Combine(AppPaths.DataDirectory, "filemanager-bookmarks.json"),
            NautilusPythonExtensionSearchDirs:
            [
                "/usr/lib64/nautilus/extensions-4",
                "/usr/lib/x86_64-linux-gnu/nautilus/extensions-4",
                "/usr/lib/nautilus/extensions-4",
                "/usr/lib64/nautilus/extensions-3.0",
                "/usr/lib/x86_64-linux-gnu/nautilus/extensions-3.0",
                "/usr/lib/nautilus/extensions-3.0",
                "/usr/local/lib/nautilus/extensions-4",
                "/usr/local/lib64/nautilus/extensions-4",
                "/usr/local/lib/nautilus/extensions-3.0",
                "/usr/local/lib64/nautilus/extensions-3.0"
            ]);
    }
}

public sealed class LinuxFileManagerIntegrationService : IFileManagerIntegrationService, IDisposable
{
    private const string NautilusExtensionFileName = "custodia_nautilus.py";
    private const string DolphinMainMenuFile = "custodia.desktop";
    private const string DolphinFolderMenuFile = "custodia-folder.desktop";
    private const string DolphinFileMenuFile = "custodia-file.desktop";
    private const string CustodiaPlaceIdPrefix = "custodia-sync-";

    private static readonly string[] DolphinMenuFileNames =
    [
        DolphinMainMenuFile,
        DolphinFolderMenuFile,
        DolphinFileMenuFile
    ];

    private static readonly XNamespace BookmarkNs = "http://www.freedesktop.org/standards/desktop-bookmarks";
    private static readonly XNamespace KdePrivNs = "http://www.kde.org/kdepriv";
    private static readonly XNamespace MimeNs = "http://www.freedesktop.org/standards/shared-mime-info";

    private readonly IAppSettingsService _settingsService;
    private readonly IDriveSyncService _syncService;
    private readonly ILocalizationService _localization;
    private readonly ILogger<LinuxFileManagerIntegrationService> _logger;
    private readonly FileManagerIntegrationPaths _paths;
    private readonly IVirtualDriveService? _virtualDrive;
    private readonly SemaphoreSlim _applyGate = new(1, 1);

    private int _disposed;

    public LinuxFileManagerIntegrationService(
        IAppSettingsService settingsService,
        IDriveSyncService syncService,
        ILocalizationService localization,
        ILogger<LinuxFileManagerIntegrationService> logger,
        IVirtualDriveService? virtualDrive = null)
        : this(settingsService, syncService, localization, logger, FileManagerIntegrationPaths.CreateDefault(), virtualDrive)
    {
    }

    internal LinuxFileManagerIntegrationService(
        IAppSettingsService settingsService,
        IDriveSyncService syncService,
        ILocalizationService localization,
        ILogger<LinuxFileManagerIntegrationService> logger,
        FileManagerIntegrationPaths paths,
        IVirtualDriveService? virtualDrive = null)
    {
        _settingsService = settingsService;
        _syncService = syncService;
        _localization = localization;
        _logger = logger;
        _paths = paths;
        _virtualDrive = virtualDrive;

        _syncService.SyncFoldersChanged += OnSyncFoldersChanged;
        _syncService.AccountChanged += OnAccountChanged;
        _localization.LanguageChanged += OnLanguageChanged;
        if (_virtualDrive is not null)
        {
            _virtualDrive.StateChanged += OnVirtualDriveStateChanged;
        }
    }

    public FileManagerEnvironmentStatus DetectEnvironment()
    {
        if (!OperatingSystem.IsLinux())
        {
            return new FileManagerEnvironmentStatus(false, false, false, false, false, false);
        }

        var hasNautilus = CheckBinaryExists("nautilus");
        var hasNautilusPython = CheckNautilusPythonInstalled();
        var hasDolphin = CheckBinaryExists("dolphin");

        var userExtPath = Path.Combine(_paths.NautilusUserExtensionsDir, NautilusExtensionFileName);
        var extInstalled = File.Exists(userExtPath) || File.Exists(_paths.NautilusSystemExtensionPath);
        var scriptsInstalled = Directory.Exists(_paths.NautilusUserScriptsDir) &&
                               Directory.EnumerateFiles(_paths.NautilusUserScriptsDir).Any();

        var dolphinInstalled =
            IsDolphinMenuActive(_paths.KioUserServiceMenusDir, _paths.KioSystemServiceMenusDir) ||
            IsDolphinMenuActive(_paths.KServices5UserMenusDir, _paths.KServices5SystemMenusDir);

        return new FileManagerEnvironmentStatus(
            IsNautilusInstalled: hasNautilus,
            IsNautilusPythonInstalled: hasNautilusPython,
            IsDolphinInstalled: hasDolphin,
            NautilusExtensionInstalled: extInstalled,
            NautilusScriptsInstalled: scriptsInstalled,
            DolphinServiceMenuInstalled: dolphinInstalled);
    }

    public async Task ApplyIntegrationAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsLinux() || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _applyGate.WaitAsync(cancellationToken);
        try
        {
            var settings = _settingsService.Current;
            var env = DetectEnvironment();
            var execCommand = string.IsNullOrWhiteSpace(_paths.ExecCommandOverride)
                ? LinuxDesktopIntegrationHelper.ResolveExecCommand()
                : _paths.ExecCommandOverride;

            var iconsChanged = InstallEmblems();
            ApplyNautilusIntegration(settings.NautilusIntegrationEnabled, env.IsNautilusPythonInstalled, execCommand);
            var dolphinChanged = ApplyDolphinIntegration(settings.DolphinIntegrationEnabled, execCommand);

            await UpdateBookmarksInternalAsync(cancellationToken);

            if (_paths.RunCacheTools)
            {
                if (iconsChanged && Directory.Exists(_paths.IconThemeRootDir))
                {
                    _ = Task.Run(() => LinuxDesktopIntegrationHelper.TryRunTool(
                        "gtk-update-icon-cache", "-f", "-t", _paths.IconThemeRootDir), CancellationToken.None);
                }

                if (dolphinChanged)
                {
                    _ = Task.Run(() =>
                    {
                        if (!LinuxDesktopIntegrationHelper.TryRunTool("kbuildsycoca6", "--noincremental"))
                        {
                            LinuxDesktopIntegrationHelper.TryRunTool("kbuildsycoca5", "--noincremental");
                        }
                    }, CancellationToken.None);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to apply Linux file manager integrations.");
        }
        finally
        {
            _applyGate.Release();
        }
    }

    public async Task UpdateBookmarksAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsLinux() || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _applyGate.WaitAsync(cancellationToken);
        try
        {
            await UpdateBookmarksInternalAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update file manager bookmarks.");
        }
        finally
        {
            _applyGate.Release();
        }
    }

    private async Task UpdateBookmarksInternalAsync(CancellationToken cancellationToken)
    {
        var settings = _settingsService.Current;
        var enabled = settings.FileManagerBookmarksEnabled;

        IReadOnlyList<BookmarkEntry> entries;
        bool removeLegacyPrefixedEntries;

        if (!enabled)
        {
            entries = [];
            removeLegacyPrefixedEntries = settings.VirtualDriveEnabled;
        }
        else if (settings.VirtualDriveEnabled)
        {
            var rawMountPath = _virtualDrive is not null && !string.IsNullOrWhiteSpace(_virtualDrive.MountPath)
                ? _virtualDrive.MountPath
                : (string.IsNullOrWhiteSpace(settings.VirtualDriveMountPath)
                    ? AppPaths.DefaultVirtualDrivePath
                    : settings.VirtualDriveMountPath);
            var normalizedMount = FileManagerStatusResolver.NormalizeLocalPath(rawMountPath);
            entries = string.IsNullOrWhiteSpace(normalizedMount)
                ? []
                : [new BookmarkEntry("virtual-drive", normalizedMount, "Custódia")];
            removeLegacyPrefixedEntries = true;

            if (_paths.RunCacheTools && !string.IsNullOrWhiteSpace(normalizedMount))
            {
                if (!Directory.Exists(normalizedMount))
                {
                    Directory.CreateDirectory(normalizedMount);
                }

                LinuxVirtualDriveService.ApplyGnomeFolderIconAndEmblem(normalizedMount);
            }
        }
        else
        {
            var folders = (await _syncService.GetSyncFoldersAsync(cancellationToken)) ?? [];
            entries = folders
                .Select(f => new BookmarkEntry(
                    f.Id,
                    f.LocalPath,
                    $"Custódia - {SanitizeSingleLine(f.EffectiveDisplayName)}"))
                .ToList();
            removeLegacyPrefixedEntries = false;
        }

        SyncGtkBookmarksEntries(
            _paths.GtkBookmarksPath,
            _paths.BookmarksStatePath,
            entries,
            enabled,
            removeLegacyPrefixedEntries);

        var env = DetectEnvironment();
        var shouldWriteDolphinPlaces = File.Exists(_paths.DolphinPlacesPath) || env.IsDolphinInstalled;
        if (shouldWriteDolphinPlaces)
        {
            SyncDolphinPlacesEntries(_paths.DolphinPlacesPath, entries, enabled);
        }
    }

    private bool InstallEmblems()
    {
        var changed = false;
        Directory.CreateDirectory(_paths.EmblemsDirectory);

        foreach (var emblem in FileManagerEmblems.AllEmblems)
        {
            var fileName = $"{emblem}.svg";
            var content = LoadEmbeddedOrDiskAssetBytes(
                $"avares://Custodia/Assets/Emblems/{fileName}",
                Path.Combine("Assets", "Emblems", fileName),
                Path.Combine("src", "Custodia.Desktop", "Assets", "Emblems", fileName));

            if (content is null || content.Length == 0)
            {
                continue;
            }

            var targetPath = Path.Combine(_paths.EmblemsDirectory, fileName);
            changed |= WriteBytesIfChanged(targetPath, content);
        }

        return changed;
    }

    private void ApplyNautilusIntegration(bool enabled, bool isNautilusPythonInstalled, string execCommand)
    {
        var userExtPath = Path.Combine(_paths.NautilusUserExtensionsDir, NautilusExtensionFileName);

        if (!enabled)
        {
            DeleteFileIfExists(userExtPath);
            DeleteDirectoryIfExists(_paths.NautilusUserScriptsDir);
            return;
        }

        var pythonBytes = LoadEmbeddedOrDiskAssetBytes(
            $"avares://Custodia/Assets/Integrations/{NautilusExtensionFileName}",
            Path.Combine("Assets", "Integrations", NautilusExtensionFileName),
            Path.Combine("src", "Custodia.Desktop", "Assets", "Integrations", NautilusExtensionFileName));

        if (pythonBytes is not null && pythonBytes.Length > 0)
        {
            var identicalSystemExists = File.Exists(_paths.NautilusSystemExtensionPath) &&
                                        File.ReadAllBytes(_paths.NautilusSystemExtensionPath).AsSpan().SequenceEqual(pythonBytes);
            if (!identicalSystemExists)
            {
                Directory.CreateDirectory(_paths.NautilusUserExtensionsDir);
                WriteBytesIfChanged(userExtPath, pythonBytes);
            }
            else
            {
                DeleteFileIfExists(userExtPath);
            }
        }

        if (isNautilusPythonInstalled)
        {
            DeleteDirectoryIfExists(_paths.NautilusUserScriptsDir);
            return;
        }

        Directory.CreateDirectory(_paths.NautilusUserScriptsDir);
        var scripts = BuildNautilusFallbackScripts(execCommand, _localization.IsEnglish);
        var expectedNames = new HashSet<string>(scripts.Keys, StringComparer.Ordinal);

        foreach (var existingFile in Directory.GetFiles(_paths.NautilusUserScriptsDir))
        {
            var name = Path.GetFileName(existingFile);
            if (!expectedNames.Contains(name))
            {
                DeleteFileIfExists(existingFile);
            }
        }

        foreach (var (fileName, scriptContent) in scripts)
        {
            var scriptPath = Path.Combine(_paths.NautilusUserScriptsDir, fileName);
            WriteTextIfChanged(scriptPath, scriptContent);
            EnsureExecutableMode(scriptPath);
        }
    }

    private bool ApplyDolphinIntegration(bool enabled, string execCommand)
    {
        var changed = false;

        if (enabled)
        {
            var kf6Menus = BuildDolphinServiceMenus(execCommand, isKf5: false);
            var kf5Menus = BuildDolphinServiceMenus(execCommand, isKf5: true);

            Directory.CreateDirectory(_paths.KioUserServiceMenusDir);
            Directory.CreateDirectory(_paths.KServices5UserMenusDir);

            foreach (var (fileName, content) in kf6Menus)
            {
                var target = Path.Combine(_paths.KioUserServiceMenusDir, fileName);
                changed |= WriteTextIfChanged(target, content);
                EnsureExecutableMode(target);
            }

            foreach (var (fileName, content) in kf5Menus)
            {
                var target = Path.Combine(_paths.KServices5UserMenusDir, fileName);
                changed |= WriteTextIfChanged(target, content);
                EnsureExecutableMode(target);
            }

            return changed;
        }

        foreach (var fileName in DolphinMenuFileNames)
        {
            changed |= DisableOrRemoveUserDesktopMenu(
                Path.Combine(_paths.KioUserServiceMenusDir, fileName),
                Path.Combine(_paths.KioSystemServiceMenusDir, fileName));

            changed |= DisableOrRemoveUserDesktopMenu(
                Path.Combine(_paths.KServices5UserMenusDir, fileName),
                Path.Combine(_paths.KServices5SystemMenusDir, fileName));
        }

        return changed;
    }

    private static bool DisableOrRemoveUserDesktopMenu(string userFilePath, string systemFilePath)
    {
        if (File.Exists(systemFilePath))
        {
            var dir = Path.GetDirectoryName(userFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            const string hiddenOverride = "[Desktop Entry]\nHidden=true\n";
            return WriteTextIfChanged(userFilePath, hiddenOverride);
        }

        if (File.Exists(userFilePath))
        {
            File.Delete(userFilePath);
            return true;
        }

        return false;
    }

    internal static IReadOnlyDictionary<string, string> BuildDolphinServiceMenus(string execCommand, bool isKf5)
    {
        var serviceTypeLine = isKf5 ? "ServiceTypes=KonqPopupMenu/Plugin\n" : string.Empty;

        var mainMenu = $"""
            [Desktop Entry]
            Type=Service
            {serviceTypeLine}MimeType=all/all;
            Actions=sync;open_drive;copy_link;toggle_pause;show_in_app;
            X-KDE-Submenu=Custódia
            Icon=custodia

            [Desktop Action sync]
            Name=Sync now
            Name[pt_BR]=Sincronizar agora
            Name[pt]=Sincronizar agora
            Icon=view-refresh
            Exec={execCommand} --shell-action sync %F

            [Desktop Action open_drive]
            Name=Open in Google Drive
            Name[pt_BR]=Abrir no Google Drive
            Name[pt]=Abrir no Google Drive
            Icon=internet-web-browser
            Exec={execCommand} --shell-action open_drive %f

            [Desktop Action copy_link]
            Name=Copy share link
            Name[pt_BR]=Copiar link de compartilhamento
            Name[pt]=Copiar link de compartilhamento
            Icon=edit-copy
            Exec={execCommand} --shell-action copy_link %f

            [Desktop Action toggle_pause]
            Name=Pause or resume sync
            Name[pt_BR]=Pausar ou retomar sincronização
            Name[pt]=Pausar ou retomar sincronização
            Icon=media-playback-pause
            Exec={execCommand} --shell-action toggle_pause %F

            [Desktop Action show_in_app]
            Name=Show in Custódia
            Name[pt_BR]=Mostrar no Custódia
            Name[pt]=Mostrar no Custódia
            Icon=custodia
            Exec={execCommand} --shell-action show_in_app %F
            """.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";

        var folderMenu = $"""
            [Desktop Entry]
            Type=Service
            {serviceTypeLine}MimeType=inode/directory;
            Actions=add_folder;
            X-KDE-Submenu=Custódia
            Icon=custodia

            [Desktop Action add_folder]
            Name=Sync folder with Custódia
            Name[pt_BR]=Sincronizar pasta com o Custódia
            Name[pt]=Sincronizar pasta com o Custódia
            Icon=folder-sync
            Exec={execCommand} --shell-action add_folder %F
            """.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";

        var fileMenu = $"""
            [Desktop Entry]
            Type=Service
            {serviceTypeLine}MimeType=all/allfiles;
            Actions=upload;
            X-KDE-Submenu=Custódia
            Icon=custodia

            [Desktop Action upload]
            Name=Upload to Google Drive
            Name[pt_BR]=Enviar para o Google Drive
            Name[pt]=Enviar para o Google Drive
            Icon=cloud-upload
            Exec={execCommand} --shell-action upload %F
            """.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [DolphinMainMenuFile] = mainMenu,
            [DolphinFolderMenuFile] = folderMenu,
            [DolphinFileMenuFile] = fileMenu
        };
    }

    internal static IReadOnlyDictionary<string, string> BuildNautilusFallbackScripts(string execCommand, bool isEnglish)
    {
        if (isEnglish)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Sync now"] = BuildNautilusScript(execCommand, "sync"),
                ["Open in Google Drive"] = BuildNautilusScript(execCommand, "open_drive"),
                ["Copy share link"] = BuildNautilusScript(execCommand, "copy_link"),
                ["Pause or resume sync"] = BuildNautilusScript(execCommand, "toggle_pause"),
                ["Sync folder or upload"] = BuildNautilusSmartAddOrUploadScript(execCommand),
                ["Show in Custódia"] = BuildNautilusScript(execCommand, "show_in_app")
            };
        }

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Sincronizar agora"] = BuildNautilusScript(execCommand, "sync"),
            ["Abrir no Google Drive"] = BuildNautilusScript(execCommand, "open_drive"),
            ["Copiar link"] = BuildNautilusScript(execCommand, "copy_link"),
            ["Pausar ou retomar"] = BuildNautilusScript(execCommand, "toggle_pause"),
            ["Sincronizar pasta ou enviar"] = BuildNautilusSmartAddOrUploadScript(execCommand),
            ["Mostrar no Custódia"] = BuildNautilusScript(execCommand, "show_in_app")
        };
    }

    internal static string BuildNautilusScript(string execCommand, string action) =>
        $$"""
        #!/usr/bin/env bash
        set -euo pipefail
        TARGETS=()
        if [[ -n "${NAUTILUS_SCRIPT_SELECTED_FILE_PATHS:-}" ]]; then
          while IFS= read -r line; do
            [[ -n "${line}" ]] && TARGETS+=("${line}")
          done <<< "${NAUTILUS_SCRIPT_SELECTED_FILE_PATHS}"
        fi
        if [[ ${#TARGETS[@]} -eq 0 ]] && [[ $# -gt 0 ]]; then
          TARGETS=("$@")
        fi
        if [[ ${#TARGETS[@]} -eq 0 ]] && [[ -n "${NAUTILUS_SCRIPT_CURRENT_URI:-}" ]]; then
          TARGETS+=("${NAUTILUS_SCRIPT_CURRENT_URI}")
        fi
        exec {{execCommand}} --shell-action {{action}} "${TARGETS[@]}"
        """.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";

    private static string BuildNautilusSmartAddOrUploadScript(string execCommand) =>
        $$"""
        #!/usr/bin/env bash
        set -euo pipefail
        TARGETS=()
        if [[ -n "${NAUTILUS_SCRIPT_SELECTED_FILE_PATHS:-}" ]]; then
          while IFS= read -r line; do
            [[ -n "${line}" ]] && TARGETS+=("${line}")
          done <<< "${NAUTILUS_SCRIPT_SELECTED_FILE_PATHS}"
        fi
        if [[ ${#TARGETS[@]} -eq 0 ]] && [[ $# -gt 0 ]]; then
          TARGETS=("$@")
        fi
        if [[ ${#TARGETS[@]} -eq 0 ]] && [[ -n "${NAUTILUS_SCRIPT_CURRENT_URI:-}" ]]; then
          TARGETS+=("${NAUTILUS_SCRIPT_CURRENT_URI}")
        fi
        ACTION="upload"
        if [[ ${#TARGETS[@]} -gt 0 ]] && [[ -d "${TARGETS[0]}" ]]; then
          ACTION="add_folder"
        fi
        exec {{execCommand}} --shell-action "${ACTION}" "${TARGETS[@]}"
        """.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";

    internal readonly record struct BookmarkEntry(string Id, string LocalPath, string Label);

    internal static void SyncGtkBookmarksFile(
        string bookmarksPath,
        string statePath,
        IReadOnlyList<LocalSyncFolder> folders,
        bool enabled)
    {
        var entries = enabled
            ? folders.Select(f => new BookmarkEntry(
                f.Id,
                f.LocalPath,
                $"Custódia - {SanitizeSingleLine(f.EffectiveDisplayName)}")).ToList()
            : [];
        SyncGtkBookmarksEntries(bookmarksPath, statePath, entries, enabled, removeLegacyPrefixedEntries: false);
    }

    internal static void SyncGtkBookmarksEntries(
        string bookmarksPath,
        string statePath,
        IReadOnlyList<BookmarkEntry> entries,
        bool enabled,
        bool removeLegacyPrefixedEntries = false)
    {
        var previouslyManaged = LoadManagedUris(statePath);
        var existingLines = File.Exists(bookmarksPath)
            ? File.ReadAllLines(bookmarksPath).ToList()
            : [];

        if (!File.Exists(bookmarksPath) && (!enabled || entries.Count == 0) && previouslyManaged.Count == 0)
        {
            return;
        }

        var desired = new List<(string Uri, string Label)>();
        var desiredUris = new HashSet<string>(StringComparer.Ordinal);
        if (enabled)
        {
            foreach (var item in entries)
            {
                var uri = ToCanonicalFileUri(item.LocalPath);
                if (string.IsNullOrWhiteSpace(uri) || !desiredUris.Add(uri))
                {
                    continue;
                }

                desired.Add((uri, SanitizeSingleLine(item.Label)));
            }
        }

        var keptLines = new List<string>();
        var existingUnmanagedUris = new HashSet<string>(StringComparer.Ordinal);

        foreach (var rawLine in existingLines)
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                continue;
            }

            var firstSpace = trimmed.IndexOfAny([' ', '\t']);
            var uriPart = firstSpace > 0 ? trimmed[..firstSpace] : trimmed;
            var labelPart = firstSpace > 0 ? trimmed[(firstSpace + 1)..].TrimStart() : string.Empty;
            var canonicalUri = CanonicalizeFileUri(uriPart);
            var isLegacyPrefixed = removeLegacyPrefixedEntries &&
                                   labelPart.StartsWith("Custódia - ", StringComparison.Ordinal);

            if (previouslyManaged.Contains(canonicalUri) || isLegacyPrefixed)
            {
                continue;
            }

            existingUnmanagedUris.Add(canonicalUri);
            keptLines.Add(rawLine);
        }

        var nextManaged = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (uri, label) in desired)
        {
            if (existingUnmanagedUris.Contains(uri))
            {
                continue;
            }

            keptLines.Add($"{uri} {label}");
            nextManaged.Add(uri);
        }

        var newContent = keptLines.Count == 0
            ? string.Empty
            : string.Join('\n', keptLines) + "\n";

        if (File.Exists(bookmarksPath) || keptLines.Count > 0)
        {
            var dir = Path.GetDirectoryName(bookmarksPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            WriteTextIfChanged(bookmarksPath, newContent);
        }

        SaveManagedUris(statePath, nextManaged);
    }

    internal static void SyncDolphinPlacesFile(
        string placesPath,
        IReadOnlyList<LocalSyncFolder> folders,
        bool enabled)
    {
        var entries = enabled
            ? folders.Select(f => new BookmarkEntry(
                f.Id,
                f.LocalPath,
                $"Custódia - {SanitizeSingleLine(f.EffectiveDisplayName)}")).ToList()
            : [];
        SyncDolphinPlacesEntries(placesPath, entries, enabled);
    }

    internal static void SyncDolphinPlacesEntries(
        string placesPath,
        IReadOnlyList<BookmarkEntry> entries,
        bool enabled)
    {
        XDocument doc;
        XElement root;

        if (File.Exists(placesPath))
        {
            try
            {
                doc = XDocument.Load(placesPath);
                root = doc.Root ?? CreateEmptyXbelRoot();
                if (doc.Root is null)
                {
                    doc = new XDocument(new XDeclaration("1.0", "UTF-8", null), root);
                }
            }
            catch
            {
                root = CreateEmptyXbelRoot();
                doc = new XDocument(
                    new XDeclaration("1.0", "UTF-8", null),
                    new XDocumentType("xbel", null, null, null),
                    root);
            }
        }
        else
        {
            if (!enabled || entries.Count == 0)
            {
                return;
            }

            root = CreateEmptyXbelRoot();
            doc = new XDocument(
                new XDeclaration("1.0", "UTF-8", null),
                new XDocumentType("xbel", null, null, null),
                root);
        }

        var beforeXml = doc.ToString(SaveOptions.DisableFormatting);

        var custBookmarks = root.Elements("bookmark")
            .Where(IsCustodiaManagedPlace)
            .ToList();
        foreach (var node in custBookmarks)
        {
            node.Remove();
        }

        var existingHrefs = root.Elements("bookmark")
            .Select(b => CanonicalizeFileUri((string?)b.Attribute("href") ?? string.Empty))
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .ToHashSet(StringComparer.Ordinal);

        if (enabled)
        {
            foreach (var item in entries)
            {
                var uri = ToCanonicalFileUri(item.LocalPath);
                if (string.IsNullOrWhiteSpace(uri) || !existingHrefs.Add(uri))
                {
                    continue;
                }

                var entry = new XElement("bookmark",
                    new XAttribute("href", uri),
                    new XElement("title", SanitizeSingleLine(item.Label)),
                    new XElement("info",
                        new XElement("metadata",
                            new XAttribute("owner", "http://freedesktop.org"),
                            new XElement(BookmarkNs + "icon", new XAttribute("name", "custodia"))),
                        new XElement("metadata",
                            new XAttribute("owner", "http://www.kde.org"),
                            new XElement("ID", $"{CustodiaPlaceIdPrefix}{item.Id}"))));
                root.Add(entry);
            }
        }

        var afterXml = doc.ToString(SaveOptions.DisableFormatting);
        if (string.Equals(beforeXml, afterXml, StringComparison.Ordinal) && File.Exists(placesPath))
        {
            return;
        }

        var dir = Path.GetDirectoryName(placesPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        using var ms = new MemoryStream();
        using (var writer = new StreamWriter(ms, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true))
        {
            doc.Save(writer, SaveOptions.None);
        }
        WriteBytesIfChanged(placesPath, ms.ToArray());
    }

    private static XElement CreateEmptyXbelRoot() =>
        new("xbel",
            new XAttribute(XNamespace.Xmlns + "bookmark", BookmarkNs.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "kdepriv", KdePrivNs.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "mime", MimeNs.NamespaceName));

    private static bool IsCustodiaManagedPlace(XElement bookmark)
    {
        var kdeMeta = bookmark.Element("info")?
            .Elements("metadata")
            .FirstOrDefault(m => string.Equals((string?)m.Attribute("owner"), "http://www.kde.org", StringComparison.Ordinal));
        var id = (string?)kdeMeta?.Element("ID");
        return !string.IsNullOrWhiteSpace(id) && id.StartsWith(CustodiaPlaceIdPrefix, StringComparison.Ordinal);
    }

    private static string ToCanonicalFileUri(string localPath)
    {
        var normalized = FileManagerStatusResolver.NormalizeLocalPath(localPath);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return string.Empty;
        }

        return CanonicalizeFileUri(new Uri(normalized).AbsoluteUri);
    }

    private static string CanonicalizeFileUri(string rawUri)
    {
        if (string.IsNullOrWhiteSpace(rawUri))
        {
            return string.Empty;
        }

        var trimmed = rawUri.Trim();
        return trimmed.Length > "file:///".Length
            ? trimmed.TrimEnd('/')
            : trimmed;
    }

    private static string SanitizeSingleLine(string value) =>
        value.Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static HashSet<string> LoadManagedUris(string statePath)
    {
        try
        {
            if (!File.Exists(statePath))
            {
                return new HashSet<string>(StringComparer.Ordinal);
            }

            var json = File.ReadAllText(statePath);
            var list = JsonSerializer.Deserialize<List<string>>(json);
            return list is null
                ? new HashSet<string>(StringComparer.Ordinal)
                : list.Select(CanonicalizeFileUri)
                    .Where(u => !string.IsNullOrWhiteSpace(u))
                    .ToHashSet(StringComparer.Ordinal);
        }
        catch
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    private static void SaveManagedUris(string statePath, HashSet<string> uris)
    {
        try
        {
            if (uris.Count == 0)
            {
                DeleteFileIfExists(statePath);
                return;
            }

            var dir = Path.GetDirectoryName(statePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var ordered = uris.OrderBy(u => u, StringComparer.Ordinal).ToArray();
            var json = JsonSerializer.Serialize(ordered);
            WriteTextIfChanged(statePath, json);
        }
        catch
        {
        }
    }

    private bool CheckBinaryExists(string binaryName)
    {
        if (_paths.BinaryExistsCheck is not null)
        {
            return _paths.BinaryExistsCheck(binaryName);
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(dir, binaryName);
                if (File.Exists(candidate))
                {
                    return true;
                }
            }
        }

        return File.Exists($"/usr/bin/{binaryName}") || File.Exists($"/bin/{binaryName}");
    }

    private bool CheckNautilusPythonInstalled()
    {
        foreach (var dir in _paths.NautilusPythonExtensionSearchDirs)
        {
            try
            {
                if (!Directory.Exists(dir))
                {
                    continue;
                }

                if (Directory.EnumerateFiles(dir, "libnautilus-python*.so*").Any())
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

    private static bool IsDolphinMenuActive(string userDir, string systemDir)
    {
        var userMenu = Path.Combine(userDir, DolphinMainMenuFile);
        if (File.Exists(userMenu))
        {
            return !IsHiddenDesktopEntry(userMenu);
        }

        var systemMenu = Path.Combine(systemDir, DolphinMainMenuFile);
        return File.Exists(systemMenu) && !IsHiddenDesktopEntry(systemMenu);
    }

    private static bool IsHiddenDesktopEntry(string desktopFilePath)
    {
        try
        {
            var lines = File.ReadAllLines(desktopFilePath);
            return lines.Any(line =>
                string.Equals(line.Trim(), "Hidden=true", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    private static byte[]? LoadEmbeddedOrDiskAssetBytes(string avaresUri, params string[] relativeFallbacks)
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri(avaresUri));
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }
        catch
        {
            foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
            {
                var dir = new DirectoryInfo(start);
                for (var depth = 0; depth < 6 && dir is not null; depth++, dir = dir.Parent)
                {
                    foreach (var rel in relativeFallbacks)
                    {
                        var candidate = Path.Combine(dir.FullName, rel);
                        if (File.Exists(candidate))
                        {
                            return File.ReadAllBytes(candidate);
                        }
                    }
                }
            }

            return null;
        }
    }

    private static bool WriteBytesIfChanged(string path, byte[] content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (File.Exists(path))
        {
            var existing = File.ReadAllBytes(path);
            if (existing.AsSpan().SequenceEqual(content))
            {
                return false;
            }
        }

        File.WriteAllBytes(path, content);
        return true;
    }

    private static bool WriteTextIfChanged(string path, string content) =>
        WriteBytesIfChanged(path, Encoding.UTF8.GetBytes(content));

    private static void EnsureExecutableMode(string path)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        catch
        {
        }
    }

    private static void DeleteFileIfExists(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static void DeleteDirectoryIfExists(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private void OnSyncFoldersChanged(object? sender, EventArgs e)
    {
        _ = UpdateBookmarksAsync();
    }

    private void OnAccountChanged(object? sender, DriveAccount e)
    {
        _ = UpdateBookmarksAsync();
    }

    private void OnLanguageChanged(object? sender, string language)
    {
        _ = ApplyIntegrationAsync();
    }

    private void OnVirtualDriveStateChanged(object? sender, EventArgs e)
    {
        _ = UpdateBookmarksAsync();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _syncService.SyncFoldersChanged -= OnSyncFoldersChanged;
        _syncService.AccountChanged -= OnAccountChanged;
        _localization.LanguageChanged -= OnLanguageChanged;
        if (_virtualDrive is not null)
        {
            _virtualDrive.StateChanged -= OnVirtualDriveStateChanged;
        }
        _applyGate.Dispose();
    }
}
