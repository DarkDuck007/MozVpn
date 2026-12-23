using Moz.App.Core.Hosting;
using Moz.App.Core.Models;
using Moz.App.Core.Services;
using Moz.App.Core.ViewModels;

namespace Moz.App.Core.Tests;

/// <summary>
/// MainViewModel with the inline dispatcher and a fresh temporary data folder per test. Never calls
/// MainViewModel.DisposeAsync: on Linux it runs gsettings to clear the GNOME proxy, which would touch the real desktop.
/// </summary>
public sealed class MainViewModelTests : IAsyncLifetime
{
    private readonly List<MainViewModel> _created = [];
    private readonly RecordingDialogs _dialogs = new();

    public Task InitializeAsync()
    {
        TestEnvironment.UseFreshDataFolder();
        TestEnvironment.AssertIsolated(new SettingsStore().Path);
        AppServices.Dialogs = _dialogs;
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var vm in _created)
            foreach (var connection in vm.Connections.ToArray())
                await connection.DisposeAsync();
        AppServices.Dialogs = new NullDialogService();
        TestEnvironment.UseFreshDataFolder();
    }

    private async Task<MainViewModel> CreateAsync()
    {
        TestEnvironment.AssertIsolated(new SettingsStore().Path);
        var vm = new MainViewModel();
        _created.Add(vm);
        TestEnvironment.AssertIsolated(vm.SettingsPath);
        await vm.InitializeAsync();
        return vm;
    }

    private static Task<AppSettings> SavedAsync() => new SettingsStore().LoadAsync();

    private static async Task<ConnectionViewModel> AddAsync(MainViewModel vm, string name, string server = "http://203.0.113.5:6889", string stun = "Auto")
    {
        if (!vm.IsEditorOpen) await vm.ToggleEditorCommand.ExecuteAsync(null);
        vm.ProfileName = name;
        vm.SelectedTransport = "Reliable";
        vm.ServerAddress = server;
        vm.StunServer = stun;
        await vm.AddConnectionCommand.ExecuteAsync(null);
        return vm.Connections.Single(c => c.Name == name);
    }

    [Fact]
    public async Task Fresh_start_has_no_profiles_and_default_draft()
    {
        var vm = await CreateAsync();
        Assert.Empty(vm.Connections);
        Assert.False(vm.HasConnections);
        Assert.Equal("Create a connection profile to begin.", vm.StatusMessage);
        Assert.Equal("Auto", vm.StunServer);
        Assert.Equal(new AppSettings().ServerAddress, vm.ServerAddress);
        Assert.True(vm.IsEditorOpen);
        Assert.True(vm.IsSimpleMode);
        Assert.NotEmpty(vm.ServerOptions);
        Assert.NotEmpty(vm.StunOptions);
        Assert.False(File.Exists(vm.SettingsPath));
    }

    [Fact]
    public async Task Adding_a_profile_normalizes_and_persists_it()
    {
        var vm = await CreateAsync();
        var connection = await AddAsync(vm, "Alpha");

        Assert.Same(connection, Assert.Single(vm.Connections));
        Assert.Same(connection, vm.SelectedConnection);
        Assert.Equal("http://203.0.113.5:6889/", connection.Profile.ServerAddress);
        Assert.False(vm.IsEditorOpen);
        Assert.False(vm.IsEditing);
        Assert.False(connection.IsConnected);

        var saved = await SavedAsync();
        var profile = Assert.Single(saved.SavedProfiles);
        Assert.Equal("Alpha", profile.Name);
        Assert.Equal("http://203.0.113.5:6889/", profile.ServerAddress);
        Assert.False(saved.IsEditorOpen);
        Assert.True(Guid.TryParseExact(profile.BrowserProfileId, "N", out _));
    }

    [Fact]
    public async Task Invalid_draft_is_reported_and_not_added()
    {
        var vm = await CreateAsync();
        vm.ProfileName = "Broken";
        vm.SelectedTransport = "Reliable";
        vm.ServerAddress = "ftp://nope";
        await vm.AddConnectionCommand.ExecuteAsync(null);

        Assert.Empty(vm.Connections);
        var error = Assert.Single(_dialogs.Errors);
        Assert.Equal("Connection not saved", error.Title);
        Assert.False(File.Exists(vm.SettingsPath));
    }

    [Fact]
    public async Task Editing_only_name_and_startup_keeps_the_connection_object()
    {
        var vm = await CreateAsync();
        var connection = await AddAsync(vm, "Alpha");
        var browserId = connection.Profile.BrowserProfileId;
        var socks = connection.SocksPort;

        await vm.EditConnectionCommand.ExecuteAsync(connection);
        Assert.True(vm.IsEditing);
        Assert.True(vm.IsEditorOpen);
        Assert.Equal("Alpha", vm.ProfileName);
        Assert.Equal("Edit Alpha", vm.EditorHeader);

        vm.ProfileName = "Beta";
        vm.AutoConnectProfile = true;
        await vm.AddConnectionCommand.ExecuteAsync(null);

        Assert.Same(connection, Assert.Single(vm.Connections));
        Assert.Equal("Beta", connection.Name);
        Assert.Equal("Beta", connection.Profile.Name);
        Assert.True(connection.Profile.AutoConnectAtLaunch);
        Assert.Equal(socks, connection.SocksPort);
        Assert.Equal(browserId, connection.Profile.BrowserProfileId);
        Assert.False(vm.IsEditing);
        Assert.Contains("without interrupting", vm.StatusMessage);

        var profile = Assert.Single((await SavedAsync()).SavedProfiles);
        Assert.Equal("Beta", profile.Name);
        Assert.True(profile.AutoConnectAtLaunch);
    }

    [Fact]
    public async Task Changing_a_connection_setting_replaces_the_connection_in_place()
    {
        var vm = await CreateAsync();
        var first = await AddAsync(vm, "First");
        var second = await AddAsync(vm, "Second");
        var browserId = second.Profile.BrowserProfileId;

        await vm.EditConnectionCommand.ExecuteAsync(second);
        vm.ServerAddress = "http://198.51.100.9:6889/";
        await vm.AddConnectionCommand.ExecuteAsync(null);

        Assert.Equal(2, vm.Connections.Count);
        Assert.Same(first, vm.Connections[0]);
        var replacement = vm.Connections[1];
        Assert.NotSame(second, replacement);
        Assert.DoesNotContain(second, vm.Connections);
        Assert.Equal("http://198.51.100.9:6889/", replacement.Profile.ServerAddress);
        Assert.Equal(browserId, replacement.Profile.BrowserProfileId);
        Assert.Same(replacement, vm.SelectedConnection);
        Assert.StartsWith("Saved connection changes", vm.StatusMessage);

        var saved = await SavedAsync();
        Assert.Equal(["First", "Second"], saved.SavedProfiles.Select(p => p.Name));
        Assert.Equal("http://198.51.100.9:6889/", saved.SavedProfiles[1].ServerAddress);
    }

    [Fact]
    public async Task Delete_requires_confirmation()
    {
        var vm = await CreateAsync();
        var connection = await AddAsync(vm, "Doomed");

        // Desktop default: the frontend installs a real prompt; without one nothing is confirmed.
        await vm.RemoveConnectionCommand.ExecuteAsync(connection);
        Assert.Single(vm.Connections);

        var prompts = new List<string>();
        vm.ConfirmAsync = (title, _, accept) => { prompts.Add($"{title}|{accept}"); return Task.FromResult(false); };
        await vm.RemoveConnectionCommand.ExecuteAsync(connection);
        Assert.Single(vm.Connections);
        Assert.Equal(["Delete connection?|Delete"], prompts);

        vm.ConfirmAsync = (_, _, _) => Task.FromResult(true);
        await vm.RemoveConnectionCommand.ExecuteAsync(connection);
        Assert.Empty(vm.Connections);
        Assert.Null(vm.SelectedConnection);
        Assert.Equal("Removed Doomed.", vm.StatusMessage);
        Assert.Empty((await SavedAsync()).SavedProfiles);
    }

    [Fact]
    public async Task Collapsing_the_editor_while_editing_asks_to_discard()
    {
        var vm = await CreateAsync();
        var connection = await AddAsync(vm, "Alpha");
        await vm.EditConnectionCommand.ExecuteAsync(connection);
        vm.ProfileName = "Unsaved";

        vm.ConfirmAsync = (_, _, _) => Task.FromResult(false);
        await vm.ToggleEditorCommand.ExecuteAsync(null);
        Assert.True(vm.IsEditorOpen);
        Assert.True(vm.IsEditing);

        vm.ConfirmAsync = (_, _, _) => Task.FromResult(true);
        await vm.ToggleEditorCommand.ExecuteAsync(null);
        Assert.False(vm.IsEditorOpen);
        Assert.False(vm.IsEditing);
        Assert.Equal("Connection", vm.ProfileName);
        Assert.Equal("Alpha", connection.Name);
        Assert.False((await SavedAsync()).IsEditorOpen);
    }

    [Fact]
    public async Task Cancel_collapses_the_editor_and_open_state_is_remembered()
    {
        var vm = await CreateAsync();
        var connection = await AddAsync(vm, "Alpha");
        await vm.EditConnectionCommand.ExecuteAsync(connection);
        Assert.True((await SavedAsync()).IsEditorOpen);

        await vm.CancelEditCommand.ExecuteAsync(null);
        Assert.False(vm.IsEditorOpen);
        Assert.False(vm.IsEditing);
        Assert.Equal("Edit cancelled.", vm.StatusMessage);
        Assert.False((await SavedAsync()).IsEditorOpen);

        await vm.ToggleEditorCommand.ExecuteAsync(null);
        Assert.True(vm.IsEditorOpen);
        Assert.True((await SavedAsync()).IsEditorOpen);

        var reopened = await CreateAsync();
        Assert.True(reopened.IsEditorOpen);
        Assert.Equal("Alpha", Assert.Single(reopened.Connections).Name);
    }

    [Fact]
    public async Task Selected_stun_becomes_the_default_and_survives_editing_a_profile()
    {
        var vm = await CreateAsync();
        var connection = await AddAsync(vm, "UsesAuto", stun: "Auto");
        var chosen = vm.StunOptions.First(StunProbeService.IsCandidate);

        vm.SelectedStunOption = chosen;
        Assert.Equal(chosen, vm.StunServer);

        // Editing a profile shows that profile's STUN; cancelling must restore the chosen default, not Auto.
        await vm.EditConnectionCommand.ExecuteAsync(connection);
        Assert.Equal("Auto", vm.StunServer);
        await vm.CancelEditCommand.ExecuteAsync(null);
        Assert.Equal(chosen, vm.StunServer);
        Assert.Equal(chosen, vm.SelectedStunOption);
        await vm.ToggleEditorCommand.ExecuteAsync(null);
        Assert.Equal(chosen, vm.StunServer);

        // A new profile picks the default up.
        var next = await AddAsync(vm, "UsesDefault", stun: vm.StunServer);
        Assert.Equal(chosen, next.Profile.StunServer);
        Assert.Equal("Auto", connection.Profile.StunServer);

        Assert.Equal(chosen, (await SavedAsync()).StunServer);
        var reopened = await CreateAsync();
        Assert.Equal(chosen, reopened.StunServer);
        Assert.Equal(chosen, reopened.SelectedStunOption);
    }

    [Fact]
    public async Task Selected_server_becomes_the_default_only_when_not_editing()
    {
        var vm = await CreateAsync();
        var connection = await AddAsync(vm, "Alpha", server: "http://203.0.113.5:6889");
        var options = vm.ServerOptions.Where(o => o.StartsWith("http", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        Assert.Equal(2, options.Length);

        await vm.ToggleEditorCommand.ExecuteAsync(null);
        vm.SelectedServerOption = options[0];
        Assert.Equal(options[0], vm.ServerAddress);

        await vm.EditConnectionCommand.ExecuteAsync(connection);
        vm.SelectedServerOption = options[1];
        Assert.Equal(options[1], vm.ServerAddress);
        await vm.CancelEditCommand.ExecuteAsync(null);

        // The selection made while editing belonged to the profile draft, not to the defaults.
        Assert.Equal(options[0].TrimEnd('/') + "/", vm.ServerAddress.TrimEnd('/') + "/");
        Assert.Equal("http://203.0.113.5:6889/", connection.Profile.ServerAddress);
        Assert.Equal(options[0].TrimEnd('/') + "/", (await SavedAsync()).ServerAddress);
    }

    [Fact]
    public async Task Stun_test_selects_and_persists_the_fastest_server()
    {
        using var slow = new FakeStunServer(delayMs: 300);
        using var fast = new FakeStunServer(delayMs: 0);
        var vm = await CreateAsync();
        vm.StunOptions.Clear();
        vm.StunOptions.Add("Auto");
        vm.StunOptions.Add(slow.Address);
        vm.StunOptions.Add(fast.Address);
        vm.StunTestTimeoutMs = 3000;

        await vm.StartStunTestsCommand.ExecuteAsync(null);

        Assert.False(vm.IsTestingStun);
        Assert.Equal(2, vm.StunResults.Count);
        Assert.All(vm.StunResults, r =>
        {
            Assert.True(r.Success);
            Assert.Equal("Succeeded", r.Status);
            Assert.Equal("OpenInternet", r.NatType);
        });
        Assert.Equal(fast.Address, vm.StunServer);
        Assert.Equal(fast.Address, vm.SelectedStunOption);
        Assert.StartsWith("Fastest result: " + fast.Address, vm.StunTestSummary);
        Assert.Empty(_dialogs.Errors);
        Assert.Equal(fast.Address, (await SavedAsync()).StunServer);

        // Reopening the editor keeps the selection instead of resetting it to Auto.
        await vm.ToggleEditorCommand.ExecuteAsync(null);
        await vm.ToggleEditorCommand.ExecuteAsync(null);
        Assert.Equal(fast.Address, vm.StunServer);

        var reopened = await CreateAsync();
        Assert.Equal(fast.Address, reopened.StunServer);
    }

    [Fact]
    public async Task Stopping_a_stun_test_keeps_the_fastest_completed_result()
    {
        using var hanging = new FakeStunServer(delayMs: 20_000);
        using var fast = new FakeStunServer(delayMs: 0);
        var vm = await CreateAsync();
        vm.StunOptions.Clear();
        vm.StunOptions.Add(hanging.Address);
        vm.StunOptions.Add(fast.Address);
        vm.StunTestTimeoutMs = 10_000;

        var run = vm.StartStunTestsCommand.ExecuteAsync(null);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!vm.StunResults.Any(r => r.Server == fast.Address && r.Success == true) && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.True(vm.IsTestingStun);
        Assert.True(vm.StopStunTestsCommand.CanExecute(null));

        await vm.StopStunTestsCommand.ExecuteAsync(null);
        await run;

        Assert.False(vm.IsTestingStun);
        var cancelled = vm.StunResults.Single(r => r.Server == hanging.Address);
        Assert.Equal("Cancelled", cancelled.Status);
        Assert.Null(cancelled.Success);
        Assert.Equal(fast.Address, vm.StunServer);
        Assert.StartsWith("Testing stopped · fastest completed result: " + fast.Address, vm.StunTestSummary);
        Assert.Equal(fast.Address, (await SavedAsync()).StunServer);
    }

    [Fact]
    public async Task Stun_test_with_no_responders_reports_and_keeps_the_previous_choice()
    {
        // A bound socket that never answers: every probe times out.
        using var silent = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        var address = "127.0.0.1:" + ((System.Net.IPEndPoint)silent.Client.LocalEndPoint!).Port;
        var vm = await CreateAsync();
        var before = vm.StunServer;
        vm.StunOptions.Clear();
        vm.StunOptions.Add(address);
        vm.StunTestTimeoutMs = 250;

        await vm.StartStunTestsCommand.ExecuteAsync(null);

        Assert.Equal(before, vm.StunServer);
        Assert.Equal("No server responded.", vm.StunTestSummary);
        Assert.Equal("No STUN server responded", Assert.Single(_dialogs.Errors).Title);
    }

    [Fact]
    public async Task Metadata_only_edit_does_not_dispose_a_connection_object()
    {
        // Guards the "edit name without disconnecting" rule from the other side: the original object keeps working
        // (its commands still respond) after a metadata-only save.
        var vm = await CreateAsync();
        var connection = await AddAsync(vm, "Alpha");
        await vm.EditConnectionCommand.ExecuteAsync(connection);
        vm.ProfileName = "Alpha renamed";
        await vm.AddConnectionCommand.ExecuteAsync(null);

        Assert.Same(connection, vm.Connections[0]);
        Assert.True(connection.ConnectCommand.CanExecute(null));
        Assert.False(connection.DisconnectCommand.CanExecute(null));
    }

    [Fact]
    public async Task An_error_whose_dialog_cannot_open_still_reaches_the_status_bar()
    {
        var vm = await CreateAsync();
        AppServices.Dialogs = new RecordingDialogs { FailToShow = true };
        await vm.ShowErrorAsync("VPN tunnel could not start", "pkexec is not installed.");
        Assert.Equal("VPN tunnel could not start: pkexec is not installed.", vm.StatusMessage);
    }

    private sealed class RecordingDialogs : IDialogService
    {
        public List<(string Title, string What)> Errors { get; } = [];
        public bool FailToShow { get; init; }
        public bool IsDialogOpen => false;
        public Task<bool> ShowAsync(string title, string message, string acceptText, string? cancelText) => Task.FromResult(false);
        public Task ShowErrorAsync(string title, string whatHappened, string? hint, string? technicalDetail)
        {
            if (FailToShow) throw new InvalidOperationException("no dialog host");
            lock (Errors) Errors.Add((title, whatHappened));
            return Task.CompletedTask;
        }
    }
}
