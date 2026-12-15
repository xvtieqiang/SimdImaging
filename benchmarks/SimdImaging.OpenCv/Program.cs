using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using OpenCvSharp;

if (args is ["--schedule-probes" or "--schedule-locality", var profilePath])
{
    ScheduleProbes.Run(profilePath, locality: args[0] == "--schedule-locality");
    return;
}

if (args.Length > 0 && args[0] == "--pyramid-pair")
{
    PyramidComparison.Run(args[1..]);
    return;
}

// Use the same black-box worker for decoded fixture pairs. Only the latency protocol
// limits the cases and uses single calls. Neither path contributes to the acceptance matrix.
if (args.Length > 0 && args[0] == "--photo")
{
    if (args.Length is not (6 or 7) || args[1] is not ("cc0-lights" or "cc0-architecture") ||
        args[4] is not ("0" or "1") || args[5] is not ("throughput" or "latency"))
        throw new ArgumentException("--photo <id> <output.json> <old-host> <0|1> <throughput|latency> [old-profile.txt]");
    var id = args[1];
    var file = Path.GetFullPath(args[2]);
    if (File.Exists(file)) throw new IOException($"Refusing to overwrite {file}.");
    var entry = File.ReadLines("tests/Fixtures/corpus.tsv").Single(line => line.StartsWith(id + "\t", StringComparison.Ordinal)).Split('\t');
    var encoded = File.ReadAllBytes($"tests/Fixtures/.cache/{id}.jpg");
    if (entry[3] != "CC0" || Hash(encoded) != entry[2]) throw new InvalidDataException("Fixture SHA or license mismatch.");
    using var image = SimdImaging.Image.Load(encoded, new SimdImaging.Abstractions.LoadOptions
        { Format = SimdImaging.Abstractions.WorkingFormat.Rgba8, ApplyOrientation = false });
    var pixels = image.WritablePixels.ToArray();
    if (image.Width != int.Parse(entry[4]) || image.Height != int.Parse(entry[5]) || pixels.Length != 4 * image.Width * image.Height)
        throw new InvalidDataException("Unexpected photo shape.");
    for (var i = 3; i < pixels.Length; i += 4)
        if (pixels[i] != 255) throw new InvalidDataException("Expected opaque input.");
    var saved = Path.GetFullPath(args[3]);
    var current = Assembly.GetExecutingAssembly().Location;
    var reverse = args[4] == "1";
    var profile = args.Length == 7 ? File.ReadAllText(args[6]).Trim() : null;
    RunWorker(image.Width, image.Height, 16, "opaque", file, reverse ? current : saved, reverse ? saved : current,
        "engine-schedule", pixels, args[5] == "latency", reverse ? null : profile, reverse ? profile : null);
    return;
}

// Isolate policy cost from the preceding OpenCV/direct call in a multi-path screen.
if (args.Length > 0 && args[0] == "--plan-control")
{
    if (args.Length != 6 || args[5] is not ("3" or "12") || args[2] is not ("640" or "1920") || args[3] is not ("opaque" or "mixed") ||
        args[4] is not ("0" or "1"))
        throw new ArgumentException("--plan-control <folder> <640|1920> <opaque|mixed> <0|1> <3|12>");
    RunPlanControl(args[1], int.Parse(args[2]), args[3], int.Parse(args[4]), int.Parse(args[5]));
    return;
}

// Bind each variant's BCL delegates before timing. The small screen can run against OpenCV alone.
if (args.Length > 0 && args[0] == "--worker")
{
    RunWorker(int.Parse(args[1]), int.Parse(args[2]), int.Parse(args[3]), args[4], args[5], args[6], args[7], args[8]);
    return;
}
var small = args.Contains("--engine-small");
var quick = args.Contains("--quick");
if (small && quick) throw new ArgumentException("Choose one exploratory mode.");
var againstIndex = Array.IndexOf(args, "--against");
if ((!small && againstIndex < 0) || (againstIndex >= 0 && againstIndex + 1 == args.Length))
    throw new ArgumentException("--against <saved before host DLL> is required for paired measurements.");
