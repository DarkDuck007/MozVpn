using Moz.App.Core.Hosting;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Moz.App.Core.Models;
using Moz.App.Core.Services;

namespace Moz.App.Core.ViewModels;

public enum EasyState
{
    Idle,
    Connecting,
    Connected,
    Failed
}

/// <summary>An entry in the easy-mode server picker. <see cref="Server"/> is null for "Automatic".</summary>
public sealed partial class EasyServerOption : ObservableObject
{
    public EasyServerOption(EasyServer? server) => Server = server;

    public EasyServer? Server { get; }
    public string Title => Server is null ? "Automatic (fastest)" : $"{Server.Name} · {Server.ProtocolLabel}";
    [ObservableProperty] private string _detail = string.Empty;
    public override string ToString() => Title;
}

/// <summary>
/// One-button connection mode. Races the catalogue servers in doubling waves (1, then 2 more after 3 s,
/// then 4 more after a further 6 s, ...), keeps the first one that connects, and learns which servers
/// connect fastest so later races try them first.
/// </summary>
public sealed partial class EasyModeViewModel : ViewModelBase, IAsyncDisposable
{
    private static readonly TimeSpan FirstWaveDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan LoserMeasurementGrace = TimeSpan.FromSeconds(2);
    private const int PortOrdinalBase = 100;
    // The simple view's old shared browser profile; it became the "Default" browser session.
    internal static readonly string EasyBrowserProfileId =
        new Guid(MD5.HashData(Encoding.UTF8.GetBytes("moz-easy-mode-browser"))).ToString("N");

    private readonly IReadOnlyList<EasyServer> _catalog;
    private readonly Func<AppSettings> _settings;
    private readonly Func<Task> _save;
    private readonly Func<Task<string>> _resolveStun;
    private readonly Func<ConnectionViewModel, Task> _clearSystemProxy;
    private readonly Func<bool> _isUiVisible;
    private readonly Action<string, string> _notify;
    private readonly Action<bool> _setVpnActive;
    private readonly Func<Task<bool>> _ensureWindowsAdminForTun;
    private readonly Func<string, string, Exception?, string?, Task>? _showError;

    /// <summary>
    /// Re-reads whether the system tunnel really runs (it may have failed during a settings restart, or sing-box
    /// exited) and updates the TUN switch and state to match, so the switch can never be stuck on a dead tunnel.
    /// </summary>
    public void SyncTunState()
    {
        var vpn = AppServices.VpnManager;
        bool running = vpn is { IsVpnRunning: true };
        if (!running && _easyTunProfileName is not null)
        {
            _easyTunProfileName = null;
            IsKillSwitchHoldingTun = false;
            if (UseTun && State == EasyState.Connected)
                SetUseTunSilently(false);
        }
        _setVpnActive(running);
        ActiveConnection?.RefreshVpnButtonText();
    }
    private CancellationTokenSource? _raceCts;
    private bool _userDisconnecting;
    private string? _easyTunProfileName;

