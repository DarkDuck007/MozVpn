using Moz.App.Core.Hosting;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Moz.App.Core.Models;
using Moz.App.Core.Services;

namespace Moz.App.Core.ViewModels;

public partial class SplitAppItemViewModel : ViewModelBase
{
    public string DisplayName { get; }
    public string Identifier { get; }
    public string? ExecutablePath { get; }
    public bool IsRunning { get; }
    public bool IsSystemApp { get; }
    public string? FlatpakAppId { get; }

    public string Subtitle => string.IsNullOrWhiteSpace(ExecutablePath)
        ? Identifier
        : $"{Identifier} · {ExecutablePath}";

    [ObservableProperty] private bool isSelected;

    public SplitAppItemViewModel(
        string displayName,
        string identifier,
        string? executablePath,
        bool isSelected,
        bool isRunning = false,
        bool isSystemApp = false,
        string? flatpakAppId = null)
    {
        DisplayName = displayName;
        Identifier = identifier;
        ExecutablePath = executablePath;
        this.isSelected = isSelected;
        IsRunning = isRunning;
        IsSystemApp = isSystemApp;
        FlatpakAppId = flatpakAppId;
    }
}

public partial class SplitDictionaryItemViewModel : ViewModelBase
{
    public string Id { get; }
    public bool IsBuiltIn { get; }

    [ObservableProperty] private string name;
    [ObservableProperty] private bool enabled;
    [ObservableProperty] private string domainsText;
    [ObservableProperty] private string ipCidrsText;
    [ObservableProperty] private string validationSummary = string.Empty;

    public string EntryCountSummary
    {
        get
        {
            var d = SplitRuleParser.ParseDomains(SplitLines(DomainsText));
            var ip = SplitRuleParser.ParseIpCidrs(SplitLines(IpCidrsText));
            int domCount = d.Exact.Count + d.Suffix.Count + d.Keyword.Count;
            return $"{domCount} domains · {ip.ValidCidrs.Count} IPs";
        }
    }

    public SplitDictionaryItemViewModel(SplitRuleDictionary model)
    {
        Id = model.Id;
        IsBuiltIn = model.IsBuiltIn;
        name = model.Name;
        enabled = model.Enabled;
        domainsText = string.Join(Environment.NewLine, model.Domains);
        ipCidrsText = string.Join(Environment.NewLine, model.IpCidrs);
        UpdateValidation();
    }

    private int _validRuleCount;

    /// <summary>Raised when adding rules switched this dictionary on (it was off, so they would have been ignored).</summary>
    public event Action<SplitDictionaryItemViewModel>? AutoEnabled;

    partial void OnDomainsTextChanged(string value) => UpdateValidation(userEdit: true);
    partial void OnIpCidrsTextChanged(string value) => UpdateValidation(userEdit: true);
    partial void OnEnabledChanged(bool value) => UpdateValidation(userEdit: false);

    private void UpdateValidation(bool userEdit = false)
    {
        var d = SplitRuleParser.ParseDomains(SplitLines(DomainsText));
        var ip = SplitRuleParser.ParseIpCidrs(SplitLines(IpCidrsText));
        int domCount = d.Exact.Count + d.Suffix.Count + d.Keyword.Count;
        int invalidCount = d.Invalid.Count + ip.Invalid.Count;
        int validCount = domCount + ip.ValidCidrs.Count;

        // Rules typed into a dictionary that is switched off were silently ignored (e.g. a domain added to the
        // disabled built-in "Local & Intranet" list). Adding rules is a clear intent to use them: switch it on.
        if (userEdit && !Enabled && validCount > _validRuleCount)
        {
            _validRuleCount = validCount;
            Enabled = true; // re-enters UpdateValidation via OnEnabledChanged
            AutoEnabled?.Invoke(this);
            return;
        }
        _validRuleCount = validCount;

        string summary = invalidCount == 0
            ? $"{domCount} valid domain rules, {ip.ValidCidrs.Count} valid IP/CIDR rules."
            : $"{domCount} domains, {ip.ValidCidrs.Count} IPs · {invalidCount} invalid line(s) will be ignored.";
        ValidationSummary = Enabled ? summary : "Dictionary is OFF: these rules are ignored. " + summary;
        OnPropertyChanged(nameof(EntryCountSummary));
    }