if (args.Length == 0 || args[0].StartsWith("--", StringComparison.Ordinal))
    throw new ArgumentException("Pass the output directory first.");
var output = Path.GetFullPath(args[0]);
Directory.CreateDirectory(output);
var before = againstIndex < 0 ? "-" : Path.GetFullPath(args[againstIndex + 1]);
var after = Assembly.GetExecutingAssembly().Location;
var sizes = quick ? new[] { (640, 360) } : new[] { (640, 360), (1280, 720), (1920, 1080), (3840, 2160) };
var scenarios = small ? EngineScreen.Scenarios : (from size in sizes from degree in new[] { 1, 16 }
    from alpha in new[] { "opaque", "mixed" } select (size.Item1, size.Item2, degree, alpha)).ToArray();
for (var repeat = 0; repeat < (small ? 2 : quick ? 1 : 3); repeat++)
{
    foreach (var (width, height, degree, alpha) in repeat % 2 == 0 ? scenarios : scenarios.Reverse())
    {
        var file = Path.Combine(output, $"{width}x{height}-d{degree}-{alpha}-r{repeat}.json");
        if (File.Exists(file)) throw new IOException($"Refusing to overwrite an existing measurement: {file}");
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
        start.Environment["DOTNET_TieredCompilation"] = "0";
        start.Environment["DOTNET_EnableAVX512F"] = "0";
        foreach (var argument in new[] { after, "--worker", width.ToString(), height.ToString(), degree.ToString(),
                     alpha, file, before, after, small ? "engine-small" : quick ? "quick" : "full" })
            start.ArgumentList.Add(argument);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Child did not start.");
        child.WaitForExit();
        if (child.ExitCode != 0) throw new InvalidOperationException($"Scenario failed: {file}");
    }
}

static byte[] Input(int width, int height, string alpha)
{
    var pixels = new byte[width * height * 4];
    new Random(20261211).NextBytes(pixels);
    for (var i = 3; i < pixels.Length; i += 4)
        pixels[i] = alpha == "opaque" ? (byte)255 : (byte)((i / 4 * 37) % 256);
    return pixels;
}

