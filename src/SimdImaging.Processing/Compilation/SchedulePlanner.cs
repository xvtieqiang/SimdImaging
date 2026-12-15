using SimdImaging.Abstractions;
using SimdImaging.Processing.Contracts;
using SimdImaging.Processing.Fusion;
using SimdImaging.Processing.Geometry;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Processing.Compilation;

/// <summary>Bounded Pareto search over legal contiguous intervals. Each label owns its actual layout.
/// Keep both ends of a cost/space frontier so a cheap prefix cannot crowd out a feasible suffix.</summary>
internal sealed class SchedulePlanner
{
    private const int Lookback = 8;
    private sealed record Label(Label? Previous, PhysicalSegment Segment, SchedulePrice Price, long Bytes)
    {
        internal PhysicalSegment[] Trace()
        {
            var count = 0;
            for (var link = this; link.Previous is not null; link = link.Previous) count++;
            var result = new PhysicalSegment[count];
            for (var link = this; link.Previous is not null; link = link.Previous) result[--count] = link.Segment;
            return result;
        }
    }

    private readonly IReadOnlyList<PlanStep> _steps;
    private readonly PhysicalRun.Key _key;
    private readonly ImageRect[]? _bounds;
    private readonly int _defaultRows;
    private readonly int _bpp;
    private readonly bool _stream;
    private readonly bool _borrowSource;
    private bool Pumped => _bounds is not null;

    private SchedulePlanner(IReadOnlyList<PlanStep> steps, PhysicalRun.Key key, ImageRect[]? bounds, bool stream = false, bool borrowSource = false)
    {
        _steps = steps;
        _stream = stream;
        _borrowSource = borrowSource;
        _key = key;
        _bounds = bounds;
        _bpp = key.Format.BytesPerPixel();
        _defaultRows = bounds is null ? ProcessingPlan.ResolveBandRows(key.Width, key.Height, steps, key.BandRows, key.Degree) : 0;
    }

    internal static PhysicalSegment[] Frame(IReadOnlyList<PlanStep> steps, PhysicalRun.Key key) =>
        new SchedulePlanner(steps, key, null).Select(null);

    internal static PhysicalSegment[] Pump(IReadOnlyList<PlanStep> steps, PhysicalRun.Key key, ImageRect[] bounds,
        bool stream, bool borrowSource = false, List<PhysicalSegment[]>? alternatives = null) =>
        new SchedulePlanner(steps, key, bounds, stream, borrowSource).Select(alternatives);

    private bool Fits(long bytes) => _key.Limit <= 0 || bytes <= _key.Limit;

    private bool Prefer(Label a, Label b)
    {
        if (!Fits(a.Bytes) || !Fits(b.Bytes)) return a.Bytes < b.Bytes || a.Bytes == b.Bytes && a.Price.Score < b.Price.Score;
        if (a.Price.Score != b.Price.Score) return a.Price.Score < b.Price.Score;
        if (a.Segment.Count == b.Segment.Count && a.Segment.Bands != b.Segment.Bands)
            return a.Segment.Bands < b.Segment.Bands;
        return a.Bytes < b.Bytes;
    }

    private static void Thin(List<Label> labels)
    {
        if (labels.Count <= Lookback) return;
        labels.Sort(static (a, b) => a.Bytes.CompareTo(b.Bytes));
        var last = labels.Count - 1;
        for (var i = 1; i < Lookback; i++) labels[i] = labels[i * last / (Lookback - 1)];
        labels.RemoveRange(Lookback, labels.Count - Lookback);
    }

