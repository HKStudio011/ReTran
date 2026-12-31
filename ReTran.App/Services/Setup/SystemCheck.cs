using System.Runtime.InteropServices;

namespace ReTran_App.Services.Setup;

/// <summary>
/// One display adapter as seen by the system: display name, discrete flag, and driver version in the
/// raw form the source supplies it (WMI gives NVIDIA's INF form "DDI.0.BRANCH.TTTT", where the BRANCH
/// segment carries the product family — see
/// <see cref="SystemCheck.TryGetNvidiaProductVersion"/> for the mapping to NVIDIA's product-version form).
/// Một display adapter hệ thống nhìn thấy: tên hiển thị, cờ card rời, phiên bản driver ở dạng thô mà
/// nguồn cung cấp (WMI trả dạng INF của NVIDIA "DDI.0.BRANCH.TTTT", trong đó segment BRANCH mang họ sản
/// phẩm — xem <see cref="SystemCheck.TryGetNvidiaProductVersion"/> để biết cách ánh xạ về dạng product version).
/// </summary>
/// <param name="Name">
/// Adapter display name, e.g. "NVIDIA GeForce RTX 5060 Ti".
/// Tên hiển thị của adapter, vd "NVIDIA GeForce RTX 5060 Ti".
/// </param>
/// <param name="IsDiscrete">
/// True for a discrete/dedicated adapter; false for an iGPU or when unknown.
/// True là card rời; false là iGPU hoặc không xác định được.
/// </param>
/// <param name="DriverVersion">
/// Raw driver version string, or null when the source could not read one.
/// Chuỗi phiên bản driver dạng thô, hoặc null khi nguồn không đọc được.
/// </param>
public sealed record VideoAdapterInfo(string Name, bool IsDiscrete, string? DriverVersion);

/// <summary>
/// Source of the display-adapter inventory consumed by <see cref="SystemCheck"/>. Implementations must
/// be defensive: an unreadable source returns an empty list, never throws.
/// Nguồn cung cấp danh sách display adapter cho <see cref="SystemCheck"/>. Implementation phải phòng
/// thủ: nguồn không đọc được thì trả danh sách rỗng, không được ném exception.
/// </summary>
public interface IVideoAdapterSource
{
    /// <summary>
    /// All display adapters present, in any order; empty when none can be read.
    /// Toàn bộ display adapter hiện có, thứ tự bất kỳ; rỗng khi không đọc được nguồn nào.
    /// </summary>
    IReadOnlyList<VideoAdapterInfo> GetAdapters();
}

/// <summary>
/// Outcome of the first-run system check: the wheel flavor (plus CUDA variant) to install, an optional
/// user-facing notice, and the hard-gate failure reason when the wizard must not start.
/// Kết quả check system lần đầu chạy: flavor wheel (kèm biến thể CUDA) sẽ cài, notice tùy chọn cho
/// người dùng, và lý do fail cổng cứng khi wizard không được phép bắt đầu.
/// </summary>
/// <param name="Ok">
/// True when every hard gate passed and the wizard may continue.
/// True khi mọi cổng cứng đạt và wizard được tiếp tục.
/// </param>
/// <param name="Flavor">
/// OCR wheel flavor selected for this machine.
/// Flavor wheel OCR được chọn cho máy này.
/// </param>
/// <param name="Notice">
/// Advisory message to show the user when the decision downgraded to CPU (driver/AMD/no-NVIDIA); null on
/// GPU. Carries an i18n key the UI resolves in the current language.
/// Thông báo advisory cho người dùng khi quyết định hạ xuống CPU (driver/AMD/không NVIDIA); null khi GPU.
/// Mang key i18n để UI resolve theo ngôn ngữ hiện hành.
/// </param>
/// <param name="FailureReason">
/// Non-null only when <paramref name="Ok"/> is false; a localizable message naming the failed gate
/// (host, file, disk, arch). Chỉ non-null khi <paramref name="Ok"/> false; thông điệp bản địa hoá nêu
/// rõ cổng đã fail (host, file, đĩa, arch).
/// </param>
/// <param name="UvExePresent">
/// Whether the bundled uv.exe exists on disk — later wizard steps skip with it (spec §4).
/// uv.exe đi kèm có tồn tại trên đĩa không — các bước sau của wizard skip nhờ cờ này (spec §4).
/// </param>
/// <param name="VenvPresent">
/// Whether the sidecar venv python already exists — the sync step can skip (spec §4).
/// Python của venv sidecar đã có chưa — bước sync có thể skip (spec §4).
/// </param>
/// <param name="CudaWheel">
/// "cu129" — the only paddlepaddle-gpu 3.4.x CUDA wheel the wizard installs — when
/// <paramref name="Flavor"/> is GPU; null when CPU.
/// "cu129" — wheel paddlepaddle-gpu 3.4.x CUDA duy nhất mà wizard cài — khi <paramref name="Flavor"/>
/// là GPU; null khi CPU.
/// </param>
public sealed record SystemCheckResult(
    bool Ok,
    OcrFlavor Flavor,
    SetupMessage? Notice,
    SetupMessage? FailureReason,
    bool UvExePresent,
    bool VenvPresent,
    string? CudaWheel);

