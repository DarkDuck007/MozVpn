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
    [ObservableProperty] private string _streamRoutes = string.Empty;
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
        LoadThemeFromSettings();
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
        StreamRoutes = _settings.StreamRoutes ?? string.Empty;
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
        _settings.ConnectionTuning.ApplyNewDefaults(); // written with the next save
        ConnectionTuning.SetHighJitterLink(_settings.ConnectionTuning.HighJitterLink);
        ConnectionTuning.SetPathPolicy(_settings.ConnectionTuning.BuildPathPolicy());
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
        AppServices.ReportStartup("profiles-ready");
        if (startupProfiles.Length > 0)
            UiDispatcher.Post(() => _ = ConnectAndroidStartupProfilesAsync(startupProfiles), background: true);
#else
        if (startupProfiles.Length > 0)
            await Task.WhenAll(startupProfiles.Select(connection => connection.ConnectCommand.ExecuteAsync(null)));
        RestoreStatus();

        _ = Task.Run(async () =>
        {
            await Task.Delay(2000);
            await UiDispatcher.InvokeAsync(CheckForUpdatesSilentAsync);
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
        AppServices.ReportStartup("auto-connect-started");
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
            AppServices.ReportStartup("auto-connect-commands-finished");
        }
    }

    internal async Task RunAndroidStartupDialogsAsync()
    {
        await Task.Delay(1000);
        if (!_settings.AndroidTunRecoveryNoticeSeen &&
            await ShowDialogAsync(
                "TUN troubleshooting",
                $"If TUN still blocks internet access, save a copy of your connection settings first. Then clear {AppIdentity.DisplayName}’s app data in Android Settings, uninstall {AppIdentity.DisplayName}, and reinstall it. Clearing app data erases saved profiles.",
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

    public void SetUiVisible(bool visible)
    {
        if (IsUiVisible == visible) return;
        IsUiVisible = visible;
        OnPropertyChanged(nameof(IsUiVisible));
        Easy.OnUiVisibleChanged();
        if (visible)
            foreach (var connection in Connections) connection.ResumeUiUpdates();
    }

    public void NotifyBackgroundMode() =>
        _notifications.Show($"{AppIdentity.DisplayName} is still running", "Active connections will continue in the background.");

    private void NotifyConnectionStatus(string title, string message)
    {
        if (!IsUiVisible) _notifications.Show(title, message);
    }

    /// <summary>True for the one-button simple view (always the startup view); false for the advanced view.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSimpleView), nameof(ShowAdvancedView), nameof(ShowAdvancedHeaderControls))]
    private bool _isSimpleMode = true;

    /// <summary>One-button connection mode; the default interface.</summary>
    public EasyModeViewModel Easy { get; }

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

    public async ValueTask DisposeAsync()
    {
        // 1. Cleanly shut down the OS-level VPN/TUN tunnel first so routing tables and DNS are restored
        if (AppServices.VpnManager != null && AppServices.VpnManager.IsVpnRunning)
        {
            try
            {
                AppServices.VpnManager.StopVpn();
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
