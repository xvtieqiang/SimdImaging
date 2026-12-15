using SimdImaging.Abstractions;
using SimdImaging.Processing.Fusion;
using SimdImaging.Processing.Geometry;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Processing.Compilation;

/// <summary>Section-level composition of the same row frontiers. Pull stages coexist. Keep the
/// producing block height in the state until its dependent resize has bound its borrowed ring.</summary>
internal static class StreamPlanner
{
    private sealed record Label(Label? Previous, PhysicalSection? Section, long Bytes, double Score);

    internal static (PhysicalSection[] Sections, long Target) Bind(PipelineRecipe recipe,
        IReadOnlyList<SectionState> states, ProcessingPlan?[] operators, ExecuteOptions options, long limit, int explicitRows)
    {
        var result = new PhysicalSection[states.Count];
        var variable = explicitRows == 0 && states.Count > 1;
        var hasResize = variable && states.Any(s => s.Sampling is not null);
        var degree = RowParallel.ResolveDegree(options.MaxDegreeOfParallelism);
        var execute = options with { MaxWorkingBytes = limit };
        List<Label> current = [new(null, null, 0, 0)];
        // Keep a complete feasible incumbent outside the sampled frontiers. Its memory
        // envelope alone cannot protect its score if a prefix is thinned before the last join.
        Label? incumbent = hasResize ? current[0] : null;
        for (var i = 0; i < states.Count; i++)
        {
            var state = states[i];
            PhysicalSection? reference = null;
            var referenceRows = incumbent?.Section?.Rows?.Layout.BlockRows ?? 0;
            var step = recipe.Steps[state.RecipeIndex];
            var next = new Dictionary<int, List<Label>>();
            var feedsResize = i + 1 < states.Count && states[i + 1].Sampling is not null;
            void Extend(Label prefix, PhysicalSection section, double cost)
            {
                var rows = feedsResize ? section.Rows?.Layout.BlockRows ?? 0 : 0;
                if (!next.TryGetValue(rows, out var bucket)) next.Add(rows, bucket = new());
                var bytes = checked(prefix.Bytes + (section.Rows?.Bytes ?? section.Scratch));
                var score = prefix.Score + cost;
                for (var j = bucket.Count - 1; j >= 0; j--)
                {
                    var other = bucket[j];
                    if (other.Bytes <= bytes && other.Score <= score) return;
                    if (other.Bytes >= bytes && other.Score >= score) bucket.RemoveAt(j);
                }
                bucket.Add(new(prefix, section, bytes, score));
            }

            if (operators[i] is { } plan)
            {
                var borrowSource = plan.Steps.Count == 1 && i > 0 && states[i - 1].Sampling is not null;
                var choices = new List<PhysicalRows>();
                var rows = PhysicalRows.Bind(plan, state.InputWidth, state.InputHeight, state.InputFormat, execute,
                    alternatives: variable ? choices : null, borrowSource: borrowSource);
                if (!variable) choices.Add(rows);
                PhysicalSection Section(PhysicalRows layout) => new(state, degree, layout.ScratchBytes, layout.Undeclared, plan, Rows: layout);
                if (hasResize)
                {
                    // One native output batch per row edge is a reproducible space envelope. The
                    // search may redistribute those bytes between any stages of the complete pull chain.
                    var quantum = Math.Max(ResizeWorkspace.OutputBatchRows, plan.Steps.Max(s => s.Definition.MinBandRows));
                    var referencePlan = ProcessingPlan.FromCompiled(plan.Steps, quantum);
                    var baseline = PhysicalRows.Bind(referencePlan, state.InputWidth, state.InputHeight, state.InputFormat, execute,
                        borrowSource: borrowSource);
                    reference = Section(baseline);
                    choices.Add(baseline);
                }
                foreach (var layout in choices)
                {
                    var section = Section(layout);
                    var cost = layout.Segments.Sum(g => g.Cost.Score);
                    foreach (var prefix in current) Extend(prefix, section, cost);
                }
            }
            else
            {
                var variants = new Dictionary<int, PhysicalSection?>();
                ResizeWorkspace.BudgetRefusal? refusal = null;
                PhysicalSection? BindGeometry(int rows)
                {
                    if (variants.TryGetValue(rows, out var cached)) return cached;
                    // A provisional global limit belongs to the complete path. A real stage
                    // refusal eliminates just this producer height, including the reference.
                    try
                    {
                        return variants[rows] = PhysicalSection.Bind(state, step, null, ExecutionBackend.Stream, options, false, rows);
                    }
                    catch (ResizeWorkspace.BudgetRefusal error) when (variable && rows > 0)
                    {
                        refusal = error;
                        return variants[rows] = null;
                    }
                }
                if (incumbent is not null) reference = BindGeometry(state.Sampling is null ? 0 : referenceRows);
                foreach (var prefix in current)
                {
                    var rows = state.Sampling is null ? 0 : prefix.Section?.Rows?.Layout.BlockRows ?? 0;
                    if (BindGeometry(rows) is { } section) Extend(prefix, section, section.StreamResize?.Price.Score ?? 0);
                }
                if (next.Count == 0) throw refusal!;
            }
            if (incumbent is not null)
            {
                incumbent = reference is null ? null : new(incumbent, reference,
                    checked(incumbent.Bytes + (reference.Rows?.Bytes ?? reference.Scratch)),
                    incumbent.Score + (reference.Rows?.Segments.Sum(g => g.Cost.Score) ?? reference.StreamResize?.Price.Score ?? 0));
            }
            current = [];
            foreach (var bucket in next.Values)
            {
                // Bound the width of generated pipelines, preserving both time and space extrema.
                const int width = 8;
                // No subsequent join can inflate the final frontier. Keep all terminal
                // candidates until the exact target and caller budget have been applied.
                if (i == states.Count - 1 || bucket.Count <= width) current.AddRange(bucket);
                else
                {
                    bucket.Sort(static (a, b) => a.Bytes.CompareTo(b.Bytes));
                    for (var k = 0; k < width; k++) current.Add(bucket[k * (bucket.Count - 1) / (width - 1)]);
                }
            }
        }
        var target = incumbent?.Bytes ?? 0;
        var ceiling = limit > 0 ? limit : long.MaxValue;
        if (target > 0) ceiling = Math.Min(ceiling, target);
        var selected = incumbent ?? current[0];
        foreach (var candidate in current)
        {
            var better = candidate.Bytes > ceiling || selected.Bytes > ceiling
                ? candidate.Bytes < selected.Bytes || candidate.Bytes == selected.Bytes && candidate.Score < selected.Score
                : candidate.Score < selected.Score || candidate.Score == selected.Score && candidate.Bytes < selected.Bytes;
            if (better) selected = candidate;
        }
        for (var i = states.Count - 1; i >= 0; i--, selected = selected.Previous!) result[i] = selected.Section!;
        return (result, target);
    }
}
