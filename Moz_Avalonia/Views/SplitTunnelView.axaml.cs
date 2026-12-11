using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Moz.App.Core.ViewModels;

namespace Moz_Avalonia.Views;

public partial class SplitTunnelView : UserControl
{
    private bool? _isWideLayout;
    private long _suppressBringIntoViewUntilTicks;

    public SplitTunnelView()
    {
        InitializeComponent();
        SettingsScrollViewer.AddHandler(RequestBringIntoViewEvent, (_, e) =>
        {
            if (Environment.TickCount64 < _suppressBringIntoViewUntilTicks)
                e.Handled = true;
        }, RoutingStrategies.Bubble);
        DataContextChanged += (_, _) =>
        {
            ResetScrollPosition();
            WatchSplitEnabled();
        };
        AttachedToVisualTree += (_, _) =>
        {
            UpdateResponsiveLayout(Bounds.Width);
            ResetScrollPosition();
        };
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && IsVisible)
                ResetScrollPosition();
        };
    }

    private SplitTunnelViewModel? _watched;

    // The rules start open when split tunneling is on and closed when it is off, and open when it is turned on.
    private void WatchSplitEnabled()
    {
        if (_watched is not null) _watched.PropertyChanged -= OnViewModelPropertyChanged;
        _watched = DataContext as SplitTunnelViewModel;
        if (_watched is null) return;
        _watched.PropertyChanged += OnViewModelPropertyChanged;
        SplitExpander.IsChecked = _watched.Enabled;
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SplitTunnelViewModel.Enabled) && _watched is { Enabled: true })
            SplitExpander.IsChecked = true;
    }

    private void OnSplitRowTapped(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        // The chevron toggles itself; the switch keeps its own meaning.
        if (e.Source is Visual source
            && (Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<ToggleSwitch>(source, includeSelf: true) is not null
                || Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<ToggleButton>(source, includeSelf: true) is not null))
            return;
        SplitExpander.IsChecked = SplitExpander.IsChecked != true;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateResponsiveLayout(e.NewSize.Width);
    }

    private void UpdateResponsiveLayout(double width)
    {
        if (width <= 0) return;
        bool isWide = width >= 760;
        if (_isWideLayout == isWide) return;
        _isWideLayout = isWide;

        if (isWide)
        {
            SplitSectionsGrid.ColumnDefinitions = ColumnDefinitions.Parse("*,*");
            SplitSectionsGrid.RowDefinitions = RowDefinitions.Parse("Auto");
            Grid.SetRow(AppsSection, 0);
            Grid.SetColumn(AppsSection, 0);
            Grid.SetRow(DomainSection, 0);
            Grid.SetColumn(DomainSection, 1);
        }
        else
        {
            SplitSectionsGrid.ColumnDefinitions = ColumnDefinitions.Parse("*");
            SplitSectionsGrid.RowDefinitions = RowDefinitions.Parse("Auto,Auto");
            Grid.SetRow(AppsSection, 0);
            Grid.SetColumn(AppsSection, 0);
            Grid.SetRow(DomainSection, 1);
            Grid.SetColumn(DomainSection, 0);
        }
    }

    private void ResetScrollPosition()
    {
        // Prevent initial ListBox SelectedItem / focus binding from auto-scrolling the page to the middle.
        _suppressBringIntoViewUntilTicks = Environment.TickCount64 + 350;
        SettingsScrollViewer.Offset = Vector.Zero;
        Dispatcher.UIThread.Post(() =>
        {
            SettingsScrollViewer.Offset = Vector.Zero;
        }, DispatcherPriority.Loaded);
    }

    private async void OnBrowseExecutableClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SplitTunnelViewModel vm) return;
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider is null) return;

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select Executable",
            AllowMultiple = false,
            FileTypeFilter = OperatingSystem.IsWindows()
                ? [new FilePickerFileType("Executables") { Patterns = ["*.exe"] }, FilePickerFileTypes.All]
                : [FilePickerFileTypes.All]
        });

        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
            vm.AddAppByPathOrName(path);
    }

    private async void OnImportDictionaryClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SplitTunnelViewModel vm) return;
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider is null) return;

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import Split-Tunnel Dictionary (.txt)",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Text Lists") { Patterns = ["*.txt", "*.list", "*.conf"] },
                FilePickerFileTypes.All
            ]
        });

        var file = files.FirstOrDefault();
        if (file is null) return;

        await using var stream = await file.OpenReadAsync();
        using var reader = new StreamReader(stream);
        string content = await reader.ReadToEndAsync();
        string name = Path.GetFileNameWithoutExtension(file.Name);
        vm.ImportDictionary(name, content);
    }

    private async void OnExportDictionaryClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not SplitTunnelViewModel vm || vm.SelectedDictionary is null) return;
        string? content = vm.ExportSelectedDictionary();
        if (content is null) return;

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider is null) return;

        var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Split-Tunnel Dictionary",
            SuggestedFileName = $"{vm.SelectedDictionary.Name}.txt",
            DefaultExtension = "txt",
            FileTypeChoices = [new FilePickerFileType("Text List") { Patterns = ["*.txt"] }]
        });

        if (file is null) return;

        await using var stream = await file.OpenWriteAsync();
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(content);
    }
}
