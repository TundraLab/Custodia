using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using TundraDrive.Desktop.ViewModels;

namespace TundraDrive.Desktop.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();

        const RoutingStrategies dragRouting = RoutingStrategies.Tunnel | RoutingStrategies.Bubble;
        AddHandler(DragDrop.DragEnterEvent, OnCredentialsDragEnter, dragRouting);
        AddHandler(DragDrop.DragOverEvent, OnCredentialsDragOver, dragRouting);
        AddHandler(DragDrop.DragLeaveEvent, OnCredentialsDragLeave, dragRouting);
        AddHandler(DragDrop.DropEvent, OnCredentialsDrop, dragRouting);

        AccountDropZone.AddHandler(DragDrop.DragEnterEvent, OnCredentialsDragEnter, dragRouting);
        AccountDropZone.AddHandler(DragDrop.DragOverEvent, OnCredentialsDragOver, dragRouting);
        AccountDropZone.AddHandler(DragDrop.DragLeaveEvent, OnCredentialsDragLeave, dragRouting);
        AccountDropZone.AddHandler(DragDrop.DropEvent, OnCredentialsDrop, dragRouting);

        AccountDropZoneButton.AddHandler(DragDrop.DragEnterEvent, OnCredentialsDragEnter, dragRouting);
        AccountDropZoneButton.AddHandler(DragDrop.DragOverEvent, OnCredentialsDragOver, dragRouting);
        AccountDropZoneButton.AddHandler(DragDrop.DragLeaveEvent, OnCredentialsDragLeave, dragRouting);
        AccountDropZoneButton.AddHandler(DragDrop.DropEvent, OnCredentialsDrop, dragRouting);

        NewIgnorePatternTextBox.KeyDown += OnIgnorePatternKeyDown;
    }

    private void OnIgnorePatternKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter && e.Key != Key.Return)
        {
            return;
        }

        if (DataContext is SettingsViewModel vm && vm.AddIgnorePatternCommand.CanExecute(null))
        {
            vm.AddIgnorePatternCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnCredentialsDragEnter(object? sender, DragEventArgs e) => UpdateDragState(e);

    private void OnCredentialsDragOver(object? sender, DragEventArgs e) => UpdateDragState(e);

    private void OnCredentialsDragLeave(object? sender, DragEventArgs e)
    {
        if (DataContext is SettingsViewModel vm)
        {
            vm.IsCredentialsDragOver = false;
        }
    }

    private void UpdateDragState(DragEventArgs e)
    {
        if (DataContext is SettingsViewModel vm &&
            vm.IsAccountsTab &&
            CanAcceptDroppedFile(e.DataTransfer))
        {
            vm.IsCredentialsDragOver = true;
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
            return;
        }

        if (DataContext is SettingsViewModel vmLeave)
        {
            vmLeave.IsCredentialsDragOver = false;
        }

        e.DragEffects = DragDropEffects.None;
    }

    private void OnCredentialsDrop(object? sender, DragEventArgs e)
    {
        if (e.Handled || DataContext is not SettingsViewModel vm)
        {
            return;
        }

        vm.IsCredentialsDragOver = false;
        if (!vm.IsAccountsTab)
        {
            return;
        }

        var path = ExtractFirstDroppedFilePath(e.DataTransfer);
        if (string.IsNullOrWhiteSpace(path))
        {
            if (CanAcceptDroppedFile(e.DataTransfer))
            {
                e.Handled = true;
                vm.ReportInvalidDroppedCredentialsFile();
            }

            return;
        }

        e.Handled = true;
        vm.StageAccountJsonFile(path);
    }

    private static bool CanAcceptDroppedFile(IDataTransfer data)
    {
        if (data.Formats.Contains(DataFormat.File))
        {
            return true;
        }

        foreach (var format in data.Formats)
        {
            var id = format.Identifier;
            if (!string.IsNullOrWhiteSpace(id) &&
                (id.Contains("uri-list", StringComparison.OrdinalIgnoreCase) ||
                 id.Contains("file", StringComparison.OrdinalIgnoreCase) ||
                 id.Contains("portal", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        if (data.TryGetFiles() is { } files && files.Length > 0)
        {
            return true;
        }

        var text = data.TryGetText();
        return !string.IsNullOrWhiteSpace(text) &&
               (text.Contains("file://", StringComparison.OrdinalIgnoreCase) ||
                text.Contains(".json", StringComparison.OrdinalIgnoreCase) ||
                Path.IsPathRooted(text.Trim()));
    }

    private static string? ExtractFirstDroppedFilePath(IDataTransfer data)
    {
        var files = data.TryGetFiles();
        if (files is not null)
        {
            foreach (var item in files)
            {
                var path = item.TryGetLocalPath() ?? item.Path?.LocalPath;
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    return path;
                }
            }
        }

        var rawText = data.TryGetText();
        if (!string.IsNullOrWhiteSpace(rawText))
        {
            foreach (var rawLine in rawText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (rawLine.StartsWith('#'))
                {
                    continue;
                }

                string? candidate = null;
                if (Uri.TryCreate(rawLine, UriKind.Absolute, out var uri) && uri.IsFile)
                {
                    candidate = uri.LocalPath;
                }
                else if (Path.IsPathRooted(rawLine))
                {
                    candidate = rawLine;
                }

                if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }
}
