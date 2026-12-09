using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Moz_Avalonia.Models;
using Moz_Avalonia.Services;

namespace Moz_Avalonia.ViewModels;

/// <summary>
/// The "Browser sessions" popup: named isolated browser profiles that keep their data between launches and are
/// independent of the connection that opens them. Also lists profile folders left by older builds (one per connection
/// profile) so they can be kept or deleted.
/// </summary>
public sealed partial class BrowserSessionsViewModel : ViewModelBase
{
    private readonly Func<AppSettings> _settings;
    private readonly Func<Task> _save;
    private readonly Func<ConnectionViewModel?, BrowserSession, Task> _launch;

    public BrowserSessionsViewModel(Func<AppSettings> settings, Func<Task> save,
        ObservableCollection<BrowserInfo> browsers, Func<ConnectionViewModel?, BrowserSession, Task> launch)
    {
        _settings = settings;
        _save = save;
        Browsers = browsers;
        _launch = launch;
    }

    public ObservableCollection<BrowserInfo> Browsers { get; }
    public ObservableCollection<BrowserSessionItemViewModel> Sessions { get; } = [];
    public ObservableCollection<LegacyBrowserDataItemViewModel> LegacyItems { get; } = [];

    /// <summary>Raised when the popup should close (a session was opened).</summary>
    public event Action? CloseRequested;

    [ObservableProperty] private ConnectionViewModel? _target;
    [ObservableProperty] private string _targetText = string.Empty;
    [ObservableProperty] private bool _hasLegacy;
    [ObservableProperty] private string _legacySummary = string.Empty;
    [ObservableProperty] private bool _isConfirmingDeleteAllLegacy;

    /// <summary>Creates the "Default" session on first use, reusing the simple view's existing browser data.</summary>
    public void EnsureInitialized()
    {
        var settings = _settings();
        if (settings.BrowserSessionsInitialized) return;
        settings.BrowserSessionsInitialized = true;
        if (settings.BrowserSessions.Count == 0)
        {
            var browser = DefaultBrowser();
            settings.BrowserSessions.Add(new BrowserSession
            {
                Id = EasyModeViewModel.EasyBrowserProfileId,
                Name = "Default",
                BrowserExecutable = browser?.Executable ?? string.Empty,
                BrowserName = browser?.Name ?? string.Empty
            });
        }
        _ = _save();
    }

    public BrowserSession? LastUsedSession()
    {
        EnsureInitialized();
        var settings = _settings();
        return settings.BrowserSessions.FirstOrDefault(s => s.Id == settings.LastBrowserSessionId)
            ?? settings.BrowserSessions.FirstOrDefault();
    }

    /// <summary>Called when the popup opens for a connection.</summary>
    public void Open(ConnectionViewModel? connection)
    {
        EnsureInitialized();
        Target = connection;
        IsConfirmingDeleteAllLegacy = false;
        Reload();
    }

    // The window can stay open while the connection goes up or down, so keep the hint current.
    partial void OnTargetChanged(ConnectionViewModel? oldValue, ConnectionViewModel? newValue)
    {
        if (oldValue is not null) oldValue.PropertyChanged -= OnTargetPropertyChanged;
        if (newValue is not null) newValue.PropertyChanged += OnTargetPropertyChanged;
        UpdateTargetText();
    }

