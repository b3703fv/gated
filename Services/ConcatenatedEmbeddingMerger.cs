using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using gated.Models;

namespace gated.Services;

internal static class ConcatenatedEmbeddingMerger
{
    public static Dictionary<string, EmbeddingData> Merge(
        IReadOnlyList<(IReadOnlyDictionary<string, EmbeddingData> Embeddings, int[] Indices)> sources)
    {
        int count = sources.Sum(source => source.Indices.Length);
        var result = new Dictionary<string, EmbeddingData>(StringComparer.Ordinal);
        var names = sources.SelectMany(source => source.Embeddings.Keys)
            .Where(name => !string.Equals(name, "Populations", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal);

        foreach (string name in names)
        {
            var present = sources.Where(source => source.Embeddings.ContainsKey(name))
                .Select(source => source.Embeddings[name]).ToArray();
            var kind = present[0].Kind;
            if (present.Any(embedding => embedding.Kind != kind))
                throw new InvalidOperationException($"Embedding '{name}' has incompatible value types across the selected samples.");

            var merged = new EmbeddingData { Kind = kind, Values = Enumerable.Repeat(float.NaN, count).ToArray() };
            bool categorical = kind == EmbeddingValueKind.Integer && present.Any(embedding => embedding.Categories.Count > 0);
            var idsByLabel = new Dictionary<string, int>(StringComparer.Ordinal);
            int nextId = 1;
            int categoryId(string label)
            {
                if (idsByLabel.TryGetValue(label, out int id)) return id;
                id = nextId++;
                idsByLabel.Add(label, id);
                merged.Categories.Add(id, label);
                return id;
            }

            if (categorical)
                foreach (var embedding in present)
                    foreach (var category in embedding.Categories.OrderBy(item => item.Key))
                        categoryId(category.Value);

            int target = 0;
            foreach (var source in sources)
            {
                if (!source.Embeddings.TryGetValue(name, out var embedding))
                {
                    target += source.Indices.Length;
                    continue;
                }
                foreach (int index in source.Indices)
                {
                    if (index >= 0 && index < embedding.Values.Length)
                    {
                        float value = embedding.Values[index];
                        if (!categorical || !float.IsFinite(value))
                            merged.Values[target] = value;
                        else if (value >= int.MinValue && (double)value <= int.MaxValue)
                        {
                            int id = Convert.ToInt32(value);
                            string label = embedding.Categories.TryGetValue(id, out string? category)
                                ? category : id.ToString(CultureInfo.InvariantCulture);
                            merged.Values[target] = categoryId(label);
                        }
                    }
                    target++;
                }
            }
            result.Add(name, merged);
        }
        return result;
    }
}
