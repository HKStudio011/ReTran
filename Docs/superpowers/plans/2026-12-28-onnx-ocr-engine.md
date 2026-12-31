# ONNX OCR Engine (C# in-process) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Chạy OCR PP-OCR bằng ONNX in-process trong ReTran.Core (C#), bỏ phụ thuộc sidecar Python cho đường OCR mới, giữ sidecar làm fallback qua config flag.

**Architecture:** Giữ nguyên seam `ISidecarRpc` — thêm `InProcessOcrRpc` dispatch các method JSON-RPC (`ocr.spot`, `ocr.models.*`, `sidecar.ping/device`) vào `OnnxOcrEngine` + `OnnxModelManager` viết mới trong `ReTran.Core/Ocr/Onnx/`. `PipelineHost`/`OcrLoop`/`OcrPipeline` không đổi. `Program.cs` chọn engine theo `CoreConfig.OcrEngine`.

**Tech Stack:** .NET 10 (net10.0-windows), Microsoft.ML.OnnxRuntime.DirectML, Clipper2, xUnit v3.

**Spec:** `Docs/superpowers/specs/2026-12-28-onnx-ocr-engine-design.md`
**Nguồn model:** `Docs/notes/2026-12-28-onnx-model-sources.md`

## Global Constraints

- Doc comment song ngữ theo `AGENTS.md` (EN first sentence + VI equivalent) cho mọi public API mới.
- Perf budget: OCR throttle ~3fps, VRAM < 1GB; không block capture/OCR pipeline.
- Build/test: `dotnet build "ReTran.Tests/ReTran.Tests.csproj" --nologo -p:WindowsAppSdkBootstrapInitialize=false`; chạy test: `dotnet "ReTran.Tests/bin/Debug/net10.0-windows10.0.19041.0/ReTran.Tests.dll" -class "<Class>" -noAutoReporters -noLogo -noColor`.
- Test đụng model thật (download network) phải skip có ghi rõ khi thiếu artifact (pattern như OCR env skips hiện có).
- Không xoá/dựng lại venv, không đụng `model-deletion.json`; sidecar path phải còn chạy hết regression cũ.
- Commit nhỏ theo task; KHÔNG push.

## Review Focus

1. **Charset sai nguồn** (v6 dict ≠ dict model v5) → decode sai toàn bộ text. Expect: mỗi model đọc charset từ `inference.yml` CỦA model đó. Test: Task 3 fixture hai yml khác nhau → charset khác nhau.
2. **Thứ tự kênh BGRA/BGR** khi feed model → accuracy giảm ngầm. Expect: pre-process nhận rõ `bgra` và swap 1 lần duy nhất. Test: Task 4/5 với ma trận synthetic kênh phân biệt.
3. **Toạ độ box sai space** (pixel prob-map vs pixel frame) → overlay vẽ lệch. Expect: `ocr.spot {seq}` trả box theo pixel frame gốc. Test: Task 7 với frame scale 2x.
4. **Download đứt ngang** để rác nửa chừng → model đếm installed oan. Expect: `.partial` marker giữ đến khi download thành công; retry dọn sạch. Test: Task 2 fake downloader throw giữa chừng.
5. **Flag onnx nhưng thiếu model/python** → crash lúc start thay vì lỗi RPC có cấu trúc. Expect: `core.start` báo `ocr-model-missing` như sidecar path. Test: Task 8.

---

### Task 0: Spike xác minh thực nghiệm (throwaway — chạy trước, không commit code)