    public EasyModeViewModel(IReadOnlyList<EasyServer> catalog, Func<AppSettings> settings, Func<Task> save,
        Func<Task<string>> resolveStun, Func<ConnectionViewModel, Task> clearSystemProxy, Func<bool> isUiVisible,
        Action<string, string> notify, Action<bool> setVpnActive, Func<Task<bool>> ensureWindowsAdminForTun,
        Func<string, string, Exception?, string?, Task>? showError = null)
    {
        _showError = showError;
        _catalog = catalog;
        _settings = settings;
        _save = save;
        _resolveStun = resolveStun;
        _clearSystemProxy = clearSystemProxy;
        _isUiVisible = isUiVisible;
        _notify = notify;
        _setVpnActive = setVpnActive;
        _ensureWindowsAdminForTun = ensureWindowsAdminForTun;

        ConnectedWork.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ActivityTracker.IsActive))
                OnPropertyChanged(nameof(ConnectRingActivity));
        };

        ServerOptions.Add(new EasyServerOption(null));
        foreach (var server in catalog) ServerOptions.Add(new EasyServerOption(server));
        _selectedOption = ServerOptions[0];
    }

    public ObservableCollection<EasyServerOption> ServerOptions { get; } = [];
    public bool HasServers => _catalog.Count > 0;
    public bool IsDesktop => !OperatingSystem.IsAndroid();
    public bool IsWindows => OperatingSystem.IsWindows();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdleArt), nameof(IsConnectedArt), nameof(IsFailedArt), nameof(IsConnecting), nameof(IsBreathing),
        nameof(IsConnected), nameof(ButtonCaption), nameof(CanChangeServer))]
    private EasyState _state = EasyState.Idle;

    [ObservableProperty] private string _statusTitle = "Not connected";
    [ObservableProperty] private string _statusDetail = AppIdentity.ConnectHint;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSystemProxyActive), nameof(SystemProxyButtonText))]
    private ConnectionViewModel? _activeConnection;

    /// <summary>The catalogue entry of the live connection (null when idle).</summary>
    [ObservableProperty] private EasyServer? _activeServer;

    /// <summary>Windows only: the active connection is the system proxy (cleared again on disconnect).</summary>
    public bool IsSystemProxyActive => ActiveConnection?.IsSystemProxy == true;
    public string SystemProxyButtonText => IsSystemProxyActive ? "Stop Windows proxy" : "Use as Windows proxy";
    [ObservableProperty] private string _activeServerName = string.Empty;

    /// <summary>The connected card shows the per-link table instead of the bandwidth graph (tap either to switch).</summary>
    [ObservableProperty] private bool _showLinkStats;

    [RelayCommand]
    private void ToggleLinkStats() => ShowLinkStats = !ShowLinkStats;

    partial void OnShowLinkStatsChanged(bool value)
    {
        if (ActiveConnection is { } connection) connection.LinkStatsRequested = value;
    }

    partial void OnActiveConnectionChanged(ConnectionViewModel? oldValue, ConnectionViewModel? newValue)
    {
        if (oldValue is not null) oldValue.LinkStatsRequested = false;
        if (newValue is not null) newValue.LinkStatsRequested = ShowLinkStats;
    }
    [ObservableProperty] private EasyServerOption _selectedOption;
    [ObservableProperty] private bool _useTun = true;
    [ObservableProperty] private bool _isKillSwitchHoldingTun;

    public bool IsIdleArt => State is EasyState.Idle or EasyState.Connecting;
    public bool IsConnectedArt => State == EasyState.Connected;
    public bool IsFailedArt => State == EasyState.Failed;
    public bool IsConnecting => State == EasyState.Connecting;
    /// <summary>The endless animation while connecting; not when nobody can see it.</summary>
    public bool IsBreathing => IsConnecting && _isUiVisible();

    internal void OnUiVisibleChanged()
    {
        OnPropertyChanged(nameof(IsBreathing));
        if (_isUiVisible()) ActiveConnection?.ResumeUiUpdates();
    }
    public bool IsConnected => State == EasyState.Connected;
    public bool CanChangeServer => State is EasyState.Idle or EasyState.Failed;

    public string ButtonCaption => State switch
    {
        EasyState.Connecting => "Cancel",
        EasyState.Connected => "Disconnect",
        EasyState.Failed => "Try again",
        _ => "Connect"
    };

    /// <summary>
    /// Slow work that runs while the Moz connection stays up (tunnel restart, TUN switch…). Wrap it in
    /// <c>using (ConnectedWork.Begin("…"))</c> and the connect button shows the yellow-on-green ring meanwhile.
    /// </summary>
    public ActivityTracker ConnectedWork { get; } = new();

    /// <summary>
    /// Set while Moz re-establishes a dropped connection: the connect button shows the yellow-on-red ring.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectRingActivity), nameof(IsTitleGood), nameof(IsTitlePending))]
    private bool _isReconnecting;

    /// <summary>The status title's colour: it must not look connected while the server is away.</summary>
    public bool IsTitleGood => IsConnected && !IsReconnecting;
    public bool IsTitlePending => IsConnecting || IsReconnecting;

    private (string Title, string Detail) _beforeReconnect;

    private void ShowReconnecting(bool reconnecting)
    {
        if (IsReconnecting == reconnecting) return;
        IsReconnecting = reconnecting;
        if (reconnecting)
        {
            _beforeReconnect = (StatusTitle, StatusDetail);
            StatusTitle = "Reconnecting…";
            StatusDetail = $"{ActiveServerName} stopped responding. Trying again…";
        }
        else if (State == EasyState.Connected)
        {
            (StatusTitle, StatusDetail) = _beforeReconnect;
        }
    }

    /// <summary>What the ring around the connect button shows. Priority: reconnecting, connecting, then background work.</summary>
    public RingActivity ConnectRingActivity =>
        IsReconnecting ? RingActivity.Reconnecting
        : State == EasyState.Connecting ? RingActivity.Connecting
        : State == EasyState.Connected && ConnectedWork.IsActive ? RingActivity.Working
        : RingActivity.None;

    partial void OnStateChanged(EasyState value)
    {
        OnPropertyChanged(nameof(ConnectRingActivity));
        OnPropertyChanged(nameof(IsTitleGood));
        OnPropertyChanged(nameof(IsTitlePending));
    }

    /// <summary>Restores the persisted pick and TUN preference. Call after settings are loaded.</summary>
    public void Load()
    {
        var settings = _settings();
        UseTun = settings.EasyUseTun;
        SelectedOption = ServerOptions.FirstOrDefault(x => x.Server?.Key == settings.EasySelectedServerKey)
                         ?? ServerOptions[0];
        RefreshServerDetails();
    }

    partial void OnSelectedOptionChanged(EasyServerOption value)
    {
        var settings = _settings();
        var key = value?.Server?.Key;
        if (settings.EasySelectedServerKey == key) return;
        settings.EasySelectedServerKey = key;
        _ = _save();
    }

    /// <summary>False only while the system tunnel is being switched (the admin prompt may be open).</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanToggleTun))] private bool _isTunBusy;
    public bool CanToggleTun => !IsTunBusy;
    private bool _applyingTun;

    partial void OnUseTunChanged(bool value)
    {
        var settings = _settings();
        if (settings.EasyUseTun != value)
        {
            settings.EasyUseTun = value;
            _ = _save();
        }

        // Desktop: switching TUN on a live connection keeps the Moz connection (and its proxies) up and only
        // adds or removes the system-wide tunnel on top of it. During a race the choice is read when it wins.
        if (_applyingTun || OperatingSystem.IsAndroid()) return;
        if (State == EasyState.Connected && ActiveConnection is { } connection)
            _ = ApplyTunToLiveConnectionAsync(connection, value);
        else if (!value && IsKillSwitchHoldingTun)
            _ = StopKillSwitchTunnelAsync();
    }

    private async Task ApplyTunToLiveConnectionAsync(ConnectionViewModel connection, bool enable)
    {
        using var work = ConnectedWork.Begin(enable ? "Starting the system-wide tunnel" : "Stopping the system-wide tunnel");
        IsTunBusy = true;
        try
        {
            if (enable)
            {
                if (OperatingSystem.IsWindows() && !await _ensureWindowsAdminForTun())
                {
                    SetUseTunSilently(false);
                    return;
                }
                await StartSystemTunnelAsync(connection);
                var vpn = AppServices.VpnManager;
                var running = vpn is { IsVpnRunning: true } && vpn.ActiveProfileName == connection.Name;
                if (!running) SetUseTunSilently(false); // admin prompt cancelled, TUN busy or failed
            }
            else
            {
                await StopSystemTunnelAsync(connection);
                connection.RefreshVpnButtonText();
            }
        }
        catch (Exception ex)
        {
            if (enable) SetUseTunSilently(false);
            SyncTunState();
            if (_showError is not null)
            {
                var (what, hint) = MainViewModel.DescribeTunFailure(ex);
                await _showError(enable ? "VPN tunnel could not start" : "VPN tunnel could not stop", what, ex, hint);
            }
            else
            {
                MozUtil.Logger.Log($"[EasyMode] TUN switch failed: {ex}");
            }
        }
        finally
        {
            IsTunBusy = false;
        }
    }

    private void SetUseTunSilently(bool value)
    {
        _applyingTun = true;
        try { UseTun = value; }
        finally { _applyingTun = false; }
    }

    // Concurrent so the same button can cancel a race that is still running.
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleAsync()
    {
        switch (State)
        {
            case EasyState.Connecting:
                _raceCts?.Cancel();
                break;
            case EasyState.Connected:
                await DisconnectAsync();
                break;
            default:
                await ConnectAsync();
                break;
        }
    }

    /// <summary>True while a race is running, a connection is up, or killswitch is holding the TUN active.</summary>
    public bool IsActive => State is EasyState.Connecting or EasyState.Connected || IsKillSwitchHoldingTun;

    /// <summary>Cancels a running race or disconnects, and waits until easy mode is idle.</summary>
    public async Task StopAsync()
    {
        if (State == EasyState.Connected)
        {
            await DisconnectAsync();
            return;
        }
        if (State == EasyState.Connecting)
        {
            _raceCts?.Cancel();
            for (var i = 0; i < 100 && State == EasyState.Connecting; i++)
                await Task.Delay(100);
        }
        if (IsKillSwitchHoldingTun)
        {
            await StopKillSwitchTunnelAsync();
        }
    }

    [RelayCommand]
    public async Task StopKillSwitchTunnelAsync()
    {
        var vpn = AppServices.VpnManager;
        if (vpn is not null && vpn.IsVpnRunning &&
            !string.IsNullOrEmpty(_easyTunProfileName) &&
            string.Equals(vpn.ActiveProfileName, _easyTunProfileName, StringComparison.Ordinal))
        {
            try
            {
                if (vpn is DesktopVpnServiceManager desktop) await desktop.StopVpnAsync();
                else vpn.StopVpn();
            }
            catch (Exception ex)
            {
                MozUtil.Logger.Log($"[EasyMode] Could not stop killswitch TUN: {ex.Message}");
            }
        }
        _easyTunProfileName = null;
        IsKillSwitchHoldingTun = false;
        _setVpnActive(false);
        if (State == EasyState.Failed)
            StatusDetail = "Tunnel stopped. Tap to reconnect.";
    }

    private async Task ConnectAsync()
    {
        if (_catalog.Count == 0)
        {
            State = EasyState.Failed;
            StatusTitle = "No servers configured";
            StatusDetail = "Resources/EasyServers.json is empty.";
            return;
        }

        if (OperatingSystem.IsWindows() && UseTun)
        {
            if (!await _ensureWindowsAdminForTun())
            {
                StatusDetail = "Turn off TUN to connect without administrator rights, or relaunch as Administrator.";
                return;
            }
        }

        var candidates = SelectedOption?.Server is { } pinned ? new[] { pinned } : RankServers();
        using var cts = new CancellationTokenSource();
        _raceCts = cts;
        State = EasyState.Connecting;
        StatusTitle = "Connecting…";
        StatusDetail = candidates.Length == 1 ? $"Trying {candidates[0].Name}" : "Looking for the fastest server";

        Attempt? winner = null;
        try
        {
            winner = await RaceAsync(candidates, cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _raceCts = null;
        }

        if (cts.IsCancellationRequested)
        {
            if (winner is not null) await winner.Connection.DisposeAsync();
            State = EasyState.Idle;
            StatusTitle = "Not connected";
            StatusDetail = "Connection cancelled.";
            return;
        }

        if (winner is null)
        {
            State = EasyState.Failed;
            StatusTitle = "Couldn't connect";
            StatusDetail = candidates.Length == 1
                ? $"{candidates[0].Name} did not respond. Pick another server or choose Automatic."
                : "None of the servers responded. Check your internet connection and try again.";
            RefreshServerDetails();
            return;
        }

        var connection = winner.Connection;
        connection.IsBackgroundAttempt = false;
        await connection.EnsureVoMProxyStartedAsync();
        ActiveConnection = connection;
        ActiveServer = winner.Server;
        ActiveServerName = $"{winner.Server.Name} · {winner.Server.ProtocolLabel}";
        connection.PropertyChanged += OnActiveConnectionChanged;
        State = EasyState.Connected;
        StatusTitle = $"Connected to {winner.Server.Name}";
        StatusDetail = $"{winner.Server.ProtocolLabel} · connected in {winner.ConnectedMs / 1000:0.0} s";
        RefreshServerDetails();
        _notify($"Connected to {winner.Server.Name}", AppIdentity.ReadyMessage);
        await StartSystemTunnelAsync(connection);
    }

    private async Task DisconnectAsync()
    {
        var connection = ActiveConnection;
        _userDisconnecting = true;
        try
        {
            await StopSystemTunnelAsync(connection);
            if (connection is not null)
            {
                connection.PropertyChanged -= OnActiveConnectionChanged;
                await connection.DisposeAsync();
            }
        }
        finally
        {
            _userDisconnecting = false;
        }

        IsReconnecting = false;
        ActiveConnection = null;
        ActiveServer = null;
        ActiveServerName = string.Empty;
        State = EasyState.Idle;
        StatusTitle = "Not connected";
        StatusDetail = AppIdentity.ConnectHint;
    }

    private async void OnActiveConnectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConnectionViewModel.IsSystemProxy))
        {
            OnPropertyChanged(nameof(IsSystemProxyActive));
            OnPropertyChanged(nameof(SystemProxyButtonText));
            return;
        }
        if (e.PropertyName == nameof(ConnectionViewModel.IsReconnecting))
        {
            if (ReferenceEquals(sender, ActiveConnection) && ActiveConnection is { IsConnected: true } active)
                ShowReconnecting(active.IsReconnecting);
            return;
        }
        if (e.PropertyName != nameof(ConnectionViewModel.IsConnected) || sender is not ConnectionViewModel connection)
            return;
        if (connection.IsConnected || _userDisconnecting || !ReferenceEquals(connection, ActiveConnection))
            return;

        // The tunnel dropped and MozManager gave up reconnecting.
        IsReconnecting = false;
        connection.PropertyChanged -= OnActiveConnectionChanged;
        var vpn = AppServices.VpnManager;
        var ownsRunningTun = vpn is { IsVpnRunning: true } && string.Equals(vpn.ActiveProfileName, connection.Name, StringComparison.Ordinal);
        var keepTunForKillSwitch = _settings().SplitTunnel.KillSwitch && ownsRunningTun;
        if (!keepTunForKillSwitch)
        {
            await StopSystemTunnelAsync(connection);
        }
        else
        {
            _easyTunProfileName = connection.Name;
            IsKillSwitchHoldingTun = true;
            _setVpnActive(true);
        }
        ActiveConnection = null;
        State = EasyState.Failed;
        StatusTitle = "Connection lost";
        StatusDetail = keepTunForKillSwitch
            ? $"{ActiveServerName} stopped responding. Killswitch is keeping the tunnel active to prevent IP leaks."
            : $"{ActiveServerName} stopped responding. Tap to reconnect.";
        await connection.DisposeAsync();
    }

    private sealed class Attempt(EasyServer server, ConnectionViewModel connection)
    {
        public EasyServer Server { get; } = server;
        public ConnectionViewModel Connection { get; } = connection;
        public Stopwatch Clock { get; } = Stopwatch.StartNew();
        public Task? ConnectTask { get; set; }
        public bool Done { get; set; }
        public bool Succeeded { get; set; }
        public double ConnectedMs { get; set; }
    }

    private async Task<Attempt?> RaceAsync(IReadOnlyList<EasyServer> ordered, CancellationToken token)
    {
        var attempts = new List<Attempt>();
        var next = 0;
        var waveSize = 1;
        var waveDelay = FirstWaveDelay;
        var waveClock = Stopwatch.StartNew();
        var raceClock = Stopwatch.StartNew();

        StartWave(waveSize);
        try
        {
            while (true)
            {
                await Task.Delay(100, token);

                foreach (var attempt in attempts.Where(x => !x.Done)) Evaluate(attempt);

                var winner = attempts.FirstOrDefault(x => x.Succeeded);
                if (winner is not null)
                {
                    _ = MeasureLosersAsync(attempts.Where(x => x != winner).ToArray());
                    return winner;
                }

                var pending = attempts.Where(x => !x.Done).ToArray();
                var remaining = next < ordered.Count;
                if (!remaining && pending.Length == 0)
                    return null;

                // Next wave: when this wave's delay elapses, or immediately if every attempt has already failed.
                if (remaining && (waveClock.Elapsed >= waveDelay || pending.Length == 0))
                {
                    waveSize *= 2;
                    waveDelay *= 2;
                    StartWave(waveSize);
                    waveClock.Restart();
                    pending = attempts.Where(x => !x.Done).ToArray();
                }

                var names = string.Join(", ", pending.Take(3).Select(x => x.Server.Name).Distinct());
                if (pending.Length > 3) names += $" +{pending.Length - 3}";
                StatusDetail = pending.Length == 0
                    ? "Waiting for servers…"
                    : $"Trying {names} · {raceClock.Elapsed.TotalSeconds:0} s";
            }
        }
        catch (OperationCanceledException)
        {
            // Failed attempts were already released in Evaluate.
            foreach (var attempt in attempts.Where(x => !x.Done || x.Succeeded))
                _ = attempt.Connection.DisposeAsync().AsTask();
            throw;
        }

        void StartWave(int size)
        {
            for (var i = 0; i < size && next < ordered.Count; i++, next++)
            {
                var server = ordered[next];
                var profile = server.ToProfile();
                profile.BrowserProfileId = EasyBrowserProfileId;
                var connection = new ConnectionViewModel(profile, PortOrdinalBase + attempts.Count, _resolveStun,
                    _clearSystemProxy, _isUiVisible, _notify)
                {
                    IsBackgroundAttempt = true,
                    NotificationName = server.Name
                };
                var attempt = new Attempt(server, connection);
                attempt.ConnectTask = connection.ConnectCommand.ExecuteAsync(null);
                attempts.Add(attempt);
            }
        }
    }

    private void Evaluate(Attempt attempt)
    {
        var connection = attempt.Connection;
        if (connection.IsConnected)
        {
            attempt.Done = true;
            attempt.Succeeded = true;
            attempt.ConnectedMs = attempt.Clock.Elapsed.TotalMilliseconds;
            RecordSuccess(attempt.Server, attempt.ConnectedMs);
            return;
        }

        var startupFinished = attempt.ConnectTask?.IsCompleted == true && !connection.IsBusy;
        var failedStatus = connection.UdpStatus is "Disconnected" or "Connection failed" or "STUN failed";
        var failed = (startupFinished && (failedStatus || !string.IsNullOrEmpty(connection.ErrorMessage))) ||
                     attempt.Clock.Elapsed >= AttemptTimeout;
        if (!failed) return;

        attempt.Done = true;
        RecordFailure(attempt.Server);
        _ = attempt.Connection.DisposeAsync().AsTask();
    }

    /// <summary>
    /// Gives attempts that were still in flight when the winner connected a short chance to finish, so their
    /// times are measured too, then releases them. Unfinished attempts are not counted as failures.
    /// </summary>
    private async Task MeasureLosersAsync(IReadOnlyList<Attempt> losers)
    {
        var inFlight = losers.Where(x => !x.Done).ToArray();
        var grace = Stopwatch.StartNew();
        while (inFlight.Any(x => !x.Done) && grace.Elapsed < LoserMeasurementGrace)
        {
            await Task.Delay(100);
            foreach (var attempt in inFlight.Where(x => !x.Done))
            {
                if (!attempt.Connection.IsConnected) continue;
                attempt.Done = true;
                RecordSuccess(attempt.Server, attempt.Clock.Elapsed.TotalMilliseconds);
            }
        }

        foreach (var attempt in inFlight) await attempt.Connection.DisposeAsync();
        // Losers that connected before the winner was picked (same 100 ms tick) still hold resources.
        foreach (var attempt in losers.Where(x => x.Succeeded)) await attempt.Connection.DisposeAsync();
        RefreshServerDetails();
    }

    private EasyServer[] RankServers()
    {
        var stats = _settings().EasyServerStats;
        return _catalog
            .Select((server, index) => (server, index, score: Score(server, index)))
            .OrderBy(x => x.score)
            .ThenBy(x => x.index)
            .Select(x => x.server)
            .ToArray();

        double Score(EasyServer server, int index)
        {
            if (!stats.TryGetValue(server.Key, out var s) || (s.Successes == 0 && s.Failures == 0))
                return 20_000 + index; // untested: after known-good servers, in catalogue order
            if (s.Successes == 0)
                return 40_000 + s.ConsecutiveFailures * 1_000 + index; // never worked
            return s.AverageConnectMs + s.ConsecutiveFailures * 8_000;
        }
    }

    private void RecordSuccess(EasyServer server, double milliseconds)
    {
        var s = GetStats(server);
        s.AverageConnectMs = s.Successes == 0 ? milliseconds : s.AverageConnectMs * 0.6 + milliseconds * 0.4;
        s.LastConnectMs = milliseconds;
        s.Successes++;
        s.ConsecutiveFailures = 0;
        s.LastSuccessUtc = DateTimeOffset.UtcNow;
        _ = _save();
    }

    private void RecordFailure(EasyServer server)
    {
        var s = GetStats(server);
        s.Failures++;
        s.ConsecutiveFailures++;
        s.LastFailureUtc = DateTimeOffset.UtcNow;
        _ = _save();
    }

    private EasyServerStats GetStats(EasyServer server)
    {
        var all = _settings().EasyServerStats;
        if (!all.TryGetValue(server.Key, out var s))
            all[server.Key] = s = new EasyServerStats();
        return s;
    }

    private void RefreshServerDetails()
    {
        var stats = _settings().EasyServerStats;
        foreach (var option in ServerOptions)
        {
            if (option.Server is null)
            {
                option.Detail = "Races servers, fastest first";
                continue;
            }

            option.Detail = !stats.TryGetValue(option.Server.Key, out var s) || (s.Successes == 0 && s.Failures == 0)
                ? "Not tested yet"
                : s.Successes == 0
                    ? "Unreachable last time"
                    : s.ConsecutiveFailures > 0
                        ? $"~{s.AverageConnectMs / 1000:0.0} s · failed last time"
                        : $"~{s.AverageConnectMs / 1000:0.0} s to connect";
        }
    }

    private async Task StartSystemTunnelAsync(ConnectionViewModel connection)
    {
        var vpn = AppServices.VpnManager;
        if (vpn is null) return;
        var wantTun = OperatingSystem.IsAndroid() || UseTun;
        if (!wantTun)
        {
            if (IsKillSwitchHoldingTun)
                await StopKillSwitchTunnelAsync();
            return;
        }

        if (vpn.IsVpnRunning)
        {
            if (IsKillSwitchHoldingTun &&
                !string.IsNullOrEmpty(_easyTunProfileName) &&
                string.Equals(vpn.ActiveProfileName, _easyTunProfileName, StringComparison.Ordinal))
            {
                // Replace the killswitch-held TUN with the new connection's port/server/config.
                // On desktop, stop first so sing-box restarts with the new config; on Android,
                // StartVpn swaps or reuses the running VpnService session in-place.
                if (vpn is DesktopVpnServiceManager desktopStop)
                    await desktopStop.StopVpnAsync();
                IsKillSwitchHoldingTun = false;
                _easyTunProfileName = null;
            }
            else
            {
                if (vpn.ActiveProfileName == connection.Name) return;
                if (!StatusDetail.Contains("TUN already in use", StringComparison.Ordinal))
                    StatusDetail += " · TUN already in use by another profile";
                return;
            }
        }

        try
        {
            vpn.UpdateNotificationStatus(connection.VpnNotificationText(true));
            var split = _settings().SplitTunnel;
            if (vpn is DesktopVpnServiceManager desktop)
                await desktop.StartVpnAsync(connection.Name, connection.TunUpstreamPort, connection.ServerAddress, split, connection.ConnectedRemoteIp, connection.VlessOutbound);
            else
                vpn.StartVpn(connection.Name, connection.TunUpstreamPort,
                    connection.ServerAddress, split, connection.ConnectedRemoteIp, connection.VlessOutbound,
                    connection.IsVoM ? connection.SocksPort : 0, connection.IsVoM ? connection.HttpPort : 0);
            _easyTunProfileName = vpn.IsVpnRunning ? connection.Name : null;
            IsKillSwitchHoldingTun = false;
            _setVpnActive(vpn.IsVpnRunning);
            connection.RefreshVpnButtonText();
        }
        catch (Exception ex)
        {
            _easyTunProfileName = null;
            IsKillSwitchHoldingTun = false;
            _setVpnActive(false);
            // Untick before the popup: a ticked box would claim the tunnel is on, and ticking it again is the retry.
            if (!OperatingSystem.IsAndroid()) SetUseTunSilently(false);
            StatusDetail = "Connected; the system-wide tunnel is off. The proxy below still works.";
            if (_showError is not null)
            {
                var (what, hint) = MainViewModel.DescribeTunFailure(ex);
                await _showError("VPN tunnel could not start", what, ex, hint);
            }
            else
            {
                MozUtil.Logger.Log($"[EasyMode] TUN start failed: {ex}");
            }
        }
    }

    private async Task StopSystemTunnelAsync(ConnectionViewModel? connection)
    {
        var vpn = AppServices.VpnManager;
        if (vpn is null || connection is null || !vpn.IsVpnRunning || vpn.ActiveProfileName != connection.Name)
            return;
        try
        {
            if (vpn is DesktopVpnServiceManager desktop) await desktop.StopVpnAsync();
            else vpn.StopVpn();
        }
        catch (Exception ex)
        {
            MozUtil.Logger.Log($"[EasyMode] Could not stop TUN: {ex.Message}");
        }
        _easyTunProfileName = null;
        IsKillSwitchHoldingTun = false;
        _setVpnActive(false);
    }

    public async ValueTask DisposeAsync()
    {
        _raceCts?.Cancel();
        if (ActiveConnection is { } connection)
        {
            connection.PropertyChanged -= OnActiveConnectionChanged;
            await StopSystemTunnelAsync(connection);
            await connection.DisposeAsync();
            ActiveConnection = null;
        }
        if (IsKillSwitchHoldingTun)
        {
            await StopKillSwitchTunnelAsync();
        }
    }
}
