using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Moz_Avalonia.Models;
using Moz_Avalonia.Services;
using MozUtil.NatUtils;

namespace Moz_Avalonia.ViewModels;

public partial class MainViewModel : ViewModelBase, IAsyncDisposable
{
    private readonly SettingsStore _settingsStore = new();
    private readonly StunProbeService _stunProbe = new();
    private readonly DesktopIntegrationService _desktop = new();
    private readonly DesktopNotificationService _notifications = new();
    private readonly Dictionary<string, MozServerDescriptor> _builtinServers = new(StringComparer.OrdinalIgnoreCase);
    private AppSettings _settings = new();
    private bool _initialized;
    private bool _lastDraftSaveSucceeded;
    private CancellationTokenSource? _stunTestCts;
    private Task? _stunTestTask;

    public Func<string, string, string, Task<bool>> ConfirmAsync { get; set; } =
        (_, _, _) => Task.FromResult(true);
    public Func<IReadOnlyList<StunNatGroup>, Task<StunNatGroup?>> ChooseStunNatGroupAsync { get; set; } =
        groups => Task.FromResult<StunNatGroup?>(groups.OrderByDescending(x => x.Count).FirstOrDefault());
    public Func<Task>? RequestExitAsync { get; set; }

    public MainViewModel()
    {
        ConfirmAsync = async (title, message, acceptText) =>
        {
            if (OperatingSystem.IsAndroid())
            {
                return await ShowDialogAsync(title, message, acceptText, true);
            }
            return false;
        };

        foreach (var channel in Enumerable.Range(1, 64)) ChannelOptions.Add(channel);
        Easy = new EasyModeViewModel(EasyServerCatalog.Load(), () => _settings, SaveAsync, ResolveAutoStunAsync,
            ClearSystemProxyForConnectionAsync, () => IsUiVisible, NotifyConnectionStatus,
            active => IsVpnActive = active, EnsureWindowsAdminForTunAsync,
            (title, what, ex, hint) => ShowErrorAsync(title, what, ex, hint));
        if (!OperatingSystem.IsAndroid())
        {
            ApplyCatalogs(ResourceCatalog.LoadServers(), ResourceCatalog.Load("StunList.txt"));
            foreach (var browser in _desktop.FindBrowsers()) Browsers.Add(browser);
        }
        BrowserSessions = new BrowserSessionsViewModel(() => _settings, SaveAsync, Browsers, LaunchBrowserSessionAsync);
    }

    public BrowserSessionsViewModel BrowserSessions { get; }

    // HTTP proxy port each browser session was last opened through (Chromium keeps the proxy it started with).
    private readonly Dictionary<string, int> _browserSessionPorts = new(StringComparer.Ordinal);

    private void ApplyCatalogs(IReadOnlyList<MozServerDescriptor> servers, IReadOnlyList<string> stunServers)
    {
        foreach (var descriptor in servers)
        {
            _builtinServers[NormalizeServer(descriptor.Address)] = descriptor;
            _builtinServers[descriptor.Address.Trim()] = descriptor;
            AddUnique(ServerOptions, descriptor.Address);
        }
        foreach (var server in stunServers) StunOptions.Add(server);
    }

    public ObservableCollection<string> ServerOptions { get; } = [];
    public ObservableCollection<string> StunOptions { get; } = [];
    public ObservableCollection<string> HttpProxyOptions { get; } = [];
    public ObservableCollection<string> TransportOptions { get; } = ["Reliable", "VoM", "MZRoam", "MPRoam", TransportNames.VoMOverMZRoam, TransportNames.VoMOverMPRoam, "Unreliable", "TCP", "BALETUN"];
    public ObservableCollection<int> ChannelOptions { get; } = [];
    public ObservableCollection<ConnectionViewModel> Connections { get; } = [];
    public ObservableCollection<StunProbeResult> StunResults { get; } = [];
    public ObservableCollection<BrowserInfo> Browsers { get; } = [];

    public string SettingsPath => _settingsStore.Path;
    public bool IsWindows => OperatingSystem.IsWindows();
    public bool IsUiVisible { get; private set; } = true;
    public bool HasConnections => Connections.Count > 0;
    public bool IsEditing => EditingConnection is not null;
    public string EditorHeader => IsEditing ? $"Edit {EditingConnection!.Name}" : "New connection";
    public string SaveButtonText => IsEditing ? "Save" : "Add";
    public string SaveAndConnectButtonText => IsEditing ? "Save & connect" : "Add & connect";
    public double ConnectionRailWidth => IsEditorOpen ? 190 : 350;
    public string EditorToggleText => IsEditorOpen ? "‹ Close editor" : "＋ New connection";
    public string SplitTunnelSummary => _settings.SplitTunnel.GetSummary();

    [ObservableProperty] private ConnectionViewModel? _selectedConnection;
    [ObservableProperty] private ConnectionViewModel? _editingConnection;
    [ObservableProperty] private string _profileName = "Connection";
    [ObservableProperty] private string _serverAddress = "https://noisy-tree-58ff.topolly84.workers.dev/";
    [ObservableProperty] private string _stunServer = "Auto";
    [ObservableProperty] private string _httpProxy = string.Empty;
    [ObservableProperty] private string _selectedTransport = "Reliable";
    [ObservableProperty] private int _maxChannels = 32;
    [ObservableProperty] private string _roamSeed = string.Empty;
    [ObservableProperty] private int _roamPortCount = 10;
    [ObservableProperty] private int _roamIntervalSeconds = 10;
    [ObservableProperty] private int _streamRotateMinSeconds = 30;
    [ObservableProperty] private int _streamRotateMaxSeconds = 120;
    [ObservableProperty] private string _streamWsPath = "/mproam";
    [ObservableProperty] private int _streamTcpPort;
    [ObservableProperty] private string _vlessUuid = VlessDefaults.DefaultUuid;
    [ObservableProperty] private string _vlessPath = VlessDefaults.DefaultWsPath;
    [ObservableProperty] private bool _useHttpProxy;
    [ObservableProperty] private bool _forceSymmetric;
    [ObservableProperty] private bool _aggressivePortScan;
    [ObservableProperty] private bool _highJitterLink;
    [ObservableProperty] private bool _skipStun;
    [ObservableProperty] private bool _autoConnectProfile;
    [ObservableProperty] private string? _selectedServerOption;
    [ObservableProperty] private string? _selectedStunOption;
    [ObservableProperty] private string? _selectedHttpProxyOption;
    [ObservableProperty] private BrowserInfo? _selectedBrowser;
    [ObservableProperty] private string _browserUrl = "https://browserleaks.com/ip";
    [ObservableProperty] private string _statusMessage = "Ready";
    [ObservableProperty] private bool _isTestingStun;
    [ObservableProperty] private bool _isVpnActive;
    public bool IsAndroid => OperatingSystem.IsAndroid();
    [ObservableProperty] private bool _isDialogVisible;
    [ObservableProperty] private string _dialogTitle = string.Empty;
    [ObservableProperty] private string _dialogMessage = string.Empty;
    [ObservableProperty] private string _dialogAcceptText = "OK";
    [ObservableProperty] private bool _isDialogCancelVisible = true;
    [ObservableProperty] private int _selectedTab;
    [ObservableProperty] private bool _isEditorOpen = true;
    [ObservableProperty] private int _stunTestBatchSize = 12;
    [ObservableProperty] private int _stunTestTimeoutMs = 1800;
    [ObservableProperty] private string _stunTestSummary = "Ready to test all configured STUN servers.";

    /// <summary>MZRoam or MPRoam (MZRoam plus stream routes), with or without VoM: all use the roam seed/port/interval fields.</summary>
    public bool IsMZRoamSelected => TransportNames.IsRoam(SelectedTransport);
    public bool IsMPRoamSelected => TransportNames.IsMPRoam(SelectedTransport);
    public bool IsVoMSelected => TransportNames.IsVoM(SelectedTransport);
    public string RoamSeedPlaceholder => FindBuiltInServer(ServerAddress)?.HasRoamSeed == true
        ? "Using predefined server seed (optional override)"
        : "Shared server seed";

    private MozServerDescriptor? FindBuiltInServer(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return null;
        if (_builtinServers.TryGetValue(address.Trim(), out var direct)) return direct;
        if (_builtinServers.TryGetValue(NormalizeServer(address), out var normalized)) return normalized;
        return null;
    }

    partial void OnSelectedTransportChanged(string value)
    {
        OnPropertyChanged(nameof(IsMZRoamSelected));
        OnPropertyChanged(nameof(IsMPRoamSelected));
        OnPropertyChanged(nameof(IsVoMSelected));
        OnPropertyChanged(nameof(RoamSeedPlaceholder));
    }

    partial void OnSelectedServerOptionChanged(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        ServerAddress = value;
        var builtIn = FindBuiltInServer(value);
        if (builtIn is not null && EditingConnection is null)
        {
            RoamPortCount = builtIn.RoamPortCount;
            RoamIntervalSeconds = builtIn.RoamIntervalSeconds;
        }
        OnPropertyChanged(nameof(RoamSeedPlaceholder));
        if (_initialized && EditingConnection is null)
            _settings.ServerAddress = NormalizeServer(value);
    }

    partial void OnSelectedStunOptionChanged(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        StunServer = value;
        if (_initialized && EditingConnection is null)
            _settings.StunServer = value.Trim();
    }
    partial void OnSelectedHttpProxyOptionChanged(string? value) { if (!string.IsNullOrWhiteSpace(value)) HttpProxy = value; }
    partial void OnEditingConnectionChanged(ConnectionViewModel? value)
    {
        OnPropertyChanged(nameof(IsEditing));
        OnPropertyChanged(nameof(EditorHeader));
        OnPropertyChanged(nameof(SaveButtonText));
        OnPropertyChanged(nameof(SaveAndConnectButtonText));
    }