/// <summary>
/// First-run system check (spec §4 step 1): picks the OCR wheel flavor — for NVIDIA, the GPU flavor
/// with the single supported paddlepaddle-gpu CUDA wheel ("cu129") when the driver reaches the
/// 576.02 floor, otherwise CPU with a notice — and fails the wizard outright on hard gates: non-x64
/// OS, missing uv.exe, disk below the per-flavor floor, unreachable network-probe host. Pure: every
/// side effect (adapter source, disk query, HTTPS probe, file existence) is injected, so the decision
/// is unit-testable with fakes.
/// Check system lần đầu chạy (spec §4 bước 1): chọn flavor wheel OCR — với NVIDIA là flavor GPU kèm
/// wheel paddlepaddle-gpu CUDA duy nhất ("cu129") khi driver đạt sàn 576.02, không thì CPU kèm notice
/// — và fail cứng wizard khi phạm cổng: OS non-x64, thiếu uv.exe, đĩa dưới ngưỡng theo flavor, host
/// probe không tới được. Thuần khiết: mọi side effect (nguồn adapter, hỏi đĩa, probe HTTPS, kiểm tra
/// file) đều được inject nên decision test được bằng fake.
/// </summary>
public static class SystemCheck
{
    // Số đo thật 2026-11-07 (Task 11b): venv GPU sau `uv sync` = 3,96 GB — sàn 8 GB vẫn dư cho model.
    // Measured 2026-11-07 (Task 11b): GPU venv after `uv sync` = 3.96 GB — the 8 GB floor still leaves
    // headroom for models.
    /// <summary>
    /// Free-disk floor for the GPU flavor (~wheel + venv + models headroom, spec §5.7) — recalibrate
    /// with measured `uv sync` sizes (spec §10).
    /// Ngưỡng đĩa trống cho flavor GPU (đệm wheel + venv + model, spec §5.7) — hiệu chỉnh bằng số đo
    /// `uv sync` thật (spec §10).
    /// </summary>
    public const long MinFreeBytesGpu = 8L * 1024 * 1024 * 1024;

    // Số đo thật 2026-11-07 (Task 11b): venv CPU sau `uv sync` = 0,67 GB, wheel paddle CPU ~105,5 MB
    // (đo 100,7 MiB) — sàn hạ từ 5 GB xuống 2 GB vẫn dư nhiều. Measured 2026-11-07 (Task 11b): CPU venv
    // after `uv sync` = 0.67 GB, paddle CPU wheel ~105.5 MB (measured 100.7 MiB) — the floor drops from
    // 5 GB to 2 GB with plenty of headroom.
    /// <summary>
    /// Free-disk floor for the CPU flavor (spec §5.7) — recalibrate with measured sizes (spec §10).
    /// Ngưỡng đĩa trống cho flavor CPU (spec §5.7) — hiệu chỉnh bằng số đo thật (spec §10).
    /// </summary>
    public const long MinFreeBytesCpu = 2L * 1024 * 1024 * 1024;

    /// <summary>
    /// Hosts setup must reach over HTTPS: PyPI, the PaddlePaddle wheel index, and GitHub (uv downloads
    /// its managed CPython from python-build-standalone releases there, spec §5.7). Published as a
    /// read-only view so callers cannot mutate the shared probe list.
    /// Các host setup phải tới được qua HTTPS: PyPI, index wheel PaddlePaddle, và GitHub (uv tải
    /// CPython managed từ python-build-standalone releases ở đó, spec §5.7). Publish dưới dạng read-only
    /// view để caller không sửa được danh sách probe chia sẻ chung.
    /// </summary>
    public static IReadOnlyList<string> NetworkProbeHosts { get; } =
        ["pypi.org", "www.paddlepaddle.org.cn", "github.com"];
    // Host model của paddlex xác nhận khi implement (spec §10) — thêm vào danh sách này lúc đó.

    // Sàn driver duy nhất cho wheel paddlepaddle-gpu 3.4.x còn lại: CUDA 12.9 GA yêu cầu Windows x86_64
    // >= 576.02 (CUDA Toolkit Release Notes Table 3). Ngưỡng mã hóa major*100+minor. Các nấc cũ bỏ sau
    // đo thật 2026-11-07: index paddle cu126 KHÔNG có wheel 3.4.0 cho cp313/win_amd64 (tối đa 3.3.1) nên
    // `uv sync` với pin ==3.4.0 không resolve được; nấc cu130 cần họ gói nvidia-*-cu13 khác + driver >= 580.
    // Chỉ còn wheel "cu129".
    //
    // Single driver floor for the only remaining paddlepaddle-gpu 3.4.x CUDA wheel: CUDA 12.9 GA requires
    // Windows x86_64 >= 576.02 (CUDA Toolkit Release Notes Table 3). Floor encoded as major*100+minor. The
    // old rungs were dropped after measuring on 2026-11-07: the paddle cu126 index has NO 3.4.0 wheel for
    // cp313/win_amd64 (max 3.3.1), so `uv sync` with the ==3.4.0 pin cannot resolve it; the cu130 rung
    // needs a different nvidia-*-cu13 package family plus driver >= 580. Only the "cu129" wheel remains.
    private const int MinDriverForCu129 = 57_602; // 576.02 — CUDA 12.9 GA

    // Hạng wheel khi phải chọn giữa nhiều adapter NVIDIA: theo SỐ PHIÊN BẢN CUDA (12.9 → 129), không so
    // sánh ordinal nhãn "cuXXX" — nhãn ngắn hơn ("cu99") hay dài hơn ("cu10x") đều làm phép so sánh chuỗi
    // sai. Giữ hạng nguyên dù mới còn một nấc duy nhất: thêm nấc sau này chỉ cần thêm một nhãn + một hạng,
    // không phụ thuộc cách đặt tên.
    // Wheel rank when several NVIDIA adapters compete: by CUDA VERSION NUMBER (12.9 → 129), never by
    // string.CompareOrdinal on the "cuXXX" label — a shorter ("cu99") or longer ("cu10x") label breaks
    // ordinal comparison. The integer rank stays even with a single rung: adding one later means adding a
    // label plus a rank, independent of the naming scheme.
    private const int Cuda129Rank = 129; // "cu129"