**Files:**
- Create (throwaway, ngoài repo): `%TEMP%\opencode\retran-onnx-spike\`
- Modify: `Docs/notes/2026-12-28-onnx-model-sources.md` (append mục "Spike 2026-12-28")

**Interfaces:**
- Produces: hằng số cho Task 3/6 — khóa yml (charset/params), tên tensor input/output det & rec, độ trễ CPU/DirectML EP, kết luận go/no-go.

- [ ] **Step 1:** Tải `PP-OCRv6_small_det_onnx` + `PP-OCRv6_small_rec_onnx` từ HF `resolve/main` vào thư mục spike; liệt kê file.
- [ ] **Step 2:** Mở `inference.yml` (+ `inference.json` nếu có), ghi lại: vị trí charset/dict, các khóa pre/post (thresh, unclip_ratio, rec height, mean/std).
- [ ] **Step 3:** Console throwaway (NuGet `Microsoft.ML.OnnxRuntime.DirectML`): load 2 session, chạy 1 frame synthetic 1280x720 BGRA qua det+rec path đơn giản; đo ms/EP (CPU vs DirectML).
- [ ] **Step 4:** Append kết quả (khóa yml, tensor names, ms, go/no-go) vào file nguồn model. **Gate: FAIL thì dừng, báo user, không sang Task 1.**

---

### Task 1: CoreConfig flag + OnnxModelCatalog

**Files:**
- Modify: `ReTran.Core/Config/CoreConfig.cs`
- Create: `ReTran.Core/Ocr/Onnx/OnnxModelCatalog.cs`
- Test: `ReTran.Tests/OnnxModelCatalogTests.cs`

**Interfaces:**
- Produces:
  - `CoreConfig.OcrEngine : string` (default `"sidecar"`; giá trị hợp lệ `"sidecar"|"onnx"`), `CoreConfig.OnnxModelsDir : string?` (null = default `<modelsRoot>/official_onnx`).
  - `OnnxModelSpec(string Name, string Kind, IReadOnlyList<string> Langs, float SizeMb, string HfRepo, string License, string SourceUrl)` (record).
  - `static class OnnxModelCatalog { IReadOnlyList<OnnxModelSpec> Models; OnnxModelSpec? Spec(string name); (string det, string rec) Recommended(string src); }` — 15 model (bỏ `chinese_cht_PP-OCRv3_mobile_rec`; tổng catalog.py là 16, trừ v3 = 15), routing port từ `ReTran.OCR/src/retran_core/ocr/catalog.py` (v6 default; legacy fallback theo `Langs`; det luôn `PP-OCRv6_small_det`).

- [ ] **Step 1:** Test fail: `OcrEngine` default `"sidecar"`; `Spec("PP-OCRv6_small_rec")` trả kind `rec` + license `Apache-2.0` + `SourceUrl` chứa `huggingface.co/PaddlePaddle/PP-OCRv6_small_rec_onnx`; `Recommended("ru")` → rec `cyrillic_PP-OCRv5_mobile_rec`; `Recommended("auto")` → v6 small pair; catalog không chứa `chinese_cht_PP-OCRv3_mobile_rec`.
- [ ] **Step 2:** Chạy test, xác nhận FAIL (chưa có class).
- [ ] **Step 3:** Implement catalog (data thuần, port routing từ catalog.py) + 2 property CoreConfig (parse từ settings.json, mặc định như trên).
- [ ] **Step 4:** Test PASS. Commit `feat(core): onnx ocr catalog + engine flag`.

---

### Task 2: OnnxModelDownloader + OnnxModelManager

**Files:**
- Create: `ReTran.Core/Ocr/Onnx/OnnxModelDownloader.cs`, `ReTran.Core/Ocr/Onnx/OnnxModelManager.cs`
- Test: `ReTran.Tests/OnnxModelManagerTests.cs`

**Interfaces:**
- Consumes: `OnnxModelCatalog` (Task 1).
- Produces:
  - `interface IOnnxModelDownloader { Task DownloadAsync(OnnxModelSpec spec, string targetDir, CancellationToken ct); }` — mặc định: HttpClient tải `inference.onnx` + `inference.yml` từ `https://huggingface.co/{HfRepo}/resolve/main/{file}`.
  - `sealed class OnnxModelManager { OnnxModelManager(string modelsDir, IOnnxModelDownloader? downloader = null); JsonObject List(); void Download(string name); void Delete(string name); void SetPair(string det, string rec); JsonObject Recommend(JsonNode? @params); bool IsInstalled(string name); }`
  - Contract JSON `List()` GIỐNG sidecar (`{"catalog":[{name,kind,langs,sizeMb,installed,inUse,downloading,downloadError?,progress?}],"active":{det,rec}}`) + thêm `sourceUrl`,`license` mỗi entry. Progress `{"receivedBytes","totalBytes","bytesPerSec"}` theo byte thật của stream. Marker `<name>.partial` cạnh dir; delete active-pair → `RpcInvalidParams`-tương đương (ném `InvalidOperationException` với message `model in use: ...`).

