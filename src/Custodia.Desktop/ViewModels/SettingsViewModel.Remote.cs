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
    private async Task GeneratePairingQrAsync()
    {
        if (_remoteControl is null || !CanGeneratePairingQr)
        {
            return;
        }

        RemotePairingFeedbackText = string.Empty;
        if (RemoteControlEnabled != _settingsService.Current.RemoteControlEnabled ||
            !string.Equals(RemoteRelayUrl.Trim(), _settingsService.Current.RemoteRelayUrl, StringComparison.Ordinal) ||
            !string.Equals(RemoteHostName.Trim(), _settingsService.Current.RemoteHostName, StringComparison.Ordinal))
        {
            await SaveSettingsAsync();
        }

        try
        {
            var session = await _remoteControl.GeneratePairingSessionAsync();
            ApplyPairingSessionVisuals(session);
        }
        catch (Exception ex)
        {
            ClearPairingQrVisuals();
            RemotePairingFeedbackText = Loc.Format("RemoteStatusErrorFmt", ex.Message);
        }
    }

    [RelayCommand]
    private void TogglePrivacyDetails() => IsPrivacyDetailsExpanded = !IsPrivacyDetailsExpanded;

    [RelayCommand]
    private void OpenQrZoom()
    {
        if (!string.IsNullOrWhiteSpace(CurrentExclusiveQrToken))
        {
            var previous = ZoomedQrBitmap;
            ZoomedQrBitmap = QrCodeGenerator.RenderBitmap(CurrentExclusiveQrToken, 440);
            previous?.Dispose();
            IsQrZoomed = true;
        }
    }

    [RelayCommand]
    private void CloseQrZoom()
    {
        IsQrZoomed = false;
    }

    [RelayCommand]
    private void RevealPinManually()
    {
        IsManualPinRevealed = true;
    }

    [RelayCommand]
    private async Task RotatePairingCodeAsync()
    {
        if (_remoteControl is null || !CanGeneratePairingQr)
        {
            return;
        }

        await GeneratePairingQrAsync();
        if (HasPairingQrCode)
        {
            RemotePairingFeedbackText = Loc.Text("PairingCodeRotatedFeedback");
        }
    }

    [RelayCommand]
    private async Task CopyPairingPinAsync()
    {
        var rawPin = _remoteControl?.ActivePairingSession?.VerificationPin;
        if (CopyTextCallback is not null && !string.IsNullOrWhiteSpace(rawPin))
        {
            await CopyTextCallback.Invoke(rawPin);
            RemotePairingFeedbackText = Loc.Text("PairingPinCopiedFeedback");
        }
    }

    [RelayCommand]
    private async Task CopyPairingUriAsync()
    {
        var tokenToCopy = !string.IsNullOrWhiteSpace(CurrentExclusiveQrToken)
            ? CurrentExclusiveQrToken
            : CurrentPairingQrUri;
        if (CopyTextCallback is not null && !string.IsNullOrWhiteSpace(tokenToCopy))
        {
            await CopyTextCallback.Invoke(tokenToCopy);
            RemotePairingFeedbackText = Loc.Text("PairingUriCopiedFeedback");
        }
    }

    [RelayCommand]
    private async Task RevokeAllRemoteDevicesAsync()
    {
        if (_remoteControl is not null)
        {
            await _remoteControl.RevokeAllDevicesAsync();
        }
    }

    private async Task RevokeRemoteDeviceAsync(string deviceId)
    {
        if (_remoteControl is not null)
        {
            await _remoteControl.RevokeDeviceAsync(deviceId);
        }
    }

    private void RefreshRemoteControlState()
    {
        if (_remoteControl is null)
        {
            RemoteConnectionStatusText = RemoteControlEnabled
                ? Loc.Text("RemoteStatusMissingRelay")
                : Loc.Text("RemoteStatusDisabled");
            return;
        }

        RemoteConnectionStatusText = _remoteControl.State switch
        {
            RemoteConnectionState.Disabled => Loc.Text("RemoteStatusDisabled"),
            RemoteConnectionState.MissingRelayUrl => Loc.Text("RemoteStatusMissingRelay"),
            RemoteConnectionState.Connecting => Loc.Text("RemoteStatusConnecting"),
            RemoteConnectionState.Connected => Loc.Text("RemoteStatusConnected"),
            RemoteConnectionState.Reconnecting => Loc.Format("RemoteStatusReconnectingFmt", HumanizeRelayError(_remoteControl.LastError)),
            RemoteConnectionState.Error => Loc.Format("RemoteStatusErrorFmt", HumanizeRelayError(_remoteControl.LastError)),
            _ => Loc.Text("RemoteStatusDisabled")
        };

        var session = _remoteControl.ActivePairingSession;
        if (session is null || session.ExpiresAtUtc <= DateTimeOffset.UtcNow)
        {
            if (IsPairingQrExpired && HasPairingQrCode)
            {
                PairingQrHintText = Loc.Text("PairingQrExpiredStatus");
            }
            else if (_pairingQrExpiresAtUtc.HasValue && HasPairingQrCode)
            {
                _ = ExpireAndRevokePairingQrAsync();
            }
            else if (PairingQrBitmap is not null)
            {
                ClearPairingQrVisuals();
            }
        }
        else if (!string.Equals(CurrentPairingQrUri, session.QrUri, StringComparison.Ordinal))
        {
            ApplyPairingSessionVisuals(session);
        }
        else if (session.HasBeenScanned && !IsPairingQrScanned && !IsPairingScanTransitionVisible)
        {
            PairingScannedBannerText = !string.IsNullOrWhiteSpace(session.ScannedByDeviceName)
                ? Loc.Format("PairingQrScannedBannerFmt", session.ScannedByDeviceName)
                : Loc.Format("PairingQrScannedBannerFmt", "Mobile");
            IsPairingQrScanned = true;
        }

        PairedRemoteDevices.Clear();
        foreach (var device in _remoteControl.PairedDevices)
        {
            var isTablet = RemotePairedDeviceItemViewModel.DetectIsTablet(device.DeviceName);
            var kindLabel = isTablet ? Loc.Text("PhoneLinkDeviceKindTablet") : Loc.Text("PhoneLinkDeviceKindPhone");
            var localTime = device.PairedAtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
            PairedRemoteDevices.Add(new RemotePairedDeviceItemViewModel(
                device.DeviceId,
                device.DeviceName,
                Loc.Format("PairedDeviceMetaFmt", localTime),
                Loc.Text("RevokeDeviceButton"),
                new AsyncRelayCommand(() => RevokeRemoteDeviceAsync(device.DeviceId)),
                isTablet,
                kindLabel));
        }

        OnPropertyChanged(nameof(HasPairedRemoteDevices));
        OnPropertyChanged(nameof(HasMultiplePairedRemoteDevices));
    }

    private string HumanizeRelayError(string? rawError)
    {
        if (string.IsNullOrWhiteSpace(rawError))
        {
            return Loc.IsEnglish ? "offline" : "sem resposta";
        }

        if (rawError.Contains("404", StringComparison.OrdinalIgnoreCase) ||
            rawError.Contains("101", StringComparison.OrdinalIgnoreCase) ||
            rawError.Contains("WebSocket", StringComparison.OrdinalIgnoreCase))
        {
            return Loc.IsEnglish
                ? "relay endpoint not active at this URL yet"
                : "serviço relay ainda não ativo neste link";
        }

        if (rawError.Contains("Name or service", StringComparison.OrdinalIgnoreCase) ||
            rawError.Contains("nodename", StringComparison.OrdinalIgnoreCase) ||
            rawError.Contains("resolve", StringComparison.OrdinalIgnoreCase))
        {
            return Loc.IsEnglish
                ? "address not found"
                : "endereço não encontrado";
        }

        if (rawError.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
            rawError.Contains("refused", StringComparison.OrdinalIgnoreCase))
        {
            return Loc.IsEnglish
                ? "no response right now"
                : "sem resposta no momento";
        }

        return Loc.IsEnglish ? "connection unavailable" : "conexão indisponível";
    }

    private void ApplyPairingSessionVisuals(RemotePairingSession session)
    {
        var exclusiveToken = RemoteCrypto.EncodeExclusiveQrToken(session.QrUri);
        ReplacePairingQrBitmap(QrCodeGenerator.RenderBitmap(exclusiveToken, 280));
        CurrentPairingQrUri = session.QrUri;
        CurrentExclusiveQrToken = exclusiveToken;
        VerificationPinDisplay = FormatVerificationPin(session.VerificationPin);
        IsPreviewPairingMode = !session.IsRelayConfigured;
        IsPairingQrScanned = session.HasBeenScanned;
        IsManualPinRevealed = false;
        IsPairingQrExpired = false;
        _pairingQrExpiresAtUtc = session.ExpiresAtUtc;
        PairingScannedBannerText = session.HasBeenScanned && !string.IsNullOrWhiteSpace(session.ScannedByDeviceName)
            ? Loc.Format("PairingQrScannedBannerFmt", session.ScannedByDeviceName)
            : Loc.Format("PairingQrScannedBannerFmt", "Mobile");
        PairingQrHintText = Loc.Format("PairingQrExpiresOnlyFmt", session.ExpiresAtUtc.ToLocalTime().ToString("HH:mm"));
        if (IsQrZoomed)
        {
            var prevZoom = ZoomedQrBitmap;
            ZoomedQrBitmap = QrCodeGenerator.RenderBitmap(exclusiveToken, 440);
            prevZoom?.Dispose();
        }

        if (session.ExpiresAtUtc <= DateTimeOffset.UtcNow)
        {
            _ = ExpireAndRevokePairingQrAsync();
        }
        else
        {
            StartPairingExpiryMonitor();
        }
    }

    private void StartPairingExpiryMonitor()
    {
        if (_pairingExpiryTimer is null)
        {
            _pairingExpiryTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _pairingExpiryTimer.Tick += (_, _) =>
            {
                if (_pairingQrExpiresAtUtc.HasValue && DateTimeOffset.UtcNow >= _pairingQrExpiresAtUtc.Value)
                {
                    _ = ExpireAndRevokePairingQrAsync();
                }
            };
        }

        if (!_pairingExpiryTimer.IsEnabled)
        {
            _pairingExpiryTimer.Start();
        }
    }

    private void StopPairingExpiryMonitor()
    {
        _pairingExpiryTimer?.Stop();
    }

    internal async Task ExpireAndRevokePairingQrAsync()
    {
        StopPairingExpiryMonitor();
        _pairingQrExpiresAtUtc = null;

        if (!HasPairingQrCode || IsPairingSuccessBannerVisible)
        {
            return;
        }

        IsQrZoomed = false;
        IsPairingScanTransitionVisible = false;
        IsPairingQrScanned = false;
        IsManualPinRevealed = false;
        IsPairingQrExpired = true;
        CurrentPairingQrUri = string.Empty;
        CurrentExclusiveQrToken = string.Empty;
        VerificationPinDisplay = string.Empty;
        PairingScannedBannerText = string.Empty;
        PairingQrHintText = Loc.Text("PairingQrExpiredStatus");

        if (_remoteControl is not null)
        {
            try
            {
                await _remoteControl.ClearPairingSessionAsync();
            }
            catch
            {
            }
        }
    }

    private async void OnRemoteQrScanned(string deviceName)
    {
        IsQrZoomed = false;
        IsPairingSuccessBannerVisible = false;
        RemotePairingFeedbackText = string.Empty;
        PairingScannedBannerText = Loc.Format("PairingQrScannedBannerFmt", deviceName);
        IsPairingScanTransitionVisible = true;

        var sessionUri = CurrentPairingQrUri;
        await Task.Delay(950);

        // Reveal the 8-digit code only if the same pairing session is still active.
        if (string.Equals(CurrentPairingQrUri, sessionUri, StringComparison.Ordinal) && HasPairingQrCode)
        {
            IsPairingScanTransitionVisible = false;
            IsPairingQrScanned = true;
        }
        else
        {
            IsPairingScanTransitionVisible = false;
        }
    }

    private async void OnRemotePairingCompleted(string deviceName)
    {
        ClearPairingQrVisuals();
        PairingSuccessBannerText = Loc.Format("PairingSuccessBannerFmt", deviceName);
        IsPairingSuccessBannerVisible = true;
        RefreshRemoteControlState();

        await Task.Delay(4500);
        IsPairingSuccessBannerVisible = false;
    }

    private static string FormatVerificationPin(string rawPin)
    {
        var clean = RemoteCrypto.NormalizeVerificationPin(rawPin);
        return clean.Length switch
        {
            6 => $"{clean[..3]} {clean[3..]}",
            8 => $"{clean[..4]} {clean[4..]}",
            _ => clean
        };
    }

    private void ReplacePairingQrBitmap(Bitmap? next)
    {
        var previous = PairingQrBitmap;
        PairingQrBitmap = next;
        previous?.Dispose();
    }

    private void ClearPairingQrVisuals()
    {
        StopPairingExpiryMonitor();
        _pairingQrExpiresAtUtc = null;
        ReplacePairingQrBitmap(null);
        var prevZoom = ZoomedQrBitmap;
        ZoomedQrBitmap = null;
        prevZoom?.Dispose();
        IsQrZoomed = false;
        IsPairingQrExpired = false;
        IsPairingScanTransitionVisible = false;
        IsPairingQrScanned = false;
        IsManualPinRevealed = false;
        PairingScannedBannerText = string.Empty;
        CurrentPairingQrUri = string.Empty;
        CurrentExclusiveQrToken = string.Empty;
        VerificationPinDisplay = string.Empty;
        IsPreviewPairingMode = false;
        PairingQrHintText = string.Empty;
        RemotePairingFeedbackText = string.Empty;
    }

}