    public SplitRuleDictionary ToModel()
    {
        return new SplitRuleDictionary
        {
            Id = Id,
            Name = string.IsNullOrWhiteSpace(Name) ? "Custom" : Name.Trim(),
            Enabled = Enabled,
            IsBuiltIn = IsBuiltIn,
            Domains = SplitLines(DomainsText).ToList(),
            IpCidrs = SplitLines(IpCidrsText).ToList()
        };
    }

    private static IEnumerable<string> SplitLines(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) yield break;
        foreach (string line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = line.Trim();
            if (!string.IsNullOrEmpty(trimmed))
                yield return trimmed;
        }
    }
}

public partial class SplitTunnelViewModel : ViewModelBase
{
    private readonly SplitTunnelSettings _working;
    private readonly List<SplitAppItemViewModel> _allApps = [];
    private CancellationTokenSource? _loadCts;
    private bool _appsLoaded;

    public event Action<bool>? CloseRequested;
    public Func<Task<string?>>? PickExecutableFileAsync { get; set; }
    public Func<Task<(string Name, string Content)?>>? ImportDictionaryFileAsync { get; set; }
    public Func<string, string, Task>? ExportDictionaryFileAsync { get; set; }

    public string ManualAppPlaceholder => OperatingSystem.IsAndroid()
        ? "Package name (e.g. com.whatsapp)"
        : OperatingSystem.IsWindows()
            ? "Executable name or path (e.g. chrome.exe)"
            : "Process name or path (e.g. firefox, /usr/bin/curl)";

    public bool IsDesktop => !OperatingSystem.IsAndroid();
    public bool IsAndroid => OperatingSystem.IsAndroid();

    [ObservableProperty] private bool enabled;
    [ObservableProperty] private bool isAppExcludeMode;
    [ObservableProperty] private bool isAppIncludeMode;
    [ObservableProperty] private bool isDomainExcludeMode;
    [ObservableProperty] private bool isDomainIncludeMode;
    [ObservableProperty] private bool bypassLan;
    [ObservableProperty] private bool killSwitch;
    /// <summary>Connection settings: high-jitter link mode for every connection.</summary>
    [ObservableProperty] private bool highJitterLink;
    private readonly ConnectionTuningSettings _tuning;

    /// <summary>Network interfaces section: which ones connections use, with live state.</summary>
    public NetworkInterfacesViewModel Interfaces { get; }

    [ObservableProperty] private string appSearchQuery = string.Empty;
    [ObservableProperty] private bool showRunningOnly;
    [ObservableProperty] private bool showSystemApps;
    [ObservableProperty] private bool isLoadingApps;
    [ObservableProperty] private string manualAppInput = string.Empty;
    [ObservableProperty] private string statusBanner = string.Empty;

    [ObservableProperty] private SplitDictionaryItemViewModel? selectedDictionary;
    [ObservableProperty] private string newDictionaryName = string.Empty;

    public ObservableCollection<SplitAppItemViewModel> FilteredApps { get; } = [];
    public ObservableCollection<SplitDictionaryItemViewModel> Dictionaries { get; } = [];

