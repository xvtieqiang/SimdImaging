using System.Runtime.InteropServices;
using OpenCvSharp;

internal static class EngineScreen
{
    internal static readonly (int Width, int Height, int Degree, string Alpha)[] Scenarios =
    [
        (640, 360, 1, "opaque"), (640, 360, 16, "opaque"), (640, 360, 16, "mixed"),
        (1920, 1080, 1, "opaque"), (1920, 1080, 16, "opaque"), (1920, 1080, 16, "mixed"),
    ];

    internal static List<Operation> Cases(int width, int height, string alpha)
    {
        var cases = new List<Operation>();
        if (alpha == "opaque")
        {
            cases.Add(new("gaussian-blur", 1, 1, width, height));
            cases.Add(new("box-blur", 1, 1, width, height));
            cases.Add(new("resize-bicubic", 1, 2, width / 2, height / 2));
            cases.Add(new("point-pair", 1, 1, width, height));
        }
        cases.Add(new("blur-pair", 1, 1, width, height));
        cases.Add(new("blur-resize-blur", 1, 2, width / 2, height / 2));
        return cases;
    }
}

// OpenCV public array operations only. Reuse covers every image in the chain, including intermediates.
internal sealed class OpenCvWorkload : IDisposable
{
    private readonly Mat _source;
    private readonly Operation _op;
    private readonly Mat? _first, _second, _invert, _brighten;
    internal Mat Result { get; }

    internal OpenCvWorkload(Mat source, Operation op)
    {
        _source = source;
        _op = op;
        Result = NewOutput();
        try
        {
            if (op.Name is "point-pair" or "blur-pair" or "blur-wide" or "blur-resize-blur") _first = NewIntermediate();
            if (op.Name == "blur-resize-blur") _second = NewOutput();
            if (op.Name == "point-pair")
            {
                _invert = Table(v => 255 - v);
                _brighten = Table(v => Math.Min(255, v + 16));
            }
        }
        catch { Dispose(); throw; }
    }

    private static Mat Table(Func<int, int> rgb)
    {
        var bytes = new byte[256 * 4];
        for (var i = 0; i < 256; i++)
        {
            bytes[4 * i] = bytes[4 * i + 1] = bytes[4 * i + 2] = (byte)rgb(i);
            bytes[4 * i + 3] = (byte)i;
        }
        var table = new Mat(1, 256, MatType.CV_8UC4);
        Marshal.Copy(bytes, 0, table.Data, bytes.Length);
        return table;
    }

    private Mat NewIntermediate() => new(_source.Rows, _source.Cols, MatType.CV_8UC4);
    private Mat NewOutput() => new(_op.Height, _op.Width, MatType.CV_8UC4);
    private static void Gaussian(Mat input, Mat output) =>
        Cv2.GaussianBlur(input, output, new Size(19, 19), 3, 3, BorderTypes.Replicate);
    private static void Box(Mat input, Mat output) =>
        Cv2.Blur(input, output, new Size(7, 7), borderType: BorderTypes.Replicate);
    private void Resize(Mat input, Mat output) => Cv2.Resize(input, output, new Size(_op.Width, _op.Height), 0, 0,
        _op.Name == "resize-bilinear" ? InterpolationFlags.Linear : InterpolationFlags.Cubic);

    internal void Reuse() => Run(Result, _first, _second);

    internal void Allocate()
    {
        using var first = _first is null ? null : NewIntermediate();
        using var second = _second is null ? null : NewOutput();
        using var output = NewOutput();
        Run(output, first, second);
    }

    private void Run(Mat output, Mat? first, Mat? second)
    {
        switch (_op.Name)
        {
            case "gaussian-blur": Gaussian(_source, output); break;
            case "box-blur": Box(_source, output); break;
            case "resize-bilinear" or "resize-bicubic": Resize(_source, output); break;
            case "point-pair":
                Cv2.LUT(_source, _invert!, first!);
                Cv2.LUT(first!, _brighten!, output);
                break;
            case "blur-wide":
                Gaussian(_source, first!);
                Cv2.Blur(first!, output, new Size(25, 25), borderType: BorderTypes.Replicate);
                break;
            case "blur-pair":
                Gaussian(_source, first!);
                Box(first!, output);
                break;
            case "blur-resize-blur":
                Gaussian(_source, first!);
                Resize(first!, second!);
                Box(second!, output);
                break;
            default: throw new InvalidOperationException($"Unknown OpenCV operation {_op.Name}.");
        }
    }

    public void Dispose()
    {
        _brighten?.Dispose();
        _invert?.Dispose();
        _second?.Dispose();
        _first?.Dispose();
        Result.Dispose();
    }
}