- [ ] **Step 1:** Test fail: (a) download thành công → marker biến mất, `IsInstalled` true; (b) downloader throw → marker còn, `downloadError` xuất hiện trong `List()`, retry được; (c) progress tăng giữa chừng (fake downloader report callback); (d) delete model active → throw; (e) `SetPair` forward sang engine-later (chỉ state); (f) `Recommend` với `{"src":"ja"}` → v6 small pair.
- [ ] **Step 2:** Chạy, FAIL.
- [ ] **Step 3:** Implement downloader (stream → file, byte progress qua callback `Action<long,long>`), manager (thread-safe, Task.Run background cho download, marker lifecycle copy từ models.py).
- [ ] **Step 4:** PASS. Commit `feat(core): onnx model manager + downloader`.

---

### Task 3: InferenceConfig (parse inference.yml)

**Files:**
- Create: `ReTran.Core/Ocr/Onnx/InferenceConfig.cs`
- Test: `ReTran.Tests/InferenceConfigTests.cs`

**Interfaces:**
- Consumes: khóa yml từ Task 0 (điền đúng tên khóa thật; nếu yml không có khóa nào thì charset lấy từ file riêng mà spike phát hiện — plan này ghi theo kết quả spike).
- Produces: `sealed record InferenceConfig(IReadOnlyList<string> Charset, float DetThresh, float DetBoxThresh, float DetUnclipRatio, float DetMaxSideRatio, int RecImgHeight, float[] Mean, float[] Scale);` + `static InferenceConfig Load(string modelDir)`.

- [ ] **Step 1:** Fixture `ReTran.Tests/TestData/onnx/inference_det.yml` + `inference_rec.yml` (copy từ spike, cắt bớt). Test fail: charset length đúng; các tham số đúng giá trị fixture; hai model cho charset khác nhau (Review Focus 1).
- [ ] **Step 2:** FAIL. **Step 3:** Implement parser (yml nhỏ — parse thủ công hoặc thư viện YamlDotNet nếu đã có trong đồ thị dependency; KHÔNG thêm dependency mới khi parse tay được).
- [ ] **Step 4:** PASS. Commit `feat(core): onnx inference config parser`.

---

### Task 4: OcrDetPostprocess (pure functions)

**Files:**
- Modify: `ReTran.Core/ReTran.Core.csproj` (NuGet `Clipper2`)
- Create: `ReTran.Core/Ocr/Onnx/OcrDetPostprocess.cs`
- Test: `ReTran.Tests/OcrDetPostprocessTests.cs`

**Interfaces:**
- Consumes: `InferenceConfig` (Task 3).
- Produces: `static class OcrDetPostprocess { public static List<float[][]> FindBoxes(float[] prob, int probW, int probH, int srcW, int srcH, InferenceConfig cfg); }` — prob map float [H*W], đầu ra mỗi box là `float[4][2]` (4 điểm `[x,y]` theo thứ tự clockwise, **pixel frame gốc** — scale ngược từ prob map), CC labeling 8-neighbors + min-area-rect (rotating calipers trên convex hull) + unclip Clipper2 + clip biên. (Ruling controller: float[][] khớp `OcrSpot.Box` và handlers.py 4x2; bản plan gốc ghi `List<float[]>` là thiếu nhất quán.)

- [ ] **Step 1:** Test fail với ma trận synthetic: (a) 1 vùng trắng chữ nhật → 1 box đúng góc (sai số 1px); (b) 2 vùng tách biệt → 2 box; (c) prob map toàn 0 → list rỗng; (d) prob map kích thước 1/2 frame → box scale x2 đúng; (e) box sát biên frame bị clip không âm.
- [ ] **Step 2:** FAIL. **Step 3:** Implement (tham chiếu thuật toán `rapidocr_onnxruntime` `DBPostProcess` — port, không copy code có license không tương thích; Clipper2 cho offset polygon). Preprocess det (resize 32-multiple + normalize) là hàm private trong engine Task 6 — phần thuần ở đây chỉ postprocess.
- [ ] **Step 4:** PASS. Commit `feat(core): onnx det postprocess`.