    private PhysicalSegment[] Select(List<PhysicalSegment[]>? alternatives)
    {
        var fronts = new List<Label>[_steps.Count + 1];
        fronts[0] = [new(null, default, default, 0)];
        foreach (var (first, count) in FusionPlanner.Segment(_steps, 0, _steps.Count, _key.AllowFusion))
        {
            for (var end = _key.ForceFusion ? first + count : first + 1; end <= first + count; end++)
            {
                var frontier = fronts[end] = new();
                var cuts = new List<Label>();
                // A producer block changes the next Resize's ring and team. Preserve each possible
                // block height through the section boundary even if its producer alone is slower.
                var outputs = alternatives is not null && end == _steps.Count ? new Dictionary<int, List<Label>>() : null;
                var length = end - first;
                var choices = _key.ForceFusion ? 1 : Math.Min(length, Lookback) + (end == first + count && length > Lookback ? 1 : 0);
                for (var n = 1; n <= choices; n++)
                {
                    var start = _key.ForceFusion || n > Lookback ? first : end - n;
                    Label? best = null;
                    void Visit(PhysicalSegment segment)
                    {
                        var bytes = checked(segment.Layout.WindowBytes + segment.Scratch.PeakBytes);
                        if (_stream && end == _steps.Count) bytes = checked(bytes + (long)_key.Width * segment.Rows * _bpp);
                        foreach (var prefix in fronts[start])
                        {
                            var live = Pumped ? checked(prefix.Bytes + bytes) : Math.Max(prefix.Bytes, checked(FrameBytes(start) + bytes));
                            var price = prefix.Price + segment.Cost.Price;
                            // Avoid allocating labels that cannot improve any continuation.
                            var bucket = frontier;
                            if (outputs is not null && !outputs.TryGetValue(segment.Rows, out bucket))
                                outputs.Add(segment.Rows, bucket = new());
                            var dominated = false;
                            for (var i = bucket.Count - 1; i >= 0; i--)
                            {
                                var other = bucket[i];
                                if (other.Bytes <= live && other.Price.Score <= price.Score &&
                                    (other.Price.Score < price.Score || other.Segment.Bands <= segment.Bands))
                                { dominated = true; break; }
                                if (other.Bytes >= live && other.Price.Score >= price.Score &&
                                    (other.Price.Score > price.Score || other.Segment.Bands >= segment.Bands))
                                    bucket.RemoveAt(i);
                            }
                            if (dominated && best is not null && best.Price.Score <= price.Score && Fits(best.Bytes)) continue;
                            var label = new Label(prefix, segment, price, live);
                            if (!dominated) bucket.Add(label);
                            if (best is null || Prefer(label, best)) best = label;
                        }
                    }
                    Candidates(start, end - start, Visit);
                    cuts.Add(best!);
                }
                if (outputs is not null)
                {
                    foreach (var bucket in outputs.Values) { Thin(bucket); frontier.AddRange(bucket); }
                }
                else Thin(frontier);
                // Sensitivity is conditional on fixed layouts. A slower retained label may be chosen
                // for a smaller downstream budget. Only compare cuts that would fit the same envelope.
                for (var i = 0; i < frontier.Count; i++)
                {
                    var label = frontier[i];
                    if (!Fits(label.Bytes)) continue;
                    var range = new PriceInterval();
                    foreach (var other in cuts)
                    {
                        if (label.Segment.First == other.Segment.First || !Fits(other.Bytes)) continue;
                        if (other.Price.Score < label.Price.Score) { range = default; break; }
                        range = range.Intersect(label.Price, other.Price);
                    }
                    if (range.Alternatives != 0)
                        frontier[i] = label with { Segment = label.Segment with { PrefixPrices = range } };
                }
            }
        }
        var final = fronts[^1];
        var winner = final[0];
        foreach (var label in final)
        {
            if (Prefer(label, winner)) winner = label;
            alternatives?.Add(label.Trace());
        }
        return winner.Trace();
    }

    private long FrameBytes(int first) => checked((first == 0 ? 2L : 3L) * _key.Width * _key.Height * _bpp);

    private void Candidates(int first, int count, Action<PhysicalSegment> visit)
    {
        var (width, height) = (_key.Width, _key.Height);
        var step = _steps[first];
        var single = step.Definition.Contract.Requirements.Threading == ThreadSafety.SingleThread;
        var whole = !FusionPlanner.IsBandable(step);
        if (!Pumped && count == 1)
        {
            var rows = whole ? height : Math.Min(height, _defaultRows);
            var bands = 1 + (height - 1) / rows;
            var workers = single ? 1 : Math.Min(_key.Degree, height);
            var separable = step.HaloY > 0 && step.Definition.Kernels.SeparableKernel is not null;
            if (!whole && !single)
            {
                if (_key.BandRows == 0 && (!_key.ExplicitSingle || separable))
                {
                    bands = ProcessingPlan.StepwiseBandCountFor(height, rows, _key.Degree);
                    rows = 1 + (height - 1) / bands;
                }
                workers = Math.Min(_key.Degree, bands);
            }
            var read = (int)Math.Min(height, rows + 2L * step.HaloY);
            var scratch = WorkingSetBudget.BindScratch(step, width, height, read, _key.Format, workers, whole);
            visit(new(first, 1, rows, bands, workers, whole, default, scratch,
                ScheduleCost.Rows(step, width, height, workers, rows, _bpp, first > 0)));
            if (!separable || single || whole || _key.Degree == 1 || _key.BandRows != 0) return;
        }
        var target = _bounds?[first + count] ?? new ImageRect(0, 0, width, height);
        var sourceWidth = _bounds?[first].Width ?? target.Width;
        var maximum = FusionDecision.BlockRows(_steps, first, count, sourceWidth, target.Height,
            _bpp, _key.Degree, Pumped, out var minimum);
        if (_key.BandRows > 0) maximum = minimum = Math.Min(target.Height, _key.BandRows);
        void Layout(RowChainGroup.Layout layout, ScheduleCost cost)
        {
            var block = layout.BlockRows;
            visit(new(first, count, block, 1 + (target.Height - 1) / block, layout.Owners, false, layout, layout.Scratch, cost));
        }
        void Enumerate(int rows) => RowChainGroup.Plan(target.Width, height, _key.Format, _steps, first, count,
            rows, _key.Degree, sourceWidth, Pumped, target.Height, _bounds, visit: Layout, borrowSource: _borrowSource);
        // Dyadic tiles and the resize consumer's native batch avoid a pixel-size threshold.
        // A frame with a single ring has no bulk windows or per-block publications.
        for (var rows = maximum; ; rows = Math.Max(minimum, rows / 2))
        {
            Enumerate(rows);
            if (rows <= minimum || !Pumped && count == 1) break;
        }
        if (_stream && maximum > ResizeWorkspace.OutputBatchRows && minimum <= ResizeWorkspace.OutputBatchRows &&
            maximum / 2 != ResizeWorkspace.OutputBatchRows) Enumerate(ResizeWorkspace.OutputBatchRows);
    }
}
