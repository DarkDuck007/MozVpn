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
        StreamRoutes = profile.StreamRoutes ?? string.Empty;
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
        var vpn = AppServices.VpnManager;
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
            StreamRoutes = StreamRoutes.Trim(),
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
        string.Equals(current.StreamRoutes ?? string.Empty, draft.StreamRoutes ?? string.Empty, StringComparison.Ordinal) &&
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
        StreamRoutes = _settings.StreamRoutes ?? string.Empty;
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
            else if (IsMPRoamSelected && StreamTcpPort == 0 &&
                     MozUtil.NatUtils.MPRoamRouteTypes.ExpandSpecs(StreamRoutes, string.IsNullOrWhiteSpace(StreamWsPath) ? null : "/mproam").Count == 0)
                error = "MPRoam needs at least one stream route: a WebSocket path (e.g. /mproam) for wss, a TCP port, or route types.";
            else if (IsMPRoamSelected && !string.IsNullOrWhiteSpace(StreamWsPath) && !StreamWsPath.Trim().StartsWith('/') &&
                     !MozUtil.NatUtils.MPRoamEndpoint.TryParse("ws=" + StreamWsPath.Trim(), "localhost", 80, false, out _))
                error = "MPRoam WebSocket must be a path (/mproam) or a ws:// / wss:// URL (e.g. wss://host/mproam).";
            else if (StreamTcpPort is < 0 or > 65535)
                error = "MPRoam TCP port must be between 1 and 65535 (0 = none).";
            else if (IsMPRoamSelected && ConnectionViewModel.FindInvalidStreamRoute(StreamRoutes) is { } badRoute)
                error = $"MPRoam route '{badRoute}' is neither a route type ({string.Join(", ", MozUtil.NatUtils.MPRoamRouteTypes.Default.Select(t => t.Name))}, default) nor a spec such as tcp=8443.";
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

            await UiDispatcher.InvokeAsync(() =>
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
}
