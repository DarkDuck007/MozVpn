using Avalonia.Controls;

namespace Moz_Avalonia.Views;

public partial class EasyModeView : UserControl
{
    public EasyModeView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => UpdateResponsiveLayout(Bounds.Width);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateResponsiveLayout(e.NewSize.Width);
    }

    private void UpdateResponsiveLayout(double width)
    {
        if (width <= 0) return;
        EasyLayoutPanel.Classes.Set("wide", width >= 780);
    }
}
