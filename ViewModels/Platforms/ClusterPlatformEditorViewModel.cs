using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows.Input;
using gated.Models;
using gated.Services;

namespace gated.ViewModels.Platforms;

public sealed class ClusterPlatformEditorViewModel : PlatformEditorViewModel
{
    private ClusterPlatform Cluster => (ClusterPlatform)Platform;

    public ClusterPlatformEditorViewModel(FlowWorkspace workspace, ClusterPlatform platform) : base(workspace, platform)
    {
        PopulationChangedCommand = new RelayCommand(_ => invalidate_result());
        if (Platform.IsRunning)
            subscribe_features();
        else if (refresh_inputs())
            invalidate_result();
    }

    public override bool UsesPopulationDrop => false;
    public override string RunCaption => "Generate heatmap";
    public ICommand PopulationChangedCommand { get; }
    public IEnumerable<FlowGroup> Groups => Workspace.Groups.Where(group => group.Samples.Count > 0);
    public IReadOnlyList<string> AggregationChoices { get; } = ["Mean", "Median", "Geometric mean"];
    public IReadOnlyList<PlotColorMap> PaletteChoices => PlotColorMaps.All;
    public bool HasHeatmap => Cluster.HasGraphics;
    public bool UseLogScale { get => Cluster.UseLogScale; set => Cluster.UseLogScale = value; }
    public bool NormalizeByFeature { get => Cluster.NormalizeByFeature; set => Cluster.NormalizeByFeature = value; }

    protected override void platform_changed(object? sender, PropertyChangedEventArgs e)
    {
        base.platform_changed(sender, e);
        OnPropertyChanged(nameof(HasHeatmap));
    }

    public FlowGroup? SelectedGroup
    {
        get => Groups.FirstOrDefault(group => group.Id == Cluster.GroupId);
        set
        {
            if (value is null || value.Id == Cluster.GroupId || !IsEditable)
                return;
            Cluster.GroupId = value.Id;
            refresh_inputs();
            invalidate_result();
            OnPropertyChanged();
        }
    }

    public int AggregationIndex
    {
        get => (int)Cluster.Aggregation;
        set
        {
            if (value < 0 || value >= AggregationChoices.Count || value == AggregationIndex) return;
            Cluster.Aggregation = (ClusterAggregation)value;
            invalidate_result();
            OnPropertyChanged();
        }
    }

    public PlotColorMap SelectedPalette
    {
        get => PlotColorMaps.Get(Cluster.Palette);
        set
        {
            if (value is null || value.Palette == Cluster.Palette) return;
            Cluster.Palette = value.Palette;
            OnPropertyChanged();
        }
    }

    protected override bool can_run() => base.can_run() && SelectedGroup is not null &&
        Platform.Populations.Any(row => row.IsSelected && row.IsEnabled && !row.IsIndeterminate) &&
        Platform.Features.Any(feature => feature.IsSelected);

    private bool refresh_inputs()
    {
        foreach (var feature in Platform.Features)
            feature.PropertyChanged -= feature_changed;
        bool selection_changed = ClusterAggregationService.RefreshInputs(Cluster, SelectedGroup);
        subscribe_features();
        invalidate_commands();
        return selection_changed;
    }

    private void subscribe_features()
    {
        foreach (var feature in Platform.Features)
            feature.PropertyChanged += feature_changed;
    }

    private void feature_changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlatformFeatureSelection.IsSelected))
            invalidate_result();
    }

    private void invalidate_result()
    {
        Platform.ClearFitResults();
        Platform.WarningText = "";
        Platform.Status = PlatformStatus.Draft;
        Platform.NotifyIntegrationDataChanged();
        invalidate_commands();
    }

    public override void Dispose()
    {
        foreach (var feature in Platform.Features)
            feature.PropertyChanged -= feature_changed;
        base.Dispose();
    }
}