    private void OnTargetPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConnectionViewModel.IsConnected))
            Dispatcher.UIThread.Post(UpdateTargetText);
    }

    private void UpdateTargetText() => TargetText = Target is { IsConnected: true } connection
        ? $"Opens through {connection.NotificationName ?? connection.Name} (HTTP proxy port {connection.HttpPort})"
        : "Connect first to open a session.";

    /// <summary>Called when the window closes: unfinished edits are dropped.</summary>
    public void OnClosed()
    {
        foreach (var item in Sessions)
        {
            if (item.IsRenaming) item.CommitRename();
            item.IsEditing = false;
            item.IsConfirmingDelete = false;
        }
        foreach (var item in LegacyItems) item.IsConfirmingDelete = false;
        IsConfirmingDeleteAllLegacy = false;
        Target = null;
    }

    private void Reload()
    {
        var settings = _settings();
        Sessions.Clear();
        foreach (var session in settings.BrowserSessions)
            Sessions.Add(new BrowserSessionItemViewModel(this, session));

        LegacyItems.Clear();
        var known = settings.BrowserSessions.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var (id, lastWrite) in DesktopIntegrationService.ListBrowserProfileFolders()
                     .Where(f => !known.Contains(f.Id)).OrderByDescending(f => f.LastWriteUtc))
        {
            var owner = settings.SavedProfiles.FirstOrDefault(p => p.BrowserProfileId == id)?.Name;
            LegacyItems.Add(new LegacyBrowserDataItemViewModel(this, id, owner, lastWrite));
        }
        HasLegacy = LegacyItems.Count > 0;
        UpdateLegacySummary();
        _ = RefreshStateAsync();
    }

    /// <summary>Running state and folder sizes; sizes can take a while for large profiles, so they load in the background.</summary>
    private async Task RefreshStateAsync()
    {
        var sessions = Sessions.ToArray();
        var legacy = LegacyItems.ToArray();
        foreach (var item in sessions) item.UpdateRunning();
        foreach (var item in legacy) item.UpdateRunning();

        var sizes = await Task.Run(() => (
            Sessions: sessions.Select(s => DesktopIntegrationService.GetBrowserProfileSize(s.Session.Id)).ToArray(),
            Legacy: legacy.Select(l => DesktopIntegrationService.GetBrowserProfileSize(l.Id)).ToArray()));

        Dispatcher.UIThread.Post(() =>
        {
            for (int i = 0; i < sessions.Length; i++) sessions[i].SizeBytes = sizes.Sessions[i];
            for (int i = 0; i < legacy.Length; i++) legacy[i].SizeBytes = sizes.Legacy[i];
            UpdateLegacySummary();
        });
    }

    internal void UpdateLegacySummary()
    {
        long total = LegacyItems.Sum(l => Math.Max(0, l.SizeBytes));
        bool measured = LegacyItems.All(l => l.SizeBytes >= 0);
        LegacySummary = LegacyItems.Count == 0
            ? string.Empty
            : $"{LegacyItems.Count} folder{(LegacyItems.Count == 1 ? "" : "s")}" + (measured ? $", {FormatSize(total)}" : ", measuring…");
    }

    internal BrowserInfo? DefaultBrowser()
    {
        var settings = _settings();
        return Browsers.FirstOrDefault(b => b.Executable == settings.PreferredBrowser) ?? Browsers.FirstOrDefault();
    }

    internal BrowserInfo? FindBrowser(BrowserSession session) =>
        Browsers.FirstOrDefault(b => b.Executable == session.BrowserExecutable);

    [RelayCommand]
    private void AddSession()
    {
        var settings = _settings();
        int n = settings.BrowserSessions.Count + 1;
        while (settings.BrowserSessions.Any(s => string.Equals(s.Name, $"Profile {n}", StringComparison.OrdinalIgnoreCase))) n++;
        var browser = DefaultBrowser();
        var session = new BrowserSession
        {
            Name = $"Profile {n}",
            BrowserExecutable = browser?.Executable ?? string.Empty,
            BrowserName = browser?.Name ?? string.Empty
        };
        settings.BrowserSessions.Add(session);
        var item = new BrowserSessionItemViewModel(this, session);
        foreach (var other in Sessions) other.IsEditing = false;
        Sessions.Add(item);
        item.BeginEdit();
        _ = _save();
    }

    [RelayCommand]
    private void RequestDeleteAllLegacy() => IsConfirmingDeleteAllLegacy = true;

    [RelayCommand]
    private void CancelDeleteAllLegacy() => IsConfirmingDeleteAllLegacy = false;

    [RelayCommand]
    private void ConfirmDeleteAllLegacy()
    {
        IsConfirmingDeleteAllLegacy = false;
        foreach (var item in LegacyItems.ToArray()) item.Delete();
    }

    internal async Task OpenAsync(BrowserSessionItemViewModel item)
    {
        // Closing the window clears Target (OnClosed), so take the connection first.
        var connection = Target;
        CloseRequested?.Invoke();
        await _launch(connection, item.Session);
    }

    internal void Persist() => _ = _save();

    internal void Remove(BrowserSessionItemViewModel item)
    {
        _settings().BrowserSessions.Remove(item.Session);
        Sessions.Remove(item);
        if (_settings().LastBrowserSessionId == item.Session.Id) _settings().LastBrowserSessionId = null;
        _ = _save();
    }

    internal void RemoveLegacy(LegacyBrowserDataItemViewModel item)
    {
        LegacyItems.Remove(item);
        HasLegacy = LegacyItems.Count > 0;
        UpdateLegacySummary();
    }

    /// <summary>Turns an old per-connection folder into a named session, keeping its data.</summary>
    internal void Adopt(LegacyBrowserDataItemViewModel item)
    {
        var settings = _settings();
        var browser = DefaultBrowser();
        var session = new BrowserSession
        {
            Id = item.Id,
            Name = item.Owner ?? $"Recovered {settings.BrowserSessions.Count + 1}",
            BrowserExecutable = browser?.Executable ?? string.Empty,
            BrowserName = browser?.Name ?? string.Empty
        };
        settings.BrowserSessions.Add(session);
        var sessionItem = new BrowserSessionItemViewModel(this, session) { SizeBytes = item.SizeBytes };
        sessionItem.UpdateRunning();
        Sessions.Add(sessionItem);
        RemoveLegacy(item);
        _ = _save();
    }

    internal static string FormatSize(long bytes) => bytes switch
    {
        < 0 => "…",
        < 1024 * 1024 => $"{bytes / 1024.0:0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB"
    };
}

