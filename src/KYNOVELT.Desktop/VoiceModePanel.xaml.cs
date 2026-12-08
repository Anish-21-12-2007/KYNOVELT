using System.Windows;
using System.Windows.Controls;

namespace KYNOVELT.Desktop;

public partial class VoiceModePanel : UserControl
{
    public VoiceModePanel()
    {
        InitializeComponent();
    }

    internal void DisposeHost() => VoiceOrb.DisposeHost();

    private void FitPanel(object sender, SizeChangedEventArgs e)
    {
        if (e.HeightChanged) Spectrum.Height = Math.Clamp(e.NewSize.Height - 610, 120, 206);
        if (!e.WidthChanged) return;
        bool sideBySide = e.NewSize.Width >= 840;
        VoiceSliders.Columns = sideBySide ? 2 : 1;
        VolumeColumn.Margin = sideBySide ? new Thickness(0, 0, 12, 0) : new Thickness(0, 0, 0, 6);
    }
}
