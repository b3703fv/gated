using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using gated.Controls;
using gated.Models;

namespace gated.Services;

internal static class ClusterAggregationService
{
    internal const string ResultKey = "cluster-aggregates";

    internal static bool RefreshInputs(ClusterPlatform platform, FlowGroup? group)
    {
        var previous_rows = platform.Populations.Where(row => row.GroupId == group?.Id)
            .ToDictionary(row => (row.GateId, row.Region));
        var previous_features = platform.Features.ToDictionary(feature => (feature.IsChannel, feature.ChannelName));
        var rows = new List<PlatformPopulationInput>();
        var features = new List<PlatformFeatureSelection>();
        if (group is not null)
        {
            var root = new PlatformPopulationInput
            {
                GroupId = group.Id,
                PopulationName = "All events",
                IsSelected = previous_rows.TryGetValue((Guid.Empty, PopulationRegion.Primary), out var previous) &&
                    previous.IsSelected && previous.IsEnabled,
                IsExpanded = previous?.IsExpanded ?? true,
                HasChildren = group.Gates.Count > 0
            };
            rows.Add(root);
            foreach (var gate in group.Gates)
                append_gate(gate, root);

            foreach (var channel in group.Channels)
                add_feature(channel.Name, channel.Label, is_channel: true);
            foreach (string embedding in group.Samples.SelectMany(sample => sample.Embeddings)
                         .GroupBy(item => item.Key, StringComparer.Ordinal)
                         .Where(items => items.All(item => !item.Value.IsCategorical))
                         .Select(items => items.Key).OrderBy(name => name, StringComparer.Ordinal))
                add_feature(embedding, "", is_channel: false);

            void append_gate(GateDefinition gate, PlatformPopulationInput parent)
            {
                foreach (var region in gate.PopulationRegions)
                {
                    previous_rows.TryGetValue((gate.Id, region), out var saved);
                    var children = gate.Children.Where(child => child.ParentPopulationRegion == region).ToArray();
                    var row = new PlatformPopulationInput
                    {
                        GroupId = group.Id, GateId = gate.Id, Region = region,
                        ParentKey = parent.RowKey, Depth = parent.Depth + 1,
                        PopulationName = gate.PopulationName(region),
                        HasChildren = children.Length > 0,
                        IsExpanded = saved?.IsExpanded ?? true,
                        IsSelected = saved is { IsSelected: true, IsEnabled: true }
                    };
                    rows.Add(row);
                    foreach (var child in children)
                        append_gate(child, row);
                }
            }

            void add_feature(string name, string label, bool is_channel)
            {
                features.Add(new PlatformFeatureSelection
                {
                    ChannelName = name, Label = label, IsChannel = is_channel,
                    IsSelected = previous_features.TryGetValue((is_channel, name), out var saved) && saved.IsSelected
                });
            }
        }

        PopulationSelectionTreeView.ApplyHierarchyStates(rows.ToArray());
        bool selection_changed = !platform.Populations.Where(is_selected).Select(row => (row.GroupId, row.GateId, row.Region, row.PopulationName))
                .SequenceEqual(rows.Where(is_selected).Select(row => (row.GroupId, row.GateId, row.Region, row.PopulationName))) ||
            !platform.Features.Where(item => item.IsSelected).Select(item => (item.IsChannel, item.ChannelName, item.Label))
                .SequenceEqual(features.Where(item => item.IsSelected).Select(item => (item.IsChannel, item.ChannelName, item.Label)));
        platform.Populations.Clear();
        foreach (var row in rows) platform.Populations.Add(row);
        platform.Features.Clear();
        foreach (var feature in features) platform.Features.Add(feature);
        return selection_changed;

        static bool is_selected(PlatformPopulationInput row) => row.IsSelected && row.IsEnabled && !row.IsIndeterminate;
    }

    private sealed record SampleData(float[,] Channels, FeatureData[] Features, int[]?[] Populations);
    private readonly record struct FeatureData(int Channel, float[]? Embedding);
    internal sealed record Input(string[] Columns, string[] Rows, Func<PlatformResultTable> Calculate);