public sealed partial class BrowserSessionItemViewModel : ViewModelBase
{
    private readonly BrowserSessionsViewModel _owner;

    public BrowserSessionItemViewModel(BrowserSessionsViewModel owner, BrowserSession session)
    {
        _owner = owner;
        Session = session;
        _name = session.Name;
    }

    public BrowserSession Session { get; }
    public ObservableCollection<BrowserInfo> Browsers => _owner.Browsers;

    [ObservableProperty] private string _name;
    [ObservableProperty] private bool _isRenaming;
    [ObservableProperty] private string _renameText = string.Empty;
    [ObservableProperty] private bool _isEditing;
    [ObservableProperty] private string _editName = string.Empty;
    [ObservableProperty] private BrowserInfo? _editBrowser;
    [ObservableProperty] private bool _isConfirmingDelete;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private long _sizeBytes = -1;
    [ObservableProperty] private string _deleteError = string.Empty;

    public bool BrowserMissing => _owner.FindBrowser(Session) is null;

    public string Subtitle
    {
        get
        {
            var browser = string.IsNullOrWhiteSpace(Session.BrowserName) ? "No browser chosen" : Session.BrowserName;
            if (BrowserMissing && !string.IsNullOrWhiteSpace(Session.BrowserExecutable)) browser += " (not installed)";
            var parts = new System.Collections.Generic.List<string> { browser };
            if (SizeBytes > 0) parts.Add(BrowserSessionsViewModel.FormatSize(SizeBytes));
            else if (SizeBytes == 0) parts.Add("empty");
            if (IsRunning) parts.Add("open");
            return string.Join(" · ", parts);
        }
    }

    public string DeletePrompt => SizeBytes > 0
        ? $"Delete \"{Name}\" and its {BrowserSessionsViewModel.FormatSize(SizeBytes)} of browsing data (logins, history, cookies)?"
        : $"Delete \"{Name}\"?";

    /// <summary>Chromium profiles do not reliably open in another browser or an older version.</summary>
    public bool ShowBrowserChangeWarning => IsEditing && SizeBytes != 0 && EditBrowser is not null &&
        !string.IsNullOrEmpty(Session.BrowserExecutable) && EditBrowser.Executable != Session.BrowserExecutable;