---

### Task 5: OcrRecDecode (crop warp + CTC)

**Files:**
- Create: `ReTran.Core/Ocr/Onnx/OcrRecDecode.cs`
- Test: `ReTran.Tests/OcrRecDecodeTests.cs`

**Interfaces:**
- Consumes: `InferenceConfig` (Task 3).
- Produces:
  - `static class OcrRecDecode { public static byte[] CropWarp(ReadOnlySpan<byte> bgra, int srcW, int srcH, float[] quad, int outH, out int outW); public static (string Text, float Score) CtcDecode(float[] logits, int seqLen, int numClasses, IReadOnlyList<string> charset); }`
  - `CropWarp`: warp perspective 4-điểm → ảnh BGR `outH x outW` (bilinear; `outW = outH * ratio`, ratio từ cạnh quad; kênh BGRA→BGR swap đúng 1 chỗ — Review Focus 2).
  - `CtcDecode`: argmax per timestep, collapse repeats, bỏ blank (index 0); score = mean prob các bước giữ lại.

- [ ] **Step 1:** Test fail: (a) CropWarp hình chữ nhật thẳng → kết quả = crop thường (pixel biên khớp); (b) quad nghiêng → góc map đúng (kiểm vài pixel mẫu); (c) CTC: logits giả lập `[-,A,A,-,B]` → `"AB"`, score mean đúng; (d) chuỗi toàn blank → rỗng.
- [ ] **Step 2:** FAIL. **Step 3:** Implement warp (inverse-mapping bilinear thuần, không dependency) + CTC.
- [ ] **Step 4:** PASS. Commit `feat(core): onnx rec crop + ctc decode`.

---

### Task 6: OnnxOcrEngine facade

**Files:**
- Modify: `ReTran.Core/ReTran.Core.csproj` (NuGet `Microsoft.ML.OnnxRuntime.DirectML` — Clipper2 đã thêm ở Task 4)
- Create: `ReTran.Core/Ocr/Onnx/OnnxOcrEngine.cs`
- Test: `ReTran.Tests/OnnxOcrEngineTests.cs`

**Interfaces:**
- Consumes: Task 3/4/5.
- Produces:
  - `sealed class OnnxOcrEngine : IDisposable { OnnxOcrEngine(string modelsDir, string detName, string recName, bool useGpu = true); string DetModel { get; } string RecModel { get; } void SetModels(string detName, string recName); IReadOnlyList<OcrSpot> Spot(ReadOnlySpan<byte> bgra, int width, int height); }`
  - `sealed record OcrSpot(float[][] Box, string Text, float Score);` — box 4 điểm pixel frame.
  - Behavior: lazy load session; det preprocess (resize 32-multiple, normalize Mean/Scale, BGRA→BGR); batch rec theo box; trả spots theo thứ tự det.

- [ ] **Step 1:** Test fail: model thật trong `official_onnx` (download bằng fixture script hoặc skip khi thiếu — ghi rõ `[SkippableFact]`/pattern OCR env skips hiện có): Spot ảnh synthetic có text vẽ (System.Drawing) trả ≥1 spot, box trong biên, score 0..1. Test structural (không cần model): constructor model thiếu → `InvalidOperationException("model init failed: ...")` message prefix giống sidecar contract.
- [ ] **Step 2:** FAIL. **Step 3:** Implement facade (SessionOptions: DirectML EP fallback CPU; 1 session per model; SetModels drop session).
- [ ] **Step 4:** PASS (ghi rõ skip nếu thiếu model). Commit `feat(core): onnx ocr engine facade`.

---

### Task 7: OcrShmReader + InProcessOcrRpc

**Files:**
- Create: `ReTran.Core/Ocr/Onnx/OcrShmReader.cs`, `ReTran.Core/Ocr/Onnx/InProcessOcrRpc.cs`
- Test: `ReTran.Tests/InProcessOcrRpcTests.cs`

