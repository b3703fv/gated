using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using gated.Models;
using gated.Services;

namespace gated.ViewModels.Platforms;

internal sealed class ClusterPlatformImplementation : PlatformImplementation<ClusterPlatform>
{
    public override PlatformKind Kind => PlatformKind.Cluster;
    public override string NamePrefix => "Cluster";
    public override string EditorTitle => "Cluster";
    public override string EditorDescription =>
        "Aggregate selected features across the cells in each selected population, pooled across samples in the group.";

    public override PlatformEditorViewModel CreateEditor(FlowWorkspace workspace, Platform platform) =>
        new ClusterPlatformEditorViewModel(workspace, Require(platform));

    public override bool Prepare(FlowWorkspace workspace, Platform platform) => true;

    public override async Task ExecuteAsync(FlowWorkspace workspace, Platform platform)
    {
        var cluster = Require(platform);
        var group = workspace.Groups.FirstOrDefault(group => group.Id == cluster.GroupId)
            ?? throw new InvalidOperationException("Select a group.");
        var input = ClusterAggregationService.Capture(group, cluster);
        if (input.Rows.Length == 0 || input.Columns.Length == 0)
            throw new InvalidOperationException("Select at least one population and one feature.");
        cluster.ProgressText = "Aggregating population features";
        var result = await Task.Run(input.Calculate);
        if (cluster.CancellationRequested)
            throw new OperationCanceledException();
        cluster.ResultTables.Clear();
        cluster.ResultTables.Add(result);
    }

    public override PlatformPresentation CreatePresentation(Platform platform)
    {
        var cluster = Require(platform);
        var result = cluster.ResultTables.FirstOrDefault(table => table.Key == ClusterAggregationService.ResultKey);
        if (result is null || result.Columns.Length < 2 || result.Rows.Count == 0)
            return PlatformPresentation.Empty;
        var values = new double[result.Rows.Count, result.Columns.Length - 1];
        for (int row = 0; row < values.GetLength(0); row++)
        for (int column = 0; column < values.GetLength(1); column++)
        {
            double value = double.TryParse(result.Rows[row][column + 1], NumberStyles.Float,
                CultureInfo.InvariantCulture, out var parsed) ? parsed : double.NaN;
            values[row, column] = cluster.UseLogScale && double.IsFinite(value)
                ? Math.Sign(value) * Math.Log10(1 + Math.Abs(value)) : value;
        }
        if (cluster.NormalizeByFeature)
        {
            for (int column = 0; column < values.GetLength(1); column++)
            {
                var finite = Enumerable.Range(0, values.GetLength(0)).Select(row => values[row, column])
                    .Where(double.IsFinite).ToArray();
                if (finite.Length == 0) continue;
                double minimum = finite.Min();
                double span = finite.Max() - minimum;
                for (int row = 0; row < values.GetLength(0); row++)
                    if (double.IsFinite(values[row, column]))
                        values[row, column] = span > 0 ? (values[row, column] - minimum) / span : 0.5;
            }
        }
        var plot = new PlatformPlotDocument
        {
            Key = "cluster-heatmap", Title = "Cluster heatmap",
            Heatmap = new ClusterHeatmap(result.Columns[1..], result.Rows.Select(row => row[0]).ToArray(),
                values, cluster.Palette, cluster.NormalizeByFeature)
        };
        return new PlatformPresentation
        {
            Plots = [plot], Outputs = [new(plot.Key, plot.Title, PlatformLayoutOutputKind.Plot, true)]
        };
    }

    public override void WritePayload(BinaryWriter writer, Platform platform) => WriteParameters(writer, platform);
    public override void ReadPayload(BinaryReader reader, Platform platform, int payloadVersion) => ReadParameters(reader, platform);
}