    partial void OnSizeBytesChanged(long value)
    {
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(DeletePrompt));
        OnPropertyChanged(nameof(ShowBrowserChangeWarning));
    }

    partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(Subtitle));
    partial void OnEditBrowserChanged(BrowserInfo? value) => OnPropertyChanged(nameof(ShowBrowserChangeWarning));
    partial void OnIsEditingChanged(bool value) => OnPropertyChanged(nameof(ShowBrowserChangeWarning));
    partial void OnNameChanged(string value) => OnPropertyChanged(nameof(DeletePrompt));

    internal void UpdateRunning() => IsRunning = DesktopIntegrationService.IsBrowserProfileInUse(Session.Id, out _);

    [RelayCommand]
    private Task Open() => _owner.OpenAsync(this);

    public void BeginRename()
    {
        IsEditing = false;
        IsConfirmingDelete = false;
        RenameText = Name;
        IsRenaming = true;
    }

    public void CommitRename()
    {
        if (!IsRenaming) return;
        IsRenaming = false;
        var text = RenameText.Trim();
        if (text.Length == 0 || text == Name) return;
        Name = Session.Name = text;
        _owner.Persist();
    }

    public void CancelRename() => IsRenaming = false;

    [RelayCommand]
    public void BeginEdit()
    {
        IsRenaming = false;
        IsConfirmingDelete = false;
        EditName = Name;
        EditBrowser = _owner.FindBrowser(Session) ?? _owner.DefaultBrowser();
        IsEditing = true;
    }

    [RelayCommand]
    private void SaveEdit()
    {
        var text = EditName.Trim();
        if (text.Length > 0) Name = Session.Name = text;
        if (EditBrowser is not null)
        {
            Session.BrowserExecutable = EditBrowser.Executable;
            Session.BrowserName = EditBrowser.Name;
        }
        IsEditing = false;
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(BrowserMissing));
        _owner.Persist();
    }

    [RelayCommand]
    private void CancelEdit() => IsEditing = false;

    [RelayCommand]
    private void RequestDelete()
    {
        IsEditing = false;
        IsRenaming = false;
        DeleteError = string.Empty;
        UpdateRunning();
        IsConfirmingDelete = true;
    }

    [RelayCommand]
    private void CancelDelete() => IsConfirmingDelete = false;

    [RelayCommand]
    private void ConfirmDelete()
    {
        try
        {
            DesktopIntegrationService.DeleteBrowserProfile(Session.Id);
        }
        catch (Exception ex)
        {
            UpdateRunning();
            DeleteError = IsRunning
                ? "Close this browser session first, then delete it."
                : $"Could not delete its data: {ex.Message}";
            return;
        }
        _owner.Remove(this);
    }
}

public sealed partial class LegacyBrowserDataItemViewModel : ViewModelBase
{
    private readonly BrowserSessionsViewModel _owner;

    public LegacyBrowserDataItemViewModel(BrowserSessionsViewModel owner, string id, string? ownerProfileName, DateTime lastWriteUtc)
    {
        _owner = owner;
        Id = id;
        Owner = ownerProfileName;
        LastWriteUtc = lastWriteUtc;
    }

    public string Id { get; }
    public string? Owner { get; }
    public DateTime LastWriteUtc { get; }

    [ObservableProperty] private long _sizeBytes = -1;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isConfirmingDelete;
    [ObservableProperty] private string _error = string.Empty;

    public string Title => Owner is null ? "Old browser data" : $"Old data from \"{Owner}\"";

    public string Detail => $"{BrowserSessionsViewModel.FormatSize(SizeBytes)} · last used {LastWriteUtc.ToLocalTime():yyyy-MM-dd}"
        + (IsRunning ? " · open" : string.Empty);

    partial void OnSizeBytesChanged(long value) => OnPropertyChanged(nameof(Detail));
    partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(Detail));

    internal void UpdateRunning() => IsRunning = DesktopIntegrationService.IsBrowserProfileInUse(Id, out _);

    [RelayCommand]
    private void Keep() => _owner.Adopt(this);

    [RelayCommand]
    private void RequestDelete()
    {
        Error = string.Empty;
        IsConfirmingDelete = true;
    }

    [RelayCommand]
    private void CancelDelete() => IsConfirmingDelete = false;

    [RelayCommand]
    public void Delete()
    {
        IsConfirmingDelete = false;
        try
        {
            DesktopIntegrationService.DeleteBrowserProfile(Id);
            _owner.RemoveLegacy(this);
        }
        catch (Exception ex)
        {
            UpdateRunning();
            Error = IsRunning ? "A browser still has this folder open. Close it first." : $"Could not delete: {ex.Message}";
        }
    }
}
