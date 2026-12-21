using System.Diagnostics;
using System.Globalization;
using SimdImaging;
using SimdImaging.Abstractions;

namespace SimdImaging.Streaming;

/// <summary>
/// Minimal 8K streaming transcode demo. With no arguments it generates a synthetic 8K PNG and runs the
/// transcode in a fresh child process, so the printed working-set delta is a cold-process reading.
/// Pass an input path (and optionally an output path) to transcode your own file instead.
/// </summary>
internal static class Program
{
    private const int DefaultWidth = 7680;
    private const int DefaultHeight = 4320;

    private static int Main(string[] args)
    {
        if (args.Length >= 3 && args[0] == "--transcode")
            return TranscodeChild(args[1], args[2]);

        if (args.Length > 2)
        {
            Console.Error.WriteLine("usage: SimdImaging.Streaming [input [output]]");
            return 2;
        }

        string? temporary = null;
        try
        {
            var input = args.Length >= 1 ? args[0] : null;
            var output = args.Length >= 2 ? args[1] : null;
            if (input is null)
            {
                temporary = Directory.CreateTempSubdirectory("simd-streaming-").FullName;
                input = Path.Combine(temporary, "input-8k.png");
                output ??= Path.Combine(temporary, "output-8k.png");
                Console.WriteLine(
                    $"generating synthetic {DefaultWidth}x{DefaultHeight} PNG " +
                    $"({MiB((long)DefaultWidth * DefaultHeight * 4)} decoded)...");
                Generate(input);
            }

            output ??= Path.ChangeExtension(input, ".out.png");
            return RunChild(input, output);
        }
        finally
        {
            if (temporary is not null)
            {
                try
                {
                    Directory.Delete(temporary, recursive: true);
                }
                catch (IOException)
                {
                    // Best effort: the demo result has already been printed.
                }
            }
        }
    }

    private static void Generate(string path)
    {
        using var image = Image.Create(DefaultWidth, DefaultHeight, WorkingFormat.Rgba8);
        var pixels = image.WritablePixels;
        for (var y = 0; y < DefaultHeight; y++)
        {
            var row = pixels.Slice(y * DefaultWidth * 4, DefaultWidth * 4);
            for (var x = 0; x < DefaultWidth; x++)
            {
                var i = x * 4;
                row[i] = (byte)(x * 255 / DefaultWidth);
                row[i + 1] = (byte)(y * 255 / DefaultHeight);
                row[i + 2] = (byte)((x + y) & 0xFF);
                row[i + 3] = 255;
            }
        }

        Image.Save(image, path);
    }

    private static int RunChild(string input, string output)
    {
        var self = Environment.ProcessPath!;
        var start = new ProcessStartInfo(self)
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };

        // `dotnet run` launches the apphost; `dotnet SimdImaging.Streaming.dll` needs the assembly first.
        if (!Path.GetFileNameWithoutExtension(self).Equals("SimdImaging.Streaming", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add("--transcode");
        start.ArgumentList.Add(input);
        start.ArgumentList.Add(output);

        using var process = Process.Start(start)!;
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Console.Write(text);
        return process.ExitCode;
    }

    private static int TranscodeChild(string input, string output)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        using var process = Process.GetCurrentProcess();
        process.Refresh();
        var baseline = process.WorkingSet64;
        long peak = baseline;
        var gate = new object();
        using var cancel = new CancellationTokenSource();
        var sampler = Task.Run(() =>
        {
            while (!cancel.IsCancellationRequested)
            {
                process.Refresh();
                var current = process.WorkingSet64;
                lock (gate)
                {
                    if (current > peak)
                        peak = current;
                }

                Thread.Sleep(1);
            }
        });

        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var stopwatch = Stopwatch.StartNew();
        var report = ImageTranscode.From(input).Run(output);
        stopwatch.Stop();
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;

        cancel.Cancel();
        sampler.Wait();

        Console.WriteLine($"input:   {input}");
        Console.WriteLine($"output:  {output}");
        Console.WriteLine(
            $"mode:    {report.Mode} (reader streaming={report.ReaderIsStreaming}, " +
            $"encoder streaming={report.EncoderIsStreaming}, fully streamed={report.FullyStreamed})");
        Console.WriteLine($"size:    {report.Width}x{report.Height}, {report.RowsWritten} rows written");
        Console.WriteLine($"engine:  peak {MiB(report.PeakWorkingBytes)}, predicted {MiB(report.PredictedWorkingBytes)}");
        Console.WriteLine($"process: peak working set +{MiB(peak - baseline)} over {MiB(baseline)} baseline");
        Console.WriteLine($"managed: {MiB(allocated)} allocated during the transcode");
        Console.WriteLine($"elapsed: {stopwatch.Elapsed.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture)} ms");
        return 0;
    }

    private static string MiB(long bytes) => bytes >= 1024 * 1024
        ? (bytes / 1024.0 / 1024.0).ToString("F1", CultureInfo.InvariantCulture) + " MiB"
        : (bytes / 1024.0).ToString("F0", CultureInfo.InvariantCulture) + " KiB";
}