    private const long BytesPerGb = 1024L * 1024 * 1024;

    private static bool NameContains(string name, string token) =>
        name.Contains(token, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Runs the check gates in order: x64 OS → uv.exe present → flavor + CUDA wheel from the adapters
    /// (the NVIDIA cu129 floor wins over AMD/iGPU notices) → disk floor for that flavor → an HTTPS probe
    /// of every <see cref="NetworkProbeHosts"/> entry. The arch gate reads <see cref="RuntimeInformation.OSArchitecture"/>
    /// through the injectable <paramref name="osArchitecture"/> seam (same pattern as
    /// <paramref name="fileExists"/>): the app ships an x64-only uv.exe and x64-only paddle wheels, so an
    /// ARM64 Windows machine — which runs Win32 code fine via emulation — must still be sent to the CPU
    /// path / fail the gate rather than assume a 32-bit OS. With <paramref name="onnxEngine"/> the
    /// sidecar artifact gate (uv.exe) and the env/models checklist rows are skipped — the in-process
    /// ONNX engine installs none of those artifacts.
    /// Chạy các cổng check theo thứ tự: OS x64 → uv.exe có mặt → flavor + wheel CUDA từ adapter (sàn
    /// cu129 của NVIDIA thắng notice AMD/iGPU) → ngưỡng đĩa theo flavor đó → probe HTTPS từng host trong
    /// <see cref="NetworkProbeHosts"/>. Cổng arch đọc <see cref="RuntimeInformation.OSArchitecture"/> qua
    /// seam inject được <paramref name="osArchitecture"/> (cùng pattern với <paramref name="fileExists"/>):
    /// app phát hành uv.exe chỉ bản x64 và wheel paddle chỉ bản x64, nên máy Windows ARM64 — vẫn chạy code
    /// Win32 bình thường nhờ emulation — vẫn phải bị cổng arch chặn, thay vì bị gán là "Windows 32-bit".
    /// Với <paramref name="onnxEngine"/>, cổng artifact sidecar (uv.exe) và các dòng checklist
    /// env/models được bỏ qua — engine ONNX in-process không cài những artifact đó.
    /// </summary>
    /// <param name="adapters">
    /// Display-adapter inventory. / Danh sách display adapter.
    /// </param>
    /// <param name="diskFreeBytes">
    /// Free bytes on the volume containing the given path; called once with <see cref="SetupPaths.AppDir"/>.
    /// Số byte trống trên ổ chứa path được đưa; gọi một lần với <see cref="SetupPaths.AppDir"/>.
    /// </param>
    /// <param name="isHostReachable">
    /// Short-timeout HTTPS reachability probe per host. / Probe HTTPS tới được hay không, timeout ngắn, theo từng host.
    /// </param>
    /// <param name="fileExists">
    /// File-existence probe for uv.exe and the venv python; defaults to <see cref="File.Exists"/>;
    /// injectable so the uv gate is unit-testable (the real uv.exe is copied into the test output too).
    /// Probe tồn tại file cho uv.exe và python của venv; mặc định là <see cref="File.Exists"/>; inject
    /// được để cổng uv unit-test được (uv.exe thật cũng được copy vào output của test).
    /// </param>
    /// <param name="osArchitecture">
    /// OS architecture the arch gate tests against <see cref="Architecture.X64"/>; defaults to
    /// <see cref="RuntimeInformation.OSArchitecture"/> and is injectable so the ARM64/X86 branch is
    /// unit-testable. Optional, so every existing call site keeps compiling.
    /// Kiến trúc OS mà cổng arch so với <see cref="Architecture.X64"/>; mặc định là
    /// <see cref="RuntimeInformation.OSArchitecture"/> và inject được để nhánh ARM64/X86 unit-test được.
    /// Optional nên mọi call site đang có vẫn compile.
    /// </param>
    /// <param name="progress">
    /// Optional checklist-progress sink: the run emits one Pending batch for the whole display order,
    /// then Running → Ok/Warn/Fail per item. Reporting failures are swallowed so the channel can never
    /// break the check itself.
    /// Kênh tiến độ checklist tuỳ chọn: lượt chạy phát một batch Pending cho toàn bộ thứ tự hiển thị,
    /// rồi Running → Ok/Warn/Fail từng mục. Lỗi của kênh báo cáo bị nuốt để không bao giờ phá lượt check.
    /// </param>
    /// <param name="countModelEntries">
    /// Counts installed models for one directory (0 when unreadable); injectable for tests, defaults to
    /// counting the entries of <c>models/official_models</c>.
    /// Đếm model đã cài trong một thư mục (0 khi không đọc được); inject cho test, mặc định đếm entry
    /// của <c>models/official_models</c>.
    /// </param>
    /// <param name="onnxEngine">
    /// True when the OCR engine flag (<c>ocrEngine</c> in <c>core\config.json</c>) selects the
    /// in-process ONNX engine: the sidecar artifact gate (uv.exe) and the env/models checklist rows
    /// are skipped — the in-process engine installs no paddle venv and no official_models. Every
    /// other gate (arch, flavor, disk, network) is unchanged.
    /// True khi cờ engine OCR (<c>ocrEngine</c> trong <c>core\config.json</c>) chọn engine ONNX
    /// in-process: cổng artifact sidecar (uv.exe) và các dòng checklist env/models được bỏ qua —
    /// engine in-process không cài venv paddle cũng không cài official_models. Mọi cổng khác
    /// (arch, flavor, đĩa, mạng) giữ nguyên.
    /// </param>
    /// <returns>
    /// The decision (Flavor, CudaWheel, Notice) when every gate passes; otherwise Ok=false with
    /// FailureReason naming the failed gate.
    /// Quyết định (Flavor, CudaWheel, Notice) khi mọi cổng đạt; ngược lại Ok=false kèm FailureReason
    /// nêu rõ cổng fail.
    /// </returns>
    public static SystemCheckResult Run(
        IVideoAdapterSource adapters,
        Func<string, long> diskFreeBytes,
        Func<string, bool> isHostReachable,
        Func<string, bool>? fileExists = null,
        Func<Architecture>? osArchitecture = null,
        Action<SetupCheckItem>? progress = null,
        Func<string, int>? countModelEntries = null,
        bool onnxEngine = false)
    {
        ArgumentNullException.ThrowIfNull(adapters);
        ArgumentNullException.ThrowIfNull(diskFreeBytes);
        ArgumentNullException.ThrowIfNull(isHostReachable);
        fileExists ??= File.Exists;
        osArchitecture ??= static () => RuntimeInformation.OSArchitecture;
        countModelEntries ??= DefaultCountModelEntries;

        bool uvExePresent = fileExists(SetupPaths.UvExe);
        bool venvPresent = fileExists(SetupPaths.VenvPythonExe);

        // UI nhận một lượt Pending cho đủ danh sách trước khi mục nào chạy — checklist hiện đủ dòng
        // ngay từ giây đầu. Engine onnx bỏ 3 dòng artifact sidecar khỏi cả batch lẫn phần chạy.
        // The UI receives one Pending batch for the full list before anything runs, so the checklist
        // shows every row from the very first moment. The onnx engine drops the 3 sidecar artifact
        // rows from both the batch and the run.
        EmitAllPending(progress, onnxEngine);

        // 1) files — cổng uv.exe, chạy TRƯỚC cổng arch (2026-11-15) để thứ tự chạy = thứ tự hiển thị
        // của checklist; hệ quả chấp nhận: máy vừa sai arch vừa thiếu uv.exe báo lỗi uv trước.
        // 2) env + 3) models — thông tin, KHÔNG phải cổng: máy mới chưa có gì vẫn qua bình thường.
        // Cả ba khối là artifact sidecar (venv/uv/paddle official_models) — engine onnx không cài gì
        // trong số đó nên bỏ qua toàn bộ: không cổng, không dòng checklist, không báo thiếu.
        // 1) files — the uv.exe gate, run BEFORE the arch gate (2026-11-15) so execution order equals
        // the checklist's display order; accepted consequence: a machine that is both wrong-arch and
        // missing uv.exe reports the uv error first.
        // 2) env + 3) models — informational, NOT gates: a clean machine still passes.
        // All three blocks are sidecar artifacts (venv/uv/paddle official_models) — the onnx engine
        // installs none of them, so skip all of it: no gate, no checklist rows, no "missing" report.
        if (!onnxEngine)
        {
            // 1) files
            Emit(progress, new SetupCheckItem(FilesCheckId, SetupCheckState.Running, LabelFiles));
            if (!uvExePresent)
            {
                SetupMessage missingUv = SetupMessage.Of("setup.fail.uvMissing", SetupPaths.UvExe);
                Emit(progress, new SetupCheckItem(FilesCheckId, SetupCheckState.Fail, LabelFiles, missingUv));
                return Fail(OcrFlavor.Cpu, missingUv, uvExePresent, venvPresent);
            }
            Emit(progress, new SetupCheckItem(FilesCheckId, SetupCheckState.Ok, LabelFiles));

            // 2) env
            Emit(progress, new SetupCheckItem(EnvCheckId, SetupCheckState.Running, LabelEnv));
            Emit(progress, new SetupCheckItem(EnvCheckId, SetupCheckState.Ok, LabelEnv,
                SetupMessage.Of(venvPresent ? "setup.check.env.present" : "setup.check.env.absent")));

            // 3) models
            int modelCount = countModelEntries(
                Path.Combine(SetupPaths.ModelsDir, SetupState.OfficialModelsSubdir));
            Emit(progress, new SetupCheckItem(ModelsCheckId, SetupCheckState.Running, LabelModels));
            Emit(progress, new SetupCheckItem(ModelsCheckId, SetupCheckState.Ok, LabelModels,
                modelCount > 0
                    ? SetupMessage.Of("setup.check.models.present", modelCount.ToString())
                    : SetupMessage.Of("setup.check.models.absent")));
        }

        // 4) arch — Không dùng Environment.Is64BitOperatingSystem: máy ARM64 trả true (Win32-on-ARM)
        // nhưng uv.exe đi kèm + wheel paddle chỉ có bản x64. Thông báo cũng không được nói "Windows 32-bit".
        // 4) arch — Environment.Is64BitOperatingSystem is deliberately not used: an ARM64 machine
        // reports true (Win32-on-ARM) while the bundled uv.exe and the paddle wheels are x64-only.
        // The message must not claim "Windows 32-bit" either.
        Architecture architecture = osArchitecture();
        SetupMessage archLabel = SetupMessage.Of(
            "setup.check.arch.label", $"Windows {architecture.ToString().ToLowerInvariant()}");
        Emit(progress, new SetupCheckItem(ArchCheckId, SetupCheckState.Running, archLabel));
        if (architecture != Architecture.X64)
        {
            SetupMessage archFail = SetupMessage.Of("setup.fail.arch", architecture.ToString());
            Emit(progress, new SetupCheckItem(ArchCheckId, SetupCheckState.Fail, archLabel, archFail));
            return Fail(OcrFlavor.Cpu, archFail, uvExePresent, venvPresent);
        }
        Emit(progress, new SetupCheckItem(ArchCheckId, SetupCheckState.Ok, archLabel));

        // 5) gpu — quyết định flavor; có notice hạ cấp (driver/AMD/không NVIDIA) là Warn, kèm notice
        // làm detail. Cảnh báo của màn 1b cũ giờ sống trong dòng này.
        // 5) gpu — the flavor decision; a downgrade notice (driver/AMD/no NVIDIA) makes it Warn with
        // the notice as its detail line. The old screen-1b advisory now lives on this row.
        (OcrFlavor flavor, SetupMessage? notice, string? cudaWheel, SetupMessage gpuLabel) =
            DecideFlavor(adapters.GetAdapters());
        Emit(progress, new SetupCheckItem(GpuCheckId, SetupCheckState.Running, gpuLabel));
        Emit(progress, new SetupCheckItem(
            GpuCheckId,
            notice is null ? SetupCheckState.Ok : SetupCheckState.Warn,
            gpuLabel,
            notice ?? SetupMessage.Of(
                flavor == OcrFlavor.Gpu ? "setup.check.gpu.build.gpu" : "setup.check.gpu.build.cpu")));

        // 6) disk
        long minimumFree = flavor == OcrFlavor.Gpu ? MinFreeBytesGpu : MinFreeBytesCpu;
        long freeBytes = diskFreeBytes(SetupPaths.AppDir);
        string flavorLabel = flavor == OcrFlavor.Gpu ? "GPU" : "CPU";
        SetupMessage diskLabel = SetupMessage.Of(
            "setup.check.disk.label", (freeBytes / (double)BytesPerGb).ToString("0.##"));
        Emit(progress, new SetupCheckItem(DiskCheckId, SetupCheckState.Running, diskLabel));
        if (freeBytes < minimumFree)
        {
            SetupMessage diskFail = SetupMessage.Of("setup.fail.disk",
                flavorLabel,
                (minimumFree / BytesPerGb).ToString(),
                (freeBytes / (double)BytesPerGb).ToString("0.##"));
            Emit(progress, new SetupCheckItem(DiskCheckId, SetupCheckState.Fail, diskLabel, diskFail));
            return Fail(flavor, diskFail, uvExePresent, venvPresent);
        }
        Emit(progress, new SetupCheckItem(DiskCheckId, SetupCheckState.Ok, diskLabel,
            SetupMessage.Of("setup.check.disk.detail",
                (minimumFree / BytesPerGb).ToString(), flavorLabel)));

        // 7) net — probe tuần tự; host lỗi dừng ngay (Fail), các mục sau giữ Pending.
        // 7) net — sequential probes; the failing host stops the run (Fail), later rows stay Pending.
        foreach (string host in NetworkProbeHosts)
        {
            SetupMessage netLabel = SetupMessage.Of("setup.check.net.label", host);
            Emit(progress, new SetupCheckItem(NetCheckId(host), SetupCheckState.Running, netLabel));
            if (!isHostReachable(host))
            {
                SetupMessage netFail = SetupMessage.Of("setup.fail.network", host);
                Emit(progress, new SetupCheckItem(NetCheckId(host), SetupCheckState.Fail, netLabel, netFail));
                return Fail(flavor, netFail, uvExePresent, venvPresent);
            }
            Emit(progress, new SetupCheckItem(NetCheckId(host), SetupCheckState.Ok, netLabel));
        }

        return new SystemCheckResult(true, flavor, notice, null, uvExePresent, venvPresent, cudaWheel);
    }

    private static SystemCheckResult Fail(OcrFlavor flavor, SetupMessage reason, bool uvExePresent, bool venvPresent)
        => new(false, flavor, null, reason, uvExePresent, venvPresent, CudaWheel: null);

    // ── checklist ids & labels (kênh tiến độ, 2026-11-15) ─────────────────────────────────────────
    // ── checklist ids & labels (progress channel, 2026-11-15) ─────────────────────────────────────

    private const string FilesCheckId = "files";
    private const string EnvCheckId = "env";
    private const string ModelsCheckId = "models";
    private const string ArchCheckId = "arch";
    private const string GpuCheckId = "gpu";
    private const string DiskCheckId = "disk";

    private static string NetCheckId(string host) => $"net:{host}";

    private static readonly SetupMessage LabelFiles = SetupMessage.Of("setup.check.files.label");
    private static readonly SetupMessage LabelEnv = SetupMessage.Of("setup.check.env.label");
    private static readonly SetupMessage LabelModels = SetupMessage.Of("setup.check.models.label");

    /// <summary>
    /// Reports one checklist item, swallowing reporting failures: the progress channel is advisory
    /// and must never break the check itself.
    /// Báo cáo một mục checklist, nuốt lỗi báo cáo: kênh tiến độ chỉ để hiển thị, không bao giờ được
    /// phá chính lượt check.
    /// </summary>
    private static void Emit(Action<SetupCheckItem>? progress, SetupCheckItem item)
    {
        try { progress?.Invoke(item); }
        catch (Exception) { }
    }

    /// <summary>
    /// Emits the full Pending batch in display order so the checklist renders every row upfront;
    /// placeholders ("…") stand for values only known once the item runs. With the onnx engine flag
    /// the three sidecar artifact rows (files/env/models) are left out of the batch entirely.
    /// Phát một lượt Pending cho toàn bộ danh sách theo thứ tự hiển thị để checklist hiện đủ dòng;
    /// giá trị chưa biết dùng placeholder ("…"). Với cờ engine onnx, ba dòng artifact sidecar
    /// (files/env/models) được loại khỏi batch hoàn toàn.
    /// </summary>
    private static void EmitAllPending(Action<SetupCheckItem>? progress, bool onnxEngine)
    {
        if (progress is null) return;

        if (!onnxEngine)
        {
            Emit(progress, new SetupCheckItem(FilesCheckId, SetupCheckState.Pending, LabelFiles));
            Emit(progress, new SetupCheckItem(EnvCheckId, SetupCheckState.Pending, LabelEnv));
            Emit(progress, new SetupCheckItem(ModelsCheckId, SetupCheckState.Pending, LabelModels));
        }
        Emit(progress, new SetupCheckItem(ArchCheckId, SetupCheckState.Pending,
            SetupMessage.Of("setup.check.arch.label", "…")));
        Emit(progress, new SetupCheckItem(GpuCheckId, SetupCheckState.Pending,
            SetupMessage.Of("setup.check.gpu.label", "…", "…")));
        Emit(progress, new SetupCheckItem(DiskCheckId, SetupCheckState.Pending,
            SetupMessage.Of("setup.check.disk.label", "…")));
        foreach (string host in NetworkProbeHosts)
        {
            Emit(progress, new SetupCheckItem(NetCheckId(host), SetupCheckState.Pending,
                SetupMessage.Of("setup.check.net.label", host)));
        }
    }

    /// <summary>
    /// Counts entries of the official-models directory (0 when missing or unreadable) for the coarse
    /// system-check cache row. Setup completion and repair do not use this count: they validate every
    /// selected model directory and reject incomplete <c>.partial</c> artifacts instead.
    /// Đếm entry của thư mục official_models (0 khi thiếu hoặc không đọc được) cho dòng kiểm tra cache
    /// tổng quát. Điều kiện hoàn tất và repair của Setup không dùng số này: chúng kiểm tra từng thư mục
    /// model đã chọn và loại artifact <c>.partial</c> chưa hoàn chỉnh.
    /// </summary>
    private static int DefaultCountModelEntries(string dir)
    {
        try
        {
            return Directory.Exists(dir) ? Directory.EnumerateFileSystemEntries(dir).Count() : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>
    /// Flavor decision (spec §3.5, §5.7): a DISCRETE NVIDIA adapter whose driver reaches the cu129 floor
    /// (≥ 576.02) → GPU flavor with the "cu129" wheel; a discrete NVIDIA adapter present but none
    /// qualifies (old or unreadable driver) → CPU + the "driver chưa đủ mới" notice that quotes 576.02
    /// and offers updating the driver and re-running Setup for the GPU flavor; discrete AMD → CPU + the
    /// spec's AMD notice; nothing else matches → CPU + a light notice that never says "card AMD".
    /// Also returns the checklist's gpu-row label (card name + driver display) for the progress channel.
    /// Quyết định flavor (spec §3.5, §5.7): adapter NVIDIA RỜI có driver đạt sàn cu129 (≥ 576.02) → GPU
    /// flavor kèm wheel "cu129"; có NVIDIA rời nhưng không adapter nào đạt (driver cũ hoặc không đọc được)
    /// → CPU + notice "driver chưa đủ mới" nêu mốc 576.02 và gợi ý cập nhật driver rồi chạy lại Setup để
    /// dùng bản GPU; AMD rời → CPU + notice AMD đúng spec; còn lại → CPU + notice nhẹ, tuyệt đối không
    /// nhắc "card AMD". Kèm label dòng gpu của checklist (tên card + driver hiển thị) cho kênh tiến độ.
    /// </summary>
    private static (OcrFlavor Flavor, SetupMessage? Notice, string? CudaWheel, SetupMessage GpuLabel) DecideFlavor(
        IReadOnlyList<VideoAdapterInfo> adapters)
    {
        bool nvidiaDiscretePresent = false;
        bool amdDiscrete = false;
        string? bestWheel = null;
        int bestWheelRank = 0;
        string? bestName = null;
        string? bestDriver = null;
        string? firstNvidiaName = null;
        string? firstNvidiaDriver = null;
        string? amdName = null;
        string? amdDriver = null;

        foreach (VideoAdapterInfo adapter in adapters)
        {
            // Spec §3.5 chỉ xét NVIDIA RỜI, đối xứng với nhánh AMD bên dưới: adapter iGPU đời cũ hoặc
            // adapter ảo đặt tên "NVIDIA …" không được chọn flavor GPU. GIỚI HẠN đã biết: IsDiscrete đến
            // từ heuristic đặt tên VideoAdapterSource.IsDiscreteName, nên adapter data-center/pro không
            // mang token GeForce/Quadro/Tesla/NVS (vd "NVIDIA T4") bị coi là không rời và rớt xuống CPU —
            // hướng fail-safe (không bao giờ cài wheel mà driver máy đó không chạy nổi).
            // Spec §3.5 considers a DISCRETE NVIDIA only, symmetric with the AMD branch below: an old iGPU
            // or a virtual adapter named "NVIDIA …" must not pick the GPU flavor. KNOWN LIMITATION:
            // IsDiscrete comes from the name heuristic VideoAdapterSource.IsDiscreteName, so a
            // data-center/pro adapter without a GeForce/Quadro/Tesla/NVS token (e.g. "NVIDIA T4") counts
            // as non-discrete and falls back to CPU — the fail-safe direction (it never installs a wheel
            // that machine's driver cannot run).
            if (adapter.IsDiscrete && NameContains(adapter.Name, "NVIDIA"))
            {
                nvidiaDiscretePresent = true;
                firstNvidiaName ??= adapter.Name;
                firstNvidiaDriver ??= adapter.DriverVersion;
                string? wheel = CudaWheelForAdapter(adapter);
                int rank = WheelRank(wheel);
                // Optimus/nhiều card NVIDIA: giữ wheel có hạng CAO NHẤT (rank số nguyên, không so nhãn).
                // Optimus / several NVIDIA cards: keep the HIGHEST-ranked wheel (integer rank, not labels).
                if (rank > bestWheelRank)
                {
                    bestWheel = wheel;
                    bestWheelRank = rank;
                    bestName = adapter.Name;
                    bestDriver = adapter.DriverVersion;
                }
            }
            else if (adapter.IsDiscrete && (NameContains(adapter.Name, "Radeon") || NameContains(adapter.Name, "AMD")))
            {
                amdDiscrete = true;
                amdName ??= adapter.Name;
                amdDriver ??= adapter.DriverVersion;
            }
        }

        if (bestWheel is not null)
        {
            return (OcrFlavor.Gpu, null, bestWheel,
                SetupMessage.Of("setup.check.gpu.label", bestName ?? "NVIDIA", NvidiaDriverDisplay(bestDriver)));
        }

        if (nvidiaDiscretePresent)
        {
            // Nội dung notice (kèm mốc sàn driver) nằm ở key i18n setup.notice.oldDriver.
            // The notice text (including the driver floor) lives in the i18n key setup.notice.oldDriver.
            return (OcrFlavor.Cpu, SetupMessage.Of("setup.notice.oldDriver"), null,
                SetupMessage.Of("setup.check.gpu.label",
                    firstNvidiaName ?? "NVIDIA", NvidiaDriverDisplay(firstNvidiaDriver)));
        }

        if (amdDiscrete)
        {
            return (OcrFlavor.Cpu, SetupMessage.Of("setup.notice.amdCpu"), null,
                SetupMessage.Of("setup.check.gpu.label", amdName ?? "AMD", amdDriver ?? "—"));
        }

        return (OcrFlavor.Cpu, SetupMessage.Of("setup.notice.noGpu"), null,
            SetupMessage.Of("setup.check.gpu.none"));
    }

    /// <summary>
    /// Formats an NVIDIA WMI driver string as the product version ("617.42"); unreadable strings fall
    /// back to the raw value, a missing one to "—".
    /// Định dạng chuỗi driver WMI của NVIDIA thành product version ("617.42"); không đọc được thì trả
    /// chuỗi thô, thiếu hẳn thì "—".
    /// </summary>
    private static string NvidiaDriverDisplay(string? rawDriver) =>
        TryGetNvidiaProductVersion(rawDriver, out (int Major, int Minor) productVersion)
            ? $"{productVersion.Major}.{productVersion.Minor:00}"
            : rawDriver ?? "—";

    private static string? CudaWheelForAdapter(VideoAdapterInfo adapter)
        => TryGetNvidiaProductVersion(adapter.DriverVersion, out var productVersion)
            ? CudaWheelForDriverVersion(productVersion.Major, productVersion.Minor)
            : null;

    /// <summary>
    /// Integer rank of a CUDA wheel label, used to pick the best wheel across several NVIDIA adapters
    /// (R43): rank = the CUDA version number ("cu129" → 129), so ordering never depends on how the label
    /// string compares. Must stay in sync with the labels returned by
    /// <see cref="CudaWheelForDriverVersion"/>; null or an unlisted label ranks 0 and never wins.
    /// Hạng nguyên của nhãn wheel CUDA, dùng để chọn wheel tốt nhất giữa nhiều adapter NVIDIA (R43):
    /// rank = số phiên bản CUDA ("cu129" → 129), nên thứ tự không bao giờ phụ thuộc cách so sánh chuỗi
    /// nhãn. Phải khớp với các nhãn mà <see cref="CudaWheelForDriverVersion"/> trả về; null hoặc nhãn chưa
    /// khai báo có hạng 0 và không bao giờ thắng.
    /// </summary>
    private static int WheelRank(string? wheel) => wheel switch
    {
        "cu129" => Cuda129Rank,
        _ => 0,
    };

    /// <summary>
    /// Maps an NVIDIA Windows product driver version (major + two-digit minor, e.g. 576 and 02 for
    /// 576.02) to the paddlepaddle-gpu 3.4.x CUDA wheel variant when the driver FULLY supports it:
    /// ≥ 576.02 → "cu129" (CUDA 12.9 GA floor, CUDA Toolkit Release Notes Table 3), below 576.02 or an
    /// out-of-format minor → null (CPU flavor). The cu130/cu126 rungs were removed after measuring on
    /// 2026-11-07: the paddle cu126 index has no 3.4.0 wheel for cp313/win_amd64 and cu130 needs a
    /// different nvidia package family. Pure.
    /// Ánh xạ product driver version NVIDIA trên Windows (major + minor đúng 2 chữ số, vd 576 và 02
    /// cho 576.02) sang biến thể wheel paddlepaddle-gpu 3.4.x CUDA khi driver hỗ trợ ĐẦY ĐỦ:
    /// ≥ 576.02 → "cu129" (sàn CUDA 12.9 GA, CUDA Toolkit Release Notes Table 3), dưới 576.02 hoặc minor
    /// sai format → null (flavor CPU). Các nấc cu130/cu126 đã bỏ sau đo thật 2026-11-07: index paddle
    /// cu126 không có wheel 3.4.0 cho cp313/win_amd64 và cu130 cần họ gói nvidia khác. Hàm thuần.
    /// </summary>
    /// <param name="productMajor">
    /// Driver major, e.g. 576. / Major của driver, vd 576.
    /// </param>
    /// <param name="productMinor">
    /// Driver minor, always two digits (0..99); out-of-range values map to null.
    /// Minor của driver, luôn 2 chữ số (0..99); ngoài khoảng → null.
    /// </param>
    /// <returns>
    /// "cu129" when the driver reaches the 576.02 floor, or null otherwise (CPU flavor).
    /// "cu129" khi driver đạt sàn 576.02, hoặc null nếu không (flavor CPU).
    /// </returns>
    public static string? CudaWheelForDriverVersion(int productMajor, int productMinor)
    {
        if (productMinor is < 0 or > 99)
        {
            return null;
        }

        int version = productMajor * 100 + productMinor;
        return version >= MinDriverForCu129 ? "cu129" : null;
    }

    /// <summary>
    /// Maps NVIDIA's WMI/INF driver version ("DDI.0.BRANCH.TTTT") to NVIDIA's product-version space
    /// (major, two-digit minor). The PRODUCT FAMILY comes from the third segment — the driver branch:
    /// 14 → 4xx, 15 → 5xx, 16 → 6xx — while TTTT encodes (productMajor % 100) * 100 + productMinor.
    /// The first segment (DDI/INF major) carries NO product information and must never gate the
    /// decision: branch 15 ships under DDI major 31 ("31.0.15.3699" = 536.99) AND under DDI major 32
    /// ("32.0.15.6094" = 560.94), and branch 14 ships under DDI major 27 ("27.21.14.5609" = 456.09).
    /// Measured on the dev machine: 2026-11-06 WMI "32.0.16.2114" ↔ nvidia-smi driver_version 621.14 and
    /// 2026-11-05 WMI "32.0.16.1742" ↔ nvidia-smi 617.42 — the hundreds digit follows the 16 branch, not
    /// the DDI major. Deriving the base from the DDI major (the behaviour before Task 10) turned 560.94
    /// into a non-existent 660.94 and made the wizard install cu130 on a machine whose driver only
    /// reaches cu126. Any other branch (e.g. 13 or 17) is refused, as are null, non-numeric and
    /// out-of-guard tails — callers treat that as "no CUDA support" and conservatively choose CPU with a
    /// notice. "nvdrv.dll", named by the old brief, does not exist on modern NVIDIA installs, so WMI is
    /// the source.
    /// Ánh xạ driver version NVIDIA dạng WMI/INF ("DDI.0.BRANCH.TTTT") sang không gian product version
    /// của NVIDIA (major, minor đúng 2 chữ số). HỌ SẢN PHẨM đến từ segment thứ ba — branch driver:
    /// 14 ⇒ 4xx, 15 ⇒ 5xx, 16 ⇒ 6xx — còn TTTT mã hóa (productMajor % 100) * 100 + productMinor. Segment
    /// đầu (DDI/INF major) KHÔNG mang thông tin sản phẩm và không bao giờ được gate: branch 15 chạy dưới
    /// DDI major 31 ("31.0.15.3699" = 536.99) LẪN 32 ("32.0.15.6094" = 560.94), còn branch 14 chạy dưới
    /// DDI major 27 ("27.21.14.5609" = 456.09). Đo trên máy dev: 2026-11-06 WMI "32.0.16.2114" ↔
    /// nvidia-smi driver_version 621.14 và 2026-11-05 WMI "32.0.16.1742" ↔ nvidia-smi 617.42 — số trăm đi
    /// theo branch 16 chứ không theo DDI major. Suy base từ DDI major (cách làm trước Task 10) biến 560.94
    /// thành 660.94 không tồn tại và khiến wizard cài cu130 trên máy mà driver chỉ tới nổi cu126. Mọi
    /// branch khác (vd 13 hay 17) bị từ chối, cùng với null, chuỗi không phải số và tail ngoài guard —
    /// caller coi là "không hỗ trợ CUDA", an toàn chọn CPU kèm notice. File "nvdrv.dll" brief cũ nhắc
    /// KHÔNG tồn tại trên bản cài NVIDIA hiện đại, nên WMI là nguồn.
    /// </summary>
    /// <param name="wmiDriverVersion">
    /// Raw WMI DriverVersion string. / Chuỗi WMI DriverVersion thô.
    /// </param>
    /// <param name="productVersion">
    /// Parsed (major, minor 0..99) when mapping succeeded. / (major, minor 0..99) khi ánh xạ thành công.
    /// </param>
    internal static bool TryGetNvidiaProductVersion(
        string? wmiDriverVersion,
        out (int Major, int Minor) productVersion)
    {
        productVersion = default;
        if (wmiDriverVersion is null)
        {
            return false;
        }

        string[] segments = wmiDriverVersion.Split('.');
        if (segments.Length < 4)
        {
            return false;
        }

        // segments[0] (DDI major) chỉ được parse như guard format — nó không còn là nguồn số trăm.
        // segments[0] (DDI major) is parsed only as a format guard — it is no longer the product base.
        if (!int.TryParse(segments[0], out _) || !int.TryParse(segments[2], out int branch)
            || !int.TryParse(segments[^1], out int tail))
        {
            return false;
        }

        // Số trăm của product version nằm ở BRANCH (segment thứ ba), không phải DDI major: branch 15
        // chạy dưới cả DDI 31 ("31.0.15.3699" = 536.99) lẫn 32 ("32.0.15.6094" = 560.94), branch 14 chạy
        // dưới DDI 27 ("27.21.14.5609" = 456.09). Xem doc comment ở trên cho chứng cứ đo thật.
        // The product version's hundreds digit comes from the BRANCH (third segment), never the DDI
        // major: branch 15 ships under DDI 31 ("31.0.15.3699" = 536.99) AND 32 ("32.0.15.6094" = 560.94),
        // and branch 14 ships under DDI 27 ("27.21.14.5609" = 456.09). Measured datapoints are in the
        // doc comment above.
        int productBase = branch switch { 14 => 400, 15 => 500, 16 => 600, _ => -1 };
        if (productBase < 0 || tail is < 0 or > 9999)
        {
            return false;
        }

        productVersion = (productBase + tail / 100, tail % 100);
        return true;
    }
}
