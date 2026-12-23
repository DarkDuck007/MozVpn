using Moz.App.Core.Hosting;
using Moz.App.Core.Models;
using Moz.App.Core.Services;
using Moz.App.Core.Services.Vpn;
using Moz.App.Core.ViewModels;

namespace Moz.App.Core.Tests;

public sealed class HostingTests : IDisposable
{
    public HostingTests() => TestEnvironment.UseFreshDataFolder();

    public void Dispose()
    {
        TestEnvironment.UseFreshDataFolder();
        UiDispatcher.Current = InlineDispatcher;
    }

    // The default dispatcher as installed by the library (no frontend in tests).
    private static readonly IUiDispatcher InlineDispatcher = UiDispatcher.Current;

    [Fact]
    public void AppIdentity_defaults_are_the_MozVpn_brand()
    {
        Assert.Equal("MozVpn", TestEnvironment.DefaultDataFolderName);
        Assert.Equal("MozVPN", TestEnvironment.DefaultDisplayName);
        Assert.Equal("DarkDuck007/MozVpn", TestEnvironment.DefaultUpdateRepository);
        Assert.Equal("MozVpnApp", TestEnvironment.DefaultUserAgent);
        Assert.Null(TestEnvironment.DefaultBrandResources);
        Assert.NotNull(AppIdentity.Version);
    }

    [Fact]
    public void Settings_path_is_isolated_from_the_real_one()
    {
        var path = new SettingsStore().Path;
        TestEnvironment.AssertIsolated(path);
        Assert.Equal("avalonia-settings.json", Path.GetFileName(path));
    }

    [Fact]
    public void DataFolderName_moves_settings_bin_run_and_browser_profiles()
    {
        AppIdentity.DataFolderName = "OtherBrandTestFolder";
        var root = Path.Combine(TestEnvironment.DataHome, "OtherBrandTestFolder");

        Assert.Equal(Path.Combine(root, "avalonia-settings.json"), new SettingsStore().Path);
        Assert.Equal(Path.Combine(root, "bin"), BinaryExtractorService.GetBinDirectory());
        Assert.Equal(Path.Combine(root, "run"), BinaryExtractorService.GetRunDirectory());
        Assert.Equal(Path.Combine(root, "browser-profiles"), DesktopIntegrationService.BrowserProfileRoot);
        const string id = "0123456789abcdef0123456789abcdef";
        Assert.Equal(Path.Combine(root, "browser-profiles", id), DesktopIntegrationService.GetBrowserProfilePath(id));
        Assert.True(Directory.Exists(Path.Combine(root, "bin")));
        Assert.True(Directory.Exists(Path.Combine(root, "run")));

        AppIdentity.DataFolderName = "AnotherFolder";
        Assert.Equal(Path.Combine(TestEnvironment.DataHome, "AnotherFolder", "avalonia-settings.json"), new SettingsStore().Path);
        Assert.Equal(Path.Combine(TestEnvironment.DataHome, "AnotherFolder", "browser-profiles"), DesktopIntegrationService.BrowserProfileRoot);
    }

    [Fact]
    public async Task Settings_saved_under_one_DataFolderName_are_not_seen_under_another()
    {
        AppIdentity.DataFolderName = "FolderA";
        await new SettingsStore().SaveAsync(new AppSettings { ServerAddress = "http://a.example/" });
        Assert.Equal("http://a.example/", (await new SettingsStore().LoadAsync()).ServerAddress);

        AppIdentity.DataFolderName = "FolderB";
        Assert.Equal(new AppSettings().ServerAddress, (await new SettingsStore().LoadAsync()).ServerAddress);
    }

    [Fact]
    public async Task UiDispatcher_default_runs_work_inline()
    {
        Assert.True(UiDispatcher.CheckAccess());

        int thread = Environment.CurrentManagedThreadId;
        int ran = 0;
        UiDispatcher.Post(() => { ran++; Assert.Equal(thread, Environment.CurrentManagedThreadId); });
        UiDispatcher.Post(() => ran++, background: true);
        Assert.Equal(2, ran);

        var actionTask = UiDispatcher.InvokeAsync(() => { ran++; });
        Assert.True(actionTask.IsCompletedSuccessfully);
        Assert.Equal(3, ran);

        var valueTask = UiDispatcher.InvokeAsync(() => 42);
        Assert.True(valueTask.IsCompletedSuccessfully);
        Assert.Equal(42, await valueTask);

        bool started = false;
        var asyncTask = UiDispatcher.InvokeAsync(async () => { started = true; await Task.Yield(); ran++; });
        Assert.True(started);
        await asyncTask;
        Assert.Equal(4, ran);
    }

