// onnxocrbench — times the REAL in-process ONNX OCR engine (ReTran.Core.Ocr.Onnx.OnnxOcrEngine)
// on synthetic frames rendered with System.Drawing:
//   1. latency/frame (warm 3 + measure 10, avg/p50/min ms, boxes/frame) on 1920x1080 + 2560x1440,
//      CPU EP vs DirectML EP;
//   2. rec batch zero-padding stress: >=8 lines with very different widths in one frame (task 6
//      review carry #1) — reports lines drawn vs found vs non-empty vs exact-text-matched;
//   3. small-text sanity (~16-20px, task 6 review carry #5): CPU vs DML decoded text on the same
//      frame (production det resize is nearest-neighbor; a Paddle sidecar cross-check is done
//      separately outside this bench via `ReTran.Core.exe ocr <png>`);
//   4. RAM: process private/working-set/peak (post full GC) while holding a det+rec session pair;
//   5. GC pressure (task 6 review carry #2): GC.GetAllocatedBytesForCurrentThread per frame -> MB/frame.
// CSV: onnxocrbench_<Label>_<timestamp>.csv written next to this script (deliberate copies for the
// docs go to Tools/Perf/data/, like the probe CSVs).
// Models: --models-dir (default %LOCALAPPDATA%\ReTran\models\official_onnx, the production default);
// missing models are auto-downloaded through OnnxModelManager (network is allowed for this tool —
// it is a measurement bench, not a CI test).
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ReTran.Core.Ocr.Onnx;
using Brushes = System.Drawing.Brushes;
using Color = System.Drawing.Color;
using Font = System.Drawing.Font;
using Graphics = System.Drawing.Graphics;

const int Warm = 3;
const int Reps = 10;

// ---- args ------------------------------------------------------------------
string modelsDir = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    @"ReTran\models\official_onnx");
string label = "run";
string epFilter = "both"; // cpu | dml | both
string? pngDir = null;

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--models-dir": modelsDir = args[++i]; break;
        case "--label": label = args[++i]; break;
        case "--ep": epFilter = args[++i].ToLowerInvariant(); break;
        case "--png-dir": pngDir = args[++i]; break;
        default:
            Console.Error.WriteLine($"onnxocrbench: unknown arg '{args[i]}'");
            return 2;
    }
}

if (epFilter is not ("cpu" or "dml" or "both"))
{
    Console.Error.WriteLine($"onnxocrbench: --ep must be cpu|dml|both, got '{epFilter}'");
    return 2;
}

string buildConfig;
#if DEBUG
buildConfig = "Debug";
#else
buildConfig = "Release";
#endif

Console.WriteLine($"onnxocrbench: engine=OnnxOcrEngine build={buildConfig} .NET={Environment.Version} " +
    $"OS={Environment.OSVersion.VersionString} cpus={Environment.ProcessorCount}");
Console.WriteLine($"onnxocrbench: modelsDir={modelsDir} ep={epFilter} warm={Warm} reps={Reps}");

// ---- models: resolve catalog pair, auto-download when missing ---------------
var manager = new OnnxModelManager(modelsDir);
JsonObject active = manager.List()["active"]!.AsObject();
string detName = active["det"]!.GetValue<string>();
string recName = active["rec"]!.GetValue<string>();

foreach (string name in new[] { detName, recName })
{
    if (manager.IsInstalled(name)) continue;

    Console.Error.WriteLine($"onnxocrbench: model '{name}' missing — downloading from HuggingFace " +
        "(network allowed for this bench)...");
    manager.Download(name);
    var wait = Stopwatch.StartNew();
    while (!manager.IsInstalled(name) && wait.Elapsed < TimeSpan.FromMinutes(10))
    {
        Thread.Sleep(500);
    }

    if (!manager.IsInstalled(name))
    {
        Console.Error.WriteLine("onnxocrbench: download did not finish in 10 minutes — " +
            "check ocr.models.list downloadError / retry, or pass --models-dir with the models pre-staged.");
        return 3;
    }
}

foreach (string name in new[] { detName, recName })
{
    long bytes = new FileInfo(Path.Combine(modelsDir, name, "inference.onnx")).Length;
    Console.WriteLine($"onnxocrbench: model {name} inference.onnx = {bytes:N0} B");
}

// ---- synthetic frames -------------------------------------------------------
// Main frames: 12 lines, widths from ~45px ("OK") to ~730px (long sentence) — the first rec batch
// of 8 therefore pads short crops against a much wider neighbour (carry #1). ASCII only.
(string Text, float Px)[] MainLines =
[
    ("OK", 36f),
    ("HP 85 / 100", 36f),
    ("Press F to continue", 36f),
    ("The quick brown fox jumps over the lazy dog", 36f),
    ("Settings > Audio > Output", 24f),
    ("WARNING: low stamina", 36f),
    ("v1.0.3 (build 20261228)", 24f),
    ("Inventory", 36f),
    ("Crafting materials: 12/40", 36f),
    ("ESC to quit to desktop", 36f),
    ("Save slot 3 - autosave enabled", 24f),
    ("Ping 23 ms | FPS 144 | GPU 61 C", 36f),
];