    public SplitTunnelViewModel(SplitTunnelSettings current, ConnectionTuningSettings? tuning = null)
    {
        _working = current.Clone();
        _tuning = tuning?.Clone() ?? new ConnectionTuningSettings();
        highJitterLink = _tuning.HighJitterLink;
        Interfaces = new NetworkInterfacesViewModel(_tuning);
        _working.EnsureDefaultDictionaries();
        Dictionaries.CollectionChanged += (_, e) =>
        {
            foreach (SplitDictionaryItemViewModel item in e.NewItems ?? Array.Empty<SplitDictionaryItemViewModel>())
                item.AutoEnabled += d => StatusBanner = $"Turned on '{d.Name}' so its new rules take effect.";
        };

        enabled = _working.Enabled;
        isAppExcludeMode = _working.AppMode == SplitTunnelMode.Exclude;
        isAppIncludeMode = _working.AppMode == SplitTunnelMode.Include;
        isDomainExcludeMode = _working.DomainMode == SplitTunnelMode.Exclude;
        isDomainIncludeMode = _working.DomainMode == SplitTunnelMode.Include;
        bypassLan = _working.BypassLan;
        killSwitch = _working.KillSwitch;

        foreach (var dict in _working.Dictionaries)
            Dictionaries.Add(new SplitDictionaryItemViewModel(dict));
        // Open on a dictionary whose rules actually apply: the user's own first, never a disabled built-in.
        SelectedDictionary = Dictionaries.FirstOrDefault(d => d.Enabled && !d.IsBuiltIn)
            ?? Dictionaries.FirstOrDefault(d => d.Enabled)
            ?? Dictionaries.FirstOrDefault();

        _ = LoadAppsAsync();
    }

    partial void OnIsAppExcludeModeChanged(bool value)
    {
        if (value && IsAppIncludeMode) IsAppIncludeMode = false;
    }

    partial void OnIsAppIncludeModeChanged(bool value)
    {
        if (value && IsAppExcludeMode) IsAppExcludeMode = false;
    }

    partial void OnIsDomainExcludeModeChanged(bool value)
    {
        if (value && IsDomainIncludeMode) IsDomainIncludeMode = false;
    }

    partial void OnIsDomainIncludeModeChanged(bool value)
    {
        if (value && IsDomainExcludeMode) IsDomainExcludeMode = false;
    }

    /// <summary>Returns true when any persisted setting differs from the initial snapshot.</summary>
    public bool HasUnsavedChanges => HasSplitTunnelChanges || HighJitterLink != _tuning.HighJitterLink || Interfaces.HasChanges;

    public ConnectionTuningSettings BuildTuning()
    {
        var tuning = _tuning.Clone();
        tuning.HighJitterLink = HighJitterLink;
        Interfaces.ApplyTo(tuning);
        return tuning;
    }

    /// <summary>True when a TUN / split-tunnel setting changed (those need the tunnel restarted).</summary>
    public bool HasSplitTunnelChanges
    {
        get
        {
            var current = BuildResult();
            if (current.Enabled != _working.Enabled ||
                current.AppMode != _working.AppMode ||
                current.DomainMode != _working.DomainMode ||
                current.BypassLan != _working.BypassLan ||
                current.KillSwitch != _working.KillSwitch)
                return true;

            string platform = SplitTunnelSettings.CurrentPlatformKey;
            var origApps = _working.Apps
                .Where(a => a.Enabled && string.Equals(a.Platform, platform, StringComparison.OrdinalIgnoreCase))
                .Select(a => AppKey(a.Identifier, a.ExecutablePath))
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var curApps = current.Apps
                .Where(a => a.Enabled && string.Equals(a.Platform, platform, StringComparison.OrdinalIgnoreCase))
                .Select(a => AppKey(a.Identifier, a.ExecutablePath))
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (!origApps.SequenceEqual(curApps, StringComparer.OrdinalIgnoreCase))
                return true;

            if (current.Dictionaries.Count != _working.Dictionaries.Count)
                return true;

            for (int i = 0; i < current.Dictionaries.Count; i++)
            {
                var a = current.Dictionaries[i];
                var b = _working.Dictionaries[i];
                if (a.Id != b.Id || a.Name != b.Name || a.Enabled != b.Enabled)
                    return true;
                if (!a.Domains.SequenceEqual(b.Domains, StringComparer.Ordinal) ||
                    !a.IpCidrs.SequenceEqual(b.IpCidrs, StringComparer.Ordinal))
                    return true;
            }

            return false;
        }
    }

    partial void OnAppSearchQueryChanged(string value) => RefreshFilteredApps();
    partial void OnShowRunningOnlyChanged(bool value) => _ = LoadAppsAsync();
    partial void OnShowSystemAppsChanged(bool value) => _ = LoadAppsAsync();

    [RelayCommand]
    private async Task LoadAppsAsync()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        IsLoadingApps = true;
        try
        {
            // Preserve current checkbox selections across reloads
            var selectedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var existing in _allApps.Where(a => a.IsSelected))
                selectedKeys.Add(AppKey(existing.Identifier, existing.ExecutablePath));

