using System;

namespace gated.Models;

public enum ClusterAggregation { Mean, Median, GeometricMean }

public sealed class ClusterPlatform : Platform
{
    public override PlatformKind Kind => PlatformKind.Cluster;
    public override bool HasGraphics => ResultTables.Count > 0;
    public override bool HasDataTable => false;

    public Guid GroupId
    {
        get => Guid.TryParse(GetParameterString("cluster_group", ""), out var id) ? id : Guid.Empty;
        set => set_parameter("cluster_group", value.ToString(), nameof(GroupId));
    }

    public ClusterAggregation Aggregation
    {
        get => get_enum_parameter("cluster_aggregation", ClusterAggregation.Mean);
        set => set_parameter("cluster_aggregation", value.ToString(), nameof(Aggregation));
    }

    public bool UseLogScale
    {
        get => get_bool_parameter("cluster_log_scale", false);
        set => set_parameter("cluster_log_scale", value, nameof(UseLogScale));
    }

    public bool NormalizeByFeature
    {
        get => get_bool_parameter("cluster_normalize", false);
        set => set_parameter("cluster_normalize", value, nameof(NormalizeByFeature));
    }

    public PlotColorPalette Palette
    {
        get => get_enum_parameter("cluster_palette", PlotColorPalette.Viridis);
        set => set_parameter("cluster_palette", value.ToString(), nameof(Palette));
    }
}

public sealed record ClusterHeatmap(string[] Features, string[] Populations, double[,] Values,
    PlotColorPalette Palette, bool Normalized);