// Small-text frame: 16-20px lines on 1280x720 — det still downscales (~0.575 toward DetMaxSide
// 736), so the nearest-neighbor resize is exercised, unlike a frame narrower than 736.
(string Text, float Px)[] SmallLines =
[
    ("quick brown", 16f),
    ("The lazy dog sleeps", 18f),
    ("Pack my box with five dozen liquor jugs", 20f),
    ("HP 100 / 100", 16f),
    ("Press any key", 18f),
    ("sphinx of black quartz, judge my vow", 20f),
];

BenchFrame Render(string name, int w, int h, (string Text, float Px)[] lines, int x0, int y0, int step)
{
    var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
    using (Graphics g = Graphics.FromImage(bmp))
    using (StringFormat fmt = new(StringFormat.GenericTypographic))
    {
        fmt.FormatFlags |= StringFormatFlags.NoWrap;
        g.Clear(Color.Black);
        for (int i = 0; i < lines.Length; i++)
        {
            (string text, float px) = lines[i];
            using Font font = new("Arial", px, FontStyle.Regular, GraphicsUnit.Pixel);
            g.DrawString(text, font, Brushes.White, x0, y0 + i * step, fmt);
        }
    }

    // Measured widths (same typographic settings as the draw) prove the width spread.
    float[] widths = new float[lines.Length];
    using (Graphics g = Graphics.FromImage(bmp))
    using (StringFormat fmt = new(StringFormat.GenericTypographic))
    {
        fmt.FormatFlags |= StringFormatFlags.NoWrap;
        for (int i = 0; i < lines.Length; i++)
        {
            (string text, float px) = lines[i];
            using Font font = new("Arial", px, FontStyle.Regular, GraphicsUnit.Pixel);
            widths[i] = g.MeasureString(text, font, new Size(int.MaxValue, int.MaxValue), fmt).Width;
        }
    }

    byte[] bgra = new byte[w * h * 4];
    BitmapData data = bmp.LockBits(
        new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
    try
    {
        Marshal.Copy(data.Scan0, bgra, 0, bgra.Length);
    }
    finally
    {
        bmp.UnlockBits(data);
    }

    return new BenchFrame(name, w, h, bgra, widths, bmp);
}

BenchFrame main1080 = Render("main1080", 1920, 1080, MainLines, 60, 40, 72);
BenchFrame main1440 = Render("main1440", 2560, 1440, MainLines, 80, 60, 96);
BenchFrame small = Render("smalltext", 1280, 720, SmallLines, 40, 30, 110);
BenchFrame[] frames = [main1080, main1440, small];

Console.WriteLine("onnxocrbench: frame line widths (px) — batch padding spread:");
foreach (BenchFrame frame in frames)
{
    Console.WriteLine($"  {frame.Name} ({frame.W}x{frame.H}): " +
        string.Join(", ", frame.Widths.Select(x => x.ToString("F0"))));
}

if (pngDir is not null)
{
    Directory.CreateDirectory(pngDir);
    foreach (BenchFrame frame in frames)
    {
        string path = Path.Combine(pngDir, frame.Name + ".png");
        frame.Bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        Console.WriteLine($"onnxocrbench: saved {path}");
    }
}

// ---- helpers -----------------------------------------------------------------
static string Norm(string s) => Regex.Replace(s.Trim(), @"\s+", " ").ToLowerInvariant();

// Match each drawn line to the nearest detected box center; the threshold keeps lines (>=72px
// apart at 1080p, >=110px on the small frame) from stealing each other's boxes.
static EvalResult Evaluate(
    BenchFrame frame, IReadOnlyList<OcrSpot> spots, (string Text, float Px)[] lines,
    int x0, int y0, int step)
{
    var texts = new List<(string Line, string Text)>(spots.Count);
    int matched = 0, nonEmpty = 0, exact = 0;
    for (int i = 0; i < lines.Length; i++)
    {
        (string text, float px) = lines[i];
        float cx = x0 + frame.Widths[i] / 2f;
        float cy = y0 + i * step + px * 0.55f;
        float threshold = Math.Max(50f, px);
        OcrSpot? best = null;
        float bestDist = float.MaxValue;
        foreach (OcrSpot spot in spots)
        {
            float sx = (spot.Box[0][0] + spot.Box[2][0]) / 2f;
            float sy = (spot.Box[0][1] + spot.Box[2][1]) / 2f;
            float dist = MathF.Sqrt((sx - cx) * (sx - cx) + (sy - cy) * (sy - cy));
            if (dist < bestDist)
            {
                bestDist = dist;
                best = spot;
            }
        }

        if (best is not null && bestDist <= threshold)
        {
            matched++;
            string decoded = best.Text ?? "";
            if (decoded.Length > 0) nonEmpty++;
            if (Norm(decoded) == Norm(text)) exact++;
            texts.Add((text, decoded));
        }
        else
        {
            texts.Add((text, "<not found>"));
        }
    }

    return new EvalResult(matched, nonEmpty, exact, texts);
}

// ---- measurement ---------------------------------------------------------------
var rows = new List<string[]>();
const string Header = "kind,stage,ep,frame,avg_ms,p50_ms,min_ms,max_ms,boxes_avg,boxes_drawn," +
    "lines_matched,lines_nonempty,lines_exact,alloc_mb_per_frame,ram_private_mb,ram_ws_mb,ram_peak_mb,note";
rows.Add(Header.Split(','));

void Row(params string[] cells) => rows.Add(cells);

void RamSnapshot(string stage, string note)
{
    // Full GC first: the number that matters for the <500 MB budget is retained private bytes,
    // not transient garbage from the last Spot. Live P/Invoke read — a cached Process instance
    // reports the same numbers at every stage (verified 2026-12-29), psapi is what Get-Process uses.
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();
    using Process p = Process.GetCurrentProcess();
    var c = new Win32Mem.Counters { cb = Marshal.SizeOf<Win32Mem.Counters>() };
    if (!Win32Mem.GetProcessMemoryInfo(p.Handle, ref c, c.cb))
    {
        throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
    }

    double priv = c.PrivateUsage / (1024.0 * 1024.0);
    double ws = c.WorkingSetSize / (1024.0 * 1024.0);
    double peak = c.PeakWorkingSetSize / (1024.0 * 1024.0);
    Console.WriteLine($"onnxocrbench: RAM [{stage}] private={priv:F1} MB  workingSet={ws:F1} MB  peak={peak:F1} MB");
    Row("ram", stage, "", "", "", "", "", "", "", "", "", "", "", "",
        priv.ToString("F1"), ws.ToString("F1"), peak.ToString("F1"), note);
}

RamSnapshot("baseline", "after frame render, no sessions");

var engines = new List<(string Ep, OnnxOcrEngine Engine)>();
var smallTexts = new Dictionary<string, List<(string Line, string Text)>>();

void RunEp(string ep, bool useGpu)
{
    var engine = new OnnxOcrEngine(modelsDir, detName, recName, useGpu);
    engines.Add((ep, engine));

    foreach (BenchFrame frame in frames)
    {
        (string Text, float Px)[] lines = frame.Name switch
        {
            "main1080" or "main1440" => MainLines,
            _ => SmallLines,
        };
        int x0 = frame.Name == "main1440" ? 80 : 40;
        int y0 = frame.Name == "main1080" ? 40 : (frame.Name == "main1440" ? 60 : 30);
        int step = frame.Name == "main1080" ? 72 : (frame.Name == "main1440" ? 96 : 110);

        // Warm (first call loads sessions + JIT; the first DML Run compiles kernels).
        for (int i = 0; i < Warm; i++)
        {
            engine.Spot(frame.Bgra, frame.W, frame.H);
        }

        var times = new double[Reps];
        long allocTotal = 0;
        int boxesTotal = 0;
        EvalResult last = new(0, 0, 0, []);
        for (int i = 0; i < Reps; i++)
        {
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            IReadOnlyList<OcrSpot> spots = engine.Spot(frame.Bgra, frame.W, frame.H);
            sw.Stop();
            allocTotal += GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            times[i] = sw.Elapsed.TotalMilliseconds;
            boxesTotal += spots.Count;
            last = Evaluate(frame, spots, lines, x0, y0, step);
        }

        Array.Sort(times);
        // shortcut: p50 = times[Reps/2] (upper median for even N) — same convention as annotbench.
        double avg = times.Average(), p50 = times[Reps / 2], min = times[0], max = times[^1];
        double allocMbPerFrame = allocTotal / (double)Reps / (1024.0 * 1024.0);

        Console.WriteLine($"onnxocrbench: [{ep}] {frame.Name} {frame.W}x{frame.H}: " +
            $"avg={avg:F1} p50={p50:F1} min={min:F1} max={max:F1} ms  " +
            $"boxes_avg={boxesTotal / (double)Reps:F1}  lines drawn={lines.Length} " +
            $"matched={last.Matched} nonEmpty={last.NonEmpty} exact={last.Exact}  " +
            $"alloc={allocMbPerFrame:F2} MB/frame");

        // Mismatch evidence: which drawn lines did not decode to their exact text (padding bug,
        // rec quality or det miss — read together with the matched/nonEmpty/exact counts).
        foreach ((string line, string decoded) in last.Texts)
        {
            if (Norm(decoded) != Norm(line))
            {
                Console.WriteLine($"onnxocrbench:   [{ep}/{frame.Name}] mismatch: '{line}' -> '{decoded}'");
            }
        }

        Row("latency", "", ep, frame.Name,
            avg.ToString("F1"), p50.ToString("F1"), min.ToString("F1"), max.ToString("F1"),
            (boxesTotal / (double)Reps).ToString("F1"), lines.Length.ToString(),
            last.Matched.ToString(), last.NonEmpty.ToString(), last.Exact.ToString(),
            allocMbPerFrame.ToString("F2"), "", "", "", "");

        if (frame.Name == "smalltext")
        {
            smallTexts[ep] = last.Texts;
        }
    }

    RamSnapshot(
        ep == "cpu" ? "cpu_pair" : (epFilter == "both" ? "dml_both" : "dml_pair"),
        ep == "cpu"
            ? "one det+rec session pair on CPU EP"
            : epFilter == "both"
                ? "CPU pair + DML pair held (upper bound; spike reference: 4 sessions = 265 MB)"
                : "one det+rec session pair on DirectML EP");
}

if (epFilter is "cpu" or "both") RunEp("cpu", useGpu: false);
if (epFilter is "dml" or "both") RunEp("dml", useGpu: true);

// ---- parity CPU vs DML on the small-text frame (carry #5) ------------------------
if (smallTexts.TryGetValue("cpu", out List<(string Line, string Text)>? cpuTexts)
    && smallTexts.TryGetValue("dml", out List<(string Line, string Text)>? dmlTexts))
{
    int same = 0, diff = 0, bothMissed = 0;
    var sb = new StringBuilder();
    for (int i = 0; i < cpuTexts.Count; i++)
    {
        (string line, string cpu) = cpuTexts[i];
        string dml = dmlTexts[i].Text;
        if (cpu == "<not found>" && dml == "<not found>")
        {
            bothMissed++;
            continue;
        }

        if (Norm(cpu) == Norm(dml)) same++;
        else
        {
            diff++;
            sb.Append($"[{line}] cpu='{cpu}' dml='{dml}'; ");
        }
    }

    int compared = cpuTexts.Count - bothMissed;
    string note = $"exact={same}/{compared} lines" +
        (bothMissed > 0 ? $", both-missed={bothMissed}" : "") +
        (diff > 0 ? $"; diffs: {sb}" : "");
    Console.WriteLine($"onnxocrbench: smalltext parity CPU vs DML — {note}");
    Row("parity", "", "cpu_vs_dml", "smalltext", "", "", "", "", "", "", "", "", "", "", "", "", "", note);
}

// ---- CSV ------------------------------------------------------------------------
string ScriptDir()
{
    DirectoryInfo? d = new(AppContext.BaseDirectory);
    while (d is not null && !File.Exists(Path.Combine(d.FullName, "onnxocrbench.csproj")))
    {
        d = d.Parent;
    }

    return d?.FullName ?? AppContext.BaseDirectory;
}

static string Csv(string field) =>
    field.Contains(',') || field.Contains('"') ? "\"" + field.Replace("\"", "\"\"") + "\"" : field;

string csvPath = Path.Combine(ScriptDir(), $"onnxocrbench_{label}_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
File.WriteAllText(csvPath, string.Join('\n', rows.Select(r => string.Join(',', r.Select(Csv)))) + "\n");
Console.WriteLine($"onnxocrbench: CSV -> {csvPath}");

foreach ((_, OnnxOcrEngine engine) in engines)
{
    engine.Dispose();
}

foreach (BenchFrame frame in frames)
{
    frame.Bmp.Dispose();
}

return 0;

record BenchFrame(string Name, int W, int H, byte[] Bgra, float[] Widths, Bitmap Bmp);

record EvalResult(int Matched, int NonEmpty, int Exact, List<(string Line, string Text)> Texts);

// Live per-process memory counters (PROCESS_MEMORY_COUNTERS) — the same API Get-Process reads.
static class Win32Mem
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Counters
    {
        public int cb;
        public int PageFaultCount;
        public long PeakWorkingSetSize;
        public long WorkingSetSize;
        public long QuotaPeakPagedPoolUsage;
        public long QuotaPagedPoolUsage;
        public long QuotaNonPagedPoolUsage;
        public long PagefileUsage;
        public long PeakPagefileUsage;
        public long PrivateUsage;
    }

    [DllImport("psapi.dll", SetLastError = true)]
    public static extern bool GetProcessMemoryInfo(IntPtr process, ref Counters counters, int size);
}
