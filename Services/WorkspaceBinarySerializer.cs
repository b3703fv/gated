using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Media;
using gated.Models;
using gated.Reduction;
using gated.ViewModels.Platforms;

namespace gated.Services;

public sealed class WorkspaceBinarySerializer
{
    private const uint magic = 0x44544731;
    private const int LegacyVersion = 56;
    private const int PreviousVersion = 57;
    public const int CurrentVersion = 58;

    public void Save(FlowWorkspace workspace, string file_path)
    {
        sync_identity_metadata(workspace);
        using var stream = new FileStream(file_path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var writer = new BinaryWriter(stream);
        writer.Write(magic);
        writer.Write(CurrentVersion);
        write_string(writer, workspace.Name);
        writer.Write(workspace.Groups.Count);
        foreach (var group in workspace.Groups)
            write_group(writer, group);

        write_platforms(writer, workspace);
        write_page_layouts(writer, workspace);
        write_recent_file_paths(writer, workspace);
        write_metadata_columns(writer, workspace);
        write_experiment_overview(writer, workspace);
    }

    public FlowWorkspace Load(string file_path)
    {
        return load(file_path);
    }

    private static FlowWorkspace load(string file_path)
    {
        using var stream = new FileStream(file_path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new BinaryReader(stream);
        if (reader.ReadUInt32() != magic)
            throw new InvalidDataException("The file is not a Gated workspace.");

        int file_version = reader.ReadInt32();
        if (file_version is not (LegacyVersion or PreviousVersion or CurrentVersion))
            throw new NotSupportedException($"Unsupported Gated workspace version: {file_version}. Supported versions are {LegacyVersion}, {PreviousVersion}, and {CurrentVersion}.");

        var workspace = new FlowWorkspace { Name = read_string(reader) };
        int group_count = reader.ReadInt32();
        for (int index = 0; index < group_count; index++)
            workspace.Groups.Add(read_group(reader, file_version));

        read_platforms(reader, workspace);
        read_page_layouts(reader, workspace, file_version);
        read_recent_file_paths(reader, workspace);
        read_metadata_columns(reader, workspace);
        read_experiment_overview(reader, workspace);

        return workspace;
    }

    private static void write_metadata_columns(BinaryWriter writer, FlowWorkspace workspace)
    {
        workspace.MetadataColumns["Group"] = MetadataColumnKind.String;
        workspace.MetadataColumns["Sample"] = MetadataColumnKind.String;
        workspace.MetadataColumns[Configuration.CytometerMetadataKey] = MetadataColumnKind.String;
        writer.Write(workspace.MetadataColumns.Count);
        foreach (var column in workspace.MetadataColumns.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            write_string(writer, column.Key);
            writer.Write((int)column.Value);
        }
    }

    private static void read_metadata_columns(BinaryReader reader, FlowWorkspace workspace)
    {
        int count = reader.ReadInt32();
        for (int index = 0; index < count; index++)
            workspace.MetadataColumns[read_string(reader)] = (MetadataColumnKind)reader.ReadInt32();
        workspace.MetadataColumns["Group"] = MetadataColumnKind.String;
        workspace.MetadataColumns["Sample"] = MetadataColumnKind.String;
        workspace.MetadataColumns[Configuration.CytometerMetadataKey] = MetadataColumnKind.String;
        sync_identity_metadata(workspace);
    }

    private static void write_experiment_overview(BinaryWriter writer, FlowWorkspace workspace)
    {
        write_string(writer, workspace.PurposeAndHypothesis);
        write_string(writer, workspace.ExperimentSetup);
        write_string(writer, workspace.Conclusions);
        write_string(writer, workspace.QualityControl);
    }

    private static void read_experiment_overview(BinaryReader reader, FlowWorkspace workspace)
    {
        workspace.PurposeAndHypothesis = read_string(reader);
        workspace.ExperimentSetup = read_string(reader);
        workspace.Conclusions = read_string(reader);
        workspace.QualityControl = read_string(reader);
    }

    private static void sync_identity_metadata(FlowWorkspace workspace)
    {
        foreach (var group in workspace.Groups)
        foreach (var sample in group.Samples)
        {
            sample.Metadata["Group"] = group.Name;
            sample.Metadata["Sample"] = sample.Name;
            sample.Metadata[Configuration.CytometerMetadataKey] = Configuration.CytometerNameForSample(sample);
        }
    }

    private static void write_group(BinaryWriter writer, FlowGroup group)
    {
        writer.Write(group.Id.ToByteArray());
        write_string(writer, group.Name);
        write_statistics(writer, group.Statistics);
        write_gate_view_options(writer, group.RootViewOptions);
        writer.Write(group.SampleRootViewOptions.Count);
        foreach (var item in group.SampleRootViewOptions.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            write_string(writer, item.Key);
            write_gate_view_options(writer, item.Value);
        }

        writer.Write(group.CompensationCandidates.Count);
        int applied_index = group.AppliedCompensation is null
            ? -1
            : group.CompensationCandidates.IndexOf(group.AppliedCompensation);
        writer.Write(applied_index);
        foreach (var compensation in group.CompensationCandidates)
            write_compensation(writer, compensation);

        writer.Write(group.Gates.Count);
        foreach (var gate in group.Gates)
            write_gate(writer, gate);

        writer.Write(group.Samples.Count);
        foreach (var sample in group.Samples)
            write_sample(writer, sample);

        writer.Write(group.ControlSamples.Count);
        foreach (var sample in group.ControlSamples)
            write_control_sample(writer, sample);

        write_spillover_state(writer, group.SpilloverCompensation);
        write_spectral_state(writer, group.SpectralUnmixing);
        writer.Write(group.SpectralSourceGroupId.HasValue);
        if (group.SpectralSourceGroupId.HasValue)
            writer.Write(group.SpectralSourceGroupId.Value.ToByteArray());
        write_mass_normalization_state(writer, group.MassNormalization);
        writer.Write(group.MassNormalizationSourceGroupId.HasValue);
        if (group.MassNormalizationSourceGroupId.HasValue)
            writer.Write(group.MassNormalizationSourceGroupId.Value.ToByteArray());
        write_mass_compensation_state(writer, group.MassCompensation);
        write_index_demultiplex_state(writer, group.IndexDemultiplex);
        writer.Write(group.IndexDemultiplexSourceGroupId.HasValue);
        if (group.IndexDemultiplexSourceGroupId.HasValue)
            writer.Write(group.IndexDemultiplexSourceGroupId.Value.ToByteArray());
    }

    private static FlowGroup read_group(BinaryReader reader, int file_version)
    {
        Guid id = new Guid(reader.ReadBytes(16));
        var group = new FlowGroup { Id = id, Name = read_string(reader) };
        read_statistics(reader, group.Statistics, file_version);
        group.RootViewOptions = read_gate_view_options(reader);
        int sample_root_view_count = reader.ReadInt32();
        for (int index = 0; index < sample_root_view_count; index++)
            group.SampleRootViewOptions[read_string(reader)] = read_gate_view_options(reader);

        int compensation_count = reader.ReadInt32();
        int applied_index = reader.ReadInt32();
        for (int index = 0; index < compensation_count; index++)
            group.CompensationCandidates.Add(read_compensation(reader));
        if (applied_index >= 0 && applied_index < group.CompensationCandidates.Count)
            group.SetAppliedCompensation(group.CompensationCandidates[applied_index], manual: true);
        else if (group.CompensationCandidates.Count > 0)
            group.SetAppliedCompensation(group.CompensationCandidates[0], manual: false);

        int gate_count = reader.ReadInt32();
        for (int index = 0; index < gate_count; index++)
            group.Gates.Add(read_gate(reader, parent: null, file_version));

        int sample_count = reader.ReadInt32();
        for (int index = 0; index < sample_count; index++)
            group.AddSample(read_sample(reader, group.Gates), recalculate: false);

        int control_sample_count = reader.ReadInt32();
        for (int index = 0; index < control_sample_count; index++)
            group.ControlSamples.Add(read_control_sample(reader));
        read_spillover_state(reader, group.SpilloverCompensation);
        read_spectral_state(reader, group.SpectralUnmixing);
        if (reader.ReadBoolean()) group.SpectralSourceGroupId = new Guid(reader.ReadBytes(16));
        read_mass_normalization_state(reader, group.MassNormalization);
        if (reader.ReadBoolean()) group.MassNormalizationSourceGroupId = new Guid(reader.ReadBytes(16));
        read_mass_compensation_state(reader, group.MassCompensation);
        read_index_demultiplex_state(reader, group.IndexDemultiplex);
        if (reader.ReadBoolean()) group.IndexDemultiplexSourceGroupId = new Guid(reader.ReadBytes(16));

        return group;
    }

    private static void write_control_sample(BinaryWriter writer, ControlSample sample)
    {
        writer.Write(sample.Id.ToByteArray());
        write_string(writer, sample.Name);
        write_channels(writer, sample.Channels);
        writer.Write(sample.EventCount);
        writer.Write(sample.ChannelCount);
        write_float_matrix_payload(writer, sample.RawEvents);
        writer.Write(sample.Metadata.Count);
        foreach (var item in sample.Metadata.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            write_string(writer, item.Key);
            write_string(writer, item.Value);
        }
    }

    private static ControlSample read_control_sample(BinaryReader reader)
    {
        Guid id = new Guid(reader.ReadBytes(16));
        string name = read_string(reader);
        var channels = read_channels(reader);
        int row_count = reader.ReadInt32();
        int column_count = reader.ReadInt32();
        var raw_events = read_float_matrix_payload(reader, row_count, column_count);
        var sample = new ControlSample(name, channels, raw_events) { Id = id };
        int metadata_count = reader.ReadInt32();
        for (int index = 0; index < metadata_count; index++)
            sample.Metadata[read_string(reader)] = read_string(reader);
        return sample;
    }

    private static void write_spillover_state(BinaryWriter writer, SpilloverCompensationState state)
    {
        write_string(writer, state.MatrixName);
        writer.Write(state.GatePresets.Count);
        foreach (var preset in state.GatePresets) write_control_gate_preset(writer, preset);

        writer.Write(state.Rows.Count);
        foreach (var row in state.Rows)
        {
            writer.Write(row.ControlSampleId.ToByteArray());
            write_string(writer, row.ParameterName);
            writer.Write(row.GatePresetId.ToByteArray());
            writer.Write(row.PositiveSelection is not null);
            if (row.PositiveSelection is { } selection)
            {
                writer.Write(selection.Minimum);
                writer.Write(selection.Maximum);
            }
        }
    }

    private static void read_spillover_state(BinaryReader reader, SpilloverCompensationState state)
    {
        state.MatrixName = read_string(reader);
        int preset_count = reader.ReadInt32();
        for (int index = 0; index < preset_count; index++) state.GatePresets.Add(read_control_gate_preset(reader));

        int row_count = reader.ReadInt32();
        for (int index = 0; index < row_count; index++)
        {
            var row = new SpilloverControlRow
            {
                ControlSampleId = new Guid(reader.ReadBytes(16)),
                ParameterName = read_string(reader)
            };
            row.GatePresetId = new Guid(reader.ReadBytes(16));
            if (reader.ReadBoolean())
                row.PositiveSelection = new SpilloverRangeSelection(reader.ReadDouble(), reader.ReadDouble());
            state.Rows.Add(row);
        }
    }

    private static void write_control_gate_preset(BinaryWriter writer, ControlGatePreset preset)
    {
        writer.Write(preset.Id.ToByteArray());
        write_string(writer, preset.Name); write_string(writer, preset.XChannel); write_string(writer, preset.YChannel);
        write_axis_settings(writer, preset.XAxis); write_axis_settings(writer, preset.YAxis);
        writer.Write(preset.Vertices.Count);
        foreach (var vertex in preset.Vertices) { writer.Write(vertex.X); writer.Write(vertex.Y); }
    }

    private static ControlGatePreset read_control_gate_preset(BinaryReader reader)
    {
        var preset = new ControlGatePreset
        {
            Id = new Guid(reader.ReadBytes(16)), Name = read_string(reader), XChannel = read_string(reader), YChannel = read_string(reader),
            XAxis = read_axis_settings(reader), YAxis = read_axis_settings(reader)
        };
        int count = reader.ReadInt32();
        for (int index = 0; index < count; index++) preset.Vertices.Add(new Point(reader.ReadDouble(), reader.ReadDouble()));
        return preset;
    }

    private static void write_spectral_state(BinaryWriter writer, SpectralUnmixingState state)
    {
        writer.Write(state.GatePresets.Count);
        foreach (var preset in state.GatePresets) write_control_gate_preset(writer, preset);
        writer.Write(state.Rows.Count);
        foreach (var row in state.Rows)
        {
            writer.Write(row.ControlSampleId.ToByteArray()); writer.Write((int)row.Role); write_string(writer, row.MoleculeName);
            writer.Write(row.UseAutomaticPeak); write_string(writer, row.PeakChannel); writer.Write(row.GatePresetId.ToByteArray());
            writer.Write(row.PositiveSelection is not null);
            if (row.PositiveSelection is { } range) { writer.Write(range.Minimum); writer.Write(range.Maximum); }
        }
        write_string_array(writer, state.DetectorNames.ToArray()); write_string_array(writer, state.SignatureNames.ToArray());
        write_float_matrix(writer, state.Signatures); write_float_matrix(writer, state.Similarity); write_float_matrix(writer, state.Coefficients);
        writer.Write(state.IsStale); writer.Write(state.IsUserModified); writer.Write(state.LinkedOutputGroupId.HasValue);
        if (state.LinkedOutputGroupId.HasValue) writer.Write(state.LinkedOutputGroupId.Value.ToByteArray());
        writer.Write(state.GeneratedSampleIds.Count);
        foreach (var pair in state.GeneratedSampleIds) { writer.Write(pair.Key.ToByteArray()); writer.Write(pair.Value.ToByteArray()); }
        writer.Write(state.DetectorSettings.Count);
        foreach (var setting in state.DetectorSettings)
        {
            write_string(writer, setting.ChannelName);
            writer.Write((int)setting.ExcitationLight);
            writer.Write(setting.PlotOrder);
        }
    }

    private static void read_spectral_state(BinaryReader reader, SpectralUnmixingState state)
    {
        int preset_count = reader.ReadInt32();
        for (int index = 0; index < preset_count; index++) state.GatePresets.Add(read_control_gate_preset(reader));
        int row_count = reader.ReadInt32();
        for (int index = 0; index < row_count; index++)
        {
            var row = new SpectralControlRow
            {
                ControlSampleId = new Guid(reader.ReadBytes(16)), Role = (SpectralControlRole)reader.ReadInt32(), MoleculeName = read_string(reader),
                UseAutomaticPeak = reader.ReadBoolean(), PeakChannel = read_string(reader), GatePresetId = new Guid(reader.ReadBytes(16))
            };
            if (reader.ReadBoolean()) row.PositiveSelection = new SpilloverRangeSelection(reader.ReadDouble(), reader.ReadDouble());
            state.Rows.Add(row);
        }
        var detectors = read_string_array(reader); var signatures = read_string_array(reader);
        var spectra = read_float_matrix(reader) ?? new float[0, 0]; var similarity = read_float_matrix(reader) ?? new float[0, 0]; var coefficients = read_float_matrix(reader) ?? new float[0, 0];
        bool stale = reader.ReadBoolean(); bool modified = reader.ReadBoolean();
        if (reader.ReadBoolean()) state.LinkedOutputGroupId = new Guid(reader.ReadBytes(16));
        int map_count = reader.ReadInt32();
        for (int index = 0; index < map_count; index++) state.GeneratedSampleIds[new Guid(reader.ReadBytes(16))] = new Guid(reader.ReadBytes(16));
        var detector_settings = new List<SpectralDetectorSetting>();
        int detector_setting_count = reader.ReadInt32();
        for (int index = 0; index < detector_setting_count; index++)
            detector_settings.Add(new SpectralDetectorSetting
            {
                ChannelName = read_string(reader),
                ExcitationLight = (ExcitationLightKind)reader.ReadInt32(),
                PlotOrder = reader.ReadInt32()
            });
        state.SetFit(detectors, signatures, spectra, similarity, coefficients);
        state.SetDetectorSettings(detector_settings);
        state.IsStale = stale; state.IsUserModified = modified;
    }

    private static void write_mass_normalization_state(BinaryWriter writer, MassNormalizationState state)
    {
        writer.Write(state.RemoveBeadsAndDoublets);
        writer.Write(state.LinkedOutputGroupId.HasValue);
        if (state.LinkedOutputGroupId.HasValue) writer.Write(state.LinkedOutputGroupId.Value.ToByteArray());
        writer.Write(state.GeneratedSampleIds.Count);
        foreach (var pair in state.GeneratedSampleIds)
        {
            writer.Write(pair.Key.ToByteArray());
            writer.Write(pair.Value.ToByteArray());
        }
        writer.Write(state.Rows.Count);
        foreach (var row in state.Rows)
        {
            writer.Write(row.SampleId.ToByteArray());
            writer.Write(row.BeadTypeId.ToByteArray());
            writer.Write(row.BeadLotId.ToByteArray());
            write_string(writer, row.BeadTypeName);
            write_string(writer, row.BeadLotName);
            write_string(writer, row.DnaChannel);
            writer.Write(row.References.Count);
            foreach (var reference in row.References)
            {
                writer.Write(reference.MassNumber);
                writer.Write(reference.ReferenceIntensity);
            }
            writer.Write(row.Gates.Count);
            foreach (var gate in row.Gates)
            {
                writer.Write(gate.MassNumber);
                write_string(writer, gate.ChannelName);
                writer.Write(gate.Vertices.Count);
                foreach (var vertex in gate.Vertices)
                {
                    writer.Write(vertex.X);
                    writer.Write(vertex.Y);
                }
            }
        }
    }

    private static void write_mass_compensation_state(BinaryWriter writer, MassCompensationState state)
    {
        write_string(writer, state.MatrixName);
        writer.Write(state.Rows.Count);
        foreach (var row in state.Rows)
        {
            writer.Write(row.ControlSampleId.ToByteArray());
            write_string(writer, row.SourceChannelName);
        }

        writer.Write(state.CalculatedMatrix is not null);
        if (state.CalculatedMatrix is not null)
        {
            write_compensation(writer, state.CalculatedMatrix);
            int annotation_rows = state.CalculatedAnnotations.GetLength(0);
            int annotation_columns = state.CalculatedAnnotations.GetLength(1);
            writer.Write(annotation_rows);
            writer.Write(annotation_columns);
            for (int row = 0; row < annotation_rows; row++)
            for (int column = 0; column < annotation_columns; column++)
                writer.Write((int)state.CalculatedAnnotations[row, column]);
            writer.Write(state.IsCalculatedMatrixStale);
        }
    }

    private static void read_mass_compensation_state(BinaryReader reader, MassCompensationState state)
    {
        state.MatrixName = read_string(reader);
        int count = reader.ReadInt32();
        for (int index = 0; index < count; index++)
            state.Rows.Add(new MassCompensationControlRow
            {
                ControlSampleId = new Guid(reader.ReadBytes(16)),
                SourceChannelName = read_string(reader)
            });

        if (!reader.ReadBoolean())
            return;

        state.CalculatedMatrix = read_compensation(reader);
        int annotation_rows = reader.ReadInt32();
        int annotation_columns = reader.ReadInt32();
        state.CalculatedAnnotations = new MassLeakageKind[annotation_rows, annotation_columns];
        for (int row = 0; row < annotation_rows; row++)
        for (int column = 0; column < annotation_columns; column++)
            state.CalculatedAnnotations[row, column] = (MassLeakageKind)reader.ReadInt32();
        state.IsCalculatedMatrixStale = reader.ReadBoolean();
    }

    private static void read_mass_normalization_state(BinaryReader reader, MassNormalizationState state)
    {
        state.RemoveBeadsAndDoublets = reader.ReadBoolean();
        if (reader.ReadBoolean()) state.LinkedOutputGroupId = new Guid(reader.ReadBytes(16));
        int generated_count = reader.ReadInt32();
        for (int index = 0; index < generated_count; index++)
            state.GeneratedSampleIds[new Guid(reader.ReadBytes(16))] = new Guid(reader.ReadBytes(16));
        int row_count = reader.ReadInt32();
        for (int index = 0; index < row_count; index++)
        {
            var row = new MassNormalizationRow
            {
                SampleId = new Guid(reader.ReadBytes(16)),
                BeadTypeId = new Guid(reader.ReadBytes(16)),
                BeadLotId = new Guid(reader.ReadBytes(16)),
                BeadTypeName = read_string(reader),
                BeadLotName = read_string(reader),
                DnaChannel = read_string(reader)
            };
            int reference_count = reader.ReadInt32();
            for (int reference_index = 0; reference_index < reference_count; reference_index++)
                row.References.Add(new MassReferenceSnapshot
                {
                    MassNumber = reader.ReadInt32(),
                    ReferenceIntensity = reader.ReadDouble()
                });
            int gate_count = reader.ReadInt32();
            for (int gate_index = 0; gate_index < gate_count; gate_index++)
            {
                var gate = new MassBeadGateState
                {
                    MassNumber = reader.ReadInt32(),
                    ChannelName = read_string(reader)
                };
                int vertex_count = reader.ReadInt32();
                for (int vertex_index = 0; vertex_index < vertex_count; vertex_index++)
                    gate.Vertices.Add(new Point(reader.ReadDouble(), reader.ReadDouble()));
                row.Gates.Add(gate);
            }
            state.Rows.Add(row);
        }
    }

    private static void write_index_demultiplex_state(BinaryWriter writer, IndexDemultiplexState state)
    {
        write_string_array(writer, state.SelectedChannels.ToArray());
        writer.Write(state.Rows.Count);
        foreach (var row in state.Rows)
        {
            writer.Write(row.SampleId.ToByteArray());
            writer.Write(row.Cutoffs.Count);
            foreach (var cutoff in row.Cutoffs)
            {
                write_string(writer, cutoff.ChannelName);
                writer.Write(cutoff.Cutoff.HasValue);
                if (cutoff.Cutoff.HasValue) writer.Write(cutoff.Cutoff.Value);
                writer.Write(cutoff.IsManual);
                write_string(writer, cutoff.FitError);
                writer.Write(cutoff.FitMaximum);
                writer.Write(cutoff.LinearSlope);
                writer.Write(cutoff.LinearIntercept);
                writer.Write(cutoff.LinearRss);
                writer.Write(cutoff.LogLogisticSlope);
                writer.Write(cutoff.LogLogisticUpper);
                writer.Write(cutoff.LogLogisticMidpoint);
                writer.Write(cutoff.LogLogisticRss);
            }
        }
        writer.Write(state.Subsets.Count);
        foreach (var subset in state.Subsets)
        {
            writer.Write(subset.Mask);
            write_string(writer, subset.Signature);
            write_string(writer, subset.Name);
            writer.Write(subset.IsIncluded);
        }
        writer.Write(state.LinkedOutputGroupId.HasValue);
        if (state.LinkedOutputGroupId.HasValue) writer.Write(state.LinkedOutputGroupId.Value.ToByteArray());
        writer.Write(state.GeneratedSampleIds.Count);
        foreach (var pair in state.GeneratedSampleIds.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            write_string(writer, pair.Key);
            writer.Write(pair.Value.ToByteArray());
        }
    }

    private static void read_index_demultiplex_state(BinaryReader reader, IndexDemultiplexState state)
    {
        foreach (string channel in read_string_array(reader) ?? []) state.SelectedChannels.Add(channel);
        int row_count = reader.ReadInt32();
        for (int row_index = 0; row_index < row_count; row_index++)
        {
            var row = new IndexDemultiplexSampleRow { SampleId = new Guid(reader.ReadBytes(16)) };
            int cutoff_count = reader.ReadInt32();
            for (int cutoff_index = 0; cutoff_index < cutoff_count; cutoff_index++)
            {
                var cutoff = new IndexDemultiplexCutoffState { ChannelName = read_string(reader) };
                if (reader.ReadBoolean()) cutoff.Cutoff = reader.ReadDouble();
                cutoff.IsManual = reader.ReadBoolean();
                cutoff.FitError = read_string(reader);
                cutoff.FitMaximum = reader.ReadDouble();
                cutoff.LinearSlope = reader.ReadDouble();
                cutoff.LinearIntercept = reader.ReadDouble();
                cutoff.LinearRss = reader.ReadDouble();
                cutoff.LogLogisticSlope = reader.ReadDouble();
                cutoff.LogLogisticUpper = reader.ReadDouble();
                cutoff.LogLogisticMidpoint = reader.ReadDouble();
                cutoff.LogLogisticRss = reader.ReadDouble();
                row.Cutoffs.Add(cutoff);
            }
            state.Rows.Add(row);
        }
        int subset_count = reader.ReadInt32();
        for (int index = 0; index < subset_count; index++)
            state.Subsets.Add(new IndexDemultiplexSubsetState
            {
                Mask = reader.ReadInt32(),
                Signature = read_string(reader),
                Name = read_string(reader),
                IsIncluded = reader.ReadBoolean()
            });
        if (reader.ReadBoolean()) state.LinkedOutputGroupId = new Guid(reader.ReadBytes(16));
        int generated_count = reader.ReadInt32();
        for (int index = 0; index < generated_count; index++)
            state.GeneratedSampleIds[read_string(reader)] = new Guid(reader.ReadBytes(16));
    }

    private static void write_sample(BinaryWriter writer, FlowSample sample)
    {
        writer.Write(sample.Id.ToByteArray());
        write_string(writer, sample.Name);
        write_channels(writer, sample.Channels);

        writer.Write(sample.EventCount);
        writer.Write(sample.ChannelCount);
        write_float_matrix_payload(writer, sample.RawEvents);

        writer.Write(sample.Embeddings.Count);
        foreach (var embedding in sample.Embeddings.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            write_string(writer, embedding.Key);
            writer.Write((int)embedding.Value.Kind);
            writer.Write(embedding.Value.Values.Length);
            foreach (float value in embedding.Value.Values)
                writer.Write(value);

            writer.Write(embedding.Value.Categories.Count);
            foreach (var category in embedding.Value.Categories.OrderBy(item => item.Key))
            {
                writer.Write(category.Key);
                write_string(writer, category.Value);
            }
        }

        writer.Write(sample.Metadata.Count);
        foreach (var item in sample.Metadata.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            write_string(writer, item.Key);
            write_string(writer, item.Value);
        }

        write_population_results(writer, sample.Populations);
    }

    private static FlowSample read_sample(BinaryReader reader, IReadOnlyList<GateDefinition> gates)
    {
        Guid id = new Guid(reader.ReadBytes(16));
        string name = read_string(reader);
        var channels = read_channels(reader);

        int row_count = reader.ReadInt32();
        int column_count = reader.ReadInt32();
        var raw_events = read_float_matrix_payload(reader, row_count, column_count);

        var sample = new FlowSample(name, channels, raw_events) { Id = id };
        int embedding_count = reader.ReadInt32();
        for (int index = 0; index < embedding_count; index++)
        {
            string embedding_name = read_string(reader);
            var kind = (EmbeddingValueKind)reader.ReadInt32();
            int value_count = reader.ReadInt32();
            var values = new float[value_count];
            for (int value_index = 0; value_index < value_count; value_index++)
                values[value_index] = reader.ReadSingle();
            var embedding = new EmbeddingData { Kind = kind, Values = values };
            int category_count = reader.ReadInt32();
            for (int category_index = 0; category_index < category_count; category_index++)
                embedding.Categories[reader.ReadInt32()] = read_string(reader);
            sample.Embeddings[embedding_name] = embedding;
        }

        int metadata_count = reader.ReadInt32();
        for (int index = 0; index < metadata_count; index++)
            sample.Metadata[read_string(reader)] = read_string(reader);

        read_population_results(reader, sample.Populations, gates);
        return sample;
    }

    private static void write_channels(BinaryWriter writer, IReadOnlyCollection<ChannelDefinition> channels)
    {
        writer.Write(channels.Count);
        foreach (var channel in channels)
        {
            writer.Write(channel.Index);
            write_string(writer, channel.Name);
            write_string(writer, channel.Label);
            writer.Write(channel.Maximum);
            writer.Write(channel.Gain);
        }
    }

    private static List<ChannelDefinition> read_channels(BinaryReader reader)
    {
        int channel_count = reader.ReadInt32();
        var channels = new List<ChannelDefinition>(channel_count);
        for (int index = 0; index < channel_count; index++)
        {
            channels.Add(new ChannelDefinition(
                reader.ReadInt32(),
                read_string(reader),
                read_string(reader),
                reader.ReadSingle(),
                reader.ReadSingle()));
        }
        return channels;
    }

    private static void write_population_results(BinaryWriter writer, IReadOnlyCollection<PopulationResult> populations)
    {
        writer.Write(populations.Count);
        foreach (var population in populations)
            write_population_result(writer, population);
    }

    private static void write_float_matrix_payload(BinaryWriter writer, float[,] values)
    {
        if (!BitConverter.IsLittleEndian)
        {
            for (int row = 0; row < values.GetLength(0); row++)
            for (int column = 0; column < values.GetLength(1); column++)
                writer.Write(values[row, column]);
            return;
        }

        var buffer = new byte[Buffer.ByteLength(values)];
        Buffer.BlockCopy(values, 0, buffer, 0, buffer.Length);
        writer.Write(buffer);
    }

    private static float[,] read_float_matrix_payload(BinaryReader reader, int row_count, int column_count)
    {
        var values = new float[row_count, column_count];
        if (!BitConverter.IsLittleEndian)
        {
            for (int row = 0; row < row_count; row++)
            for (int column = 0; column < column_count; column++)
                values[row, column] = reader.ReadSingle();
            return values;
        }

        var buffer = new byte[Buffer.ByteLength(values)];
        reader.BaseStream.ReadExactly(buffer);
        Buffer.BlockCopy(buffer, 0, values, 0, buffer.Length);
        return values;
    }

    private static void write_population_result(BinaryWriter writer, PopulationResult population)
    {
        writer.Write(population.Gate.Id.ToByteArray());
        writer.Write((int)population.Region);
        write_int_array(writer, population.EventIndices);
        writer.Write(population.EventCount);

        writer.Write(population.Statistics.Count);
        foreach (var statistic in population.Statistics)
        {
            writer.Write((int)statistic.Kind);
            write_string(writer, statistic.ChannelName);
            writer.Write(statistic.Value);
            write_string(writer, statistic.PythonDisplayName);
        }

        write_population_results(writer, population.Children);
    }

    private static void read_population_results(
        BinaryReader reader,
        ICollection<PopulationResult> target,
        IReadOnlyList<GateDefinition> gates)
    {
        int count = reader.ReadInt32();
        for (int index = 0; index < count; index++)
        {
            var population = read_population_result(reader, gates);
            if (population is not null)
                target.Add(population);
        }
    }

    private static PopulationResult? read_population_result(BinaryReader reader, IReadOnlyList<GateDefinition> gates)
    {
        Guid gate_id = new Guid(reader.ReadBytes(16));
        var region = (PopulationRegion)reader.ReadInt32();
        var event_indices = read_int_array(reader) ?? [];
        int event_count = reader.ReadInt32();
        var gate = find_gate(gates, gate_id);

        int statistic_count = reader.ReadInt32();
        var statistics = new List<StatisticResult>(statistic_count);
        for (int index = 0; index < statistic_count; index++)
        {
            statistics.Add(new StatisticResult
            {
                Kind = (StatisticKind)reader.ReadInt32(),
                ChannelName = read_string(reader),
                Value = reader.ReadDouble(),
                PythonDisplayName = read_string(reader)
            });
        }

        var children = new List<PopulationResult>();
        read_population_results(reader, children, gates);
        if (gate is null)
            return null;

        var population = new PopulationResult
        {
            Gate = gate,
            Region = region,
            EventIndices = event_indices,
            EventCount = event_count
        };
        foreach (var statistic in statistics)
            population.Statistics.Add(statistic);
        foreach (var child in children)
            population.Children.Add(child);
        return population;
    }

    private static GateDefinition? find_gate(IEnumerable<GateDefinition> gates, Guid id)
    {
        foreach (var gate in gates)
        {
            if (gate.Id == id)
                return gate;
            var child = find_gate(gate.Children, id);
            if (child is not null)
                return child;
        }

        return null;
    }

    private static void write_gate(BinaryWriter writer, GateDefinition gate)
    {
        writer.Write(gate.Id.ToByteArray());
        write_string(writer, gate.Name);
        writer.Write((int)gate.Kind);
        write_string(writer, gate.XChannel);
        writer.Write(gate.YChannel is not null);
        if (gate.YChannel is not null)
            write_string(writer, gate.YChannel);
        writer.Write((int)gate.ParentPopulationRegion);

        writer.Write(gate.XMinimum);
        writer.Write(gate.XMaximum);
        write_axis_scale(writer, gate.XScale);
        writer.Write(gate.YMinimum);
        writer.Write(gate.YMaximum);
        write_axis_scale(writer, gate.YScale);

        write_string(writer, gate.PreferredXChannel);
        writer.Write(gate.PreferredYChannel is not null);
        if (gate.PreferredYChannel is not null)
            write_string(writer, gate.PreferredYChannel);
        writer.Write(gate.PreferredXMinimum);
        writer.Write(gate.PreferredXMaximum);
        write_axis_scale(writer, gate.PreferredXScale);
        writer.Write(gate.PreferredYMinimum);
        writer.Write(gate.PreferredYMaximum);
        write_axis_scale(writer, gate.PreferredYScale);
        write_gate_plot_options(
            writer,
            gate.PreferredPlotMode,
            gate.PreferredShowOutlierPoints,
            gate.PreferredDrawLargeDots,
            gate.PreferredShowGridlines,
            gate.PreferredShowGateAnnotations,
            gate.PreferredShowGateAnnotationNames,
            gate.PreferredContourLevelCount,
            gate.PreferredDensitySmoothing,
            gate.PreferredDensityPalette,
            gate.PreferredDotColor);

        writer.Write(gate.SamplePreferredViews.Count);
        foreach (var item in gate.SamplePreferredViews.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            write_string(writer, item.Key);
            write_gate_view_options(writer, item.Value);
        }

        writer.Write(gate.PopulationNames.Count);
        foreach (var item in gate.PopulationNames.OrderBy(item => item.Key))
        {
            writer.Write((int)item.Key);
            write_string(writer, item.Value);
        }

        writer.Write(gate.PopulationPreferredViews.Count);
        foreach (var item in gate.PopulationPreferredViews.OrderBy(item => item.Key))
        {
            writer.Write((int)item.Key);
            write_gate_view_options(writer, item.Value);
        }

        writer.Write(gate.Vertices.Count);
        foreach (var vertex in gate.Vertices)
        {
            writer.Write(vertex.X);
            writer.Write(vertex.Y);
        }

        write_statistics(writer, gate.Statistics);

        writer.Write(gate.IsTreeExpanded);
        writer.Write(gate.BooleanFirstGateId.HasValue);
        if (gate.BooleanFirstGateId.HasValue)
            writer.Write(gate.BooleanFirstGateId.Value.ToByteArray());
        writer.Write((int)gate.BooleanFirstRegion);
        writer.Write(gate.BooleanSecondGateId.HasValue);
        if (gate.BooleanSecondGateId.HasValue)
            writer.Write(gate.BooleanSecondGateId.Value.ToByteArray());
        writer.Write((int)gate.BooleanSecondRegion);

        writer.Write(gate.Children.Count);
        foreach (var child in gate.Children)
            write_gate(writer, child);
    }

    private static GateDefinition read_gate(BinaryReader reader, GateDefinition? parent, int file_version)
    {
        Guid id = new Guid(reader.ReadBytes(16));
        var gate = new GateDefinition
        {
            Id = id,
            Name = read_string(reader),
            Kind = (GateKind)reader.ReadInt32(),
            XChannel = read_string(reader),
            Parent = parent
        };
        if (reader.ReadBoolean())
            gate.YChannel = read_string(reader);
        gate.ParentPopulationRegion = (PopulationRegion)reader.ReadInt32();

        gate.XMinimum = reader.ReadDouble();
        gate.XMaximum = reader.ReadDouble();
        gate.XScale = read_axis_scale(reader);
        gate.YMinimum = reader.ReadDouble();
        gate.YMaximum = reader.ReadDouble();
        gate.YScale = read_axis_scale(reader);

        gate.PreferredXChannel = read_string(reader);
        if (reader.ReadBoolean())
            gate.PreferredYChannel = read_string(reader);
        gate.PreferredXMinimum = reader.ReadDouble();
        gate.PreferredXMaximum = reader.ReadDouble();
        gate.PreferredXScale = read_axis_scale(reader);
        gate.PreferredYMinimum = reader.ReadDouble();
        gate.PreferredYMaximum = reader.ReadDouble();
        gate.PreferredYScale = read_axis_scale(reader);
        read_gate_plot_options(
            reader,
            value => gate.PreferredPlotMode = value,
            value => gate.PreferredShowOutlierPoints = value,
            value => gate.PreferredDrawLargeDots = value,
            value => gate.PreferredShowGridlines = value,
            value => gate.PreferredShowGateAnnotations = value,
            value => gate.PreferredShowGateAnnotationNames = value,
            value => gate.PreferredContourLevelCount = value,
            value => gate.PreferredDensitySmoothing = value,
            value => gate.PreferredDensityPalette = value,
            value => gate.PreferredDotColor = value);

        int sample_view_count = reader.ReadInt32();
        for (int index = 0; index < sample_view_count; index++)
            gate.SamplePreferredViews[read_string(reader)] = read_gate_view_options(reader);

        int population_name_count = reader.ReadInt32();
        for (int index = 0; index < population_name_count; index++)
        {
            var region = (PopulationRegion)reader.ReadInt32();
            gate.PopulationNames[region] = read_string(reader);
        }

        int population_view_count = reader.ReadInt32();
        for (int index = 0; index < population_view_count; index++)
        {
            var region = (PopulationRegion)reader.ReadInt32();
            gate.PopulationPreferredViews[region] = read_gate_view_options(reader);
        }

        int vertex_count = reader.ReadInt32();
        for (int index = 0; index < vertex_count; index++)
            gate.Vertices.Add(new Point(reader.ReadDouble(), reader.ReadDouble()));

        read_statistics(reader, gate.Statistics, file_version);
        gate.IsTreeExpanded = reader.ReadBoolean();
        if (reader.ReadBoolean())
            gate.BooleanFirstGateId = new Guid(reader.ReadBytes(16));
        gate.BooleanFirstRegion = (PopulationRegion)reader.ReadInt32();
        if (reader.ReadBoolean())
            gate.BooleanSecondGateId = new Guid(reader.ReadBytes(16));
        gate.BooleanSecondRegion = (PopulationRegion)reader.ReadInt32();

        int child_count = reader.ReadInt32();
        for (int index = 0; index < child_count; index++)
            gate.Children.Add(read_gate(reader, gate, file_version));

        return gate;
    }

    private static void write_gate_view_options(BinaryWriter writer, GateViewOptions view)
    {
        write_string(writer, view.XChannel);
        writer.Write(view.YChannel is not null);
        if (view.YChannel is not null)
            write_string(writer, view.YChannel);
        writer.Write(view.XMinimum);
        writer.Write(view.XMaximum);
        write_axis_scale(writer, view.XScale);
        writer.Write(view.YMinimum);
        writer.Write(view.YMaximum);
        write_axis_scale(writer, view.YScale);
        write_gate_plot_options(
            writer,
            view.PlotMode,
            view.ShowOutlierPoints,
            view.DrawLargeDots,
            view.ShowGridlines,
            view.ShowGateAnnotations,
            view.ShowGateAnnotationNames,
            view.ContourLevelCount,
            view.DensitySmoothing,
            view.DensityPalette,
            view.DotColor);
    }

    private static GateViewOptions read_gate_view_options(BinaryReader reader)
    {
        var view = new GateViewOptions
        {
            XChannel = read_string(reader)
        };
        if (reader.ReadBoolean())
            view.YChannel = read_string(reader);
        view.XMinimum = reader.ReadDouble();
        view.XMaximum = reader.ReadDouble();
        view.XScale = read_axis_scale(reader);
        view.YMinimum = reader.ReadDouble();
        view.YMaximum = reader.ReadDouble();
        view.YScale = read_axis_scale(reader);
        read_gate_plot_options(
            reader,
            value => view.PlotMode = value,
            value => view.ShowOutlierPoints = value,
            value => view.DrawLargeDots = value,
            value => view.ShowGridlines = value,
            value => view.ShowGateAnnotations = value,
            value => view.ShowGateAnnotationNames = value,
            value => view.ContourLevelCount = value,
            value => view.DensitySmoothing = value,
            value => view.DensityPalette = value,
            value => view.DotColor = value);
        return view;
    }

    private static void write_gate_plot_options(
        BinaryWriter writer,
        PlotMode plot_mode,
        bool show_outlier_points,
        bool draw_large_dots,
        bool show_gridlines,
        bool show_gate_annotations,
        bool show_gate_annotation_names,
        int contour_level_count,
        int density_smoothing,
        PlotColorPalette density_palette,
        DotColorSettings dot_color)
    {
        writer.Write((int)plot_mode);
        writer.Write(show_outlier_points);
        writer.Write(draw_large_dots);
        writer.Write(show_gridlines);
        writer.Write(show_gate_annotations);
        writer.Write(show_gate_annotation_names);
        writer.Write(contour_level_count);
        writer.Write(density_smoothing);
        writer.Write((int)density_palette);
        write_dot_color_settings(writer, dot_color);
    }

    private static void read_gate_plot_options(
        BinaryReader reader,
        Action<PlotMode> set_plot_mode,
        Action<bool> set_show_outlier_points,
        Action<bool> set_draw_large_dots,
        Action<bool> set_show_gridlines,
        Action<bool> set_show_gate_annotations,
        Action<bool> set_show_gate_annotation_names,
        Action<int> set_contour_level_count,
        Action<int> set_density_smoothing,
        Action<PlotColorPalette> set_density_palette,
        Action<DotColorSettings> set_dot_color)
    {
        set_plot_mode((PlotMode)reader.ReadInt32());
        set_show_outlier_points(reader.ReadBoolean());
        set_draw_large_dots(reader.ReadBoolean());
        set_show_gridlines(reader.ReadBoolean());
        set_show_gate_annotations(reader.ReadBoolean());
        set_show_gate_annotation_names(reader.ReadBoolean());
        set_contour_level_count(reader.ReadInt32());
        set_density_smoothing(reader.ReadInt32());
        set_density_palette((PlotColorPalette)reader.ReadInt32());
        set_dot_color(read_dot_color_settings(reader));
    }

    private static void write_dot_color_settings(BinaryWriter writer, DotColorSettings settings)
    {
        write_string(writer, settings.ChannelName);
        writer.Write((int)settings.Palette);
        writer.Write(settings.UseLogScale);
        writer.Write(settings.AvailableMinimum);
        writer.Write(settings.AvailableMaximum);
        writer.Write(settings.RangeMinimum);
        writer.Write(settings.RangeMaximum);
        writer.Write(settings.ClampNegativeValuesToZero);
    }

    private static DotColorSettings read_dot_color_settings(BinaryReader reader)
    {
        string channel_name = read_string(reader);
        var palette = (PlotColorPalette)reader.ReadInt32();
        bool use_log_scale = reader.ReadBoolean();
        double available_minimum = reader.ReadDouble();
        double available_maximum = reader.ReadDouble();
        double range_minimum = reader.ReadDouble();
        double range_maximum = reader.ReadDouble();
        bool clamp_negative_values_to_zero = reader.ReadBoolean();
        var settings = new DotColorSettings
        {
            ChannelName = channel_name,
            Palette = palette
        };
        if (string.IsNullOrWhiteSpace(channel_name))
        {
            settings.SetAvailableRange(double.NaN, double.NaN);
        }
        else
        {
            settings.SetAvailableRangeForChannel(channel_name, available_minimum, available_maximum, clamp_negative_values_to_zero);
            settings.SetRange(range_minimum, range_maximum);
        }
        settings.UseLogScale = use_log_scale;
        return settings;
    }

    private static void write_compensation(BinaryWriter writer, CompensationMatrix compensation)
    {
        write_string(writer, compensation.Name);
        writer.Write(compensation.ChannelNames.Count);
        foreach (string channel_name in compensation.ChannelNames)
            write_string(writer, channel_name);

        int rows = compensation.Values.GetLength(0);
        int columns = compensation.Values.GetLength(1);
        writer.Write(rows);
        writer.Write(columns);
        for (int row = 0; row < rows; row++)
        for (int column = 0; column < columns; column++)
            writer.Write(compensation.Values[row, column]);
    }

    private static CompensationMatrix read_compensation(BinaryReader reader)
    {
        string name = read_string(reader);
        int channel_count = reader.ReadInt32();
        var channel_names = new string[channel_count];
        for (int index = 0; index < channel_count; index++)
            channel_names[index] = read_string(reader);

        int rows = reader.ReadInt32();
        int columns = reader.ReadInt32();
        var values = new float[rows, columns];
        for (int row = 0; row < rows; row++)
        for (int column = 0; column < columns; column++)
            values[row, column] = reader.ReadSingle();

        return CompensationMatrix.Create(name, channel_names, values);
    }

    private static void write_page_layouts(BinaryWriter writer, FlowWorkspace workspace)
    {
        writer.Write(workspace.PageLayouts.Count);
        foreach (var layout in workspace.PageLayouts)
        {
            write_string(writer, layout.Name);
            write_page_elements(writer, workspace, layout);
        }
    }

    private static void read_page_layouts(BinaryReader reader, FlowWorkspace workspace, int file_version)
    {
        int layout_count = reader.ReadInt32();
        for (int index = 0; index < layout_count; index++)
        {
            var layout = new PageLayout { Name = read_string(reader) };
            read_page_elements(reader, workspace, layout, file_version);
        }
    }

    private static void write_platforms(BinaryWriter writer, FlowWorkspace workspace)
    {
        writer.Write(workspace.Platforms.Count);
        foreach (var job in workspace.Platforms)
        {
            writer.Write(job.Id.ToByteArray());
            writer.Write((int)job.Kind);
            write_string(writer, job.Name);
            writer.Write((int)job.Status);
            write_string(writer, job.WarningText);
            writer.Write(job.CurrentStep);

            writer.Write((int)job.Axis.Transform);
            writer.Write(job.Axis.Minimum);
            writer.Write(job.Axis.Maximum);
            write_logicle_parameters(writer, job.Axis.Logicle);

            using (var payload_stream = new MemoryStream())
            using (var payload_writer = new BinaryWriter(payload_stream))
            {
                payload_writer.Write(1);
                PlatformCatalog.Get(job.Kind).WritePayload(payload_writer, job);
                payload_writer.Flush();
                writer.Write(checked((int)payload_stream.Length));
                writer.Write(payload_stream.GetBuffer(), 0, checked((int)payload_stream.Length));
            }

            writer.Write(job.Populations.Count);
            foreach (var selection in job.Populations)
            {
                writer.Write(selection.RowKey.ToByteArray());
                writer.Write(selection.ParentKey.HasValue);
                if (selection.ParentKey.HasValue)
                    writer.Write(selection.ParentKey.Value.ToByteArray());
                writer.Write(selection.GroupId.ToByteArray());
                writer.Write(selection.SampleId.ToByteArray());
                writer.Write(selection.GateId.ToByteArray());
                writer.Write((int)selection.Region);
                write_string(writer, selection.GroupName);
                write_string(writer, selection.SampleName);
                write_string(writer, selection.PopulationName);
                writer.Write(selection.IsSelected);
                writer.Write(selection.IsEnabled);
                writer.Write(selection.IsIndeterminate);
                writer.Write(selection.Depth);
                writer.Write(selection.HasChildren);
                writer.Write(selection.IsExpanded);
                writer.Write(selection.IsPopulation);
                writer.Write(selection.IsPlatformDropped);
                writer.Write(selection.EventCount);
            }

            writer.Write(job.Features.Count);
            foreach (var feature in job.Features)
            {
                writer.Write(feature.RowKey.ToByteArray());
                writer.Write(feature.ParentKey.HasValue);
                if (feature.ParentKey.HasValue)
                    writer.Write(feature.ParentKey.Value.ToByteArray());
                write_string(writer, feature.ChannelName);
                write_string(writer, feature.Label);
                writer.Write(feature.IsSelected);
                writer.Write(feature.IsEnabled);
                writer.Write(feature.IsIndeterminate);
                writer.Write(feature.IsExpanded);
                write_string(writer, feature.GroupName);
                writer.Write(feature.Depth);
                writer.Write(feature.HasChildren);
                writer.Write(feature.IsChannel);
            }

            writer.Write(job.RowMap.Sources.Count);
            foreach (var source in job.RowMap.Sources)
            {
                writer.Write(source.GroupId.ToByteArray());
                writer.Write(source.SampleId.ToByteArray());
                writer.Write(source.GateId.ToByteArray());
                writer.Write((int)source.Region);
            }
            write_int_array(writer, job.RowMap.SourceIds);
            write_int_array(writer, job.RowMap.EventIndices);

            write_float_matrix(writer, job.Compensated);
            write_float_matrix(writer, job.Matrix);
            write_int_array(writer, job is IntegrationPlatform platform_integration ? platform_integration.BatchIds : []);
            write_float_matrix(writer, null);
            write_float_matrix(writer, job is MultivariatePlatform multivariate ? multivariate.Normalized : null);
            write_float_matrix(writer, job.Transformed);
            write_string(writer, "");
            write_platform_results(writer, job);
        }
    }

    private static void read_platforms(BinaryReader reader, FlowWorkspace workspace)
    {
        int job_count = reader.ReadInt32();
        for (int index = 0; index < job_count; index++)
        {
            var id = new Guid(reader.ReadBytes(16));
            var kind = (PlatformKind)reader.ReadInt32();
            var job = PlatformCatalog.Get(kind).CreateModel();
            job.Id = id;
            job.Name = read_string(reader);
            job.Status = (PlatformStatus)reader.ReadInt32();
            job.WarningText = read_string(reader);
            job.CurrentStep = reader.ReadInt32();
            job.Axis.Transform = (PlatformTransformationKind)reader.ReadInt32();
            job.Axis.Minimum = reader.ReadDouble();
            job.Axis.Maximum = reader.ReadDouble();
            job.Axis.Logicle = read_logicle_parameters(reader);
            int payload_length = reader.ReadInt32();
            if (payload_length < 0 || payload_length > reader.BaseStream.Length - reader.BaseStream.Position)
                throw new InvalidDataException("Invalid platform implementation payload length.");
            using (var payload_stream = new MemoryStream(reader.ReadBytes(payload_length), writable: false))
            using (var payload_reader = new BinaryReader(payload_stream))
            {
                int payload_version = payload_reader.ReadInt32();
                if (payload_version != 1)
                    throw new NotSupportedException($"Unsupported platform payload version: {payload_version}.");
                PlatformCatalog.Get(kind).ReadPayload(payload_reader, job, payload_version);
            }

            int population_count = reader.ReadInt32();
            for (int item = 0; item < population_count; item++)
            {
                job.Populations.Add(new PlatformPopulationInput
                {
                    RowKey = new Guid(reader.ReadBytes(16)),
                    ParentKey = reader.ReadBoolean() ? new Guid(reader.ReadBytes(16)) : null,
                    GroupId = new Guid(reader.ReadBytes(16)),
                    SampleId = new Guid(reader.ReadBytes(16)),
                    GateId = new Guid(reader.ReadBytes(16)),
                    Region = (PopulationRegion)reader.ReadInt32(),
                    GroupName = read_string(reader),
                    SampleName = read_string(reader),
                    PopulationName = read_string(reader),
                    IsSelected = reader.ReadBoolean(),
                    IsEnabled = reader.ReadBoolean(),
                    IsIndeterminate = reader.ReadBoolean(),
                    Depth = reader.ReadInt32(),
                    HasChildren = reader.ReadBoolean(),
                    IsExpanded = reader.ReadBoolean(),
                    IsPopulation = reader.ReadBoolean(),
                    IsPlatformDropped = reader.ReadBoolean(),
                    EventCount = reader.ReadInt32()
                });
            }

            int feature_count = reader.ReadInt32();
            for (int item = 0; item < feature_count; item++)
            {
                job.Features.Add(new PlatformFeatureSelection
                {
                    RowKey = new Guid(reader.ReadBytes(16)),
                    ParentKey = reader.ReadBoolean() ? new Guid(reader.ReadBytes(16)) : null,
                    ChannelName = read_string(reader),
                    Label = read_string(reader),
                    IsSelected = reader.ReadBoolean(),
                    IsEnabled = reader.ReadBoolean(),
                    IsIndeterminate = reader.ReadBoolean(),
                    IsExpanded = reader.ReadBoolean(),
                    GroupName = read_string(reader),
                    Depth = reader.ReadInt32(),
                    HasChildren = reader.ReadBoolean(),
                    IsChannel = reader.ReadBoolean()
                });
            }

            int source_count = reader.ReadInt32();
            var row_map_sources = new List<PlatformRowMapSource>(source_count);
            for (int row = 0; row < source_count; row++)
            {
                row_map_sources.Add(new PlatformRowMapSource
                {
                    GroupId = new Guid(reader.ReadBytes(16)),
                    SampleId = new Guid(reader.ReadBytes(16)),
                    GateId = new Guid(reader.ReadBytes(16)),
                    Region = (PopulationRegion)reader.ReadInt32()
                });
            }
            job.RowMap.Set(row_map_sources, read_int_array(reader) ?? [], read_int_array(reader) ?? []);

            job.Compensated = read_float_matrix(reader);
            job.Matrix = read_float_matrix(reader);
            var batch_ids = read_int_array(reader) ?? [];
            var legacy_logicle = read_float_matrix(reader);
            var normalized = read_float_matrix(reader);
            if (job is IntegrationPlatform loaded_integration)
                loaded_integration.BatchIds = batch_ids;
            if (job is MultivariatePlatform multivariate)
                multivariate.Normalized = normalized ?? legacy_logicle;
            job.Transformed = read_float_matrix(reader);
            _ = read_string(reader);
            read_platform_results(reader, job);
            PlatformInitializer.RefreshTransformations(workspace, job);
            workspace.Platforms.Add(job);
        }
    }

    private static void write_platform_results(BinaryWriter writer, Platform job)
    {
        writer.Write(job.ResultTables.Count);
        foreach (var table in job.ResultTables)
        {
            write_string(writer, table.Key);
            write_string(writer, table.Title);
            writer.Write(table.Columns.Length);
            foreach (string column in table.Columns)
                write_string(writer, column);
            writer.Write(table.Rows.Count);
            foreach (var row in table.Rows)
            {
                writer.Write(row.Length);
                foreach (string value in row)
                    write_string(writer, value);
            }
        }

        writer.Write(job.PlotSeries.Count);
        foreach (var series in job.PlotSeries)
        {
            write_string(writer, series.Key);
            write_string(writer, series.Title);
            write_string(writer, series.XLabel);
            write_string(writer, series.YLabel);
            writer.Write(series.SourceId);
            writer.Write((int)series.Role);
            write_double_array(writer, series.X);
            write_double_array(writer, series.Y);
        }

        writer.Write(job.FitCurves.Count);
        foreach (var curve in job.FitCurves)
        {
            write_string(writer, curve.Key);
            write_string(writer, curve.Title);
            write_string(writer, curve.XLabel);
            write_string(writer, curve.YLabel);
            writer.Write(curve.SourceId);
            writer.Write((int)curve.Role);
            writer.Write((int)curve.Kind);
            writer.Write((int)curve.FitTransformation);
            write_logicle_parameters(writer, curve.FitLogicle);
            writer.Write(curve.Normalizer);
            write_double_array(writer, curve.Parameters);
            write_string_array(writer, curve.ModelKeys);
            write_double_array(writer, curve.Weights);
            writer.Write(curve.Intercept);
        }

        writer.Write(job.PlatformStatistics.Count);
        foreach (var statistic in job.PlatformStatistics)
        {
            write_string(writer, statistic.Name);
            write_string(writer, statistic.Value);
        }
    }

    private static void read_platform_results(BinaryReader reader, Platform job)
    {
        int table_count = reader.ReadInt32();
        for (int table_index = 0; table_index < table_count; table_index++)
        {
            var table = new PlatformResultTable
            {
                Key = read_string(reader),
                Title = read_string(reader),
                Columns = read_string_array(reader)
            };
            int row_count = reader.ReadInt32();
            for (int row_index = 0; row_index < row_count; row_index++)
                table.Rows.Add(read_string_array(reader));
            job.ResultTables.Add(table);
        }

        int series_count = reader.ReadInt32();
        for (int series_index = 0; series_index < series_count; series_index++)
        {
            job.PlotSeries.Add(new PlatformPlotSeries
            {
                Key = read_string(reader),
                Title = read_string(reader),
                XLabel = read_string(reader),
                YLabel = read_string(reader),
                SourceId = reader.ReadInt32(),
                Role = (PlatformSeriesRole)reader.ReadInt32(),
                X = read_double_array(reader) ?? [],
                Y = read_double_array(reader) ?? []
            });
        }

        int curve_count = reader.ReadInt32();
        for (int curve_index = 0; curve_index < curve_count; curve_index++)
        {
            var curve = new PlatformFitCurve
            {
                Key = read_string(reader),
                Title = read_string(reader),
                XLabel = read_string(reader),
                YLabel = read_string(reader),
                SourceId = reader.ReadInt32(),
                Role = (PlatformSeriesRole)reader.ReadInt32(),
                Kind = (PlatformFitCurveKind)reader.ReadInt32(),
                FitTransformation = (PlatformTransformationKind)reader.ReadInt32(),
                FitLogicle = read_logicle_parameters(reader),
                Normalizer = reader.ReadDouble(),
                Parameters = read_double_array(reader) ?? [],
                ModelKeys = read_string_array(reader),
                Weights = read_double_array(reader) ?? [],
                Intercept = reader.ReadDouble()
            };
            job.FitCurves.Add(curve);
            if (curve.Role == PlatformSeriesRole.Component)
            {
                if (!job.Components.TryGetValue(curve.Key, out var components))
                {
                    components = new List<PlatformFitCurve>();
                    job.Components[curve.Key] = components;
                }
                components.Add(curve);
            }
            else
            {
                job.Models[curve.Key] = curve;
            }
        }

        int statistic_count = reader.ReadInt32();
        for (int statistic_index = 0; statistic_index < statistic_count; statistic_index++)
        {
            job.PlatformStatistics.Add(new PlatformStatisticResult
            {
                Name = read_string(reader),
                Value = read_string(reader)
            });
        }
    }

    private static void write_page_elements(BinaryWriter writer, FlowWorkspace workspace, PageLayout layout)
    {
        var serializable = layout.Elements
            .Select(element => (Element: element, Reference: create_page_reference(workspace, element), PlatformIndex: platform_index(workspace, element)))
            .Where(item => item.Element.ElementKind != PageElementKind.FlowPlot || item.Reference is not null)
            .Where(item => item.Element.ElementKind != PageElementKind.PopulationHierarchy || item.Reference is not null)
            .Where(item => item.Element.ElementKind is not (PageElementKind.PlatformPlot or PageElementKind.PlatformStatisticTable) || item.PlatformIndex >= 0)
            .ToArray();

        writer.Write(serializable.Length);
        foreach (var item in serializable)
        {
            var element = item.Element;
            writer.Write((int)element.ElementKind);
            writer.Write(element.Id.ToByteArray());
            writer.Write(element.ParentElementId.HasValue);
            if (element.ParentElementId.HasValue)
                writer.Write(element.ParentElementId.Value.ToByteArray());
            if (element.ElementKind == PageElementKind.FlowPlot)
            {
                var reference = item.Reference!.Value;
                writer.Write(reference.GroupIndex);
                writer.Write(reference.SampleIndex);
                writer.Write(reference.GatePath.Length);
                foreach (int gate_index in reference.GatePath)
                    writer.Write(gate_index);
                writer.Write(reference.HasPopulation);
                writer.Write((int)reference.PopulationRegion);
            }
            else if (element.ElementKind is PageElementKind.PlatformPlot or PageElementKind.PlatformStatisticTable)
            {
                var platform = element is PlatformPlotElement platform_plot_element
                    ? platform_plot_element.Platform
                    : ((PlatformStatisticTableElement)element).Platform;
                writer.Write((platform?.Id ?? Guid.Empty).ToByteArray());
                write_string(writer, element is PlatformPlotElement platform_plot ? platform_plot.OutputKey : element is PlatformStatisticTableElement platform_table ? platform_table.OutputKey : "");
            }
            else if (element is PopulationHierarchyElement hierarchy)
            {
                var reference = item.Reference!.Value;
                writer.Write(reference.GroupIndex);
                int selected_sample_index = hierarchy.SelectedSampleId is { } selected_sample_id
                    ? hierarchy.Group!.Samples.ToList().FindIndex(sample => sample.Id == selected_sample_id)
                    : -1;
                writer.Write(selected_sample_index);
            }
            else
            {
                writer.Write(0);
            }

            writer.Write(element.X);
            writer.Write(element.Y);
            writer.Write(element.Size);
            writer.Write(element.Width);
            writer.Write(element.Height);
            write_string(writer, element.Title);
            writer.Write((int)element.PlotMode);
            writer.Write(element.ShowGridlines);
            writer.Write(element.ShowOutlierPoints);
            writer.Write(element.DrawLargeDots);
            writer.Write(element.ShowTickLabels);
            writer.Write(element.UsePseudocolor);
            writer.Write(element.ShowGates);
            writer.Write(element.ShowGateAnnotations);
            writer.Write(element.ShowGateAnnotationNames);
            writer.Write(element.ContourLevelCount);
            writer.Write(element.DensitySmoothing);
            writer.Write((int)element.DensityPalette);
            write_axis_settings(writer, element.XAxis);
            write_axis_settings(writer, element.YAxis);
            write_string(writer, element.DotColor.ChannelName);
            writer.Write((int)element.DotColor.Palette);
            writer.Write(element.DotColor.UseLogScale);
            writer.Write(element.DotColor.AvailableMinimum);
            writer.Write(element.DotColor.AvailableMaximum);
            writer.Write(element.DotColor.RangeMinimum);
            writer.Write(element.DotColor.RangeMaximum);
            if (element is PageAnnotationElement annotation)
                writer.Write(annotation.Color.ToUInt32());
            if (element is PageLineElement line)
            {
                writer.Write(line.StrokeWidth);
                writer.Write((int)line.StrokeStyle);
                writer.Write((int)line.StartEndStyle);
                writer.Write((int)line.EndEndStyle);
                writer.Write(line.StartAtMinimumX);
                writer.Write(line.StartAtMinimumY);
            }
            if (element is PagePolylineElement polyline)
            {
                writer.Write(polyline.Vertices.Count);
                foreach (var vertex in polyline.Vertices)
                {
                    writer.Write(vertex.X);
                    writer.Write(vertex.Y);
                }
            }
            else if (element is PageTextElement text)
            {
                write_string(writer, text.Text);
                writer.Write(text.FontSize);
                write_string(writer, text.FontFamily);
                writer.Write((int)text.FontWeight);
                writer.Write(text.LineHeightRatio);
            }
            else if (element is StatisticTableElement statistic_table)
                write_statistic_table_columns(writer, workspace, statistic_table);
            else if (element is PlatformStatisticTableElement platform_table)
                write_platform_table_column_layouts(writer, platform_table);
        }
    }

    private static void read_page_elements(BinaryReader reader, FlowWorkspace workspace, PageLayout layout, int file_version)
    {
        int count = reader.ReadInt32();
        for (int index = 0; index < count; index++)
        {
            var element_kind = (PageElementKind)reader.ReadInt32();
            var element_id = new Guid(reader.ReadBytes(16));
            Guid? parent_element_id = null;
            if (reader.ReadBoolean())
                parent_element_id = new Guid(reader.ReadBytes(16));

            int group_index = -1;
            int sample_index = -1;
            int[] gate_path = [];
            bool has_population = false;
            var population_region = PopulationRegion.Primary;
            Guid platform_id = Guid.Empty;
            string platform_plot_key = "";
            int hierarchy_group_index = -1;
            int hierarchy_sample_index = -1;
            if (element_kind == PageElementKind.FlowPlot)
            {
                group_index = reader.ReadInt32();
                sample_index = reader.ReadInt32();
                int path_length = reader.ReadInt32();
                gate_path = new int[path_length];
                for (int path_index = 0; path_index < path_length; path_index++)
                    gate_path[path_index] = reader.ReadInt32();
                has_population = reader.ReadBoolean();
                population_region = (PopulationRegion)reader.ReadInt32();
            }
            else if (element_kind is PageElementKind.PlatformPlot or PageElementKind.PlatformStatisticTable)
            {
                platform_id = new Guid(reader.ReadBytes(16));
                platform_plot_key = read_string(reader);
            }
            else if (element_kind == PageElementKind.PopulationHierarchy)
            {
                hierarchy_group_index = reader.ReadInt32();
                hierarchy_sample_index = reader.ReadInt32();
            }
            else
            {
                _ = reader.ReadInt32();
            }

            double x = reader.ReadDouble();
            double y = reader.ReadDouble();
            double size = reader.ReadDouble();
            double width = reader.ReadDouble();
            double height = reader.ReadDouble();
            string title = read_string(reader);
            var plot_mode = (PlotMode)reader.ReadInt32();
            bool show_gridlines = reader.ReadBoolean();
            bool show_outlier_points = reader.ReadBoolean();
            bool draw_large_dots = reader.ReadBoolean();
            bool show_tick_labels = reader.ReadBoolean();
            bool use_pseudocolor = reader.ReadBoolean();
            bool show_gates = reader.ReadBoolean();
            bool show_gate_annotations = reader.ReadBoolean();
            bool show_gate_annotation_names = reader.ReadBoolean();
            int contour_level_count = reader.ReadInt32();
            int density_smoothing = reader.ReadInt32();
            var density_palette = (PlotColorPalette)reader.ReadInt32();
            var x_axis = read_axis_settings(reader);
            var y_axis = read_axis_settings(reader);
            string dot_color_channel = read_string(reader);
            var dot_color_palette = (PlotColorPalette)reader.ReadInt32();
            bool dot_color_use_log_scale = reader.ReadBoolean();
            double dot_color_available_minimum = reader.ReadDouble();
            double dot_color_available_maximum = reader.ReadDouble();
            double dot_color_range_minimum = reader.ReadDouble();
            double dot_color_range_maximum = reader.ReadDouble();

            PagePlotElement element;
            if (element_kind == PageElementKind.FlowPlot)
            {
                if (group_index < 0 || group_index >= workspace.Groups.Count)
                    continue;

                var group = workspace.Groups[group_index];
                var sample = sample_index >= 0 && sample_index < group.Samples.Count
                    ? group.Samples[sample_index]
                    : null;
                var gate = gate_path.Length == 0 ? null : resolve_gate_path(group, gate_path);
                if (gate_path.Length > 0 && gate is null)
                    continue;

                var population = gate is not null && has_population && sample is not null
                    ? find_population(sample.Populations, gate, population_region)
                    : null;
                element = new PagePlotElement
                {
                    Id = element_id,
                    Group = group,
                    Sample = sample,
                    Gate = gate,
                    Population = population,
                    UsesPopulation = has_population,
                    PopulationRegion = population_region,
                    XAxis = x_axis,
                    YAxis = y_axis,
                    DotColor = create_dot_color_settings(dot_color_channel, dot_color_palette, dot_color_use_log_scale, dot_color_available_minimum, dot_color_available_maximum, dot_color_range_minimum, dot_color_range_maximum)
                };
            }
            else if (element_kind == PageElementKind.PlatformPlot)
            {
                var platform = workspace.Platforms.FirstOrDefault(item => item.Id == platform_id);
                if (platform is null)
                    continue;
                element = new PlatformPlotElement
                {
                    Id = element_id,
                    ParentElementId = parent_element_id,
                    Platform = platform,
                    OutputKey = platform_plot_key,
                    XAxis = x_axis,
                    YAxis = y_axis,
                    DotColor = create_dot_color_settings(dot_color_channel, dot_color_palette, dot_color_use_log_scale, dot_color_available_minimum, dot_color_available_maximum, dot_color_range_minimum, dot_color_range_maximum)
                };
            }
            else if (element_kind == PageElementKind.PlatformStatisticTable)
            {
                var platform = workspace.Platforms.FirstOrDefault(item => item.Id == platform_id);
                if (platform is null)
                    continue;
                element = new PlatformStatisticTableElement
                {
                    Id = element_id,
                    ParentElementId = parent_element_id,
                    Platform = platform,
                    OutputKey = platform_plot_key,
                    XAxis = x_axis,
                    YAxis = y_axis,
                    DotColor = create_dot_color_settings(dot_color_channel, dot_color_palette, dot_color_use_log_scale, dot_color_available_minimum, dot_color_available_maximum, dot_color_range_minimum, dot_color_range_maximum)
                };
            }
            else if (element_kind == PageElementKind.PopulationHierarchy)
            {
                if (hierarchy_group_index < 0 || hierarchy_group_index >= workspace.Groups.Count)
                    continue;
                var group = workspace.Groups[hierarchy_group_index];
                Guid? selected_sample_id = hierarchy_sample_index >= 0 && hierarchy_sample_index < group.Samples.Count
                    ? group.Samples[hierarchy_sample_index].Id
                    : null;
                element = new PopulationHierarchyElement
                {
                    Id = element_id,
                    ParentElementId = parent_element_id,
                    Group = group,
                    SelectedSampleId = selected_sample_id,
                    XAxis = x_axis,
                    YAxis = y_axis,
                    DotColor = create_dot_color_settings(dot_color_channel, dot_color_palette, dot_color_use_log_scale, dot_color_available_minimum, dot_color_available_maximum, dot_color_range_minimum, dot_color_range_maximum)
                };
            }
            else if (element_kind == PageElementKind.LineAnnotation)
            {
                element = new PageLineElement
                {
                    Id = element_id,
                    ParentElementId = parent_element_id,
                    XAxis = x_axis,
                    YAxis = y_axis,
                    DotColor = create_dot_color_settings(dot_color_channel, dot_color_palette, dot_color_use_log_scale, dot_color_available_minimum, dot_color_available_maximum, dot_color_range_minimum, dot_color_range_maximum)
                };
            }
            else if (element_kind == PageElementKind.PolylineAnnotation && file_version >= CurrentVersion)
            {
                element = new PagePolylineElement
                {
                    Id = element_id,
                    ParentElementId = parent_element_id,
                    XAxis = x_axis,
                    YAxis = y_axis,
                    DotColor = create_dot_color_settings(dot_color_channel, dot_color_palette, dot_color_use_log_scale, dot_color_available_minimum, dot_color_available_maximum, dot_color_range_minimum, dot_color_range_maximum)
                };
            }
            else if (element_kind == PageElementKind.TextAnnotation)
            {
                element = new PageTextElement
                {
                    Id = element_id,
                    ParentElementId = parent_element_id,
                    XAxis = x_axis,
                    YAxis = y_axis,
                    DotColor = create_dot_color_settings(dot_color_channel, dot_color_palette, dot_color_use_log_scale, dot_color_available_minimum, dot_color_available_maximum, dot_color_range_minimum, dot_color_range_maximum)
                };
            }
            else
            {
                element = new StatisticTableElement
                {
                    Id = element_id,
                    ParentElementId = parent_element_id,
                    XAxis = x_axis,
                    YAxis = y_axis,
                    DotColor = create_dot_color_settings(dot_color_channel, dot_color_palette, dot_color_use_log_scale, dot_color_available_minimum, dot_color_available_maximum, dot_color_range_minimum, dot_color_range_maximum)
                };
            }

            element.X = x;
            element.Y = y;
            element.Size = size;
            element.Title = title;
            element.PlotMode = plot_mode;
            element.ShowGridlines = show_gridlines;
            element.ShowOutlierPoints = show_outlier_points;
            element.DrawLargeDots = draw_large_dots;
            element.ShowTickLabels = show_tick_labels;
            element.UsePseudocolor = use_pseudocolor;
            element.ShowGates = show_gates;
            element.ShowGateAnnotations = show_gate_annotations;
            element.ShowGateAnnotationNames = show_gate_annotation_names;
            element.ContourLevelCount = contour_level_count;
            element.DensitySmoothing = density_smoothing;
            element.DensityPalette = density_palette;
            initialize_dot_color_range(element, reset_selection: false);
            if (element is PageAnnotationElement annotation)
                annotation.Color = Color.FromUInt32(reader.ReadUInt32());
            if (element is PageLineElement line)
            {
                line.StrokeWidth = reader.ReadDouble();
                line.StrokeStyle = (PageLineStrokeStyle)reader.ReadInt32();
                line.StartEndStyle = (PageLineEndStyle)reader.ReadInt32();
                line.EndEndStyle = (PageLineEndStyle)reader.ReadInt32();
                line.StartAtMinimumX = reader.ReadBoolean();
                line.StartAtMinimumY = reader.ReadBoolean();
            }
            if (element is PagePolylineElement polyline)
            {
                int vertex_count = reader.ReadInt32();
                var vertices = new Point[vertex_count];
                for (int vertex_index = 0; vertex_index < vertex_count; vertex_index++)
                    vertices[vertex_index] = new Point(reader.ReadDouble(), reader.ReadDouble());
                polyline.SetVertices(vertices);
            }
            else if (element is PageTextElement text)
            {
                text.Text = read_string(reader);
                text.FontSize = reader.ReadDouble();
                text.FontFamily = read_string(reader);
                text.FontWeight = (PageTextWeight)reader.ReadInt32();
                text.LineHeightRatio = reader.ReadDouble();
            }
            else if (element is StatisticTableElement statistic_table)
                read_statistic_table_columns(reader, workspace, statistic_table);
            else if (element is PlatformStatisticTableElement platform_table)
                read_platform_table_column_layouts(reader, platform_table);
            // Table width is constrained by its visible column layout. Restore that
            // layout before applying the persisted dimensions so hidden columns do
            // not force the element back to its full default width.
            if (element is not PlatformPlotElement plot || !plot.TryResizeHeatmap(width, height))
            {
                element.Width = width;
                element.Height = height;
            }
            layout.Elements.Add(element);
        }
        workspace.PageLayouts.Add(layout);
    }

    private static void initialize_dot_color_range(PagePlotElement element, bool reset_selection)
    {
        if (string.IsNullOrWhiteSpace(element.DotColor.ChannelName) ||
            actual_dot_color_range(element) is not { } range)
            return;

        element.DotColor.SetAvailableRangeForChannel(element.DotColor.ChannelName, range.Minimum, range.Maximum, range.ClampNegativeValuesToZero, force_reset_selection: reset_selection);
    }

    private static (double Minimum, double Maximum, bool ClampNegativeValuesToZero)? actual_dot_color_range(PagePlotElement element)
    {
        if (dot_color_channel_definition(element) is { } channel)
        {
            var theoretical_range = Configuration.DefaultChannelRange(channel.Maximum);
            double theoretical_maximum = double.IsFinite(channel.Maximum) && channel.Maximum > 0
                ? channel.Maximum
                : theoretical_range.Maximum;
            return (0, theoretical_maximum, true);
        }

        double minimum = double.PositiveInfinity;
        double maximum = double.NegativeInfinity;
        int count = 0;
        foreach (var sample in dot_color_samples(element))
        {
            int[]? event_indices = ReferenceEquals(sample, element.Sample) ? element.Population?.EventIndices : null;
            foreach (float value in sample.GetChannelValues(element.DotColor.ChannelName, event_indices))
            {
                if (float.IsNaN(value) || float.IsInfinity(value))
                    continue;

                minimum = Math.Min(minimum, value);
                maximum = Math.Max(maximum, value);
                count++;
            }
        }

        return count > 0 && maximum > minimum ? (minimum, maximum, false) : null;
    }

    private static ChannelDefinition? dot_color_channel_definition(PagePlotElement element) =>
        element.Sample?.Channels.FirstOrDefault(channel => channel.Name == element.DotColor.ChannelName) ??
        element.Group?.Channels.FirstOrDefault(channel => channel.Name == element.DotColor.ChannelName);

    private static IEnumerable<FlowSample> dot_color_samples(PagePlotElement element)
    {
        if (element.Sample is not null)
            yield return element.Sample;
        else if (element.Group is not null)
        {
            foreach (var sample in element.Group.Samples)
                yield return sample;
        }
    }

    private static DotColorSettings create_dot_color_settings(
        string channel_name,
        PlotColorPalette palette,
        bool use_log_scale,
        double available_minimum,
        double available_maximum,
        double range_minimum,
        double range_maximum)
    {
        var settings = new DotColorSettings
        {
            ChannelName = channel_name,
            Palette = palette
        };
        if (string.IsNullOrWhiteSpace(channel_name))
        {
            settings.SetAvailableRange(double.NaN, double.NaN);
        }
        else
        {
            settings.SetAvailableRange(available_minimum, available_maximum);
            settings.SetRange(range_minimum, range_maximum);
        }
        settings.UseLogScale = use_log_scale;
        return settings;
    }

    private static void write_statistic_table_columns(BinaryWriter writer, FlowWorkspace workspace, StatisticTableElement table)
    {
        writer.Write(table.Columns.Count);
        foreach (var column in table.Columns)
        {
            int group_index = column.Group is null ? -1 : workspace.Groups.IndexOf(column.Group);
            writer.Write(group_index);
            writer.Write(column.Gate is not null && column.Group is not null && try_create_gate_path(column.Group.Gates, column.Gate, [], out var gate_path));
            if (column.Gate is not null && column.Group is not null && try_create_gate_path(column.Group.Gates, column.Gate, [], out var path))
            {
                writer.Write(path.Length);
                foreach (int gate_index in path)
                    writer.Write(gate_index);
            }
            int statistic_index = -1;
            if (column.Statistic is not null)
            {
                if (column.Gate is not null)
                    statistic_index = column.Gate.Statistics.IndexOf(column.Statistic);
                else if (column.Group is not null)
                    statistic_index = column.Group.Statistics.IndexOf(column.Statistic);
            }
            writer.Write(statistic_index);
            write_string(writer, column.Title);
        }
    }

    private static void write_platform_table_column_layouts(BinaryWriter writer, PlatformStatisticTableElement table)
    {
        writer.Write(table.ColumnLayouts.Count);
        foreach (var layout in table.ColumnLayouts.OrderBy(item => item.SourceIndex))
        {
            writer.Write(layout.SourceIndex);
            write_string(writer, layout.Name);
            writer.Write(layout.Width);
            writer.Write(layout.IsVisible);
        }
    }

    private static void read_platform_table_column_layouts(BinaryReader reader, PlatformStatisticTableElement table)
    {
        int count = reader.ReadInt32();
        for (int index = 0; index < count; index++)
        {
            table.ColumnLayouts.Add(new PlatformTableColumnLayout
            {
                SourceIndex = reader.ReadInt32(),
                Name = read_string(reader),
                Width = reader.ReadDouble(),
                IsVisible = reader.ReadBoolean()
            });
        }
    }

    private static void read_statistic_table_columns(BinaryReader reader, FlowWorkspace workspace, StatisticTableElement table)
    {
        int column_count = reader.ReadInt32();
        for (int index = 0; index < column_count; index++)
        {
            int group_index = reader.ReadInt32();
            bool has_gate = reader.ReadBoolean();
            int[] gate_path = [];
            if (has_gate)
            {
                int path_length = reader.ReadInt32();
                gate_path = new int[path_length];
                for (int path_index = 0; path_index < path_length; path_index++)
                    gate_path[path_index] = reader.ReadInt32();
            }
            int statistic_index = reader.ReadInt32();
            string title = read_string(reader);
            if (group_index < 0 || group_index >= workspace.Groups.Count)
                continue;
            var group = workspace.Groups[group_index];
            var gate = has_gate ? resolve_gate_path(group, gate_path) : null;
            var statistics = gate?.Statistics ?? group.Statistics;
            if (statistic_index < 0 || statistic_index >= statistics.Count)
                continue;
            table.Columns.Add(new StatisticTableColumn
            {
                Group = group,
                Gate = gate,
                Statistic = statistics[statistic_index],
                Title = title
            });
        }
    }

    private static int platform_index(FlowWorkspace workspace, PagePlotElement element) =>
        element switch
        {
            PlatformPlotElement plot => plot.Platform is null ? -1 : workspace.Platforms.IndexOf(plot.Platform),
            PlatformStatisticTableElement table => table.Platform is null ? -1 : workspace.Platforms.IndexOf(table.Platform),
            _ => -1
        };

    private static void write_recent_file_paths(BinaryWriter writer, FlowWorkspace workspace)
    {
        writer.Write(workspace.RecentFilePaths.Count);
        foreach (string path in workspace.RecentFilePaths)
            write_string(writer, path);
    }

    private static void read_recent_file_paths(BinaryReader reader, FlowWorkspace workspace)
    {
        int count = reader.ReadInt32();
        for (int index = 0; index < count; index++)
        {
            string path = read_string(reader);
            if (!string.IsNullOrWhiteSpace(path))
                workspace.RecentFilePaths.Add(path);
        }
    }

    private static PageElementReference? create_page_reference(FlowWorkspace workspace, PagePlotElement element)
    {
        if (element.Group is null)
            return null;

        int group_index = workspace.Groups.IndexOf(element.Group);
        if (group_index < 0)
            return null;

        int[] gate_path = [];
        if (element.Gate is not null && !try_create_gate_path(element.Group.Gates, element.Gate, [], out gate_path))
            return null;

        int sample_index = element.Sample is null ? -1 : element.Group.Samples.IndexOf(element.Sample);
        if (element.Sample is not null && sample_index < 0)
            return null;

        return new PageElementReference(
            group_index,
            sample_index,
            gate_path,
            element.Gate is not null && element.UsesPopulation,
            element.UsesPopulation ? element.PopulationRegion : PopulationRegion.Primary);
    }

    private static bool try_create_gate_path(IReadOnlyList<GateDefinition> gates, GateDefinition target, int[] prefix, out int[] path)
    {
        for (int index = 0; index < gates.Count; index++)
        {
            var gate = gates[index];
            var current = prefix.Append(index).ToArray();
            if (ReferenceEquals(gate, target))
            {
                path = current;
                return true;
            }

            if (try_create_gate_path(gate.Children, target, current, out path))
                return true;
        }

        path = [];
        return false;
    }

    private static GateDefinition? resolve_gate_path(FlowGroup group, IReadOnlyList<int> path)
    {
        if (path.Count == 0)
            return null;

        IReadOnlyList<GateDefinition> gates = group.Gates;
        GateDefinition? gate = null;
        foreach (int index in path)
        {
            if (index < 0 || index >= gates.Count)
                return null;
            gate = gates[index];
            gates = gate.Children;
        }

        return gate;
    }

    private static PopulationResult? find_population(IEnumerable<PopulationResult> populations, GateDefinition gate, PopulationRegion region)
    {
        foreach (var population in populations)
        {
            if (population.Gate == gate && population.Region == region)
                return population;
            var child = find_population(population.Children, gate, region);
            if (child is not null)
                return child;
        }

        return null;
    }

    private static void write_axis_settings(BinaryWriter writer, AxisSettings axis)
    {
        write_string(writer, axis.ChannelName);
        writer.Write(axis.Minimum);
        writer.Write(axis.Maximum);
        write_axis_scale(writer, axis.Scale);
    }

    private static AxisSettings read_axis_settings(BinaryReader reader) =>
        new()
        {
            ChannelName = read_string(reader),
            Minimum = reader.ReadDouble(),
            Maximum = reader.ReadDouble(),
            Scale = read_axis_scale(reader)
        };

    private static void write_statistics(BinaryWriter writer, IReadOnlyCollection<StatisticDefinition> statistics)
    {
        writer.Write(statistics.Count);
        foreach (var statistic in statistics)
        {
            writer.Write((int)statistic.Kind);
            write_string(writer, statistic.ChannelName);
            write_string(writer, statistic.DisplayName);
            writer.Write(statistic.DenominatorGateId.HasValue);
            if (statistic.DenominatorGateId.HasValue)
                writer.Write(statistic.DenominatorGateId.Value.ToByteArray());
            writer.Write((int)statistic.DenominatorPopulationRegion);
            if (statistic.Kind != StatisticKind.Python)
                continue;

            write_string(writer, statistic.PythonSource);
            write_string(writer, statistic.PythonCallableName);
            writer.Write(statistic.PythonApiVersion);
            write_string(writer, statistic.PythonDisplayName);
            write_string(writer, statistic.PythonParametersJson);
        }
    }

    private static void read_statistics(BinaryReader reader, ICollection<StatisticDefinition> statistics, int file_version)
    {
        int count = reader.ReadInt32();
        for (int index = 0; index < count; index++)
        {
            int serialized_kind = reader.ReadInt32();
            var kind = file_version == LegacyVersion && serialized_kind >= 7
                ? (StatisticKind)(serialized_kind + 1)
                : (StatisticKind)serialized_kind;
            var statistic = new StatisticDefinition
            {
                Kind = kind,
                ChannelName = read_string(reader)
            };
            statistic.DisplayName = read_string(reader);
            if (file_version >= PreviousVersion)
            {
                if (reader.ReadBoolean())
                    statistic.DenominatorGateId = new Guid(reader.ReadBytes(16));
                statistic.DenominatorPopulationRegion = (PopulationRegion)reader.ReadInt32();
            }
            if (statistic.Kind == StatisticKind.Python)
            {
                statistic.PythonSource = read_string(reader);
                statistic.PythonCallableName = read_string(reader);
                statistic.PythonApiVersion = reader.ReadInt32();
                statistic.PythonDisplayName = read_string(reader);
                statistic.PythonParametersJson = read_string(reader);
            }
            statistics.Add(statistic);
        }
    }

    private static void write_axis_scale(BinaryWriter writer, AxisScale scale)
    {
        writer.Write((int)scale.Kind);
        writer.Write(scale.Logicle.T);
        writer.Write(scale.Logicle.W);
        writer.Write(scale.Logicle.M);
        writer.Write(scale.Logicle.A);
        writer.Write(scale.ArcsinhCofactor);
    }

    private static AxisScale read_axis_scale(BinaryReader reader)
    {
        var scale = new AxisScale
        {
            Kind = (CoordinateScaleKind)reader.ReadInt32(),
            Logicle = new LogicleParameters(
                reader.ReadDouble(),
                reader.ReadDouble(),
                reader.ReadDouble(),
                reader.ReadDouble())
        };
        scale.ArcsinhCofactor = reader.ReadDouble();
        return scale;
    }

    private static void write_logicle_parameters(BinaryWriter writer, LogicleParameters parameters)
    {
        writer.Write(parameters.T);
        writer.Write(parameters.W);
        writer.Write(parameters.M);
        writer.Write(parameters.A);
    }

    private static LogicleParameters read_logicle_parameters(BinaryReader reader) =>
        new(reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble());

    private static void write_cytonorm_options(BinaryWriter writer, CytoNormOptions options)
    {
        writer.Write(options.QuantileCount);
        write_double_array(writer, options.Quantiles);
        writer.Write(options.MinimumCellsPerCluster);
        writer.Write((int)options.Goal);
        writer.Write(options.GoalBatch.HasValue);
        if (options.GoalBatch.HasValue)
            writer.Write(options.GoalBatch.Value);
        write_double_array(writer, options.Limits);
    }

    private static CytoNormOptions read_cytonorm_options(BinaryReader reader)
    {
        int quantile_count = reader.ReadInt32();
        var quantiles = read_double_array(reader);
        int minimum_cells = reader.ReadInt32();
        var goal = (CytoNormGoal)reader.ReadInt32();
        int? goal_batch = reader.ReadBoolean() ? reader.ReadInt32() : null;
        var limits = read_double_array(reader);
        return new CytoNormOptions
        {
            QuantileCount = quantile_count,
            Quantiles = quantiles,
            MinimumCellsPerCluster = minimum_cells,
            Goal = goal,
            GoalBatch = goal_batch,
            Limits = limits
        };
    }

    private static void write_float_matrix(BinaryWriter writer, float[,]? matrix)
    {
        writer.Write(matrix is not null);
        if (matrix is null)
            return;
        int rows = matrix.GetLength(0);
        int columns = matrix.GetLength(1);
        writer.Write(rows);
        writer.Write(columns);
        write_float_matrix_payload(writer, matrix);
    }

    private static float[,]? read_float_matrix(BinaryReader reader)
    {
        if (!reader.ReadBoolean())
            return null;
        int rows = reader.ReadInt32();
        int columns = reader.ReadInt32();
        return read_float_matrix_payload(reader, rows, columns);
    }

    private static void write_int_array(BinaryWriter writer, int[]? values)
    {
        writer.Write(values is not null);
        if (values is null)
            return;
        writer.Write(values.Length);
        foreach (int value in values)
            writer.Write(value);
    }

    private static int[]? read_int_array(BinaryReader reader)
    {
        if (!reader.ReadBoolean())
            return null;
        int length = reader.ReadInt32();
        var values = new int[length];
        if (BitConverter.IsLittleEndian)
        {
            var buffer = new byte[Buffer.ByteLength(values)];
            reader.BaseStream.ReadExactly(buffer);
            Buffer.BlockCopy(buffer, 0, values, 0, buffer.Length);
            return values;
        }

        for (int index = 0; index < length; index++)
            values[index] = reader.ReadInt32();
        return values;
    }

    private static void write_double_array(BinaryWriter writer, double[]? values)
    {
        writer.Write(values is not null);
        if (values is null)
            return;
        writer.Write(values.Length);
        foreach (double value in values)
            writer.Write(value);
    }

    private static double[]? read_double_array(BinaryReader reader)
    {
        if (!reader.ReadBoolean())
            return null;
        int length = reader.ReadInt32();
        var values = new double[length];
        if (BitConverter.IsLittleEndian)
        {
            var buffer = new byte[Buffer.ByteLength(values)];
            reader.BaseStream.ReadExactly(buffer);
            Buffer.BlockCopy(buffer, 0, values, 0, buffer.Length);
            return values;
        }

        for (int index = 0; index < length; index++)
            values[index] = reader.ReadDouble();
        return values;
    }

    private static void write_string_array(BinaryWriter writer, string[]? values)
    {
        writer.Write(values?.Length ?? 0);
        if (values is null)
            return;
        foreach (string value in values)
            write_string(writer, value);
    }

    private static string[] read_string_array(BinaryReader reader)
    {
        int length = reader.ReadInt32();
        var values = new string[length];
        for (int index = 0; index < length; index++)
            values[index] = read_string(reader);
        return values;
    }

    private static void write_string(BinaryWriter writer, string? value) =>
        writer.Write(value ?? "");

    private static string read_string(BinaryReader reader) =>
        reader.ReadString();

    private readonly record struct PageElementReference(
        int GroupIndex,
        int SampleIndex,
        int[] GatePath,
        bool HasPopulation,
        PopulationRegion PopulationRegion);
}
