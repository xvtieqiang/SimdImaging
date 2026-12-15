using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using SimdImaging;
using SimdImaging.Abstractions;
using SimdImaging.Processing;
using SimdImaging.Processing.Internal;

// Each variant loads this bridge against its real library files. Only BCL delegates cross the seam.
internal static class PyramidComparison
{
    internal static void Run(string[] args)
    {
        if (args.Length != 5 || args[2] is not ("ll" or "fusion" or "rl" or "rl.motion" or "gaussian" or "box" or "sharpen" or "resize" or "grayscale" or "saturation" or "crop"))
            throw new ArgumentException("Expected width height operation before-directory after-directory.");
        var width = int.Parse(args[0]);
        var height = int.Parse(args[1]);
        var op = args[2];
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        var beforeDirectory = Path.GetFullPath(args[3]);
        var afterDirectory = Path.GetFullPath(args[4]);
        var before = new PyramidVariant(beforeDirectory);
        var after = new PyramidVariant(afterDirectory);
        var variants = new[] { before.Create(width, height, op), after.Create(width, height, op) };
        var times = new[] { new List<double>(), new List<double>() };
        var allocations = new[] { new List<long>(), new List<long>() };
        var sampleCounts = new[] { new List<int>(), new List<int>() };
        var elapsed = new[] { new List<double>(), new List<double>() };
        var continuous = op is not ("ll" or "fusion");
        try
        {
            // Hashing executes one full warm-up before the independently timed calls.
            var hashes = variants.Select(v => ((Func<string>)v["output"])()).ToArray();
            if (hashes[0] != hashes[1]) throw new InvalidOperationException("Changed output bytes.");
            if (continuous)
                foreach (var variant in variants)
                {
                    var warmup = Stopwatch.GetTimestamp();
                    do { ((Action)variant["run"])(); }
                    while (Stopwatch.GetElapsedTime(warmup).TotalMilliseconds < 350);
                }
            for (var round = 0; round < (continuous ? 7 : 5); round++)
            {
                for (var offset = 0; offset < 2; offset++)
                {
                    var index = (round + offset) % 2;
                    var allocated = GC.GetTotalAllocatedBytes(precise: true);
                    var stamp = Stopwatch.GetTimestamp();
                    var count = 0;
                    do { ((Action)variants[index]["run"])(); count++; }
                    while (continuous && Stopwatch.GetElapsedTime(stamp).TotalMilliseconds < 150);
                    var duration = Stopwatch.GetElapsedTime(stamp).TotalMilliseconds;
                    times[index].Add(duration / count);
                    sampleCounts[index].Add(count);
                    elapsed[index].Add(duration);
                    allocations[index].Add((GC.GetTotalAllocatedBytes(precise: true) - allocated) / count);
                }
            }
            if (variants.Any(v => ((Func<string>)v["output"])() != hashes[0]))
                throw new InvalidOperationException("Changed repeated output bytes.");
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                protocol = op is "ll" or "fusion" ? "pyramid-fullpath-paired-v1-five-rounds"
                    : "operator-fullpath-paired-v3-150ms-seven-rounds", width, height, op,
                format = Environment.GetEnvironmentVariable("SIMDIMAGING_PAIR_FORMAT") ?? "Rgba8",
                degree = Environment.GetEnvironmentVariable("SIMDIMAGING_PAIR_DEGREE") ?? "default",
                sha256 = hashes[0], samples = times, allocations, sampleCounts, elapsed,
                before = HashFile(Path.Combine(beforeDirectory, "SimdImaging.Processing.dll")),
                after = HashFile(Path.Combine(afterDirectory, "SimdImaging.Processing.dll")),
                machine = Environment.MachineName,
                cpu = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"),
                os = RuntimeInformation.OSDescription, runtime = RuntimeInformation.FrameworkDescription,
                avx2 = System.Runtime.Intrinsics.X86.Avx2.IsSupported,
                tiered = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"),
            }));
        }
        finally
        {
            foreach (var variant in variants) ((Action)variant["dispose"])();
        }
    }

    private static string HashFile(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
}

