# Thiết kế: OCR engine ONNX in-process trong C#

> Ngày: 2026-12-28. Trạng thái: đã duyệt trong hội thoại (user "ok tiếp đi").
> Nguồn model: `Docs/notes/2026-12-28-onnx-model-sources.md` (đã kiểm chứng).

## Intent & why

Bỏ sidecar Python (paddleocr/paddlex, ~2GB RAM, vi phạm budget <500MB, setup phải cài uv/venv)
bằng OCR ONNX chạy in-process trong ReTran.Core (C#). Rust KHÔNG tham gia đường OCR
(Rust chỉ cho hook D3D11 — quyết định đã chốt: Rust DLL + P/Invoke không mua được gì đo được,
cả hai đường đều gọi chung onnxruntime).

## Goals / Non-goals / Anti-goals

- **Goals:** engine ONNX in-process C#; catalog ONNX với nguồn chính thức (HF org `PaddlePaddle`)
  + license hiển thị kèm model trong UI; config flag rollback về sidecar; setup wizard nhận artifact ONNX.
- **Non-goals:** không xoá sidecar Python trong đợt này (giữ làm fallback); không đổi translation;
  không đổi overlay/UI ngoài phần hiển thị nguồn model; không viết Rust.
- **Anti-goals:** tự convert model bằng paddle2onnx (chỉ khi chinese_cht v3 vẫn cần — hiện có thể bỏ);
  dùng nguồn cộng đồng cho model đã có nguồn chính thức.

## Constraints

- Performance budget: OCR throttle ~3 fps, VRAM < 1GB, total footprint < 500MB RAM (mục tiêu mới).
- Mọi public API C# có doc comment song ngữ (EN trước, VI sau).
- Test: xUnit v3; focused runs `-p:WindowsAppSdkBootstrapInitialize=false`; OCR env skips phải ghi rõ.
- Không sửa code ngoài phạm vi spec; SpecKit là nguồn sự thật (doc này).

## Approaches đã cân nhắc

1. **C# in-process ONNX (chọn)** — không process boundary, tái dùng xUnit, DirectML EP không cần
   cài CUDA runtime. Tradeoff: port pre/post-processing (det DB-postprocess, rec CTC) sang C#.
2. Rust cdylib + P/Invoke (C ABI + NativeAOT) — loại vì thêm lớp FFI thuần chi phí,
   hiệu năng/RAM như nhau (cùng onnxruntime.dll bên dưới), thêm cargo build vào pipeline.
3. Rust sidecar JSON-RPC — loại: giữ đúng cơ chế IPC đang muốn bỏ.
4. Sidecar paddleocr `engine="onnxruntime"` — chỉ dùng làm bằng chứng tương thích artifact,
   không giải RAM/setup nên không chọn.

## Design

- **Seam giữ nguyên `ISidecarRpc`:** thêm `InProcessOcrRpc : ISidecarRpc` trong Core — dispatch
  đúng các method JSON-RPC (`ocr.spot`, `ocr.models.*`, `sidecar.ping`, `sidecar.device`) vào
  engine ONNX + model manager C#. `PipelineHost`, `OcrPipeline`, `OcrLoop`, `EnsureOcrPairInstalledAsync`
  **không đổi**. `Program.cs` chọn `SidecarProcess` hoặc `InProcessOcrRpc` theo `CoreConfig.OcrEngine`
  (`"sidecar"` mặc định | `"onnx"`).
- **`ReTran.Core/Ocr/Onnx/`:**
  - `OnnxModelCatalog` — 17 model (name/kind/langs/sizeMb/hfRepo/license/sourceUrl) + routing
    `Recommended(src)` port từ `catalog.py` (v6 default; legacy fallback theo ngôn ngữ).
  - `OnnxModelManager` — list/download/delete/set/recommend; marker `.partial`; progress theo byte
    thật (khác trick đo thư mục của Python); trả JSON cùng shape sidecar, thêm `sourceUrl`/`license`.
  - `OnnxModelDownloader` (`IOnnxModelDownloader` injectable) — tải `inference.onnx` + `inference.yml`
    từ `https://huggingface.co/PaddlePaddle/{model}_onnx/resolve/main/...`.
  - `InferenceConfig` — parse charset + tham số pre/post từ `inference.yml` (khóa chính xác do spike
    Task 0 xác định).
  - `OcrDetPostprocess` (binarize → contours → unclip qua Clipper2) và `OcrRecDecode`
    (crop warp quad 4 điểm + CTC decode) — hàm thuần, test độc lập.
  - `OnnxOcrEngine` — `InferenceSession` với DirectML EP (fallback CPU); `Spot(bgra,w,h) → spots`
    theo pixel frame.
  - `OcrShmReader` — port phần đọc `Local\ReTran.Ocr.V1` từ `shm.py` (đường `{seq,w,h}`).
- **NuGet thêm:** `Microsoft.ML.OnnxRuntime.DirectML`, `Clipper2`.
- **Model dir:** `CoreConfig.OnnxModelsDir`, mặc định `<cùng gốc với PADDLE_PDX_CACHE_HOME>/official_onnx/<name>`
  — tách khỏi thư mục paddle-format để không đụng cache cũ.
- **App/UI:** `OcrModelInfo` thêm `SourceUrl?`, `License?` (null khi sidecar path → UI ẩn);
  trang quản lý model hiển thị nguồn + license từng model (yêu cầu user: "show nguồn kèm theo model").
- **Setup wizard:** khi `OcrEngine=onnx`, các bước venv/uv/paddle-model bỏ qua; màn det/rec vẫn hỏi
  và cài qua `ocr.models.*` (đã là RPC chung cả hai engine).

## Còn lại cho builder

- Khóa yml chính xác của `inference.yml` (charset, det thresh/unclip, rec height) — Task 0 spike
  trả lời, không đoán.
- Chọn EP cuối (DirectML vs CPU) theo benchmark Task 0/11.
- Việc giữ/bỏ `chinese_cht_PP-OCRv3_mobile_rec`: mặc định bỏ khỏi catalog ONNX (v6 route được
  zh-hant); chỉ thêm lại qua RapidOCR nếu test thực tế thiếu.
