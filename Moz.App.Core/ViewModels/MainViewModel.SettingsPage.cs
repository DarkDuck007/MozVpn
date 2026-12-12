using Moz.App.Core.Hosting;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Moz.App.Core.Models;
using Moz.App.Core.Services;
using MozUtil.NatUtils;

namespace Moz.App.Core.ViewModels;

public partial class MainViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSimpleView), nameof(ShowAdvancedView), nameof(ShowAdvancedHeaderControls))]
    private bool _isSettingsOpen;

    [ObservableProperty] private SplitTunnelViewModel? _settingsViewModel;

    public bool ShowSimpleView => IsSimpleMode && !IsSettingsOpen;

    public bool ShowAdvancedView => !IsSimpleMode && !IsSettingsOpen;

    public bool ShowAdvancedHeaderControls => !IsSimpleMode && !IsSettingsOpen;

    [RelayCommand]
    private async Task ToggleSettingsAsync()
    {
        if (IsSettingsOpen)
        {
            await CloseSettingsWithPromptAsync();
        }
        else
        {
            OpenSettingsPage();
        }
    }

    private async Task CloseSettingsWithPromptAsync()
    {
        var vm = SettingsViewModel;
        if (vm is not null && vm.HasUnsavedChanges)
        {
            bool apply = await ConfirmAsync(
                "Unsaved Settings",
                "You have unsaved changes in Settings. Apply them before closing?",
                "Apply");
            if (apply)
            {
                await ApplyAndCloseSettingsAsync(vm);
                return;
            }
        }
        CloseSettingsPage();
    }

    [RelayCommand]
    private void OpenSplitTunnel() => OpenSettingsPage();

    private void OpenSettingsPage()
    {
        CloseSettingsPage();

        var vm = new SplitTunnelViewModel(_settings.SplitTunnel, _settings.ConnectionTuning);
        vm.CloseRequested += OnSettingsCloseRequested;
        vm.Interfaces.Start();
        SettingsViewModel = vm;
        IsSettingsOpen = true;
    }

    private void CloseSettingsPage()
    {
        if (SettingsViewModel is not null)
        {
            SettingsViewModel.CloseRequested -= OnSettingsCloseRequested;
            SettingsViewModel.Interfaces.Stop();
            SettingsViewModel = null;
        }
        IsSettingsOpen = false;
    }

    private async void OnSettingsCloseRequested(bool saved)
    {
        var vm = SettingsViewModel;
        if (!saved || vm is null)
        {
            CloseSettingsPage();
            return;
        }
        await ApplyAndCloseSettingsAsync(vm);
    }

    private async Task ApplyAndCloseSettingsAsync(SplitTunnelViewModel vm)
    {
        CloseSettingsPage();

        bool onlyTuningChanged = !vm.HasSplitTunnelChanges && vm.HasUnsavedChanges;
        _settings.SplitTunnel = vm.BuildResult();
        _settings.ConnectionTuning = vm.BuildTuning();
        OnPropertyChanged(nameof(SplitTunnelSummary));
        await SaveAsync();
        // Connection tuning applies to live connections at once; it never needs the tunnel restarted.
        bool jitterChanged = ConnectionTuning.HighJitterLink != _settings.ConnectionTuning.HighJitterLink;
        ConnectionTuning.SetHighJitterLink(_settings.ConnectionTuning.HighJitterLink);
        ConnectionTuning.SetPathPolicy(_settings.ConnectionTuning.BuildPathPolicy());
        if (onlyTuningChanged)
        {
            StatusMessage = jitterChanged && ConnectionTuning.HighJitterLink
                ? "Settings saved. High-jitter link mode is on for all connections."
                : "Settings saved.";
            return;
        }

        if (!_settings.SplitTunnel.KillSwitch)
        {
            if (Easy.IsKillSwitchHoldingTun)
            {
                await Easy.StopKillSwitchTunnelAsync();
            }
            else if (AppServices.VpnManager is { IsVpnRunning: true } runningVpn)
            {
                var owner = Connections.FirstOrDefault(c => string.Equals(c.Name, runningVpn.ActiveProfileName, StringComparison.Ordinal));
                if (owner is not null && !owner.IsConnected)
                {
                    if (runningVpn is DesktopVpnServiceManager desktop)
                        await desktop.StopVpnAsync();
                    else
                        runningVpn.StopVpn();
                    IsVpnActive = false;
                    foreach (var c in Connections) c.RefreshVpnButtonText();
                }
            }
        }

        if (AppServices.VpnManager is { IsVpnRunning: true } vpn)
        {
            StatusMessage = "Applying TUN & split-tunneling settings to active tunnel…";
            using var work = Easy.ConnectedWork.Begin("Restarting the tunnel with the new settings");
            try
            {
                await vpn.RestartIfRunningAsync(_settings.SplitTunnel);
                SyncVpnState();
                StatusMessage = IsVpnActive ? $"Settings updated ({SplitTunnelSummary})." : "Settings saved; TUN tunnel is off.";
            }
            catch (Exception ex)
            {
                // The restart stops the old tunnel first, so on failure it is off: make every toggle say so,
                // or the UI keeps showing an active tunnel that can then be neither stopped nor started.
                SyncVpnState();
                StatusMessage = $"Settings saved ({SplitTunnelSummary}); TUN tunnel is off.";
                var (what, hint) = DescribeTunFailure(ex);
                await ShowErrorAsync("Tunnel could not restart with the new settings",
                    "Your settings were saved, but the tunnel had to restart to apply them and did not come back up. " + what,
                    ex, "Turn the tunnel on again to retry with the new settings. " + hint);
            }
        }
        else
        {
            StatusMessage = $"Settings saved ({SplitTunnelSummary}).";
        }
    }

    private readonly SemaphoreSlim _saveSemaphore = new(1, 1);

    private async Task SaveSettingsAsync()
    {
        await _saveSemaphore.WaitAsync();
        try
        {
            await _settingsStore.SaveAsync(_settings);
        }
        finally
        {
            _saveSemaphore.Release();
        }
    }

    public async Task SaveAsync()
    {
        if (!_initialized) return;
        _settings.ServerAddress = ServerAddress;
        _settings.StunServer = StunServer;
        _settings.HttpProxy = HttpProxy;
        _settings.Transport = SelectedTransport;
        _settings.MaxChannels = MaxChannels;
        _settings.RoamSeed = RoamSeed;
        _settings.RoamPortCount = Math.Clamp(RoamPortCount, 1, 256);
        _settings.RoamIntervalSeconds = Math.Clamp(RoamIntervalSeconds, 1, 3600);
        _settings.StreamRotateMinSeconds = StreamRotateMinSeconds;
        _settings.StreamRotateMaxSeconds = StreamRotateMaxSeconds;
        _settings.StreamWsPath = StreamWsPath.Trim();
        _settings.StreamTcpPort = StreamTcpPort;
        _settings.StreamRoutes = StreamRoutes.Trim();
        _settings.VlessUuid = VlessUuid.Trim();
        _settings.VlessPath = VlessPath.Trim();
        _settings.UseHttpProxy = UseHttpProxy;
        _settings.ForceSymmetric = ForceSymmetric;
        _settings.AggressivePortScan = AggressivePortScan;
        _settings.HighJitterLink = HighJitterLink;
        _settings.SkipStun = SkipStun;
        _settings.AutoConnectSavedProfiles = false;
        _settings.IsEditorOpen = IsEditorOpen;
        _settings.StunTestBatchSize = Math.Clamp(StunTestBatchSize, 1, 64);
        _settings.StunTestTimeoutMs = Math.Clamp(StunTestTimeoutMs, 250, 30000);
        _settings.PreferredBrowser = SelectedBrowser?.Executable ?? string.Empty;
        var builtInAddresses = ResourceCatalog.LoadServers().Select(x => x.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _settings.CustomServers = ServerOptions.Where(x => !builtInAddresses.Contains(x)).ToList();
        _settings.CustomStunServers = StunOptions.Except(ResourceCatalog.Load("StunList.txt")).ToList();
        _settings.CustomHttpProxies = HttpProxyOptions.ToList();
        _settings.SavedProfiles = Connections.Select(x => x.Profile).ToList();
        _settings.SuccessfulStuns = SuccessfulStuns.ToList();
        await SaveSettingsAsync();
    }

    private async Task PersistEditorStateAsync()
    {
        if (!_initialized) return;
        _settings.IsEditorOpen = IsEditorOpen;
        await SaveSettingsAsync();
    }
}