            string platform = SplitTunnelSettings.CurrentPlatformKey;
            var savedForPlatform = _working.Apps
                .Where(a => a.Enabled && string.Equals(a.Platform, platform, StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var saved in savedForPlatform)
                selectedKeys.Add(AppKey(saved.Identifier, saved.ExecutablePath));

            IReadOnlyList<DiscoveredApp> discovered = [];
            if (AppServices.AppDiscovery != null)
            {
                discovered = ShowRunningOnly && IsDesktop
                    ? await AppServices.AppDiscovery.GetRunningAppsAsync(ct)
                    : await AppServices.AppDiscovery.GetInstalledAppsAsync(ShowSystemApps, ct);
            }

            if (ct.IsCancellationRequested) return;

            _allApps.Clear();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Always include previously saved/manual rules at top so they never disappear
            foreach (var saved in savedForPlatform)
            {
                string key = AppKey(saved.Identifier, saved.ExecutablePath);
                if (!seen.Add(key)) continue;
                _allApps.Add(new SplitAppItemViewModel(
                    string.IsNullOrWhiteSpace(saved.DisplayName) ? saved.Identifier : saved.DisplayName,
                    saved.Identifier,
                    saved.ExecutablePath,
                    isSelected: selectedKeys.Contains(key),
                    flatpakAppId: saved.FlatpakAppId));
            }

            foreach (var app in discovered)
            {
                string key = AppKey(app.Identifier, app.ExecutablePath);
                if (!seen.Add(key)) continue;
                _allApps.Add(new SplitAppItemViewModel(
                    app.DisplayName,
                    app.Identifier,
                    app.ExecutablePath,
                    isSelected: selectedKeys.Contains(key),
                    isRunning: app.IsRunning,
                    isSystemApp: app.IsSystemApp,
                    flatpakAppId: app.FlatpakAppId));
            }

            _appsLoaded = true;
            RefreshFilteredApps();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            StatusBanner = $"Could not enumerate apps: {ex.Message}";
        }
        finally
        {
            IsLoadingApps = false;
        }
    }

    private void RefreshFilteredApps()
    {
        string q = AppSearchQuery.Trim();
        FilteredApps.Clear();

        IEnumerable<SplitAppItemViewModel> query = _allApps;
        if (!string.IsNullOrEmpty(q))
        {
            query = query.Where(a =>
                a.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                a.Identifier.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                (a.ExecutablePath?.Contains(q, StringComparison.OrdinalIgnoreCase) == true));
        }

        foreach (var item in query.OrderByDescending(a => a.IsSelected).ThenBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase))
            FilteredApps.Add(item);
    }

    [RelayCommand]
    private void AddManualApp()
    {
        AddAppByPathOrName(ManualAppInput);
        ManualAppInput = string.Empty;
    }

    public void AddAppByPathOrName(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput)) return;
        string trimmed = rawInput.Trim().Trim('"');
        bool isPath = trimmed.Contains('/') || trimmed.Contains('\\');
        string identifier = isPath ? Path.GetFileName(trimmed) : trimmed;
        string? path = isPath ? trimmed : null;
        if (string.IsNullOrWhiteSpace(identifier)) return;

        string key = AppKey(identifier, path);
        var existing = _allApps.FirstOrDefault(a => string.Equals(AppKey(a.Identifier, a.ExecutablePath), key, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            existing.IsSelected = true;
        }
        else
        {
            _allApps.Insert(0, new SplitAppItemViewModel(identifier, identifier, path, isSelected: true));
        }

        _appsLoaded = true;
        RefreshFilteredApps();
        StatusBanner = $"Added {identifier}.";
    }

    [RelayCommand]
    private void AddDictionary()
    {
        string name = string.IsNullOrWhiteSpace(NewDictionaryName)
            ? $"Dictionary {Dictionaries.Count + 1}"
            : NewDictionaryName.Trim();

        var item = new SplitDictionaryItemViewModel(new SplitRuleDictionary
        {
            Name = name,
            Enabled = true
        });
        Dictionaries.Add(item);
        SelectedDictionary = item;
        NewDictionaryName = string.Empty;
    }

    [RelayCommand]
    private void DeleteSelectedDictionary()
    {
        if (SelectedDictionary is null) return;
        int idx = Dictionaries.IndexOf(SelectedDictionary);
        Dictionaries.Remove(SelectedDictionary);
        SelectedDictionary = Dictionaries.Count > 0 ? Dictionaries[Math.Clamp(idx, 0, Dictionaries.Count - 1)] : null;
    }

    public void ImportDictionary(string name, string content)
    {
        var model = SplitRuleParser.ImportPlainText(name, content);
        var vm = new SplitDictionaryItemViewModel(model);
        Dictionaries.Add(vm);
        SelectedDictionary = vm;
        StatusBanner = $"Imported '{vm.Name}' ({vm.EntryCountSummary}).";
    }

    public string? ExportSelectedDictionary()
    {
        if (SelectedDictionary is null) return null;
        return SplitRuleParser.ExportPlainText(SelectedDictionary.ToModel());
    }

    public SplitTunnelSettings BuildResult()
    {
        string platform = SplitTunnelSettings.CurrentPlatformKey;

        List<SplitAppRule> mergedApps;
        if (!_appsLoaded)
        {
            mergedApps = _working.Apps.Select(a => new SplitAppRule
            {
                Platform = a.Platform,
                DisplayName = a.DisplayName,
                Identifier = a.Identifier,
                ExecutablePath = a.ExecutablePath,
                FlatpakAppId = a.FlatpakAppId,
                Enabled = a.Enabled
            }).ToList();
        }
        else
        {
            // Keep rules saved for other platforms intact; replace only current platform's apps
            mergedApps = _working.Apps
                .Where(a => !string.Equals(a.Platform, platform, StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var app in _allApps.Where(a => a.IsSelected))
            {
                mergedApps.Add(new SplitAppRule
                {
                    Platform = platform,
                    DisplayName = app.DisplayName,
                    Identifier = app.Identifier,
                    ExecutablePath = app.ExecutablePath,
                    FlatpakAppId = app.FlatpakAppId,
                    Enabled = true
                });
            }
        }

        return new SplitTunnelSettings
        {
            Enabled = Enabled,
            Mode = null,
            AppMode = IsAppIncludeMode ? SplitTunnelMode.Include : SplitTunnelMode.Exclude,
            DomainMode = IsDomainIncludeMode ? SplitTunnelMode.Include : SplitTunnelMode.Exclude,
            BypassLan = BypassLan,
            KillSwitch = KillSwitch,
            BlockIpv6Leaks = true,
            BlockWebRtcLeaks = true,
            Apps = mergedApps,
            Dictionaries = Dictionaries.Select(d => d.ToModel()).ToList()
        };
    }

    [RelayCommand]
    private async Task BrowseExecutableAsync()
    {
        if (PickExecutableFileAsync is null) return;
        string? path = await PickExecutableFileAsync();
        if (!string.IsNullOrWhiteSpace(path)) AddAppByPathOrName(path);
    }

    [RelayCommand]
    private async Task ImportDictionaryFileCommandImplAsync()
    {
        if (ImportDictionaryFileAsync is null) return;
        var imported = await ImportDictionaryFileAsync();
        if (imported is not null) ImportDictionary(imported.Value.Name, imported.Value.Content);
    }

    [RelayCommand]
    private async Task ExportSelectedDictionaryAsync()
    {
        if (SelectedDictionary is null || ExportDictionaryFileAsync is null) return;
        string? content = ExportSelectedDictionary();
        if (content is not null)
        {
            await ExportDictionaryFileAsync(SelectedDictionary.Name, content);
            StatusBanner = $"Exported '{SelectedDictionary.Name}'.";
        }
    }

    [RelayCommand]
    private void Save() => CloseRequested?.Invoke(true);

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(false);

    private static string AppKey(string identifier, string? path)
        => !string.IsNullOrWhiteSpace(path) ? path.Trim() : identifier.Trim();
}