    [Fact]
    public async Task UiDispatcher_forwards_to_an_installed_dispatcher()
    {
        var recorder = new RecordingDispatcher();
        UiDispatcher.Current = recorder;

        UiDispatcher.Post(() => { }, background: true);
        await UiDispatcher.InvokeAsync(() => { });
        Assert.Equal(7, await UiDispatcher.InvokeAsync(() => 7));
        Assert.False(UiDispatcher.CheckAccess());
        Assert.Equal(["post:True", "invoke", "invoke<T>", "check"], recorder.Calls);
    }

    [Fact]
    public async Task NullDialogService_accepts_nothing_and_shows_nothing()
    {
        var dialogs = new NullDialogService();
        Assert.False(dialogs.IsDialogOpen);
        Assert.False(await dialogs.ShowAsync("t", "m", "OK", "Cancel"));
        Assert.False(await dialogs.ShowAsync("t", "m", "OK", null));
        var error = dialogs.ShowErrorAsync("t", "what", "hint", "detail");
        Assert.True(error.IsCompletedSuccessfully);
        Assert.False(dialogs.IsDialogOpen);
    }

    [Fact]
    public async Task AppServices_defaults_need_no_frontend()
    {
        Assert.IsType<NullDialogService>(AppServices.Dialogs);
        Assert.False(await AppServices.SetClipboardTextAsync("text"));
    }

    [Fact]
    public async Task New_connection_starts_with_bad_status_and_unknown_latency()
    {
        var vm = new ConnectionViewModel(new ConnectionProfile { Name = "x" }, 0, () => Task.FromResult("Auto"),
            _ => Task.CompletedTask, () => true, (_, _) => { }, (43001, 43002));
        Assert.Equal(StatusTone.Bad, vm.StatusTone);
        Assert.Equal(LatencyTone.Unknown, vm.LatencyTone);
        Assert.False(vm.IsConnected);
        await vm.DisposeAsync();
    }

    private sealed class RecordingDispatcher : IUiDispatcher
    {
        public List<string> Calls { get; } = [];
        public bool CheckAccess() { Calls.Add("check"); return false; }
        public void Post(Action action, bool background = false) { Calls.Add("post:" + background); action(); }
        public Task InvokeAsync(Action action) { Calls.Add("invoke"); action(); return Task.CompletedTask; }
        public Task InvokeAsync(Func<Task> action) { Calls.Add("invoke-async"); return action(); }
        public Task<T> InvokeAsync<T>(Func<T> action) { Calls.Add("invoke<T>"); return Task.FromResult(action()); }
    }

    /// <summary>The log is one long text: a change for every line would copy up to 512 KB each time.</summary>
    [Fact]
    public async Task Log_lines_are_shown_together_and_none_is_lost()
    {
        bool visible = true;
        var vm = new ConnectionViewModel(new ConnectionProfile { Name = "x" }, 0, () => Task.FromResult("Auto"),
            _ => Task.CompletedTask, () => visible, (_, _) => { });
        int changes = 0;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.Log)) Interlocked.Increment(ref changes); };
        var append = typeof(ConnectionViewModel).GetMethod("AppendLog", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .CreateDelegate<Action<string>>(vm);

        Parallel.For(0, 1000, i => append($"line {i}."));
        for (int i = 0; i < 40 && !Enumerable.Range(0, 1000).All(n => vm.Log.Contains($"line {n}.")); i++) await Task.Delay(100);
        Assert.All(Enumerable.Range(0, 1000), n => Assert.Contains($"line {n}.", vm.Log));
        Assert.InRange(changes, 1, 4);

        visible = false;
        int before = changes;
        for (int i = 0; i < 5000; i++) append($"hidden {i}. {new string('x', 100)}");
        await Task.Delay(800);
        Assert.Equal(before, changes);
        visible = true;
        vm.ResumeUiUpdates();
        Assert.Contains("hidden 4999.", vm.Log);
        Assert.InRange(vm.Log.Length, 100_000, 256 * 1024);
        Assert.Equal(before + 1, changes);
        await vm.DisposeAsync();
    }
}