    partial void OnIsEditorOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ConnectionRailWidth));
        OnPropertyChanged(nameof(EditorToggleText));
    }

    public async Task InitializeAsync()
    {
#if ANDROID
        var catalogs = Task.Run(() => (ResourceCatalog.LoadServers(), ResourceCatalog.Load("StunList.txt")));
        var settings = Task.Run(_settingsStore.LoadAsync);
        await Task.WhenAll(settings, catalogs);
        _settings = await settings;
        var (servers, stunServers) = await catalogs;
        ApplyCatalogs(servers, stunServers);
#else
        _settings = await _settingsStore.LoadAsync();
#endif
        _settings.SplitTunnel ??= new SplitTunnelSettings();
        _settings.SplitTunnel.MigrateLegacyMode();
        OnPropertyChanged(nameof(SplitTunnelSummary));
        ServerAddress = _settings.ServerAddress;
        StunServer = _settings.StunServer;
        HttpProxy = _settings.HttpProxy;
        SelectedTransport = TransportOptions.Contains(_settings.Transport) ? _settings.Transport : "Reliable";
        MaxChannels = Math.Clamp(_settings.MaxChannels, 1, 64);
        RoamSeed = _settings.RoamSeed ?? string.Empty;
        RoamPortCount = Math.Clamp(_settings.RoamPortCount > 0 ? _settings.RoamPortCount : 10, 1, 256);
        RoamIntervalSeconds = Math.Clamp(_settings.RoamIntervalSeconds > 0 ? _settings.RoamIntervalSeconds : 10, 1, 3600);
        StreamRotateMinSeconds = _settings.StreamRotateMinSeconds;
        StreamRotateMaxSeconds = _settings.StreamRotateMaxSeconds;
        StreamWsPath = _settings.StreamWsPath ?? "/mproam";
        StreamTcpPort = _settings.StreamTcpPort;
        VlessUuid = string.IsNullOrWhiteSpace(_settings.VlessUuid) ? VlessDefaults.DefaultUuid : _settings.VlessUuid;
        VlessPath = string.IsNullOrWhiteSpace(_settings.VlessPath) ? VlessDefaults.DefaultWsPath : _settings.VlessPath;
        UseHttpProxy = _settings.UseHttpProxy;
        ForceSymmetric = _settings.ForceSymmetric;
        AggressivePortScan = _settings.AggressivePortScan;
        HighJitterLink = _settings.HighJitterLink;
        SkipStun = _settings.SkipStun;
        IsEditorOpen = _settings.IsEditorOpen;
        // Every launch opens the simple (one-button) view; the header logo switches to the advanced view.
        IsSimpleMode = true;
        Easy.Load();
        StunTestBatchSize = Math.Clamp(_settings.StunTestBatchSize, 1, 64);
        StunTestTimeoutMs = Math.Clamp(_settings.StunTestTimeoutMs, 250, 30000);
        foreach (var custom in _settings.CustomServers)
        {
            var parsed = MZRoamProtocol.ParseServerLine(custom);
            if (parsed is not null)
            {
                if (parsed.HasRoamSeed)
                {
                    _builtinServers[NormalizeServer(parsed.Address)] = parsed;
                    _builtinServers[parsed.Address.Trim()] = parsed;
                }
                AddUnique(ServerOptions, parsed.Address);
            }
        }
        MergeOptions(StunOptions, _settings.CustomStunServers);
        MergeOptions(HttpProxyOptions, _settings.CustomHttpProxies);
        SynchronizeServerSelections();
        SelectedBrowser = Browsers.FirstOrDefault(x => x.Executable == _settings.PreferredBrowser) ?? Browsers.FirstOrDefault();

        var migratedGlobalStartup = _settings.AutoConnectSavedProfiles;
        if (migratedGlobalStartup)
        {
            foreach (var profile in _settings.SavedProfiles) profile.AutoConnectAtLaunch = true;
            _settings.AutoConnectSavedProfiles = false;
        }

        _settings.ConnectionTuning ??= new ConnectionTuningSettings();
        ConnectionTuning.SetHighJitterLink(_settings.ConnectionTuning.HighJitterLink);
        ConnectionTuning.HighJitterSuggested -= OnHighJitterSuggested;
        ConnectionTuning.HighJitterSuggested += OnHighJitterSuggested;

#if ANDROID
        await RestoreAndroidProfilesAsync();
#else
        foreach (var profile in _settings.SavedProfiles)
            AddProfile(profile);
#endif

        SuccessfulStuns.Clear();
        if (_settings.SuccessfulStuns != null)
        {
            SuccessfulStuns.AddRange(_settings.SuccessfulStuns);
        }
        _initialized = true;
        if (migratedGlobalStartup) await SaveAsync();
        var startupProfiles = Connections.Where(connection => connection.Profile.AutoConnectAtLaunch).ToArray();
#if ANDROID
        RestoreStatus();
        App.ReportAndroidStartup("profiles-ready");
        if (startupProfiles.Length > 0)
            Dispatcher.UIThread.Post(() => _ = ConnectAndroidStartupProfilesAsync(startupProfiles), DispatcherPriority.Background);
#else
        if (startupProfiles.Length > 0)
            await Task.WhenAll(startupProfiles.Select(connection => connection.ConnectCommand.ExecuteAsync(null)));
        RestoreStatus();

        _ = Task.Run(async () =>
        {
            await Task.Delay(2000);
            await Dispatcher.UIThread.InvokeAsync(CheckForUpdatesSilentAsync);
        });
#endif
    }

    private void RestoreStatus() =>
        StatusMessage = Connections.Count == 0 ? "Create a connection profile to begin." : $"Restored {Connections.Count} connection profile(s).";

#if ANDROID
    private async Task RestoreAndroidProfilesAsync()
    {
        var profiles = _settings.SavedProfiles.ToArray();
        var ports = await Task.Run(() =>
        {
            var reserved = new List<(int Socks, int Http)>(profiles.Length);
            try
            {
                for (var ordinal = 0; ordinal < profiles.Length; ordinal++)
                    reserved.Add(PortAllocator.ReserveProfilePorts(ordinal));
                return reserved;
            }
            catch
            {
                foreach (var pair in reserved) ReleasePorts(pair);
                throw;
            }
        });

        var restored = 0;
        try
        {
            for (; restored < profiles.Length; restored++)
                AddProfile(profiles[restored], ports[restored]);
        }
        finally
        {
            for (; restored < ports.Count; restored++)
                ReleasePorts(ports[restored]);
        }

        static void ReleasePorts((int Socks, int Http) pair)
        {
            PortAllocator.Release(pair.Socks);
            PortAllocator.Release(pair.Http);
        }
    }

    private async Task ConnectAndroidStartupProfilesAsync(ConnectionViewModel[] profiles)
    {
        App.ReportAndroidStartup("auto-connect-started");
        try
        {
            await Task.WhenAll(profiles
                .Where(profile => Connections.Contains(profile) && profile.ConnectCommand.CanExecute(null))
                .Select(profile => profile.ConnectCommand.ExecuteAsync(null)));
        }
        catch (Exception ex)
        {
            MozUtil.Logger.Log($"[App] Startup auto-connect failed: {ex}");
        }
        finally
        {
            App.ReportAndroidStartup("auto-connect-commands-finished");
        }
    }

    internal async Task RunAndroidStartupDialogsAsync()
    {
        await Task.Delay(1000);
        if (!_settings.AndroidTunRecoveryNoticeSeen &&
            await ShowDialogAsync(
                "TUN troubleshooting",
                "If TUN still blocks internet access, save a copy of your connection settings first. Then clear MozVPN’s app data in Android Settings, uninstall MozVPN, and reinstall it. Clearing app data erases saved profiles.",
                "OK",
                showCancel: false))
        {
            _settings.AndroidTunRecoveryNoticeSeen = true;
            await SaveSettingsAsync();
        }
        // The STUN recommendation belongs to the advanced view: the app starts in the simple view, where
        // automatic server racing does not need it. It is offered once when the user opens the advanced view.
        await CheckForUpdatesSilentAsync();
    }
