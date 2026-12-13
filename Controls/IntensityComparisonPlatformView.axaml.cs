using Avalonia.Controls;
using gated.Models;
using gated.ViewModels.Platforms;

namespace gated.Controls;

public partial class IntensityComparisonPlatformView : UserControl
{
    public IntensityComparisonPlatformView()
    {
        InitializeComponent();
    }

    private void display_range_changed(double minimum, double maximum)
    {
        if (DataContext is not IntensityComparisonPlatformEditorViewModel { Platform: IntensityComparisonPlatform platform })
            return;
        if (minimum == platform.Axis.Minimum && maximum == platform.Axis.Maximum)
            platform.ResetDisplayIntensityRange();
        else
            platform.DisplayIntensityRange = (minimum, maximum);
    }

    private void display_maximum_committed(double maximum)
    {
        if (double.IsFinite(maximum) && maximum > 0 &&
            DataContext is IntensityComparisonPlatformEditorViewModel { IsLogicleTransformation: true } editor)
            editor.LogicleT = maximum;
    }
}