static void RunPlanControl(string directory, int width, string alpha, int repeat, int radius)
{
    const int degree = 16;
    var height = width * 9 / 16;
    Directory.CreateDirectory(directory);
    var file = Path.Combine(directory, $"{width}x{height}-d{degree}-{alpha}-box{radius}-r{repeat}.json");
    if (File.Exists(file)) throw new IOException($"Refusing to overwrite an existing measurement: {file}");
    using var host = new Variant(Assembly.GetExecutingAssembly().Location);
    var pixels = Input(width, height, alpha);
    var actions = host.Create(pixels, width, height, degree, radius == 3 ? "blur-pair" : "blur-wide", width, height);
    try
    {
        string[] paths = ["plan-auto", "plan-fused", "plan-stepwise"];
        var runs = paths.Select(path => (Action)actions[path]).ToArray();
        var reference = ((Func<byte[]>)actions["serialBytes"])();
        void Check()
        {
            foreach (var path in paths)
                if (!((Func<byte[]>)actions[path + "Bytes"])().AsSpan().SequenceEqual(reference))
                    throw new InvalidDataException($"Policy changed the reference output: {path}");
        }
        Check();
        // Every policy appears equally often at each position and follows each other policy equally often
        // within a round. Reverse both the warmup and round order in the second process.
        int[][] permutations = [[0,1,2], [2,1,0], [1,2,0], [0,2,1], [2,0,1], [1,0,2]];
        if (repeat != 0) Array.Reverse(permutations);
        foreach (var index in permutations[0]) Sample(runs[index], 350);
        var samples = paths.Select(_ => new List<Reading>()).ToArray();
        for (var cycle = 0; cycle < 3; cycle++)
            foreach (var order in permutations)
                foreach (var index in order) samples[index].Add(Sample(runs[index], 50));
        Check();
        var timings = paths.Select((path, i) => new { path, medianMs = Median(samples[i].Select(r => r.Ms)),
            samples = samples[i], report = Parse(((Func<string>)actions[path + "Report"])()) }).ToArray();
        File.WriteAllText(file, JsonSerializer.Serialize(new { protocol = "blur-policy-v1-350ms-18x50ms",
            width, height, degree, alpha, radius, repeat, inputSha256 = Hash(pixels), sha256 = Hash(reference),
            machine = Environment.MachineName, runtime = RuntimeInformation.FrameworkDescription,
            scheduleProfile = Environment.GetEnvironmentVariable(SimdImaging.Processing.Fusion.ScheduleMachine.Variable),
            host.Fingerprints, permutations, timings }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"{width} {alpha} box{radius} r{repeat}: " + string.Join(" | ", timings.Select(t => $"{t.path}={t.medianMs:F3} ms")));
    }
    finally { ((Action)actions["dispose"])(); }
}

static void RunWorker(int width, int height, int degree, string alpha, string file, string beforeHost,
    string afterHost, string mode, byte[]? photo = null, bool latency = false,
    string? beforeRates = null, string? afterRates = null)
{
    var schedule = mode == "engine-schedule";
    var small = mode == "engine-small" || schedule;
    if (schedule && (degree != 16 || alpha != "opaque" || beforeHost == "-"))
        throw new ArgumentException("The schedule slice requires both assemblies and 16-worker opaque inputs.");
    using var before = small && beforeHost == "-" ? null : new Variant(beforeHost, beforeRates);
    using var after = new Variant(afterHost, afterRates);
    Cv2.SetNumThreads(degree);
    var pixels = photo ?? Input(width, height, alpha);
    using var cvSource = new Mat(height, width, MatType.CV_8UC4);
    Marshal.Copy(pixels, 0, cvSource.Data, pixels.Length);
    var cases = small ? EngineScreen.Cases(width, height, alpha) : (from filter in new[] { "resize-bilinear", "resize-bicubic" }
        from ratio in new[] { (1, 2), (2, 3), (2, 1) }
        select new Operation(filter, ratio.Item1, ratio.Item2, width * ratio.Item1 / ratio.Item2,
            height * ratio.Item1 / ratio.Item2)).ToList();
    if (schedule) cases.Add(new("blur-wide", 1, 1, width, height));
    if (latency) cases.RemoveAll(op => op.Name is not ("resize-bicubic" or "blur-wide" or "blur-resize-blur"));
    if (mode == "full")
    {
        cases.Add(new("gaussian-blur", 1, 1, width, height));
        cases.Add(new("box-blur", 1, 1, width, height));
    }
    var rows = new List<object>();
    foreach (var op in cases)
    {
        var old = before?.Create(pixels, width, height, degree, op.Name, op.Width, op.Height);
        var current = after.Create(pixels, width, height, degree, op.Name, op.Width, op.Height);
        try
        {
            if (small && old is not null && !old.ContainsKey("serialBytes"))
                throw new InvalidOperationException("Rebuild the before host with the engine-small bridge before comparing chains.");
            using var cv = new OpenCvWorkload(cvSource, op);
            var paths = new List<(string Name, Action Run)>();
            if (old is not null)
            {
                paths.Add(("before-direct", (Action)old["direct"]));
                paths.Add(("before-pipe", (Action)old["pipe"]));
            }
            paths.Add(("after-direct", (Action)current["direct"]));
            paths.Add(("after-pipe", (Action)current["pipe"]));
            paths.Add(("opencv-reuse", cv.Reuse));
            paths.Add(("opencv-allocate", cv.Allocate));
            var comparePlans = small && op.Name is ("point-pair" or "blur-pair" or "blur-wide");
            var hasAuto = comparePlans && current.ContainsKey("plan-auto");
            if (comparePlans)
            {
                if (hasAuto) paths.Add(("plan-auto", (Action)current["plan-auto"]));
                paths.Add(("plan-stepwise", (Action)current["plan-stepwise"]));
                paths.Add(("plan-fused", (Action)current["plan-fused"]));
            }
            var compareRows = comparePlans || (small && op.Name == "blur-resize-blur");
            void AddAdapters(Dictionary<string, Delegate> variant, string name)
            {
                if (!compareRows) return;
                paths.Add(($"{name}-stream", (Action)variant["stream"]));
                if (comparePlans) paths.Add(($"{name}-region", (Action)variant["region"]));
            }
            if (old is not null) AddAdapters(old, "before");
            AddAdapters(current, "after");
            byte[] ReadResults()
            {
                var reference = small ? ((Func<byte[]>)current["serialBytes"])() : ((Func<byte[]>)old!["directBytes"])();
                if (reference.Length != checked(op.Width * op.Height * 4))
                    throw new InvalidDataException($"Unexpected output shape: {op}");
                void Compare(Dictionary<string, Delegate> variant, string path)
                {
                    if (!((Func<byte[]>)variant[path])().AsSpan().SequenceEqual(reference))
                        throw new InvalidDataException($"Real-assembly output bytes changed: {op} {path}");
                }
                if (old is not null)
                {
                    if (small) Compare(old, "directBytes");
                    Compare(old, "pipeBytes");
                }
                if (comparePlans)
                {
                    if (hasAuto) Compare(current, "plan-autoBytes");
                    Compare(current, "plan-stepwiseBytes");
                    Compare(current, "plan-fusedBytes");
                }
                void CheckAdapters(Dictionary<string, Delegate> variant)
                {
                    if (!compareRows) return;
                    Compare(variant, "streamBytes");
                    if (!comparePlans) return;
                    var region = ((Func<byte[]>)variant["regionBytes"])();
                    var regionStride = 4 * (width / 2);
                    if (region.Length != regionStride * (height / 2)) throw new InvalidDataException("Region shape mismatch.");
                    for (var y = 0; y < height / 2; y++)
                        if (!region.AsSpan(regionStride * y, regionStride).SequenceEqual(
                            reference.AsSpan(((y + height / 4) * width + width / 4) * 4, regionStride)))
                            throw new InvalidDataException($"Region differs from cropped serial output: {op}");
                }
                CheckAdapters(current);
                if (old is not null) CheckAdapters(old);
                Compare(current, "directBytes");
                Compare(current, "pipeBytes");
                return reference;
            }
            var initialHash = small ? Hash(ReadResults()) : null;
            byte[] ReadOpenCv()
            {
                cv.Reuse();
                var outputBytes = new byte[checked(op.Width * op.Height * 4)];
                Marshal.Copy(cv.Result.Data, outputBytes, 0, outputBytes.Length);
                return outputBytes;
            }
            var initialCvHash = small ? Hash(ReadOpenCv()) : null;
            if (latency) paths.RemoveAll(p => p.Name.EndsWith("-direct", StringComparison.Ordinal) ||
                p.Name.StartsWith("plan-", StringComparison.Ordinal));
            foreach (var path in paths) Sample(path.Run, 350);
            var samples = paths.Select(_ => new List<Reading>()).ToArray();
            for (var round = 0; round < (latency ? 21 : 12); round++)
                for (var offset = 0; offset < paths.Count; offset++)
                {
                    var index = (round + offset) % paths.Count;
                    samples[index].Add(Sample(paths[index].Run, latency ? 0 : 30));
                }
            var bytes = ReadResults();
            if (small && initialHash != Hash(bytes)) throw new InvalidDataException($"Output changed while timing: {op}");
            var cvBytes = ReadOpenCv();
            if (small && initialCvHash != Hash(cvBytes)) throw new InvalidDataException($"OpenCV output changed while timing: {op}");
            long errorSum = 0;
            var maxError = 0;
            for (var i = 0; i < bytes.Length; i++)
            {
                var error = Math.Abs(bytes[i] - cvBytes[i]);
                errorSum += error;
                maxError = Math.Max(maxError, error);
            }
            var timings = samples.Select((readings, i) => new { path = paths[i].Name,
                medianMs = Median(readings.Select(r => r.Ms)), minMs = readings.Min(r => r.Ms), maxMs = readings.Max(r => r.Ms),
                medianManagedBytes = Median(readings.Select(r => r.ManagedBytes)), samples = readings }).ToArray();
            rows.Add(new { op.Name, op.Numerator, op.Denominator, op.Width, op.Height, timings,
                sha256 = Hash(bytes), cvSha256 = Hash(cvBytes), cvMae = (double)errorSum / bytes.Length, cvMaxError = maxError,
                beforeDiagnostics = old is null ? (JsonElement?)null : Parse(((Func<string>)old["diagnostics"])()),
                afterDiagnostics = Parse(((Func<string>)current["diagnostics"])()),
                streamBudget = compareRows ? ((Func<long>)current["streamBudget"])() : 0,
                beforeStreamBudget = compareRows && old is not null ? ((Func<long>)old["streamBudget"])() : 0,
                beforePlanReport = comparePlans && old is not null ? (JsonElement?)Parse(((Func<string>)old["plan-fusedReport"])()) : null,
                streamSchedule = compareRows && current.TryGetValue("streamSchedule", out var streamSchedule)
                    ? (JsonElement?)Parse(((Func<string>)streamSchedule)()) : null,
                regionSchedule = comparePlans && current.TryGetValue("regionSchedule", out var regionSchedule)
                    ? (JsonElement?)Parse(((Func<string>)regionSchedule)()) : null,
                planReports = comparePlans ? new {
                    automatic = hasAuto ? (JsonElement?)Parse(((Func<string>)current["plan-autoReport"])()) : null,
                    fused = Parse(((Func<string>)current["plan-fusedReport"])()),
                    stepwise = Parse(((Func<string>)current["plan-stepwiseReport"])()) } : null,
                beforeProfile = old is null ? (JsonElement?)null : Parse(((Func<string>)old["profile"])()),
                afterProfile = Parse(((Func<string>)current["profile"])()) });
            Console.WriteLine($"{width}x{height} d={degree} {alpha} {op.Name} {op.Numerator}/{op.Denominator}: " +
                string.Join(" | ", timings.Select(t => $"{t.path}={(latency ? t.minMs : t.medianMs):F3} ms")));
        }
        finally { if (old is not null) ((Action)old["dispose"])(); ((Action)current["dispose"])(); }
    }
    File.WriteAllText(file, JsonSerializer.Serialize(new
    {
        protocol = latency ? "cc0-latency-v1-350ms-21calls" : photo is not null ? "cc0-pair-v1-350ms-12x30ms" : schedule ? "engine-schedule-v1-350ms-12x30ms-2children" : small ? "engine-small-v3-350ms-12x30ms-2children" : "resize-isolated-v3-6paths-350ms-12x30ms-3children",
        scheduleProfile = Environment.GetEnvironmentVariable(SimdImaging.Processing.Fusion.ScheduleMachine.Variable),
        beforeRates = before?.Profile, afterRates = after.Profile,
        acceptanceRun = mode == "full", before = before?.Fingerprints, after = after.Fingerprints,
        avx2 = System.Runtime.Intrinsics.X86.Avx2.IsSupported,
        tieredCompilation = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"),
        machine = Environment.MachineName, processorCount = Environment.ProcessorCount,
        os = RuntimeInformation.OSDescription, runtime = RuntimeInformation.FrameworkDescription,
        cpu = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"), utc = DateTimeOffset.UtcNow,
        openCv = Cv2.GetVersionString(), openCvThreads = Cv2.GetNumThreads(), optimized = Cv2.UseOptimized(),
        width, height, degree, alpha, inputSha256 = Hash(pixels),
        semantics = "SimdImaging: antialiased scale-aware reconstruction, premultiplied alpha; OpenCV: straight-channel filtering with distinct kernels/coefficients. Output differences are measured, not parity.", rows,
    }, new JsonSerializerOptions { WriteIndented = true }));
}

static JsonElement Parse(string json) => JsonSerializer.Deserialize<JsonElement>(json);
static Reading Sample(Action run, int milliseconds)
{
    var allocated = GC.GetTotalAllocatedBytes(precise: true);
    var watch = Stopwatch.StartNew();
    var count = 0;
    do { run(); count++; } while (watch.ElapsedMilliseconds < milliseconds);
    return new Reading(watch.Elapsed.TotalMilliseconds / count,
        (GC.GetTotalAllocatedBytes(precise: true) - allocated) / (double)count, count, watch.Elapsed.TotalMilliseconds);
}
static double Median(IEnumerable<double> values)
{
    var sorted = values.Order().ToArray();
    return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
}
static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
sealed record Reading(double Ms, double ManagedBytes, int Count, double ElapsedMs);
sealed record Operation(string Name, int Numerator, int Denominator, int Width, int Height);

sealed class Variant : AssemblyLoadContext, IDisposable
{
    private readonly AssemblyDependencyResolver _resolver;
    private readonly Func<byte[], int, int, int, string, int, int, Dictionary<string, Delegate>> _create;
    public object Fingerprints { get; }
    public string? Profile { get; }
    public Variant(string host, string? profile = null) : base(isCollectible: true)
    {
        _resolver = new AssemblyDependencyResolver(host);
        var assembly = LoadFromAssemblyPath(host);
        // A legacy host can require a different profile version. Initialize its isolated
        // static machine before any worker runs, then restore the process environment.
        const string variable = SimdImaging.Processing.Fusion.ScheduleMachine.Variable;
        var previous = Environment.GetEnvironmentVariable(variable);
        Profile = profile ?? previous;
        if (profile is not null)
        {
            try
            {
                Environment.SetEnvironmentVariable(variable, profile);
                var library = LoadFromAssemblyName(new AssemblyName("SimdImaging.Processing"));
                var type = library.GetType("SimdImaging.Processing.Fusion.ScheduleMachine", throwOnError: true)!;
                System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(type.TypeHandle);
            }
            finally { Environment.SetEnvironmentVariable(variable, previous); }
        }
        _create = assembly.GetType("ComparisonBridge", throwOnError: true)!.GetMethod("Create")!
            .CreateDelegate<Func<byte[], int, int, int, string, int, int, Dictionary<string, Delegate>>>();
        Fingerprints = new { host = Digest(host), processing = Digest(Path.Combine(Path.GetDirectoryName(host)!, "SimdImaging.Processing.dll")),
            abstractions = Digest(Path.Combine(Path.GetDirectoryName(host)!, "SimdImaging.Abstractions.dll")),
            facade = Digest(Path.Combine(Path.GetDirectoryName(host)!, "SimdImaging.dll")) };
    }
    public Dictionary<string, Delegate> Create(byte[] bytes, int w, int h, int degree, string op, int dw, int dh)
        => _create(bytes, w, h, degree, op, dw, dh);
    protected override Assembly? Load(AssemblyName name)
    {
        var file = _resolver.ResolveAssemblyToPath(name);
        return file is null ? null : LoadFromAssemblyPath(file);
    }
    protected override nint LoadUnmanagedDll(string name)
    {
        var file = _resolver.ResolveUnmanagedDllToPath(name);
        return file is null ? 0 : LoadUnmanagedDllFromPath(file);
    }
    public void Dispose() => Unload();
    private static string Digest(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();
}