#endif

    [RelayCommand]
    private async Task AddConnectionAsync()
    {
        _lastDraftSaveSucceeded = false;
        if (!ValidateDraft(out var error))
        {
            await ShowErrorAsync("Connection not saved", error, hint: "Fix the highlighted field and save again.");
            return;
        }
        var profile = CreateDraftProfile();
        if (EditingConnection is null)
        {
            SelectedConnection = AddProfile(profile);
            StatusMessage = $"Added {profile.Name}. It can remain active while you use another connection.";
        }
        else
        {
            if (HasSameConnectionSettings(EditingConnection.Profile, profile))
            {
                EditingConnection.UpdateProfileMetadata(profile.Name, profile.AutoConnectAtLaunch);
                SelectedConnection = EditingConnection;
                StatusMessage = $"Saved profile options for {profile.Name} without interrupting its connection.";
            }
            else
            {
                SelectedConnection = await ReplaceProfileAsync(EditingConnection, profile);
                StatusMessage = $"Saved connection changes to {profile.Name}.";
            }
            EditingConnection = null;
        }
        IsEditorOpen = false;
        await SaveAsync();
        _lastDraftSaveSucceeded = true;
    }

    [RelayCommand]
    private async Task AddAndConnectAsync()
    {
        await AddConnectionAsync();
        if (_lastDraftSaveSucceeded && SelectedConnection is not null && !SelectedConnection.IsConnected)
            await SelectedConnection.ConnectCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private async Task RemoveConnectionAsync(ConnectionViewModel? connection)
    {
        if (connection is null) return;
        var name = connection.Name;
        if (!await ConfirmAsync("Delete connection?",
                $"Delete the saved profile “{name}”? This cannot be undone.", "Delete"))
            return;
        if (EditingConnection == connection) EditingConnection = null;
        await connection.DisposeAsync();
        Connections.Remove(connection);
        if (SelectedConnection == connection) SelectedConnection = Connections.FirstOrDefault();
        OnPropertyChanged(nameof(HasConnections));
        await SaveAsync();
        StatusMessage = $"Removed {name}.";
    }

    [RelayCommand]
    private void DeselectConnection()
    {
        SelectedConnection = null;
    }

    [RelayCommand]
    private async Task ToggleVpnModeAsync(ConnectionViewModel? connection)
    {
        if (connection is null || App.VpnManager is null) return;
        using var work = Easy.ConnectedWork.Begin("Switching the system-wide tunnel");

        // Case 1: Tapping a running profile -> Disconnect only the OS tunnel, keep backend connection alive
        if (App.VpnManager.IsVpnRunning && App.VpnManager.ActiveProfileName == connection.Name)
        {
            StatusMessage = "Stopping TUN tunnel...";
            if (App.VpnManager is Services.DesktopVpnServiceManager desktopVpn)
            {
                await desktopVpn.StopVpnAsync();
            }
            else
            {
                App.VpnManager.StopVpn();
            }
            IsVpnActive = false;
            foreach (var c in Connections) c.RefreshVpnButtonText();
            StatusMessage = "TUN device tunnel stopped.";
            return;
        }

        // Case 2: Connection is not connected to the backend yet -> Prompt user to connect first
        if (!connection.IsConnected)
        {
            await ShowMessageAsync(
                "Not Connected",
                $"You must connect to the Moz server for '{connection.Name}' first before enabling VPN Mode."
            );
            return;
        }

        // Case 3: Switch tunnels with confirmation dialog if another profile's tunnel is active
        if (App.VpnManager.IsVpnRunning && App.VpnManager.ActiveProfileName != connection.Name)
        {
            bool confirm = await ConfirmAsync(
                "Switch VPN Tunnel?",
                $"VPN tunnel is currently active for '{App.VpnManager.ActiveProfileName}'. Do you want to switch the tunnel to '{connection.Name}'?",
                "Switch"
            );

            if (!confirm) return;

            // Stop the previous tunnel
            if (App.VpnManager is Services.DesktopVpnServiceManager desktopVpnSwitch)
            {
                await desktopVpnSwitch.StopVpnAsync();
            }
            else
            {
                App.VpnManager.StopVpn();
            }
            foreach (var c in Connections) c.RefreshVpnButtonText();
        }

        // Start the OS VPN Service (pointing to this connection's SocksPort and server address)
        if (!await EnsureWindowsAdminForTunAsync())
            return;

        StatusMessage = $"Activating TUN Tunnel for {connection.Name}...";
        try
        {
            if (App.VpnManager is Services.DesktopVpnServiceManager desktopVpn)
            {
                await desktopVpn.StartVpnAsync(connection.Name, connection.TunUpstreamPort, connection.ServerAddress, _settings.SplitTunnel, connection.ConnectedRemoteIp, connection.VlessOutbound);
            }
            else
            {
                App.VpnManager.UpdateNotificationStatus(connection.VpnNotificationText(connection.IsConnected));
                App.VpnManager.StartVpn(connection.Name, connection.TunUpstreamPort, connection.ServerAddress, _settings.SplitTunnel, connection.ConnectedRemoteIp, connection.VlessOutbound,
                    connection.IsVoM ? connection.SocksPort : 0, connection.IsVoM ? connection.HttpPort : 0);
            }

            SyncVpnState();
            if (IsVpnActive)
            {
                StatusMessage = $"TUN Tunnel active: {connection.Name}";
            }
            else
            {
                StatusMessage = "TUN tunnel is off.";
                await ShowErrorAsync("VPN tunnel did not start",
                    $"The system-wide tunnel for '{connection.Name}' stopped right after starting.",
                    hint: "Your Moz connection is still up. Try again; if it keeps failing, check the log.");
            }
        }
        catch (Exception ex)
        {
            SyncVpnState();
            StatusMessage = "TUN tunnel is off.";
            var (what, hint) = DescribeTunFailure(ex);
            await ShowErrorAsync("VPN tunnel could not start", what, ex, hint);
        }
    }

    public async Task<bool> EnsureWindowsAdminForTunAsync()
    {
        if (!OperatingSystem.IsWindows())
            return true;

        if (Services.Vpn.WindowsVpnBackend.IsAdministrator())
            return true;

        bool relaunch = await ConfirmAsync(
            "Administrator Rights Required",
            "TUN mode on Windows requires administrator privileges to create the virtual network adapter.\n\nWould you like to relaunch MozVPN as Administrator?",
            "Relaunch as Admin");

        if (!relaunch)
        {
            StatusMessage = "TUN requires administrator rights on Windows.";
            return false;
        }

        if (Services.Vpn.WindowsVpnBackend.TryRelaunchAsAdministrator(out var error))
        {
            StatusMessage = "Relaunching MozVPN as Administrator…";
            if (RequestExitAsync is not null)
                await RequestExitAsync();
            return false;
        }

        StatusMessage = "TUN requires administrator rights on Windows.";
        await ShowErrorAsync("Could not restart as administrator",
            error ?? "MozVPN could not relaunch itself with administrator rights.",
            hint: "Right-click MozVPN and choose \"Run as administrator\", then turn the tunnel on again.");
        return false;
    }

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

    private bool _highJitterSuggestionShown;

    /// <summary>A connection's pings show sustained high jitter: offer the mode once per session.</summary>
    private async void OnHighJitterSuggested(string connectionName, MozUtil.Clients.JitterReport report)
    {
        if (_highJitterSuggestionShown || ConnectionTuning.HighJitterLink) return;
        _highJitterSuggestionShown = true;
        try
        {
            NotifyConnectionStatus("Unstable latency detected",
                $"{connectionName}: latency swings by about {report.SpreadMs} ms. High-jitter link mode may help.");
            bool enable = await ConfirmAsync("Unstable latency detected",
                $"The latency of “{connectionName}” keeps swinging by about {report.SpreadMs} ms " +
                $"(typical round trip {report.MedianRttMs} ms). On links like this, High-jitter link mode is usually much faster.\n\n" +
                "Turn it on for all connections now? It applies without reconnecting, and you can turn it off again in " +
                "Settings → Connection settings. Leave it off on normal links.",
                "Turn on");
            if (!enable) return;
            _settings.ConnectionTuning.HighJitterLink = true;
            await SaveAsync();
            ConnectionTuning.SetHighJitterLink(true);
            StatusMessage = "High-jitter link mode is on for all connections.";
        }
        catch (Exception ex)
        {
            MozUtil.Logger.Log($"[MainViewModel] High-jitter prompt failed: {ex}");
        }
    }

    private void OpenSettingsPage()
    {
        if (SettingsViewModel is not null)
            SettingsViewModel.CloseRequested -= OnSettingsCloseRequested;

        var vm = new SplitTunnelViewModel(_settings.SplitTunnel, _settings.ConnectionTuning);
        vm.CloseRequested += OnSettingsCloseRequested;
        SettingsViewModel = vm;
        IsSettingsOpen = true;
    }

    private void CloseSettingsPage()
    {
        if (SettingsViewModel is not null)
        {
            SettingsViewModel.CloseRequested -= OnSettingsCloseRequested;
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
        ConnectionTuning.SetHighJitterLink(_settings.ConnectionTuning.HighJitterLink);
        if (onlyTuningChanged)
        {
            StatusMessage = ConnectionTuning.HighJitterLink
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
            else if (App.VpnManager is { IsVpnRunning: true } runningVpn)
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

        if (App.VpnManager is { IsVpnRunning: true } vpn)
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

    [RelayCommand]
    private async Task EditConnectionAsync(ConnectionViewModel? connection)
    {
        if (connection is null) return;
        if (EditingConnection is not null && EditingConnection != connection &&
            !await ConfirmAsync("Discard changes?",
                $"Discard the unsaved changes to “{EditingConnection.Name}”?", "Discard"))
            return;
        EditingConnection = connection;
        IsEditorOpen = true;
        SelectedConnection = connection;
        var profile = connection.Profile;
        ProfileName = profile.Name;
        ServerAddress = profile.ServerAddress;
        StunServer = profile.StunServer;
        SynchronizeServerSelections();
        HttpProxy = profile.HttpProxy;
        SelectedTransport = profile.Transport;
        MaxChannels = profile.MaxChannels;
        var builtIn = FindBuiltInServer(profile.ServerAddress);
        RoamSeed = (builtIn?.HasRoamSeed == true && string.Equals(profile.RoamSeed, builtIn.RoamSeed, StringComparison.Ordinal))
            ? string.Empty
            : (profile.RoamSeed ?? string.Empty);
        RoamPortCount = profile.RoamPortCount > 0 ? profile.RoamPortCount : (builtIn?.RoamPortCount ?? 10);
        RoamIntervalSeconds = profile.RoamIntervalSeconds > 0 ? profile.RoamIntervalSeconds : (builtIn?.RoamIntervalSeconds ?? 10);
        StreamRotateMinSeconds = profile.StreamRotateMinSeconds;
        StreamRotateMaxSeconds = profile.StreamRotateMaxSeconds;
        StreamWsPath = profile.StreamWsPath ?? string.Empty;
        StreamTcpPort = profile.StreamTcpPort;
        VlessUuid = string.IsNullOrWhiteSpace(profile.VlessUuid) ? VlessDefaults.DefaultUuid : profile.VlessUuid;
        VlessPath = string.IsNullOrWhiteSpace(profile.VlessPath) ? VlessDefaults.DefaultWsPath : profile.VlessPath;
        UseHttpProxy = profile.UseHttpProxy;
        ForceSymmetric = profile.ForceSymmetric;
        AggressivePortScan = profile.AggressivePortScan;
        HighJitterLink = profile.HighJitterLink;
        SkipStun = profile.SkipStun;
        AutoConnectProfile = profile.AutoConnectAtLaunch;
        StatusMessage = connection.IsConnected
            ? "Name and startup changes are applied without interruption. Connection-setting changes restart the profile; use Save & connect to reconnect it."
            : $"Editing {connection.Name}.";
        await PersistEditorStateAsync();
    }

    [RelayCommand]
    private async Task CancelEditAsync()
    {
        EditingConnection = null;
        RestoreNewConnectionDraft();
        IsEditorOpen = false;
        await PersistEditorStateAsync();
        StatusMessage = "Edit cancelled.";
    }

    [RelayCommand]
    private async Task ToggleEditorAsync()
    {
        if (IsEditorOpen)
        {
            if (EditingConnection is not null &&
                !await ConfirmAsync("Discard changes?",
                    $"Discard the unsaved changes to “{EditingConnection.Name}”?", "Discard"))
                return;

            EditingConnection = null;
            RestoreNewConnectionDraft();
            IsEditorOpen = false;
            await PersistEditorStateAsync();
            return;
        }

        EditingConnection = null;
        RestoreNewConnectionDraft();
        IsEditorOpen = true;
        await PersistEditorStateAsync();
    }

    [RelayCommand]
    private async Task UseAsSystemProxyAsync(ConnectionViewModel? connection)
    {
        if (!IsWindows)
        {
            await ShowErrorAsync("System proxy not available", "Automatic system proxy configuration is available only on Windows.");
            return;
        }
        if (connection is null || !connection.IsConnected)
        {
            await ShowErrorAsync("Not connected", "Connect that profile before using it as the system proxy.");
            return;
        }
        try
        {
            if (connection.IsSystemProxy)
            {
                StatusMessage = await _desktop.ClearSystemProxyAsync();
                connection.IsSystemProxy = false;
                return;
            }
            StatusMessage = await _desktop.SetSystemProxyAsync(connection.HttpPort, connection.SocksPort);
            // The simple view's connection is not a saved profile, so flag it explicitly: its disconnect
            // path clears the Windows proxy only when IsSystemProxy is set.
            ClearSystemProxyFlags();
            connection.IsSystemProxy = true;
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("System proxy could not be changed",
                "Windows did not accept the proxy setting change.", ex,
                "Your connection is unaffected. You can set the proxy manually in Windows Settings > Network > Proxy.");
        }
    }

    /// <summary>Opens the last used browser session (the desktop views open the sessions popup instead).</summary>
    [RelayCommand]
    private async Task LaunchBrowserAsync(ConnectionViewModel? connection)
    {
        var session = BrowserSessions.LastUsedSession();
        if (session is null)
        {
            await ShowMessageAsync("No browser session", "Create a browser session first.");
            return;
        }
        await LaunchBrowserSessionAsync(connection, session);
    }

    private async Task LaunchBrowserSessionAsync(ConnectionViewModel? connection, BrowserSession session)
    {
        if (connection is null || !connection.IsConnected)
        {
            await ShowMessageAsync("Not Connected", "Connect before opening a proxied browser.");
            return;
        }
        var browser = Browsers.FirstOrDefault(b => b.Executable == session.BrowserExecutable);
        if (browser is null && string.IsNullOrWhiteSpace(session.BrowserExecutable))
            browser = Browsers.FirstOrDefault(b => b.Executable == _settings.PreferredBrowser) ?? Browsers.FirstOrDefault();
        if (browser is null)
        {
            if (Browsers.Count == 0)
                await ShowErrorAsync("No supported browser found", "No Chromium-family browser was detected.",
                    hint: "Install Chromium, Chrome, Brave, Edge, or Vivaldi, then try again.");
            else
                await ShowErrorAsync("Browser not found", $"{session.BrowserName} ({session.BrowserExecutable}) is no longer installed.",
                    hint: $"Edit \"{session.Name}\" with the pencil button and choose another browser.");
            return;
        }

        var via = connection.NotificationName ?? connection.Name;
        if (DesktopIntegrationService.IsBrowserProfileInUse(session.Id, out _) &&
            (!_browserSessionPorts.TryGetValue(session.Id, out var port) || port != connection.HttpPort))
        {
            // A running Chromium ignores --proxy-server from a second launch and opens the window in its existing
            // process, which still uses the proxy it started with.
            bool reopen = await ConfirmAsync($"\"{session.Name}\" is already open",
                $"That browser window is not using {via}. A running browser keeps the proxy it started with. " +
                $"Close it and reopen it through {via}? Your tabs are restored if the browser is set to continue where you left off.",
                "Close and reopen");
            if (!reopen) return;
            if (!await _desktop.CloseBrowserProfileAsync(session.Id, TimeSpan.FromSeconds(10)))
            {
                await ShowErrorAsync("Browser is still open", $"\"{session.Name}\" did not close.",
                    hint: "Close that browser window yourself, then open the session again.");
                return;
            }
        }

        try
        {
            if (session.BrowserExecutable != browser.Executable)
            {
                session.BrowserExecutable = browser.Executable;
                session.BrowserName = browser.Name;
            }
            StatusMessage = $"{session.Name}: {_desktop.LaunchBrowser(browser, connection.HttpPort, session.Id, BrowserUrl)}";
            _browserSessionPorts[session.Id] = connection.HttpPort;
            session.LastUsedUtc = DateTimeOffset.UtcNow;
            _settings.LastBrowserSessionId = session.Id;
            _settings.PreferredBrowser = browser.Executable;
            SelectedBrowser = browser;
            await SaveAsync();
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("Browser could not be opened", $"{browser.Name} could not be started with the proxy settings.", ex);
        }
    }

    [RelayCommand]
    private async Task CopyProxyAsync(ConnectionViewModel? connection)
    {
        if (connection is null || !connection.IsConnected) return;
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow.Clipboard: not null } desktop)
        {
            await desktop.MainWindow.Clipboard.SetTextAsync($"{connection.HttpAddress}{Environment.NewLine}{connection.SocksAddress}");
            StatusMessage = "Proxy addresses copied to the clipboard.";
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartStunTests))]
    private async Task StartStunTestsAsync()
    {
        if (IsTestingStun) return;
        _stunTestCts?.Dispose();
        _stunTestCts = new CancellationTokenSource();
        var token = _stunTestCts.Token;
        var candidates = StunOptions.Where(StunProbeService.IsCandidate)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var timeout = Math.Clamp(StunTestTimeoutMs, 250, 30000);
        var batchSize = Math.Clamp(StunTestBatchSize, 1, 64);

        IsTestingStun = true;
        NotifyStunCommandStates();
        StunResults.Clear();
        foreach (var server in candidates) StunResults.Add(new StunProbeResult(server, timeout));
        StunTestSummary = $"0 / {candidates.Length} completed · batch size {batchSize}";
        StatusMessage = $"Testing all {candidates.Length} configured STUN servers…";
        try
        {
            using var gate = new SemaphoreSlim(batchSize);
            var completed = 0;
            var tasks = StunResults.Select(async item =>
            {
                await gate.WaitAsync(token);
                try
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        item.Status = "Sending / waiting";
                        item.Detail = $"Waiting up to {timeout} ms for a binding response";
                    });
                    var outcome = await _stunProbe.ProbeAsync(item.Server, timeout, token);
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        item.Success = outcome.Success;
                        item.LatencyMs = outcome.LatencyMs;
                        item.NatType = outcome.NatType;
                        item.Status = outcome.Success ? "Succeeded" :
                            outcome.LatencyMs >= timeout ? "Timed out" : "Failed";
                        item.Detail = outcome.Detail;
                        if (outcome.Success)
                        {
                            _ = AddSuccessfulStunAsync(item.Server);
                        }
                        completed++;
                        StunTestSummary = $"{completed} / {candidates.Length} completed · " +
                                          $"{StunResults.Count(x => x.Success == true)} responding";
                    });
                }
                finally { gate.Release(); }
            }).ToArray();
            _stunTestTask = Task.WhenAll(tasks);
            await _stunTestTask;

            await SelectFastestStunResultAsync(false);
        }
        catch (OperationCanceledException)
        {
            foreach (var result in StunResults.Where(x => x.Success is null))
            {
                result.Status = "Cancelled";
                result.Detail = "Test stopped by user";
            }
            await SelectFastestStunResultAsync(true);
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("STUN test failed", "The STUN server test stopped because of an error.", ex);
        }
        finally
        {
            IsTestingStun = false;
            _stunTestTask = null;
            NotifyStunCommandStates();
        }
    }

    private bool CanStartStunTests() => !IsTestingStun;

    [RelayCommand]
    private async Task RestartStunTestsAsync()
    {
        await StopStunTestsAsync();
        await StartStunTestsAsync();
    }

    private bool CanStopStunTests() => IsTestingStun;

    [RelayCommand(CanExecute = nameof(CanStopStunTests))]
    private async Task StopStunTestsAsync()
    {
        if (!IsTestingStun || _stunTestCts is null) return;
        _stunTestCts.Cancel();
        if (_stunTestTask is not null)
            try { await _stunTestTask; } catch (OperationCanceledException) { }
    }

    private void NotifyStunCommandStates()
    {
        StartStunTestsCommand.NotifyCanExecuteChanged();
        StopStunTestsCommand.NotifyCanExecuteChanged();
        RestartStunTestsCommand.NotifyCanExecuteChanged();
    }

    private async Task SelectFastestStunResultAsync(bool partialRun)
    {
        var successful = StunResults.Where(x => x.Success == true && x.LatencyMs.HasValue).ToArray();
        if (successful.Length == 0)
        {
            StunTestSummary = partialRun ? "Testing stopped; no completed probe succeeded." : "No server responded.";
            if (partialRun)
            {
                StatusMessage = "STUN testing stopped before a server responded.";
            }
            else
            {
                StatusMessage = "STUN test finished: no server responded.";
                await ShowErrorAsync("No STUN server responded",
                    "None of the tested STUN servers answered, so your NAT type could not be determined.",
                    hint: "Check that this network allows outgoing UDP. Connections can still work in Auto mode, or with an HTTP proxy.");
            }
            return;
        }

        var groups = successful.GroupBy(x => string.IsNullOrWhiteSpace(x.NatType) ? "Unknown" : x.NatType)
            .Select(x => new StunNatGroup(x.Key, x.OrderBy(result => result.LatencyMs).ToArray()))
            .OrderByDescending(x => x.Count).ThenBy(x => x.FastestLatencyMs).ToArray();
        var trustedGroup = groups.Length == 1 ? groups[0] : await ChooseStunNatGroupAsync(groups);
        if (trustedGroup is null)
        {
            StunTestSummary = "NAT results disagree; no group was selected.";
            StatusMessage = "STUN results were not applied because no NAT type was selected.";
            return;
        }

        var winner = trustedGroup.Results.OrderBy(x => x.LatencyMs).First();

        StunServer = winner.Server;
        SelectedStunOption = winner.Server;
        _settings.StunServer = winner.Server;
        if (_initialized) await _settingsStore.SaveAsync(_settings);
        var prefix = partialRun ? "Testing stopped · fastest completed result" : "Fastest result";
        StunTestSummary = $"{prefix}: {winner.Server} ({winner.LatencyMs} ms) · " +
                          $"trusted NAT: {trustedGroup.NatType} ({trustedGroup.Count} server(s))";
        StatusMessage = $"Selected {winner.Server} ({winner.LatencyMs} ms)" +
                        (partialRun ? " from the completed STUN tests." : ".");
    }

    [RelayCommand]
    private async Task AddCustomServerAsync()
    {
        var parsed = MZRoamProtocol.ParseServerLine(ServerAddress);
        if (parsed is not null && parsed.HasRoamSeed)
        {
            _builtinServers[NormalizeServer(parsed.Address)] = parsed;
            _builtinServers[parsed.Address.Trim()] = parsed;
            ServerAddress = parsed.Address;
            RoamSeed = parsed.RoamSeed!;
            RoamPortCount = parsed.RoamPortCount;
            RoamIntervalSeconds = parsed.RoamIntervalSeconds;
            AddUnique(ServerOptions, ServerAddress);
            await SaveAsync();
            return;
        }

        if (IsMZRoamSelected)
        {
            var host = MZRoamProtocol.ExtractHost(ServerAddress);
            if (string.IsNullOrWhiteSpace(host))
            {
                await ShowErrorAsync("Invalid server address", "Enter a valid Moz server address or hostname.");
                return;
            }
            ServerAddress = ServerAddress.Trim();
            AddUnique(ServerOptions, ServerAddress);
            await SaveAsync();
            return;
        }

        if (!Uri.TryCreate(NormalizeServer(ServerAddress), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            await ShowErrorAsync("Invalid server address", "Enter a valid HTTP or HTTPS Moz server URL, for example http://203.0.113.5:6889/.");
            return;
        }
        ServerAddress = uri.AbsoluteUri;
        AddUnique(ServerOptions, ServerAddress);
        await SaveAsync();
    }

    [RelayCommand]
    private async Task AddCustomStunAsync()
    {
        if (!LooksLikeEndpoint(StunServer)) { await ShowErrorAsync("Invalid STUN server", "Enter a STUN server as host:port, for example stun.l.google.com:19302."); return; }
        AddUnique(StunOptions, StunServer.Trim());
        await SaveAsync();
    }

    [RelayCommand]
    private async Task AddCustomHttpProxyAsync()
    {
        if (string.IsNullOrWhiteSpace(HttpProxy)) { await ShowErrorAsync("Missing HTTP proxy", "Enter an HTTP proxy address before adding it."); return; }
        AddUnique(HttpProxyOptions, HttpProxy.Trim());
        await SaveAsync();
    }

    public List<string> SuccessfulStuns { get; } = new();

    private async Task AddSuccessfulStunAsync(string server)
    {
        lock (SuccessfulStuns)
        {
            SuccessfulStuns.Remove(server);
            SuccessfulStuns.Add(server);
        }
        await SaveAsync();
    }

    public async Task<bool> ShowDialogAsync(string title, string message, string acceptText, bool showCancel = true)
    {
        var content = new StackPanel { Spacing = 14, Width = 280 };
        content.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.Bold, FontSize = 16, Foreground = Brush.Parse("White") });
        content.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 13, Foreground = Brush.Parse("#B8CAD9") });

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10, Margin = new Thickness(0, 6, 0, 0) };
        
        if (showCancel)
        {
            var cancelButton = new Button { Content = "Cancel", MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
            cancelButton.Click += (s, e) => DialogHostAvalonia.DialogHost.Close("MobileDialogHost", false);
            buttons.Children.Add(cancelButton);
        }

        var acceptButton = new Button { Content = acceptText, Classes = { "accent" }, MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
        acceptButton.Click += (s, e) => DialogHostAvalonia.DialogHost.Close("MobileDialogHost", true);
        buttons.Children.Add(acceptButton);

        content.Children.Add(buttons);

        var result = await DialogHostAvalonia.DialogHost.Show(content, "MobileDialogHost");
        return result is bool b && b;
    }

    public async Task ShowMessageAsync(string title, string message)
    {
        if (OperatingSystem.IsAndroid())
        {
            await ShowDialogAsync(title, message, "OK", false);
        }
        else
        {
            await ConfirmAsync(title, message, "OK");
        }
    }

    private readonly SemaphoreSlim _errorDialogGate = new(1, 1);

    /// <summary>
    /// Reports a failure the user needs to know about as a popup (never in the status bar, which is for progress and
    /// informational messages). Shows what failed in plain words, an optional hint on what to do, and the technical
    /// detail separately. Dialogs are queued, so several errors never collide. The full exception goes to the log.
    /// </summary>
    public Task ShowErrorAsync(string title, string whatHappened, Exception? ex = null, string? hint = null)
    {
        if (ex is not null)
            MozUtil.Logger.Log($"[Error] {title}: {whatHappened}{Environment.NewLine}{ex}");
        else
            MozUtil.Logger.Log($"[Error] {title}: {whatHappened}");

        return Dispatcher.UIThread.InvokeAsync(async () =>
        {
            await _errorDialogGate.WaitAsync();
            try
            {
                // Another (non-error) dialog may be open; DialogHost shows one at a time.
                while (DialogHostAvalonia.DialogHost.IsDialogOpen("MobileDialogHost"))
                    await Task.Delay(200);

                var content = new StackPanel { Spacing = 12, Width = 360 };
                content.Children.Add(new TextBlock
                {
                    Text = "⚠ " + title, FontWeight = FontWeight.Bold, FontSize = 16,
                    Foreground = Brush.Parse("#FF8A80"), TextWrapping = TextWrapping.Wrap
                });
                content.Children.Add(new TextBlock
                {
                    Text = whatHappened, TextWrapping = TextWrapping.Wrap, FontSize = 13, Foreground = Brush.Parse("White")
                });
                if (!string.IsNullOrWhiteSpace(hint))
                {
                    content.Children.Add(new TextBlock
                    {
                        Text = hint, TextWrapping = TextWrapping.Wrap, FontSize = 13, Foreground = Brush.Parse("#B8CAD9")
                    });
                }
                if (ex is not null)
                {
                    content.Children.Add(new TextBlock { Text = "Details", FontSize = 11, Foreground = Brush.Parse("#7F93A6") });
                    content.Children.Add(new Border
                    {
                        Background = Brush.Parse("#1AFFFFFF"), CornerRadius = new CornerRadius(4), Padding = new Thickness(8),
                        MaxHeight = 160,
                        Child = new ScrollViewer
                        {
                            Content = new SelectableTextBlock
                            {
                                Text = UnwrapMessage(ex), TextWrapping = TextWrapping.Wrap, FontSize = 11,
                                Foreground = Brush.Parse("#B8CAD9"), FontFamily = new FontFamily("Consolas, Menlo, monospace")
                            }
                        }
                    });
                }

                var ok = new Button { Content = "OK", Classes = { "accent" }, MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
                ok.Click += (_, _) => DialogHostAvalonia.DialogHost.Close("MobileDialogHost", true);
                content.Children.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                    Margin = new Thickness(0, 6, 0, 0), Children = { ok }
                });

                await DialogHostAvalonia.DialogHost.Show(content, "MobileDialogHost");
            }
            catch (Exception dialogEx)
            {
                MozUtil.Logger.Log($"[Error] Could not show error dialog: {dialogEx.Message}");
            }
            finally
            {
                _errorDialogGate.Release();
            }
        });

        static string UnwrapMessage(Exception e)
        {
            var parts = new List<string>();
            for (var cur = e; cur is not null; cur = cur.InnerException)
                if (!parts.Contains(cur.Message)) parts.Add(cur.Message);
            return string.Join(Environment.NewLine, parts);
        }
    }

    /// <summary>Plain-language explanation and next step for a TUN start/restart failure.</summary>
    internal static (string What, string Hint) DescribeTunFailure(Exception ex)
    {
        string msg = ex.Message;
        if (msg.Contains("administrator", StringComparison.OrdinalIgnoreCase))
            return ("The system-wide tunnel needs administrator rights, and MozVPN is not running as administrator.",
                "Close MozVPN, then right-click it and choose \"Run as administrator\".");
        if (msg.Contains("Application Control", StringComparison.OrdinalIgnoreCase) || msg.Contains("blocked", StringComparison.OrdinalIgnoreCase))
            return ("Windows blocked the tunnel helper (sing-box.exe) from running.",
                "Smart App Control or antivirus software is blocking it. Allow MozVPN in your security software, or use a signed MozVPN build.");
        if (ex is TimeoutException)
            return ("The virtual network adapter did not come up in time.",
                "Another VPN, or security software, may be holding the network stack. Try again; if it keeps failing, disconnect other VPNs and check the log.");
        if (msg.Contains("exited with code", StringComparison.OrdinalIgnoreCase))
            return ("The tunnel helper (sing-box) stopped while setting up the tunnel.",
                "The details below show its last output. Another VPN adapter or leftover tunnel can cause this; try again after closing other VPN software.");
        return ("The system-wide tunnel could not be started.",
            "Your Moz connection is still up, and its proxy keeps working. Try turning the tunnel on again; if it keeps failing, check the log.");
    }

    /// <summary>The tunnel died on its own (sing-box crashed, adapter removed): fix the toggles and tell the user.</summary>
    public void OnTunnelStoppedUnexpectedly(string? profileName, string reason)
    {
        Dispatcher.UIThread.Post(() =>
        {
            SyncVpnState();
            StatusMessage = "TUN tunnel is off.";
            _ = ShowErrorAsync("VPN tunnel stopped unexpectedly",
                $"The system-wide tunnel{(string.IsNullOrEmpty(profileName) ? "" : $" for '{profileName}'")} stopped on its own, so traffic now goes directly to the internet. {reason}",
                hint: "Your Moz connection may still be up. Turn the tunnel on again; if it keeps stopping, check the log.");
        });
    }

    /// <summary>Re-reads whether the tunnel really runs and updates every toggle and button to match.</summary>
    public void SyncVpnState()
    {
        IsVpnActive = App.VpnManager?.IsVpnRunning ?? false;
        foreach (var c in Connections) c.RefreshVpnButtonText();
        Easy.SyncTunState();
    }

    public async Task ShowStartupStunDialogAsync()
    {
        var content = new StackPanel { Spacing = 14, Width = 280 };
        content.Children.Add(new TextBlock { Text = "STUN Test Recommended", FontWeight = FontWeight.Bold, FontSize = 16, Foreground = Brush.Parse("White") });
        content.Children.Add(new TextBlock 
        { 
            Text = "It is recommended to run a full STUN test first to determine your NAT type. If skipped, the first connection in AUTO mode will take longer to resolve a working server.", 
            TextWrapping = TextWrapping.Wrap, 
            FontSize = 13, 
            Foreground = Brush.Parse("#B8CAD9") 
        });

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10, Margin = new Thickness(0, 6, 0, 0) };
        
        var laterButton = new Button { Content = "Later", MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
        laterButton.Click += (s, e) => DialogHostAvalonia.DialogHost.Close("MobileDialogHost", false);
        buttons.Children.Add(laterButton);

        var testButton = new Button { Content = "Switch & Test", Classes = { "accent" }, MinWidth = 110, HorizontalContentAlignment = HorizontalAlignment.Center };
        testButton.Click += (s, e) => DialogHostAvalonia.DialogHost.Close("MobileDialogHost", true);
        buttons.Children.Add(testButton);

        content.Children.Add(buttons);

        var result = await DialogHostAvalonia.DialogHost.Show(content, "MobileDialogHost");
        if (result is bool b && b)
        {
            SelectedTab = 1;
            if (CanStartStunTests())
            {
                _ = StartStunTestsAsync();
            }
        }
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        await CheckForUpdatesInternalAsync(isStartup: false);
    }

    public async Task CheckForUpdatesSilentAsync()
    {
        await CheckForUpdatesInternalAsync(isStartup: true);
    }

    private async Task CheckForUpdatesInternalAsync(bool isStartup)
    {
        string owner = "DarkDuck007";
        string repo = "MozVpn";
        string latestReleaseUrl = $"https://api.github.com/repos/{owner}/{repo}/releases/latest";

        if (!isStartup)
        {
            StatusMessage = "Checking for updates…";
        }

        try
        {
            using var client = new System.Net.Http.HttpClient();
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MozVpnApp");
            client.Timeout = TimeSpan.FromSeconds(6);

            var response = await client.GetStringAsync(latestReleaseUrl);
            using var doc = System.Text.Json.JsonDocument.Parse(response);
            var root = doc.RootElement;

            if (root.TryGetProperty("tag_name", out var tagProp) &&
                root.TryGetProperty("html_url", out var urlProp))
            {
                var tag = tagProp.GetString() ?? "1.0.0";
                var downloadUrl = urlProp.GetString() ?? string.Empty;
                var changelog = root.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() : string.Empty;

                var versionStr = tag.TrimStart('v', 'V').Split('-')[0];
                if (!Version.TryParse(versionStr, out var remoteVersion))
                {
                    if (!isStartup)
                    {
                        await ShowMessageAsync("Update Check Failed", $"Unrecognized release version tag: {tag}");
                    }
                    return;
                }
                var currentVersion = GetCurrentVersion();

                var relMajor = remoteVersion.Major;
                var relMinor = remoteVersion.Minor;
                var relBuild = remoteVersion.Build >= 0 ? remoteVersion.Build : 0;
                var relRevision = remoteVersion.Revision >= 0 ? remoteVersion.Revision : 0;

                var curMajor = currentVersion.Major;
                var curMinor = currentVersion.Minor;
                var curBuild = currentVersion.Build >= 0 ? currentVersion.Build : 0;
                var curRevision = currentVersion.Revision >= 0 ? currentVersion.Revision : 0;

                var normalizedRemote = new Version(relMajor, relMinor, relBuild, relRevision);
                var normalizedCurrent = new Version(curMajor, curMinor, curBuild, curRevision);

                if (normalizedRemote > normalizedCurrent)
                {
                    bool update = await ConfirmAsync(
                        "Update Available",
                        $"A new version ({tag}) is available. Would you like to view the release page?\n\nChangelog:\n{changelog}",
                        "Update"
                    );

                    if (update && !string.IsNullOrEmpty(downloadUrl))
                    {
                        OpenUrl(downloadUrl);
                    }
                }
                else if (!isStartup)
                {
                    await ShowMessageAsync("Up to Date", $"You are running the latest version ({currentVersion}).");
                }
            }
        }
        catch (System.Net.Http.HttpRequestException httpEx)
        {
            if (!isStartup)
            {
                if (httpEx.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    await ShowMessageAsync("Up to Date", "No releases published on GitHub yet.");
                }
                else
                {
                    await ShowMessageAsync("Update Check Failed", $"Could not connect to GitHub: {httpEx.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            if (!isStartup)
            {
                await ShowMessageAsync("Update Check Failed", $"Could not check for updates: {ex.Message}");
            }
        }
    }

    private Version GetCurrentVersion()
    {
#if ANDROID
        try
        {
            var context = global::Android.App.Application.Context;
            var packageInfo = context.PackageManager?.GetPackageInfo(context.PackageName!, 0);
            if (!string.IsNullOrWhiteSpace(packageInfo?.VersionName) &&
                Version.TryParse(packageInfo.VersionName.TrimStart('v', 'V').Split('-')[0], out var androidVersion))
            {
                return androidVersion;
            }
        }
        catch { }
#endif
        return typeof(MainViewModel).Assembly.GetName().Version ?? new Version(1, 3, 0);
    }

    private void OpenUrl(string url)
    {
#if ANDROID
        try
        {
            var intent = new global::Android.Content.Intent(global::Android.Content.Intent.ActionView, global::Android.Net.Uri.Parse(url));
            intent.AddFlags(global::Android.Content.ActivityFlags.NewTask);
            global::Android.App.Application.Context.StartActivity(intent);
        }
        catch (Exception ex)
        {
            _ = ShowErrorAsync("Link could not be opened", "The update page could not be opened.", ex);
        }
#else
        try
        {
            global::System.Diagnostics.Process.Start(new global::System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _ = ShowErrorAsync("Link could not be opened", "The link could not be opened in your browser.", ex);
        }
#endif
    }

    public async Task<string> ResolveAutoStunAsync()
    {
        StatusMessage = "Auto mode resolving STUN…";

        // 1. Prioritize currently selected STUN server if it's a specific server (not "Auto" or empty)
        string currentStun = StunServer;
        if (!string.IsNullOrWhiteSpace(currentStun) && 
            !currentStun.Equals("Auto", StringComparison.OrdinalIgnoreCase) && 
            StunProbeService.IsCandidate(currentStun))
        {
            StatusMessage = $"Auto mode testing current STUN: {currentStun}…";
            var outcome = await _stunProbe.ProbeAsync(currentStun, 1500, CancellationToken.None);
            if (outcome.Success)
            {
                await AddSuccessfulStunAsync(currentStun);
                StatusMessage = $"Auto STUN reused current: {currentStun} ({outcome.LatencyMs} ms).";
                return currentStun;
            }
        }

        // 2. Try previously successful STUN servers in order of their last success
        List<string> history;
        lock (SuccessfulStuns)
        {
            // Reverse so we try most recently successful ones first
            history = SuccessfulStuns.AsEnumerable().Reverse().ToList();
        }

        foreach (var server in history)
        {
            if (server == currentStun) continue; // Already tested
            StatusMessage = $"Auto mode testing historical STUN: {server}…";
            var outcome = await _stunProbe.ProbeAsync(server, 1500, CancellationToken.None);
            if (outcome.Success)
            {
                await AddSuccessfulStunAsync(server);
                StatusMessage = $"Auto STUN chose historical: {server} ({outcome.LatencyMs} ms).";
                return server;
            }
        }

        // 3. Fallback: test all candidates
        StatusMessage = "Auto mode testing all STUN candidates…";
        var candidates = StunOptions.Where(StunProbeService.IsCandidate)
            .Except(history)
            .Except(new[] { currentStun })
            .ToArray();

        if (candidates.Length == 0 && history.Count == 0 && StunProbeService.IsCandidate(currentStun))
        {
            candidates = new[] { currentStun };
        }

        if (candidates.Length > 0)
        {
            var timeout = Math.Clamp(StunTestTimeoutMs, 250, 30000);
            var batchSize = Math.Clamp(StunTestBatchSize, 1, 64);
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            // Run STUN testing in background, continuing even after early return
            _ = Task.Run(async () =>
            {
                using var gate = new SemaphoreSlim(batchSize);
                var tasks = candidates.Select(async server =>
                {
                    await gate.WaitAsync();
                    try
                    {
                        var outcome = await _stunProbe.ProbeAsync(server, timeout, CancellationToken.None);
                        if (outcome.Success)
                        {
                            await AddSuccessfulStunAsync(server);
                            tcs.TrySetResult(server);
                        }
                    }
                    catch { }
                    finally
                    {
                        gate.Release();
                    }
                }).ToArray();

                await Task.WhenAll(tasks);
                // If everything completes and no successful STUN server was found, resolve the TCS with empty
                tcs.TrySetResult(string.Empty);
            });

            var firstWinner = await tcs.Task;
            if (!string.IsNullOrEmpty(firstWinner))
            {
                return firstWinner;
            }
        }

        throw new InvalidOperationException("Auto STUN could not find a responding server. Add or select a STUN server manually.");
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

    private ConnectionViewModel AddProfile(ConnectionProfile profile, (int Socks, int Http)? reservedPorts = null)
    {
        var connection = new ConnectionViewModel(profile, Connections.Count, ResolveAutoStunAsync,
            ClearSystemProxyForConnectionAsync, () => IsUiVisible, NotifyConnectionStatus, reservedPorts,
            HandleAdvancedConnectionDisconnectedAsync);
        Connections.Add(connection);
        SelectedConnection ??= connection;
        OnPropertyChanged(nameof(HasConnections));
        return connection;
    }

    private async Task<ConnectionViewModel> ReplaceProfileAsync(ConnectionViewModel oldConnection, ConnectionProfile profile)
    {
        var index = Connections.IndexOf(oldConnection);
        if (index < 0) return AddProfile(profile);
        await oldConnection.DisposeAsync();
        var replacement = new ConnectionViewModel(profile, index, ResolveAutoStunAsync,
            ClearSystemProxyForConnectionAsync, () => IsUiVisible, NotifyConnectionStatus,
            onDisconnected: HandleAdvancedConnectionDisconnectedAsync);
        Connections[index] = replacement;
        return replacement;
    }

    private async Task HandleAdvancedConnectionDisconnectedAsync(ConnectionViewModel connection)
    {
        if (_settings.SplitTunnel.KillSwitch) return;
        var vpn = App.VpnManager;
        if (vpn is null || !vpn.IsVpnRunning || !string.Equals(vpn.ActiveProfileName, connection.Name, StringComparison.Ordinal))
            return;
        if (vpn is DesktopVpnServiceManager desktop)
            await desktop.StopVpnAsync();
        else
            vpn.StopVpn();
        IsVpnActive = false;
        foreach (var c in Connections) c.RefreshVpnButtonText();
        StatusMessage = $"TUN tunnel stopped because {connection.Name} disconnected.";
    }

    private async Task ClearSystemProxyForConnectionAsync(ConnectionViewModel connection)
    {
        if (!connection.IsSystemProxy) return;
        StatusMessage = await _desktop.ClearSystemProxyAsync();
        ClearSystemProxyFlags();
        connection.IsSystemProxy = false;
    }

    private void ClearSystemProxyFlags()
    {
        foreach (var item in Connections) item.IsSystemProxy = false;
        if (Easy.ActiveConnection is { } easy) easy.IsSystemProxy = false;
    }

    public void SetUiVisible(bool visible)
    {
        if (IsUiVisible == visible) return;
        IsUiVisible = visible;
        if (visible)
            foreach (var connection in Connections) connection.ResumeUiUpdates();
    }

    public void NotifyBackgroundMode() =>
        _notifications.Show("Moz VPN is still running", "Active connections will continue in the background.");

    private void NotifyConnectionStatus(string title, string message)
    {
        if (!IsUiVisible) _notifications.Show(title, message);
    }

    private ConnectionProfile CreateDraftProfile()
    {
        var parsed = MZRoamProtocol.ParseServerLine(ServerAddress);
        var cleanAddress = parsed?.Address ?? ServerAddress;
        var builtIn = FindBuiltInServer(cleanAddress);
        var isRoam = IsMZRoamSelected;
        var effectiveSeed = !string.IsNullOrWhiteSpace(RoamSeed)
            ? RoamSeed.Trim()
            : (!string.IsNullOrWhiteSpace(parsed?.RoamSeed) ? parsed!.RoamSeed! : (builtIn?.RoamSeed ?? string.Empty));

        return new()
        {
            BrowserProfileId = EditingConnection?.Profile.BrowserProfileId ?? Guid.NewGuid().ToString("N"),
            Name = string.IsNullOrWhiteSpace(ProfileName) ? $"Connection {Connections.Count + 1}" : ProfileName.Trim(),
            ServerAddress = isRoam ? cleanAddress.Trim() : NormalizeServer(cleanAddress),
            StunServer = StunServer.Trim(),
            HttpProxy = HttpProxy.Trim(),
            Transport = SelectedTransport,
            MaxChannels = Math.Clamp(MaxChannels, 1, 64),
            RoamSeed = effectiveSeed,
            RoamPortCount = Math.Clamp(RoamPortCount, 1, 256),
            RoamIntervalSeconds = Math.Clamp(RoamIntervalSeconds, 1, 3600),
            StreamRotateMinSeconds = StreamRotateMinSeconds,
            StreamRotateMaxSeconds = StreamRotateMaxSeconds,
            StreamWsPath = StreamWsPath.Trim(),
            StreamTcpPort = StreamTcpPort,
            VlessUuid = IsVoMSelected ? VlessUuid.Trim() : string.Empty,
            VlessPath = IsVoMSelected ? VlessPath.Trim() : string.Empty,
            UseHttpProxy = UseHttpProxy,
            ForceSymmetric = ForceSymmetric,
            AggressivePortScan = AggressivePortScan,
            HighJitterLink = HighJitterLink,
            SkipStun = SkipStun,
            AutoConnectAtLaunch = AutoConnectProfile
        };
    }

    private static bool HasSameConnectionSettings(ConnectionProfile current, ConnectionProfile draft) =>
        current.ServerAddress.Equals(draft.ServerAddress, StringComparison.OrdinalIgnoreCase) &&
        current.StunServer.Equals(draft.StunServer, StringComparison.OrdinalIgnoreCase) &&
        current.HttpProxy.Equals(draft.HttpProxy, StringComparison.Ordinal) &&
        current.Transport.Equals(draft.Transport, StringComparison.Ordinal) &&
        current.MaxChannels == draft.MaxChannels &&
        string.Equals(current.RoamSeed, draft.RoamSeed, StringComparison.Ordinal) &&
        current.RoamPortCount == draft.RoamPortCount &&
        current.RoamIntervalSeconds == draft.RoamIntervalSeconds &&
        current.StreamRotateMinSeconds == draft.StreamRotateMinSeconds &&
        current.StreamRotateMaxSeconds == draft.StreamRotateMaxSeconds &&
        string.Equals(current.StreamWsPath, draft.StreamWsPath, StringComparison.Ordinal) &&
        current.StreamTcpPort == draft.StreamTcpPort &&
        string.Equals(current.VlessUuid, draft.VlessUuid, StringComparison.Ordinal) &&
        string.Equals(current.VlessPath, draft.VlessPath, StringComparison.Ordinal) &&
        current.UseHttpProxy == draft.UseHttpProxy &&
        current.ForceSymmetric == draft.ForceSymmetric &&
        current.AggressivePortScan == draft.AggressivePortScan &&
        current.HighJitterLink == draft.HighJitterLink &&
        current.SkipStun == draft.SkipStun;

    private void RestoreNewConnectionDraft()
    {
        ProfileName = "Connection";
        ServerAddress = _settings.ServerAddress;
        StunServer = _settings.StunServer;
        SynchronizeServerSelections();
        HttpProxy = _settings.HttpProxy;
        SelectedTransport = TransportOptions.Contains(_settings.Transport) ? _settings.Transport : "Reliable";
        MaxChannels = Math.Clamp(_settings.MaxChannels, 1, 64);
        RoamSeed = _settings.RoamSeed ?? string.Empty;
        RoamPortCount = Math.Clamp(_settings.RoamPortCount > 0 ? _settings.RoamPortCount : 10, 1, 256);
        RoamIntervalSeconds = Math.Clamp(_settings.RoamIntervalSeconds > 0 ? _settings.RoamIntervalSeconds : 10, 1, 3600);
        StreamRotateMinSeconds = _settings.StreamRotateMinSeconds;
        StreamRotateMaxSeconds = _settings.StreamRotateMaxSeconds;
        StreamWsPath = _settings.StreamWsPath ?? "/mproam";
        StreamTcpPort = _settings.StreamTcpPort;
        VlessUuid = string.IsNullOrWhiteSpace(_settings.VlessUuid) ? VlessDefaults.DefaultUuid : _settings.VlessUuid;
        VlessPath = string.IsNullOrWhiteSpace(_settings.VlessPath) ? VlessDefaults.DefaultWsPath : _settings.VlessPath;
        UseHttpProxy = _settings.UseHttpProxy;
        ForceSymmetric = _settings.ForceSymmetric;
        AggressivePortScan = _settings.AggressivePortScan;
        HighJitterLink = _settings.HighJitterLink;
        SkipStun = _settings.SkipStun;
        AutoConnectProfile = false;
    }

    private bool ValidateDraft(out string error)
    {
        var parsed = MZRoamProtocol.ParseServerLine(ServerAddress);
        var cleanAddress = parsed?.Address ?? ServerAddress;

        if (IsMZRoamSelected)
        {
            var host = MZRoamProtocol.ExtractHost(cleanAddress);
            var builtIn = FindBuiltInServer(cleanAddress);
            var hasSeed = !string.IsNullOrWhiteSpace(RoamSeed) ||
                          (parsed?.HasRoamSeed == true) ||
                          (builtIn?.HasRoamSeed == true);

            if (string.IsNullOrWhiteSpace(host))
                error = "Enter a valid Moz server hostname, IP, or URL.";
            else if (!hasSeed)
                error = "Enter a seed value for MZRoam (or select a server with a predefined seed).";
            else if (RoamPortCount is < 1 or > 256)
                error = "MZRoam port count must be between 1 and 256.";
            else if (RoamIntervalSeconds is < 1 or > 3600)
                error = "MZRoam time interval must be between 1 and 3600 seconds.";
            else if (StreamRotateMaxSeconds != 0 &&
                     (StreamRotateMinSeconds < 10 || StreamRotateMaxSeconds < StreamRotateMinSeconds || StreamRotateMaxSeconds > 86400))
                error = "Connection rotation must be 0 (off) or a range from at least 10 s, with max ≥ min.";
            else if (IsMPRoamSelected && string.IsNullOrWhiteSpace(StreamWsPath) && StreamTcpPort == 0)
                error = "MPRoam needs a WebSocket path (e.g. /mproam) or a TCP port for its stream routes.";
            else if (IsMPRoamSelected && !string.IsNullOrWhiteSpace(StreamWsPath) && !StreamWsPath.Trim().StartsWith('/') &&
                     !MozUtil.NatUtils.MPRoamEndpoint.TryParse("ws=" + StreamWsPath.Trim(), "localhost", 80, false, out _))
                error = "MPRoam WebSocket must be a path (/mproam) or a ws:// / wss:// URL (e.g. wss://host/mproam).";
            else if (StreamTcpPort is < 0 or > 65535)
                error = "MPRoam TCP port must be between 1 and 65535 (0 = none).";
            else
            {
                error = string.Empty;
                return true;
            }
            return false;
        }

        if (!Uri.TryCreate(NormalizeServer(cleanAddress), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            error = "Enter a valid Moz server URL.";
        else if (!StunServer.Equals("Auto", StringComparison.OrdinalIgnoreCase) && !LooksLikeEndpoint(StunServer))
            error = "Select Auto or enter a STUN server as host:port.";
        else if (UseHttpProxy && string.IsNullOrWhiteSpace(HttpProxy))
            error = "Enter the HTTP proxy used to initiate the connection.";
        else { error = string.Empty; return true; }
        return false;
    }

    private static string NormalizeServer(string value) => value.Trim().TrimEnd('/') + "/";
    private void SynchronizeServerSelections()
    {
        SelectedServerOption = ServerOptions.FirstOrDefault(value =>
            NormalizeServer(value).Equals(NormalizeServer(ServerAddress), StringComparison.OrdinalIgnoreCase));
        SelectedStunOption = StunOptions.FirstOrDefault(value =>
            value.Equals(StunServer, StringComparison.OrdinalIgnoreCase));
    }

    private static bool LooksLikeEndpoint(string value) => value.Trim().LastIndexOf(':') > 0 && ushort.TryParse(value[(value.LastIndexOf(':') + 1)..], out var port) && port > 0;
    private static void AddUnique(ObservableCollection<string> target, string value) { if (!target.Contains(value, StringComparer.OrdinalIgnoreCase)) target.Add(value); }
    private static void MergeOptions(ObservableCollection<string> target, IEnumerable<string> values) { foreach (var value in values) AddUnique(target, value); }

    /// <summary>True for the one-button simple view (always the startup view); false for the advanced view.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSimpleView), nameof(ShowAdvancedView), nameof(ShowAdvancedHeaderControls))]
    private bool _isSimpleMode = true;

    /// <summary>One-button connection mode; the default interface.</summary>
    public EasyModeViewModel Easy { get; }


    partial void OnServerAddressChanged(string value)
    {
        OnPropertyChanged(nameof(RoamSeedPlaceholder));
        if (!_initialized || string.IsNullOrWhiteSpace(value)) return;

        var parsed = MZRoamProtocol.ParseServerLine(value);
        if (parsed is not null && parsed.HasRoamSeed && value.Contains('|'))
        {
            _builtinServers[NormalizeServer(parsed.Address)] = parsed;
            _builtinServers[parsed.Address.Trim()] = parsed;
            RoamSeed = parsed.RoamSeed!;
            RoamPortCount = parsed.RoamPortCount;
            RoamIntervalSeconds = parsed.RoamIntervalSeconds;
            if (!string.IsNullOrWhiteSpace(parsed.Alias) && EditingConnection is null)
            {
                ProfileName = parsed.Alias;
            }
            return;
        }

        if (EditingConnection is not null) return;

        var builtIn = FindBuiltInServer(value);
        if (builtIn is not null && !string.IsNullOrWhiteSpace(builtIn.Alias))
        {
            ProfileName = builtIn.Alias;
            return;
        }

        if (IsMZRoamSelected ||
            (!value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
             !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            string? alias = null;
            try
            {
                using var client = new System.Net.Http.HttpClient();
                client.Timeout = TimeSpan.FromMilliseconds(1500);
                var url = value.Trim().TrimEnd('/') + "/alias";
                var response = await client.GetAsync(url);
                if (response.IsSuccessStatusCode)
                {
                    alias = (await response.Content.ReadAsStringAsync()).Trim();
                }
            }
            catch {}

            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (EditingConnection is null)
                {
                    if (!string.IsNullOrWhiteSpace(alias))
                    {
                        ProfileName = alias;
                    }
                    else
                    {
                        ProfileName = "Connection";
                    }
                }
            });
        });
    }

    /// <summary>Header logo: switches between the simple and the advanced view.</summary>
    [RelayCommand]
    private async Task ToggleViewAsync()
    {
        if (IsSettingsOpen)
        {
            await CloseSettingsWithPromptAsync();
            return;
        }

        if (!IsSimpleMode)
        {
            IsSimpleMode = true;
            return;
        }

        // Easy-mode connections are not shown in the advanced view, so they must end before switching.
        if (Easy.IsActive)
        {
            const string title = "Disconnect first?";
            var message = Easy.IsConnected
                ? $"You are connected to {Easy.ActiveServerName}. Disconnect before switching to Advanced mode."
                : Easy.IsKillSwitchHoldingTun
                    ? "Killswitch is keeping the TUN tunnel active. Stop it before switching to Advanced mode."
                    : "A connection attempt is running. Stop it before switching to Advanced mode.";
            const string accept = "Disconnect and switch";
            var confirmed = OperatingSystem.IsAndroid()
                ? await ShowDialogAsync(title, message, accept, showCancel: true)
                : await ConfirmAsync(title, message, accept);
            if (!confirmed) return;
            await Easy.StopAsync();
            if (Easy.IsActive) return;
        }

        IsSimpleMode = false;
    }

    private bool _stunRecommendationOffered;

    partial void OnIsSimpleModeChanged(bool value)
    {
        // Offer the STUN test at most once per session, and only after the user opens the advanced view.
        if (value || _stunRecommendationOffered || !OperatingSystem.IsAndroid() || SuccessfulStuns.Count != 0)
            return;
        _stunRecommendationOffered = true;
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                if (!DialogHostAvalonia.DialogHost.IsDialogOpen("MobileDialogHost"))
                    await ShowStartupStunDialogAsync();
            }
            catch (Exception ex)
            {
                MozUtil.Logger.Log($"STUN recommendation dialog failed: {ex.Message}");
            }
        });
    }

    public async ValueTask DisposeAsync()
    {
        // 1. Cleanly shut down the OS-level VPN/TUN tunnel first so routing tables and DNS are restored
        if (App.VpnManager != null && App.VpnManager.IsVpnRunning)
        {
            try
            {
                App.VpnManager.StopVpn();
                IsVpnActive = false;
            }
            catch (Exception ex)
            {
                MozUtil.Logger.Log($"Error stopping VPN tunnel during shutdown: {ex.Message}");
            }
        }

        // 2. Clear any active desktop-wide system proxy (Windows registry / GNOME gsettings)
        try
        {
            StatusMessage = await _desktop.ClearSystemProxyAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not clear system proxy: {ex.Message}";
        }
        ClearSystemProxyFlags();

        _stunTestCts?.Cancel();
        if (_stunTestTask is not null)
            try { await _stunTestTask; } catch (OperationCanceledException) { }
        _stunTestCts?.Dispose();
        await SaveAsync();
        await Easy.DisposeAsync();
        foreach (var connection in Connections.ToArray()) await connection.DisposeAsync();
    }
}