**Interfaces:**
- Consumes: Task 2/6; `ISidecarRpc` (`ReTran.Core/OcrClient/ISidecarRpc.cs`); `OcrShm` layout (`ReTran.Core/Ocr/OcrShm.cs` — writer có sẵn, port phần đọc từ `ReTran.OCR/src/retran_core/ocr/shm.py`).
- Produces:
  - `sealed class OcrShmReader : IDisposable { OcrShmReader(string mapName); (byte[] Bgra, int Width, int Height) Read(long seq); }` — chờ event/seq như shm.py, timeout → `TimeoutException`.
  - `sealed class InProcessOcrRpc : ISidecarRpc { InProcessOcrRpc(OnnxModelManager manager, Func<OnnxOcrEngine>? engineFactory = null, string? ocrShmName = null); Task<JsonNode?> CallAsync(string method, JsonNode? @params, CancellationToken ct); }`
  - Methods: `ocr.spot` ({seq,width,height} qua shm reader — box pixel frame, sai số 0; {image} base64 PNG/JPEG qua System.Drawing decode, scale-box mapping như `handlers.py`); `ocr.models.list/download/delete/set/recommend` → manager (download nhận `{"accepted":true}`); `sidecar.ping` → `"pong"`; `sidecar.device` → `{"device":"gpu-dml"|"cpu","name":...}`; method lạ → error JSON-RPC `-32601` shape GIỐNG `SidecarRpcException`.

- [ ] **Step 1:** Test fail: (a) spot {image} với PNG synthetic qua engine fake (engineFactory trả fake) → `{spots,elapsed_ms}` shape đúng; (b) spot {seq} với writer+reader cùng mapName thật → box giữ pixel frame khi frame 2x prob (Review Focus 3); (c) `{seq}` khi reader null → `-32602` shape; (d) model manager handlers ủy quyền đúng; (e) method lạ → SidecarRpcException code -32601.
- [ ] **Step 2:** FAIL. **Step 3:** Implement (JSON shape đối chiếu `handlers.py` + `models.py` — đây là contract test chống sidecar).
- [ ] **Step 4:** PASS. Commit `feat(core): in-process ocr rpc adapter`.

---

### Task 8: Program.cs wiring theo flag

**Files:**
- Modify: `ReTran.Core/Program.cs` (`RunServeAsync`, khu vực dòng 74–81)
- Test: `ReTran.Tests/InProcessWiringTests.cs` (nếu wiring tách được hàm thuần; nếu không, test qua `PipelineHostTests` pattern với rpc fake)

**Interfaces:**
- Consumes: Task 7; `CoreConfig.OcrEngine` (Task 1).
- Produces: `RunServeAsync` — `OcrEngine=="onnx"` → `InProcessOcrRpc(manager, ocrShmName: config tương đương đường sidecar)` (KHÔNG spawn python); ngược lại giữ nguyên SidecarProcess path. Thêm factory `static ISidecarRpc BuildOcrRpc(CoreConfig config, string? ocrShmName)` thuần để test được.

- [ ] **Step 1:** Test fail: `BuildOcrRpc` với `OcrEngine="sidecar"` + python thiếu → trả null như hiện trạng; `"onnx"` → trả `InProcessOcrRpc`, KHÔNG đụng OcrBootstrap.ResolvePythonExe.
- [ ] **Step 2:** FAIL. **Step 3:** Wire Program.cs dùng factory; giữ log "ocr engine: onnx|sidecar" một dòng qua logger hiện có.
- [ ] **Step 4:** PASS + chạy focused `PipelineHostTests`, `OcrModelRpcTests`, `ServeOcrTests` (regression sidecar path). Commit `feat(core): wire in-process onnx engine flag`.

---

### Task 9: App — hiển thị nguồn + license model

**Files:**
- Modify: `ReTran.App/Services/Setup/OcrCatalogDisplay.cs` (`OcrModelInfo` thêm `string? SourceUrl = null, string? License = null`), `ReTran.App/Core/PipelineController.cs` (`ListOcrModelsAsync` parse 2 field mới), Razor trang quản lý model (consumer của `OcrCatalogDisplay`/`ListOcrModelsAsync` — grep trước khi sửa)
- Test: `ReTran.Tests/` (test parse controller + contract UI hiện có)