    internal static Input Capture(FlowGroup group, ClusterPlatform platform)
    {
        var populations = platform.Populations.Where(row => row.IsSelected && row.IsEnabled && !row.IsIndeterminate).ToArray();
        var features = platform.Features.Where(feature => feature.IsSelected).ToArray();
        string[] columns = features.Select(feature => !feature.IsChannel ? $"{feature.ChannelName} (embedding)"
            : string.IsNullOrWhiteSpace(feature.Label) ? feature.ChannelName : $"{feature.Label} ({feature.ChannelName})").ToArray();
        var by_key = platform.Populations.ToDictionary(row => row.RowKey);
        string[] labels = populations.Select(population =>
            populations.Count(other => other.PopulationName == population.PopulationName) > 1
                ? population_path(population) : population.PopulationName).ToArray();
        var samples = group.Samples.Select(sample =>
        {
            var lookup = new Dictionary<(Guid, PopulationRegion), int[]>();
            add_populations(sample.Populations);
            return new SampleData(sample.CompensatedEvents, features.Select(feature => feature.IsChannel
                ? new FeatureData(sample.GetChannelIndex(feature.ChannelName), null)
                : new FeatureData(-1, sample.Embeddings.TryGetValue(feature.ChannelName, out var embedding) && !embedding.IsCategorical
                    ? embedding.Values : null)).ToArray(),
                populations.Select(row => row.GateId == Guid.Empty ? null
                    : lookup.GetValueOrDefault((row.GateId, row.Region), [])).ToArray());

            void add_populations(IEnumerable<PopulationResult> results)
            {
                foreach (var result in results)
                {
                    lookup[(result.Gate.Id, result.Region)] = result.EventIndices;
                    add_populations(result.Children);
                }
            }
        }).ToArray();
        var aggregation = platform.Aggregation;
        return new Input(columns, labels, () => calculate(samples, columns, labels, aggregation, () => platform.CancellationRequested));

        string population_path(PlatformPopulationInput row) =>
            row.ParentKey is { } key && by_key.TryGetValue(key, out var parent) && parent.GateId != Guid.Empty
                ? $"{population_path(parent)} / {row.PopulationName}" : row.PopulationName;
    }

    private static PlatformResultTable calculate(SampleData[] samples, string[] columns, string[] labels,
        ClusterAggregation aggregation, Func<bool> cancelled)
    {
        var table = new PlatformResultTable { Key = ResultKey, Title = "Cluster heatmap", Columns = ["Population", ..columns] };
        var assigned = samples.Select(sample => new bool[sample.Channels.GetLength(0)]).ToArray();
        for (int row = 0; row < labels.Length; row++)
        {
            var sums = new double[columns.Length];
            var counts = new long[columns.Length];
            var has_zero = new bool[columns.Length];
            var has_negative = new bool[columns.Length];
            var medians = aggregation == ClusterAggregation.Median
                ? columns.Select(_ => new List<float>()).ToArray() : null;
            for (int sample_index = 0; sample_index < samples.Length; sample_index++)
            {
                var sample = samples[sample_index];
                var used = assigned[sample_index];
                var indices = sample.Populations[row];
                int length = indices?.Length ?? used.Length;
                for (int index = 0; index < length; index++)
                {
                    if ((index & 4095) == 0 && cancelled())
                        throw new OperationCanceledException();
                    int cell = indices is null ? index : indices[index];
                    if ((uint)cell >= (uint)used.Length || used[cell])
                        continue;
                    used[cell] = true;
                    for (int column = 0; column < columns.Length; column++)
                    {
                        var feature = sample.Features[column];
                        float value = feature.Channel >= 0 ? sample.Channels[cell, feature.Channel]
                            : feature.Embedding is { } values && cell < values.Length ? values[cell] : float.NaN;
                        if (!float.IsFinite(value))
                            continue;
                        counts[column]++;
                        if (medians is not null)
                            medians[column].Add(value);
                        else if (aggregation == ClusterAggregation.GeometricMean)
                        {
                            if (value < 0) has_negative[column] = true;
                            else if (value == 0) has_zero[column] = true;
                            else sums[column] += Math.Log(value);
                        }
                        else
                            sums[column] += value;
                    }
                }
            }
            var result = new string[columns.Length + 1];
            result[0] = labels[row];
            for (int column = 0; column < columns.Length; column++)
            {
                if (cancelled()) throw new OperationCanceledException();
                double value = counts[column] == 0 ? double.NaN : aggregation switch
                {
                    ClusterAggregation.Median => median(medians![column]),
                    ClusterAggregation.GeometricMean => has_negative[column] ? double.NaN
                        : has_zero[column] ? 0 : Math.Exp(sums[column] / counts[column]),
                    _ => sums[column] / counts[column]
                };
                result[column + 1] = value.ToString("R", CultureInfo.InvariantCulture);
            }
            table.Rows.Add(result);
        }
        return table;
    }

    private static double median(List<float> values)
    {
        values.Sort();
        int middle = values.Count / 2;
        return values.Count % 2 == 0 ? ((double)values[middle - 1] + values[middle]) / 2 : values[middle];
    }
}