public static class PyramidComparisonBridge
{
    public static Dictionary<string, Delegate> Create(int width, int height, string op)
    {
        var format = Enum.Parse<WorkingFormat>(Environment.GetEnvironmentVariable("SIMDIMAGING_PAIR_FORMAT") ?? "Rgba8");
        if (int.TryParse(Environment.GetEnvironmentVariable("SIMDIMAGING_PAIR_DEGREE"), out var degree))
            RowParallel.DegreeOverride = degree;
        var source = Image.Create(width, height, format);
        var second = Image.Create(width, height, format);
        var random = new Random(20261211);
        random.NextBytes(source.WritablePixels);
        random.NextBytes(second.WritablePixels);
        if (format == WorkingFormat.Rgba32F)
        {
            var samples = MemoryMarshal.Cast<byte, float>(source.WritablePixels);
            for (var i = 0; i < samples.Length; i++)
                samples[i] = i % 4 == 3 ? random.NextSingle() : random.NextSingle() * 4f - 0.25f;
        }
        WorkingBuffer Fuse() => ExposureFusionOps.Fuse([source[0].Pixels.View, second[0].Pixels.View], levels: 5);
        Image Process() => op switch
        {
            "ll" => source.Pipe().LocalLaplacian().ToImage(),
            "rl" => source.Pipe().RichardsonLucy(1.5f, 10).ToImage(),
            "rl.motion" => source.Pipe().RichardsonLucyMotion(15, 25f, 10).ToImage(),
            "gaussian" => source.Pipe().GaussianBlur(3f).ToImage(),
            "box" => source.Pipe().BoxBlur(5).ToImage(),
            "sharpen" => source.Pipe().Sharpen(0.6f, 1f).ToImage(),
            "resize" => source.Pipe().Resize(Math.Max(1, width / 2), Math.Max(1, height / 2), Resampler.Bicubic).ToImage(),
            "grayscale" => source.Pipe().Grayscale().ToImage(),
            "saturation" => source.Pipe().Saturation(1.5f).ToImage(),
            "crop" => source.Pipe().Crop(new ImageRect(0, 0, Math.Max(1, width / 2), Math.Max(1, height / 2))).ToImage(),
            _ => throw new ArgumentOutOfRangeException(nameof(op)),
        };
        void Run()
        {
            if (op != "fusion") { using var result = Process(); }
            else { using var result = Fuse(); }
        }
        string Output()
        {
            if (op != "fusion")
            {
                using var result = Process();
                return Convert.ToHexString(SHA256.HashData(result.WritablePixels));
            }
            using var fusion = Fuse();
            return Convert.ToHexString(SHA256.HashData(((System.Buffers.IMemoryOwner<byte>)fusion).Memory.Span));
        }
        return new()
        {
            ["run"] = (Action)Run,
            ["output"] = (Func<string>)Output,
            ["dispose"] = (Action)(() => { source.Dispose(); second.Dispose(); }),
        };
    }
}

// One comparison owns one process; the contexts live until that process exits, matching the measured protocol.
internal sealed class PyramidVariant(string directory) : AssemblyLoadContext(isCollectible: false)
{
    internal Dictionary<string, Delegate> Create(int width, int height, string op)
    {
        var bridge = LoadFromAssemblyPath(Assembly.GetExecutingAssembly().Location)
            .GetType(nameof(PyramidComparisonBridge), throwOnError: true)!.GetMethod("Create")!
            .CreateDelegate<Func<int, int, string, Dictionary<string, Delegate>>>();
        return bridge(width, height, op);
    }

    protected override Assembly? Load(AssemblyName name)
    {
        var path = Path.Combine(directory, name.Name + ".dll");
        return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
    }

}