**Interfaces:**
- Consumes: Task 2 (JSON có `sourceUrl`,`license`).
- Produces: `OcrModelInfo(Name, Kind, Langs, SizeMb, SourceUrl?, License?)`; UI hiển thị license + link nguồn cạnh model (sidecar path → field null → ẩn).

- [ ] **Step 1:** Test fail parse: JSON có/không 2 field → property đúng/null.
- [ ] **Step 2:** FAIL. **Step 3:** Parse + UI (một dòng license + link `sourceUrl`, style theo pattern hiện có).
- [ ] **Step 4:** PASS + focused UI contract tests. Commit `feat(app): show ocr model source and license`.

---

### Task 10: Setup wizard nhận engine flag

**Files:**
- Modify: `ReTran.App/Services/Setup/*` (chỉ vùng OCR artifact check; grep `uv sync`/`venv`/`official_models` trong Setup trước khi sửa)
- Test: `ReTran.Tests/SetupCoordinatorTests.cs`, `ReTran.Tests/SetupStateTests.cs` (focused)

**Interfaces:**
- Consumes: `CoreConfig.OcrEngine` (Task 1) qua settings.
- Produces: khi `OcrEngine=onnx`: các bước check/sync venv + uv + paddle models **bỏ qua** (không fail); màn det/rec vẫn hỏi và cài model qua `ocr.models.*` (đã chạy chung). Flag sidecar: hành vi giữ nguyên 100%.

- [ ] **Step 1:** Regression fail: state `OcrEngine=onnx` + venv KHÔNG tồn tại → wizard không báo lỗi venv, đi tiếp màn model; `sidecar` + venv thiếu → báo như cũ.
- [ ] **Step 2:** FAIL. **Step 3:** Implement nhánh flag (điều kiện duy nhất quanh check artifact).
- [ ] **Step 4:** PASS + chạy focused set theo AGENTS.md (`SetupStateTests` + `SetupCoordinatorTests`). Commit `feat(app): setup wizard onnx artifact path`.

---

### Task 11: Perf + docs + full verification

**Files:**
- Create: `Tools/Perf/onnx-ocr-benchmark.*` (theo pattern script perf hiện có)
- Modify: `Docs/performance.md`, `AGENTS.md` (trạng thái OCR), `Docs/notes/2026-12-28-onnx-model-sources.md` (kết quả benchmark)

**Interfaces:**
- Consumes: Task 6 engine.

- [ ] **Step 1:** Script benchmark: 10 frame thật (screenshot màn hình có text qua capture CLI hiện có) → đo ms/frame CPU vs DirectML, RSS process Core khi onnx engine, ghi CSV như pattern hiện có.
- [ ] **Step 2:** So tiêu chí: latency/frame @3fps budget, RSS < 500MB tổng (không tính App), accuracy sanity (so text vài frame với sidecar nếu máy có venv — optional, ghi rõ nếu skip).
- [ ] **Step 3:** Ghi số vào `Docs/performance.md`; update `AGENTS.md` (mục OCR sidecar: thêm trạng thái onnx in-process + flag); append kết quả vào note nguồn model.
- [ ] **Step 4:** Full suite (`ReTran.Tests` isolated TEMP) + `dotnet build "ReTran Project.slnx" -c Release`. Ghi rõ mọi skip. Commit `docs: onnx ocr perf numbers + status`.

---

## Self-review

- Spec coverage: flag/catalog (T1), model manager (T2), config parser (T3), det (T4), rec (T5), engine (T6), seam+shm (T7), wiring (T8), UI nguồn+license (T9), setup (T10), perf/docs (T11), spike gate (T0) — khớp design; `chinese_cht` loại khỏi catalog ONNX theo design.
- Type consistency: `OnnxModelSpec`/`InferenceConfig`/`OcrSpot` dùng thống nhất các task; `ISidecarRpc.CallAsync` giữ nguyên chữ ký hiện có.
- Review Focus 1→T3, 2→T5, 3→T7, 4→T2, 5→T8: đều có test.
- Proportion: các task chỉ chốt signature + test + giá trị spec; thân thuật toán để implementer (trừ thuật toán warp/CTC/DB đã mô tả 1 dòng).
