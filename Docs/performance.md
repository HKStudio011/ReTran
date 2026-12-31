# ReTran — Performance Budget Measurements

Mỗi milestone đo với game/thiết bị thật và ghi số vào đây.
Hard budget (spec §7 / AGENTS.md): capture < 2% CPU; OCR ~3 fps, VRAM < 1GB; UI 10–15 fps; OBS ~10 fps; tổng < 8% CPU + < 500 MB RAM.

Tất cả số dưới đây **đo thật trên máy này** (2026-09-23), không ước lượng. Lệnh đo và output thô ghi ở cuối mỗi phần.

---

## M2 OCR baseline (2026-09-23)

### Máy đo

| Thành phần | Giá trị | Nguồn |
|---|---|---|
| CPU | Intel Core i5-13400F, 10 cores / 16 logical processors | `Get-CimInstance Win32_Processor` |
| RAM | 68.475.105.280 bytes (~63,8 GiB) | `Get-CimInstance Win32_ComputerSystem.TotalPhysicalMemory` |
| GPU | NVIDIA GeForce RTX 5060 Ti — **không dùng trong measurement này** | `Get-CimInstance Win32_VideoController` |

- **Fixture chính:** `1920×1080` PNG, 3 dòng text, tạo bằng script PIL đúng theo brief Task 7 (lưu `%TEMP%\m2-perf-1080p.png`). Đây là fixture đo chính.
- **Fixture phụ (anchor so sánh):** `640×96` PNG "HELLO RETRAN" (font PIL mặc định, chữ nhỏ) — tạo thêm để đối chiếu với fixture 640×96 của T5.
- **Backend:** `paddlepaddle 3.3.1` **CPU build** — xác minh thật: `paddle.is_compiled_with_cuda() → False`, `paddle.device.get_device() → "cpu"`; `paddleocr 3.4.1`, PP-OCR mặc định, `lang=en`, `enable_mkldnn=False` (workaround PaddlePaddle/Paddle#77340 trong `paddle_engine.py`).
- **Phương pháp:** script driver `%TEMP%\m2-perf.py` (subprocess sidecar `python -m retran_core serve`, JSON-RPC stdio): 1 ping warm-up + 1 cold `ocr.spot` + **N=5 warm** `ocr.spot` liên tiếp; **RSS/CPU đo bằng `psutil` trên TOÀN BỘ process tree sidecar** (`Process.memory_info().rss/peak_wset`, `cpu_times` delta / wall) — vì sidecar chạy dạng **2 process** (parent ~4,6 MB proxy + worker cùng cmdline `python.exe -m retran_core serve` làm toàn bộ OCR); CPU nền máy đo bằng `psutil.cpu_percent`.

### Bối cảnh đo (background load — quan trọng khi đọc số)

Máy **không idle** trong toàn bộ window đo. Quy trình khác của user đang chạy (không bị tắt): `ComfyUI setup.py install` (nhiều `cicc.exe` compile), `Hermes`, `vmmemWSL`, `Brave`, `laya-mcp`, `unsloth studio`. CPU nền đo được:

| Timepoint | Machine CPU % |
|---|---|
| Trước run fixture nhỏ | 95,2% |
| Sau run fixture nhỏ | 77,5% |
| Trước run 1080p | 60,8% |
| Trong spot-loop 1080p (start → end) | 72,9% → 82,5% |
| Sau run 1080p | 96,7% |

→ **Wall-clock latency dưới đây bị kéo dài bởi contention; coi như upper-bound-ish.** CPU-seconds của process (ít nhạy contention hơn) ghi kèm. Sample top consumer (4s, không chạy OCR): `python(laya-mcp) ~134%`, `OpenCode ~96%`, `vmmemWSL ~84%`, `Hermes ~77%+54%`, `Brave ~45%`, nhiều `cicc.exe ~32–37%`.

### Số liệu — fixture 1920×1080 (chính)

| Metric | Giá trị | Ghi chú |
|---|---|---|
| Serve + sidecar ping (spawn → pong) | **0,667 s** | process→ready 0,676 s |
| RSS sidecar (tree) idle trước OCR | **37,1 MB** | parent 4,6 + worker 32,5 MB; `psutil` |
| CPU sidecar idle (2 s sample) | **0,0%** (1 core) | `cpu_times` delta / 2 s |
| Lần gọi đầu (cold: engine init + load model đã cache) | **57,985 s** | sidecar `elapsed_ms = 57983` |
| Warm 1 | **35,467 s** | |
| Warm 2 | **33,477 s** | |
| Warm 3 | **36,689 s** | |
| Warm 4 | **35,432 s** | |
| Warm 5 | **55,727 s** | |
| **Warm min / median / mean / max** (N=5) | **33,477 / 35,467 / 39,358 / 55,727 s** | median dùng cho fps ceiling |
| Spot-loop CPU (tree, trong 5 warm) | **519,5% / 1 core** ≈ 5,2 core ≈ **32,5% tổng 16 luồng** | 1022,4 CPU-s / 196,8 s wall |
| RSS sidecar (tree) sau warm | **394,9 MB** | steady state |
| **Peak working set sidecar (tree)** | **11.309,7 MB (~11,0 GiB)** | sum `peak_wset` — worker đạt 11.280 MB sau cold |
| Số spots fixture | **3** | texts: `fubtitle line number three...`, `HELLO RETRAN - M2 OCR PERF TEST`, `ne quick brown fox...` (2 lỗi char đầu — chất lượng rec, không phải perf) |
| **FPS ceiling (từ median warm)** | **0,028 fps** (≈ 1 frame / 35,5 s) | 1 / 35,467 s |
| VRAM | **0** | paddle CPU build — xác minh ở trên |

### Số liệu — fixture phụ 640×96 (anchor; T5 dùng cùng kích thước)

| Metric | Giá trị | Ghi chú |
|---|---|---|
| Serve + sidecar ping | **0,376 s** | process→ready 0,389 s |
| RSS idle (tree) / CPU idle | **36,9 MB / 0,0%** | |
| Cold call | **14,379 s** | `elapsed_ms = 14378` |
| Warm min / median / mean / max (N=5) | **2,010 / 3,003 / 3,014 / 3,809 s** | các lượt: 2,010 · 2,770 · 3,480 · 3,809 · 3,003 |
| Spot-loop CPU (tree) | **690,8% / 1 core** | 104,1 CPU-s / 15,07 s wall |
| RSS tree sau warm / peak WSS tree | **619,1 MB / 934,6 MB** | |
| Số spots | **0** | font PIL mặc định quá nhỏ → det không thấy text; timing vẫn hợp lệ (det+rec đã chạy) |
| FPS ceiling (median) | **0,333 fps** | 1 / 3,003 s |

### CLI one-shot — `ReTran.Core ocr <png>` (process → first result, end-to-end)

Mỗi lần CLI là cold (spawn sidecar mới + init model + network model-source check — thấy trong stderr: `Checking connectivity to the model hosters`).

| Run | Fixture | Wall | Exit | Kết quả |
|---|---|---|---|---|
| 1 | 1920×1080 | 30,466 s | **1** | `ocr failed: ocr.spot timed out after 30s (includes first-time model load).` |
| 2 | 1920×1080 | 30,362 s | **1** | cùng lỗi timeout |
| 3 | 1920×1080 | 30,300 s | **1** | cùng lỗi timeout (stderr xác nhận) |
| 4 | 640×96 | 19,028 s | 0 | pass |
| 5 | 640×96 | 18,186 s | 0 | pass |
| 6 | 640×96 | (stdout `elapsed_ms = 18199`) | 0 | `{"spots":[],"elapsed_ms":18199,"new_texts":[]}` |

**Cold 1080p (~58 s measured) vượt `OcrPipeline.Timeout = 30 s` → CLI 1080p fail (exit 1).** Fixture nhỏ pass (~18–19 s < 30 s).

### Đối chiếu budget (AGENTS.md)

| Budget row | Budget | Measured (M2) | Verdict |
|---|---|---|---|
| Capture CPU | < 2% CPU | chưa có capture trong M2 | **N/A** — đo ở milestone có capture loop |
| OCR throughput | ~3 fps (≤ ~333 ms/lượt) | 1080p median **35,467 ms (35,5 s) → 0,028 fps** (vượt ~106×); 640×96 median **3,003 ms → 0,33 fps** (vượt ~9×) | **BREACH** |
| OCR VRAM | < 1 GB | **0** (paddle CPU, `cuda_compiled=False`) | **PASS** |
| UI/overlay update | 10–15 fps | chưa có UI loop trong M2 | **N/A** |
| OBS export | ~10 fps | chưa có OBS trong M2 | **N/A** |
| Translation | diff-based, không block pipeline | chưa có translation trong M2 | **N/A** |
| Tổng CPU (khi gaming+streaming) | < 8% | idle sidecar **0,0%**; spot-loop đang chạy **~32,5% tổng CPU** (5,2 core); M2 chưa có pipeline loop liên tục | idle **PASS** / active **BREACH** nếu sustain — chốt lại khi có loop thật |
| Tổng RAM | < 500 MB | steady 1080p **394,9 MB** (PASS); **peak 11.309,7 MB** (1080p) & **934,6 MB** (640×96) | steady 1080p PASS / **peak BREACH**; 640×96 steady+và peak BREACH |

### Ghi chú / hạn chế đo (đọc trước khi dùng số)

1. **Background load 60–96% CPU** (bảng trên) suốt thời gian đo — wall-latency không phải quiet-machine baseline. Không tắt được process của user (measurement-only). CPU-seconds của process đã ghi kèm để giảm nhạy contention.
2. **Peak WSS ~11 GiB** là số đo thật (`peak_wset` Windows) — bất thường so với OCR 1080p; nguyên nhân gốc không điều tra được trong scope measurement-only (không sửa code). Steady-state chỉ ~395 MB.
3. **Enable_mkldnn=False** (crash workaround paddle#77340) + stderr CLI cho thấy init load cả `PP-OCRv5_server_det` (model server-size!) + doc-preproc models (`PP-LCNet_x1_0_doc_ori`, `UVDoc`, `PP-LCNet_x1_0_textline_ori`) + `en_PP-OCRv5_mobile_rec` — giải thích phần nào latency/RAM CPU-path.
4. **Sidecar là 2 process** (parent proxy ~4,6 MB + worker cùng cmdline làm OCR, tồn tại ngay sau ping) — footprint luôn đo cả tree; root cause process con không điều tra (scope measurement-only).
5. **Không reproduce "warm ~sub-second" của T5:** fixture T5 là 640×96 (Arial 48pt) và T5 chạy trong điều kiện load khác; tại thời điểm đo này fixture 640×96 median đã 3,0 s (máy 77–95% CPU nền), 1080p median 35,5 s. Số hiện tại là baseline mới, ghi nhận trung thực.
6. **Model cache:** stderr xác nhận `Model files already exist. Using cached files.` — cold time KHÔNG tính download; nhưng mỗi cold init có network `Checking connectivity to the model hosters` (chưa set `PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK`).
7. Chạy đầu tiên script N=10 bị timeout shell 180 s (dưới load) — **bị loại, không dùng làm số**; số chính thức là run N=5 phía trên.

### Lệnh đo (reproduce)

```powershell
# Fixture 1080p: uv run python %TEMP%\m2-make-fixture.py   (PIL, 3 dòng text — đúng script brief)
# Fixture 640x96: uv run python %TEMP%\m2-small-fixture.py
# Driver: (workdir ReTran.OCR/)
$b64 = [Convert]::ToBase64String([IO.File]::ReadAllBytes("$env:TEMP\m2-perf-1080p.png"))
uv run --with psutil "$env:TEMP\m2-perf.py" "D:\Code\ReTran Project" $b64 5
# CLI one-shot:
Measure-Command { & "ReTran.Core\bin\Debug\net10.0-windows\ReTran.Core.exe" ocr "$env:TEMP\m2-perf-1080p.png" }
# CPU paddle xác minh:
uv run python -c "import paddle; print(paddle.is_compiled_with_cuda(), paddle.device.get_device())"
# Machine info:
Get-CimInstance Win32_Processor; Get-CimInstance Win32_ComputerSystem; Get-CimInstance Win32_VideoController
```

---

## M3 frame loop + perf gate (2026-09-26)

### Máy đo

| Thành phần | Giá trị | Nguồn |
|---|---|---|
| CPU | Intel Core i5-13400F, 10 cores / 16 logical processors | `Get-CimInstance Win32_Processor` |
| RAM | 68.475.105.280 bytes (~63,8 GiB) | `Get-CimInstance Win32_ComputerSystem.TotalPhysicalMemory` |
| GPU | NVIDIA GeForce RTX 5060 Ti — **không dùng trong measurement này** | `Get-CimInstance Win32_VideoController` |

- **Perf gate T2/T3 applied:** pin `PP-OCRv5_mobile_det` + `en_PP-OCRv5_mobile_rec` (bỏ doc-preprocess pipelines), downscale long-side **1280 px** trước detect (Python-side trong `decode_image_b64` — tên lúc đo là `decode_png_b64`, T4 (2026-10-21) đã đổi để nhận JPEG **hoặc** PNG — áp cho cả one-shot lẫn loop). Paddle **CPU build** → VRAM 0.
- **Fixture:** `%TEMP%\m3-perf-1080p.png` (1920×1080, Arial 64pt, 2 dòng) + `%TEMP%\m3-perf-640x96.png` (640×96, Arial 48pt) — tạo bằng script PIL đúng brief Step 3.
- **Nguồn loop đo được:** cửa sổ Notepad (`--hwnd`) chứa text fixture — vì `--monitor 0` fail (xem disclosure ở mục loop).

### Bối cảnh đo (background load — quan trọng khi đọc số)

Máy **không idle** trong toàn bộ window đo (user quyết định 2026-09-26: đo ngay, không tắt app — STOP gate đã gỡ). CPU nền (`Get-Counter '\Processor(_Total)\% Processor Time'`, 3 samples × 2s):

| Timepoint | Machine CPU % |
|---|---|
| Preflight lần đầu (13:51:17) | 54,59% |
| Trước đo — Step 2 (14:27:39) | **42,97%** |
| Sau toàn bộ đo (14:48:24) | 56,63% |

→ Wall-clock latency chịu contention (coi như upper-bound-ish). Attribution CPU dùng **per-process** ở mục "CPU / RAM" (phần contribution của pipeline, không phải số máy idle). Mọi verdict wall/RAM là **provisional**.

### Số liệu — one-shot (cold + warm N=5, hai fixture)

| Fixture | Cold (s) | Warm min | Warm median | Warm mean | Ghi chú |
|---|---|---|---|---|---|
| 1920×1080 | **14,72** (raw 14,7238413) | 8833 ms | **8951 ms** | 9363,4 ms | raw: 8991 · 11206 · 8836 · 8951 · 8833 |
| 640×96 | **7,43** (raw 7,4286935) | 7088 ms | **7456 ms** | 7470,8 ms | raw: 7542 · 7456 · 7092 · 7088 · 8176 |

- **Cold** = `Measure-Command` wall: exe spawn + sidecar spawn + net model-source check + model load + inference. **Warm** = `elapsed_ms` sidecar báo lại (decode + 1280 downscale + `engine.spot`).
- **Không chạy warm-up riêng** — model đã cache (stderr xác nhận `Model files already exist. Using cached files.`), nhưng mỗi run vẫn có network `Checking connectivity to the model hosters`.
- **Mỗi lần one-shot là sidecar/process mới** → `elapsed_ms` "warm" vẫn gồm first-call model init trong process đó; số steady-state thật chỉ có ở loop (frames 2–10).
- **So M2:** cold 1080p M2 = 30,4–30,5 s → CLI **timeout fail** (exit 1) → M3 **14,72 s pass**; 640×96 M2 wall 18–19 s → M3 **7,43 s**. Warm median M2 (steady, cùng sidecar) 1080p 35,467 s → M3 loop steady 8983 ms ≈ **4× nhanh hơn** (tham khảo — content/load khác nhau).

### Số liệu — loop throughput

Nguồn dùng được: **`--hwnd` (cửa sổ Notepad, fixture text)**. Cả 2 nguồn đều fail khi chạy **vanilla** (không workaround):

- `--monitor 0`: `timed out after 5s waiting for first frame.` (lệnh `capture screen` chi tiết hơn: `timed out after 5s waiting for the first frame on monitor 0 (on HDR displays the DXGI source skips non-BGRA frames by design - try an SDR monitor or 'capture window').`) — đúng lỗi HDR đã thấy ở M2.
- `--hwnd` (vanilla): sidecar crash giữa loop → `sidecar lost: sidecar exited`; root cause trong stderr: `UnicodeEncodeError: 'charmap' codec can't encode character '\u2261' in position 1929: character maps to <undefined>` — `jsonrpc.py` `print(out)` với `ensure_ascii=False` ghi ra stdout cp1252, payload chứa `≡` (icon menu hamburger của Win11 Notepad bị OCR đúng). **Không sửa code (measurement-only)** → workaround env `PYTHONUTF8=1` (chỉ đổi encoding stdout sidecar, không đổi logic OCR/capture).

Với `PYTHONUTF8=1` + `ocr loop --hwnd 0x3E1E78 --max-frames 10` → **exit 0, 10/10 frame**:

| Metric | Giá trị |
|---|---|
| wall | **100,08 s** |
| fps đạt được | **0,1 fps** (10 / 100,08 s) |
| `elapsed_ms` 10 frame | 15817 · 8377 · 8686 · 9071 · 12448 · 8546 · 9309 · 8983 · 9137 · 8798 |
| median (10 frame) | **9027 ms** |
| median frames 2–10 (steady; frame 1 = 15817 ms gồm model init) | **8983 ms** |

### CPU / RAM (trong lúc loop)

`ocr loop --hwnd 0x3E1E78 --fps 3 --max-frames 30` chạy nền (`Start-Job`, exe path tuyệt đối, `PYTHONUTF8=1`), sample **8 s** bằng `uv run --with psutil` (workdir `ReTran.OCR/`, `Start-Sleep 2` trước khi scan). `cpu_pct` = average per-process trong cửa sổ 8 s ≈ t+3 s … t+11 s của loop = **giai đoạn model-init + early frames** (không phải average cả 30-frame run). Filter cmdline `ReTran.Core`/`retran_core` — 3 dòng self-match (chính tool đo) đã loại khỏi số pipeline.

| PID | Name | cpu_pct | rss_mb | peak_mb | Vai trò |
|---|---|---|---|---|---|
| 12572 | ReTran.Core.exe | 5,0 | 79,3 | 91,4 | **core** (capture + PNG encode + RPC) |
| 45204 | python.exe | 258,2 | 542,8 | 689,9 | **sidecar worker** (làm OCR) |
| 1332 | python.exe | 0,0 | 4,6 | 4,6 | python cùng cmdline `-m retran_core serve` (parent proxy) |
| 41240 | python.exe | 0,0 | 4,6 | 4,6 | python cùng cmdline `-m retran_core serve` (thứ 3, xuất hiện sau ~6 s — helper, 0% CPU) |
| 10664 | python.exe | 0,6 | 21,7 | 21,7 | *self-match* — chính script psutil (cmdline chứa `retran_core`) |
| 50264 | uv.exe | 0,0 | 24,2 | 24,2 | *self-match* — `uv run` (cmdline chứa `retran_core`) |
| 52488 | pwsh.exe | 3,7 | 94,8 | 94,9 | *self-match* — shell chạy lệnh đo |

- **Pipeline (core + sidecar, loại self-match):** CPU **263,2%** (5,0 + 258,2 + 0,0 + 0,0) ≈ **16,5% tổng 16 luồng**; RSS sum **631,3 MB**; tree peak sum **790,5 MB**.
- Attribution xác minh bằng tree probe (run 5 frame): `ReTran.Core.exe (49464) → python -m retran_core serve (34752) → python cùng cmdline (44496, worker)`.
- Method note: `peak_mb` = `peak_wset` per-process; **sum theo tree = caveat M2** (không tách được peak thật từng tầng). Không đo được RAM idle riêng (sidecar chỉ tồn tại trong lúc loop).

### Đối chiếu budget (AGENTS.md)

| Row | M2 baseline | M3 measured | Budget | Verdict |
|---|---|---|---|---|
| Capture CPU | N/A (M2 chưa có capture) | core tổng **5,0%** (không tách được capture riêng) | < 2% | **provisional BREACH (core tổng, capture chưa tách)** |
| OCR throughput | 1080p median 35,467 s → 0,028 fps; 640×96 3,003 s → 0,33 fps | loop median **9027 ms** → ~0,11 fps (từ median) / 0,1 fps (từ wall); one-shot warm median 8951 / 7456 ms | ≤ ~333 ms (~3 fps) | **BREACH ~27×** (provisional) |
| OCR VRAM | 0 (paddle CPU build) | **0** (cùng CPU build) | < 1 GB | **PASS** |
| UI/overlay update | N/A | N/A | 10–15 fps | **N/A** |
| OBS export | N/A | N/A | ~10 fps | **N/A** |
| Translation | N/A | N/A | diff-based, không block pipeline | **N/A** |
| Tổng CPU (khi gaming+streaming) | idle 0,0%; active ~32,5% tổng | loop: core+sidecar **263,2% ≈ 16,5% tổng 16 luồng** | < 8% | **BREACH** (provisional) |
| Tổng RAM | steady 394,9 MB PASS; peak 11.309,7 MB BREACH | active RSS **631,3 MB**; peak tree sum **790,5 MB** | < 500 MB | **BREACH** (RSS + peak; provisional) |

### Ghi chú / hạn chế đo (đọc trước khi dùng số)

1. **Background 42,97–56,63% CPU** (bảng Bối cảnh) suốt window đo → wall-clock = upper-bound-ish; verdict **provisional**. Attribution per-process ở trên tách rõ contribution pipeline (core 5,0% + worker 258,2%).
2. **Loop vanilla fail cả 2 nguồn:** `--monitor 0` = HDR first-frame timeout (verbatim ở trên); `--hwnd` = sidecar crash `UnicodeEncodeError '≡'` (bug thật: stdout cp1252 vs `ensure_ascii=False`; `≡` = icon menu Notepad bị OCR đúng). Số loop lấy với workaround env **`PYTHONUTF8=1`** — disclosed, không sửa code.
3. **Trong quá trình đo có 1 lần gõ nhầm hex HWND** (`0xF11B6` ≠ handle thật `0xF11A6`) → first-frame timeout; đã chạy lại với handle đúng. Không dùng số của lần chạy nhầm.
4. **One-shot ≠ steady-state:** mỗi run spawn sidecar mới → `elapsed_ms` gồm first-call model init + net model-source check. Steady-state thật = loop frames 2–10 (**median 8983 ms**). Không tách download (model đã cache).
5. **Sample CPU/RAM 8 s đầu loop** (model-init + early frames), không phải average cả 30-frame run. `peak_mb` = per-process `peak_wset`, sum tree = caveat M2. Filter cmdline self-match (uv/pwsh/script) đã loại.
6. **Loop source = cửa sổ Notepad 1920×1080** (input downscale 1280 theo gate; nội dung gồm chrome/toolbar/icons của Notepad) — đo throughput, không so trực tiếp spot-count với fixture PNG.

### Lệnh reproduce

```powershell
# Step 1 — build
dotnet build "ReTran Project.slnx"

# Step 2 — background CPU snapshot (confounder, không STOP)
$samples = (Get-Counter '\Processor(_Total)\% Processor Time' -SampleInterval 2 -MaxSamples 3).CounterSamples | ForEach-Object { $_.CookedValue }
"bg CPU avg: $(($samples | Measure-Object -Average).Average) %"

# Step 3 — fixtures (workdir ReTran.OCR/, uv context có PIL)
uv run python -c @"
import os
from PIL import Image, ImageDraw, ImageFont
t = os.environ['TEMP']
im = Image.new('RGB', (1920, 1080), 'white')
d = ImageDraw.Draw(im)
f = ImageFont.truetype('arial.ttf', 64)
d.text((40, 40), 'HELLO RETRAN M3 PERF TEST', fill='black', font=f)
d.text((40, 160), 'The quick brown fox jumps over the lazy dog.', fill='black', font=f)
im.save(os.path.join(t, 'm3-perf-1080p.png'))
im2 = Image.new('RGB', (640, 96), 'white')
d2 = ImageDraw.Draw(im2)
d2.text((10, 20), 'HELLO RETRAN - M2 OCR PERF TEST', fill='black', font=ImageFont.truetype('arial.ttf', 48))
im2.save(os.path.join(t, 'm3-perf-640x96.png'))
print('fixtures at', t)
"@

# Step 4 — one-shot cold + warm N=5 (workdir repo root)
$exe = "ReTran.Core\bin\Debug\net10.0-windows\ReTran.Core.exe"
(Measure-Command { & $exe ocr "$env:TEMP\m3-perf-1080p.png" | Out-Null }).TotalSeconds
(Measure-Command { & $exe ocr "$env:TEMP\m3-perf-640x96.png" | Out-Null }).TotalSeconds
1..5 | ForEach-Object { (& $exe ocr "$env:TEMP\m3-perf-1080p.png" | ConvertFrom-Json).elapsed_ms }
1..5 | ForEach-Object { (& $exe ocr "$env:TEMP\m3-perf-640x96.png" | ConvertFrom-Json).elapsed_ms }

# Step 5 — loop throughput (vanilla: --monitor 0 fail HDR; --hwnd vanilla crash cp1252)
# workaround: PYTHONUTF8=1 + HWND Notepad chứa text fixture (Get-Process notepad → MainWindowHandle → hex)
# NOTE: 0x3E1E78 là handle CỦA SESSION ĐO CŨ — session-specific; derive lại theo dòng trên, đừng copy máy móc.
$env:PYTHONUTF8 = '1'
$sw = [Diagnostics.Stopwatch]::StartNew()
$out = & $exe ocr loop --hwnd 0x3E1E78 --max-frames 10
$sw.Stop()
"wall_s: $([math]::Round($sw.Elapsed.TotalSeconds,2))  achieved_fps: $([math]::Round(10/$sw.Elapsed.TotalSeconds,2))"
$out | ForEach-Object { ($_ | ConvertFrom-Json).elapsed_ms }

# Step 6 — CPU/RAM trong lúc loop (PYTHONUTF8=1; uv từ ReTran.OCR/, exe path tuyệt đối)
# Chạy standalone: tự set PYTHONUTF8 ở dưới (đừng phụ thuộc Step 5).
# 0x3E1E78 là handle session đo cũ — derive lại như Step 5 (Get-Process notepad → MainWindowHandle → hex);
# exe path tuyệt đối cũng là của máy đo — sửa lại theo máy mình.
$env:PYTHONUTF8 = '1'
$job = Start-Job -ScriptBlock { param($x) & $x ocr loop --hwnd 0x3E1E78 --fps 3 --max-frames 30 } `
  -ArgumentList 'D:\Code\ReTran Project\ReTran.Core\bin\Debug\net10.0-windows\ReTran.Core.exe'
Start-Sleep -Seconds 2
uv run --with psutil python -c @"
import psutil, time, json
procs = []
for p in psutil.process_iter(['name', 'cmdline']):
    try:
        name = p.info['name'] or ''
        cmd = ' '.join(p.info['cmdline'] or [])
        if 'ReTran.Core' in name or 'retran_core' in cmd:
            p.cpu_percent(None)
            procs.append(p)
    except psutil.Error:
        pass
time.sleep(8)
rows = [{'name': p.info['name'], 'pid': p.pid, 'cpu_pct': p.cpu_percent(None),
         'rss_mb': round(p.memory_info().rss / 2**20, 1),
         'peak_mb': round((p.memory_info().peak_wset or 0) / 2**20, 1)}
        for p in procs if p.is_running()]
print(json.dumps(rows, indent=2))
"@
Wait-Job $job | Receive-Job; Remove-Job $job -Force

# Machine info
Get-CimInstance Win32_Processor; Get-CimInstance Win32_ComputerSystem; Get-CimInstance Win32_VideoController
```

---

## M4 translation (2026-10-07)

### Máy đo

| Thành phần | Giá trị | Nguồn |
|---|---|---|
| CPU | Intel Core i5-13400F, 10 cores / 16 logical processors | `Get-CimInstance Win32_Processor` |
| RAM | 68.475.105.280 bytes (~63,8 GiB) | `Get-CimInstance Win32_ComputerSystem.TotalPhysicalMemory` |
| GPU | NVIDIA GeForce RTX 5060 Ti — **không dùng trong measurement này** | `Get-CimInstance Win32_VideoController` |

Backend giống M2/M3: `paddlepaddle` **CPU build** → VRAM 0. Không có GPU path trong M4 (chưa làm).

**Nguồn capture dùng được để đo:** `--hwnd` (cửa sổ thật). `screen`/`monitor 0` **không** dùng được trên máy này — DXGI không frame nào (đúng lỗi HDR đã ghi ở M3): `core.start` vẫn trả `{"running":true}`, loop chết sau ~5 s với `pipeline.state {"running":false,"reason":"capture-error"}`. Vì vậy test integration `ServeM4IntegrationTests.Serve_Start_EmitsFrameTranslated_AndRequestsCache_SkipEam` (ghim `screen`/monitor 0 theo spec) **skip-êm trên máy này**; đường `frame.translated` + `translate.request_cache` được verify bằng probe `--hwnd` (bên dưới) và bằng chính test đó khi tạm trỏ sang nguồn cửa sổ.

### Bối cảnh đo (background load)

Máy **không idle** trong window đo (không tắt được process của user — measurement-only).

| Timepoint | Machine CPU % (`Get-Counter '\Processor(_Total)\% Processor Time'`) |
|---|---|
| Trước khi bật pipeline (baseline) | 14,45 · 14,72 · 13,91 · 19,56 · 11,09 |
| Trong lúc probe serve `--hwnd` (run 1) | 80,44 · 83,63 · 78,15 |
| Trong lúc pipeline chạy từ UI App (App+Core+sidecar) | 86,35 · 85,28 · 83,92 |
| Trong lúc App+Core idle (không pipeline) | 44,42 · 34,02 · 44,88 |
| Sau khi dọn pipeline | 27,01 · 21,42 · 24,39 · 23,74 · 30,53 |

→ Wall-clock latency dưới đây **bị kéo dài bởi contention** (coi như upper-bound-ish). Attribution CPU dùng **per-process** (`Get-Process .CPU` delta / wall) như M2/M3; `% 1 core` = delta/wall×100, `% 16 luồng` = delta/wall/16×100.

### Số liệu — pipeline serve (`--hwnd`, cửa sổ thật), scripted stdio

Probe: spawn `ReTran.Core.exe --serve`, `core.ping` → `core.start {source:{kind:"window",hwnd}, translate:{provider:"google",src:"auto",dst:"vi"}}`, trả lời `translate.request_cache` bằng all-miss như App sẽ làm, chạy ~90–99 s rồi `core.stop`. **Hai run độc lập** (R1, R2).

| Metric | R1 | R2 |
|---|---|---|
| Spawn → `core.ping` → `"pong"` | **111,6 ms** | **99,6 ms** |
| `core.start` → `{"running":true}` | 125,6 ms (tức thời) | 115,0 ms |
| **`core.start` → `frame.translated` đầu tiên** | **13,07 s** | **12,87 s** |
| Số frame trong cửa sổ đo | 12 (92,81 s) | 12 (99,06 s) |
| fps đạt được (wall) | **0,129 fps** | **0,121 fps** |
| Chu kỳ steady (frame 2→12) | median ~7,13 s · min 7,03 s · max 7,76 s (mean 7,24 s) | median ~7,96 s · min 7,12 s · max 8,15 s (mean 7,84 s) |
| Boxes / frame | 31 (30 có text) | 31→33 (30→32 có text) |
| `translate.request_cache` | **1 request** (27 text, lúc 13,116 s) | **2 request** (27 text lúc 12,913 s; 13 text lúc 43,538 s) |
| `translate.put` | **0** | **0** |
| `core.stop` round-trip | 39,3 ms | 44,5 ms |

Đọc số trên:

- **Diff-based hoạt động:** nội dung cửa sổ không đổi ⇒ **không** request cache nào thêm trong ~80 s tiếp theo (R1). R2 có request thứ 2 vì nội dung cửa sổ **thật sự đổi** giữa chừng (Notepad đổi CRLF→LF, tiêu đề tab đổi) → chỉ 13 text mới được tra, không re-tra 30 text cũ.
- **Dịch không bao giờ block tick:** cả 27 text đều **dịch fail** (Google HTTP 429, xem dưới) nhưng chu kỳ vẫn đều ~7,1–7,8 s ⇒ `warn: translate failed ...` chỉ ghi stderr, tick không đứng. Đây là bằng chứng thực nghiệm cho spec §4.1/§4.2.
- Frame đầu 12,9–13,1 s = cold OCR (init model + inference đầu). Sidecar không warm-up riêng; model đã cache (stderr: `Model files already exist. Using cached files.`).

### Số liệu — CPU / RAM

**A. Pipeline chạy, điều khiển từ UI App thật** (`Bắt đầu` trên trang Điều khiển; nguồn = cửa sổ `ReTran App (msedgewebview2.exe)`; sample **50,5 s** giữa lúc pipeline đang chạy; App khởi động với `PYTHONUTF8=1`, xem disclosure 5):

| PID | Name | CPU Δ | % 1 core | % 16 luồng | RSS (MB) | Peak WS (MB) | Vai trò |
|---|---|---|---|---|---|---|---|
| 51984 | ReTran.App.exe | 0,36 CPU-s | 0,7% | **0,04%** | 220,9 | 221,7 | **App (UI + WebView + cache EF)** |
| 38568 | ReTran.Core.exe | 2,19 CPU-s | 4,3% | **0,27%** | 102,7 | 156,3 | **Core (capture + PNG + RPC)** |
| 21624 | python.exe | 0,00 CPU-s | 0,0% | 0,00% | 4,0 | 4,0 | sidecar parent proxy |
| 18560 | python.exe | 484,39 CPU-s | 959,5% | **59,97%** | 346,5 | 532,7 | **sidecar worker (OCR)** |
| — | **Tổng pipeline** | **486,94 CPU-s** | 964,5% | **60,28%** | **RSS sum 674,1** | **peak sum 914,7** | |

**B. Pipeline chạy, scripted stdio, không có App** (probe R2; sample **50,6 s**):

| PID | Name | CPU Δ | % 1 core | % 16 luồng | RSS (MB) | Peak WS (MB) |
|---|---|---|---|---|---|---|
| 46000 | ReTran.Core.exe | 3,66 CPU-s | 7,2% | 0,45% | 91,0 | 128,1 |
| 48652 | python.exe | 0,00 CPU-s | 0,0% | 0,00% | 4,0 | 4,1 |
| 2320 | python.exe | 441,94 CPU-s | 872,6% | 54,54% | 335,7 | 551,2 |
| — | **Tổng** | **445,6 CPU-s** | 879,8% | **55,0%** | **RSS sum 430,7** | **peak sum 683,4** |

**C. App + Core idle (Core đã spawn, sidecar đã lên, pipeline CHƯA start)** — sample **50,5 s**:

| PID | Name | CPU Δ | % 1 core | RSS (MB) | Peak WS (MB) |
|---|---|---|---|---|---|
| 7764 | ReTran.App.exe | 0,08 CPU-s | 0,2% | 200,4 | 206,3 |
| 6832 | ReTran.Core.exe | 0,00 CPU-s | 0,0% | 34,8 | 34,9 |
| 33172 | python.exe (sidecar parent) | 0,00 CPU-s | 0,0% | 4,0 | 4,1 |
| 5616 | python.exe (sidecar worker, chưa OCR) | 0,00 CPU-s | 0,0% | 31,6 | 31,7 |
| — | **Tổng** | **0,08 CPU-s** | **0,2%** | **RSS sum 270,8** | **peak sum 277,0** |

**D. Overlay/OBS feed (App đang chạy pipeline, `curl -N http://127.0.0.1:17863/events`)**:

| Metric | Giá trị |
|---|---|
| Số event `data:` trong 45 s | 8 (2 event đầu = snapshot bắt kịp) |
| Nhịp steady | 5,5–6,0 s / khung (median ~5,6 s ⇒ **~0,17 fps**) |
| Kích thước payload | **2.550 byte/khung** (`{"boxes":[{x,y,w,h,t}...]}`, toạ độ đã normalize 0–1) — **n = 1 mẫu duy nhất** (8 event trong cửa sổ 45 s đều dài đúng 2.550 B vì nội dung cửa sổ không đổi); chưa có mẫu đa dạng nội dung |

### Số liệu — latency dịch (Google)

**Không đo được latency dịch thành công**: endpoint `translate.googleapis.com` trả **HTTP 429 (Too Many Requests)** cho mọi request từ IP máy này trong suốt phiên đo. `ReTran.Core translate "hello world" --dst vi --src en` ×10 (cách nhau 3 s): **10/10 exit 1**, đều in `translate failed: Google translate endpoint returned HTTP 429.` Wall **491,7 / 574,3 (median) / 595,6 (mean) / 733 ms** (10 giá trị: 574,3 · 491,7 · 733,0 · 666,2 · 578,5 · 523,8 · 661,1 · 691,6 · 540,2 · 495,1; median theo quy ước **lower-median** = phần tử thứ 5 của 10 giá trị đã sort — cùng quy ước với M2/M3) — đây là **latency nhánh lỗi** (gồm spawn process), **không phải** latency dịch thành công.

Hệ quả trực tiếp trên số đo: `translated` của mọi box là `null` (hiển thị text gốc — đúng nhánh fail của spec §7), `translate.put` = 0, cache DB không có dòng nào ⇒ **không đo được** chi phí "cache hit = 0 network call" và **không đo được** latency dịch thực.

### E2E thật qua UI (không scripted)

| Bước | Kết quả |
|---|---|
| Mở App → badge `Core: …` | Core child được spawn tự động, `ReTran.Core.exe` + sidecar python lên |
| Trang Điều khiển render | Pipeline card (badge, dropdown Màn hình/Cửa sổ, `Làm mới danh sách`/`Bắt đầu`/`Dừng`), card Dịch, nav `Cài đặt` — tiếng Việt, đúng spec §6.1 |
| `core.list_sources` → dropdown Cửa sổ | Liệt kê cửa sổ thật kèm process: `Cửa sổ — m4-perf-fixture.txt - Notepad (notepad.exe)`, `… ReTran App (msedgewebview2.exe)`, `… Chat - Unsloth - Brave (brave.exe)`, … |
| Bấm `Bắt đầu` | badge → **● Đang chạy**; `frame.translated` về App; overlay SSE `/events` phát khung có text thật (`ReTran`, `Điều khiển`, …) |
| Overlay/OBS | `GET http://127.0.0.1:17863/overlay` → HTTP 200; `GET /events` (SSE) → 8 khung/45 s, 2.550 B/khung |
| Bấm `Dừng` | badge → **■ Đang dừng**; Core RSS 102,7 → 84 MB |
| Trang Cài đặt + `Lưu cài đặt` | Ghi `%LOCALAPPDATA%\ReTran\settings.json` = `{"provider":"google","src":"auto","dst":"vi","apiKey":null}` |
| Bấm `Bắt đầu` lại (phiên mới) | **không verify được** cache hit — cache rỗng vì Google 429 (xem "cần đo thật" #2) |
| Đổi `dst` trong Cài đặt → `Lưu cài đặt` → `Bắt đầu` lại → bản dịch đổi ngôn ngữ | **placeholder, chưa verify được** — cần provider trả bản dịch; ở phiên đo mọi lần dịch đều 429 nên không có mốc "bản dịch đổi" để so (xem "cần đo thật" #1). Đường *cấu hình* đã verify: `Lưu cài đặt` ghi `settings.json`, và `PipelineController` đọc `dst` khi start |

### Đối chiếu budget (AGENTS.md)

| Budget row | Budget | Measured (M4) | Verdict |
|---|---|---|---|
| Capture CPU | < 2% CPU | Core tổng (capture + PNG + RPC) **4,3% của 1 core = 0,27% tổng 16 luồng** (UI-driven) / **7,2% 1 core = 0,45%** (scripted). Chưa tách được riêng phần capture | **provisional BREACH** nếu đọc budget theo %1 core (4,3–7,2% > 2%); **PASS** nếu theo %16 luồng. Cùng cách đọc như M3 (Core tổng, capture chưa tách) |
| OCR throughput | ~3 fps (≤ ~333 ms/lượt) | steady **~7,1–8,0 s/lượt ⇒ 0,12–0,14 fps**; cold 12,9–13,1 s | **BREACH ~22–25×** (provisional — cùng nguyên nhân M3: paddle CPU build, contention nền 80–86%) |
| OCR VRAM | < 1 GB | **0** (paddle CPU build) | **PASS** |
| UI/overlay update | 10–15 fps | SSE overlay **~0,17 fps** nhưng **đây là nhịp bị giới hạn bởi OCR** (mỗi khung = 1 chu kỳ OCR), không phải giới hạn render; App CPU khi pipeline chạy chỉ 0,04% 16 luồng | **không kết luận** (thiếu số đo khi OCR nhanh — xem "cần đo thật") |
| OBS export | ~10 fps | Cùng feed `/events`, payload 2.550 B/khung; chưa nối OBS thật | **N/A** (chưa có OBS Browser Source thật trong phiên đo) |
| Translation | diff-based, không block pipeline, cache hit = 0 network call | diff-based **PASS** (1 request/27 text rồi im 80 s; nội dung đổi → chỉ 13 text mới). Không block **PASS** (27 dịch fail, tick vẫn ~7,1 s). **Cache hit chưa đo được** (Google 429) | **PASS một phần / chưa đo phần cache-hit** |
| Tổng CPU (khi gaming+streaming) | < 8% | Pipeline chạy: **60,28% tổng 16 luồng** (App 0,04% · Core 0,27% · **sidecar worker 59,97%**). Idle (chưa start): **0,2% 1 core** | **BREACH** (do OCR CPU; App+Core tự thân chỉ 0,31% — cùng verdict M3) |
| Tổng RAM | < 500 MB | Pipeline chạy: **RSS sum 674,1 MB** (App 220,9 · Core 102,7 · sidecar 350,5); **peak sum 914,7 MB**. Idle: RSS sum 270,8 MB / peak 277,0 MB | **BREACH khi chạy** (RSS + peak) / **PASS khi idle** (cùng caveat M2/M3: `peak_wset` theo tree không tách được từng tầng) |

### Quyết định tradeoff (user-approved, 2026-10-08)

Các số **BREACH** ở bảng trên (OCR throughput, tổng CPU, tổng RAM khi chạy) là **provisional** — đo dưới contention nền 78–86% CPU, chưa có game + OBS thật (placeholder #3), và sidecar vẫn là **paddle CPU build** chưa throttle. **User đã duyệt (2026-10-08) chấp nhận ship M4 với các số provisional này.**

**Điều kiện kèm theo (bắt buộc trước khi coi perf gate đạt):** việc xử lý sidecar OCR là hạng mục **bắt buộc**, gồm (1) chuyển paddle sang **GPU build** (`is_compiled_with_cuda() → False` hiện tại — placeholder #4) và (2) **throttle** OCR về budget ~3 fps (placeholder #6). Cho tới khi hai việc này xong, không verdict BREACH nào được đổi thành PASS do quyết định này — 8 placeholder ở bảng dưới giữ nguyên.

### Cần đo thật (placeholder — chưa có số ở M4)

| # | Cần đo | Vì sao chưa có |
|---|---|---|
| 1 | Latency dịch Google **thành công** (p50/p95) | Endpoint trả **HTTP 429** từ IP máy này suốt phiên đo (10/10 lần, cả probe lẫn CLI) |
| 2 | **Cache hit = 0 network call** (đo số request mạng khi bắt đầu lại phiên) | Cache DB rỗng vì (1) ⇒ không có dòng nào để hit |
| 3 | Budget CPU/RAM **khi gaming + streaming thật** (game + OBS) | Phiên đo không có game/OBS; chỉ có cửa sổ văn phòng. Số ở đây là **provisional** |
| 4 | **OCR trên GPU** (VRAM < 1 GB, ~3 fps) | `paddlepaddle` trên máy này là **CPU build** (`is_compiled_with_cuda() → False`); chưa cài bản GPU |
| 5 | Nguồn `screen` / full-screen capture | DXGI không frame nào trên máy này (lỗi HDR, xem M3) ⇒ mọi số capture đo bằng nguồn `window` |
| 6 | `frame.translated` ở tần 10–15 fps | Tần khung bị chi phối bởi OCR (~7 s/lượt); cần máy có GPU OCR để đo nhịp thật của tầng UI/overlay |
| 7 | **Đổi `dst` → `Lưu cài đặt` → `Bắt đầu` lại → bản dịch đổi ngôn ngữ** | Cần provider trả bản dịch (429 ở toàn bộ phiên đo, xem (1)) ⇒ không có mốc "bản dịch đổi" để so. Đường cấu hình (`Lưu cài đặt` ghi `settings.json`) đã verify |
| 8 | `translated` hiển thị **song song** với text gốc (overlay/OBS hiện cả hai khi dịch xong) | Ô `translated` chỉ toàn `null` vì dịch luôn fail; chưa quan sát được trạng thái "đã dịch" ngoài đời |

### Ghi chú / hạn chế đo (đọc trước khi dùng số)

1. **Background 78–86% CPU** suốt window pipeline (bảng Bối cảnh) → wall-clock = upper-bound-ish; verdict throughput/CPU **provisional**. Baseline *trước* khi bật pipeline chỉ 11–19,6%, phần chênh còn lại là tiến trình khác của user + chính pipeline.
2. **Google 429 là blocker của số đo M4** — mọi nhánh "dịch thành công / cache hit" đều không đo được. Nhánh fail đo rất tốt (không block tick).
3. **Hai hệ capture khác nhau** cho hai bảng số: probe scripted dùng cửa sổ Notepad 1161×714 (27–33 box), UI-driven dùng cửa sổ App 1424×635 (~2.550 B/khung). Không so chéo tuyệt đối giữa hai bảng.
4. **Sidecar là 2 process** (parent proxy ~4 MB + worker làm OCR) — footprint đo cả tree như M2/M3; `peak_wset` sum theo tree không tách được peak từng tầng.
5. **`PYTHONUTF8=1` là workaround env, không sửa code:** sidecar in ra stdout bằng cp1252 và **crash** (`UnicodeEncodeError: '≡'`) khi OCR đọc được ký tự ngoài cp1252 (icon hamburger `≡` của Notepad, hoặc text tiếng Việt). Đã tái hiện: chạy pipeline cửa sổ Notepad từ UI App **không** set env → badge **"Lỗi core: sidecar-exited"**; set `PYTHONUTF8=1` rồi chạy lại → chạy bình thường, khung về đều. Đây là **bug thật còn tồn tại** (M2 note 4 / M3 note 2), chưa fix trong production ⇒ cần fix encoding stdout của sidecar (hoặc ép UTF-8 trong `SidecarProcess`).
6. **Test integration: 2/3 assert thật, 1/3 assert 0 lần trên máy này.** `Serve_PingStopListSources_Roundtrip_SkipEamWithoutExe` và `Serve_StartWithBogusProvider_Rejects_SkipEamWithoutExe` assert thật (PASS). `Serve_Start_EmitsFrameTranslated_AndRequestsCache_SkipEam` ghim `screen`/monitor 0 nên **không có frame nào để assert** ở máy này (xem mục nguồn capture) và **assert 0 lần** — xUnit v2 không skip động được, nên nhánh đó in dòng `SKIPPED (env): …` qua `ITestOutputHelper` (xem `--logger "console;verbosity=detailed"`), output thật của phiên đo:
   `SKIPPED (env): pipeline.state {running:false, reason:"capture-error"} before any frame — the capture source or sidecar died in this environment`.
   **Lượt chờ hết giờ mà pipeline còn sống thì FAIL, không skip**; `pipeline.state {running:false}` cũng chỉ skip khi `reason` là `capture-error` / `sidecar-exited` — `internal` hoặc lý do lạ là **crash của loop** ⇒ FAIL (đã verify bằng mutation, xem dưới). Vì có 2 loại dấu hiệu, test dùng 2 marker: `SKIPPED (env): …` = **assert 0 lần**; `ENV NOTE: …` = assert đã chạy xong rồi mới gặp giới hạn môi trường (ví dụ frame đầu OK nhưng pipeline chết trước frame kế tiếp). Đường assert đó **đã** verify bằng 5 mutation trên bản test tạm trỏ nguồn cửa sổ: (a) đổi `seq` trong `frame.translated` thành string → FAIL tại parse `seq`; (b) cho `JsonRpcCacheChannel.LookupAsync` bỏ request `translate.request_cache` → FAIL tại `Assert.NotEmpty(CacheLookups)`; (c) đổi `src` trong request cache → FAIL tại `Assert.Equal("auto", src)`; (d) đổi tên method notify `frame.translated` → `frame.translated.MUTANT` (loop vẫn sống) → **FAIL sau 90 s** với message `no frame.translated within 90s while the pipeline was still alive …`; (e) đổi `reason` của `pipeline.state` thành giá trị lạ → **FAIL** với message `pipeline.state {running:false, reason:"…"} before any frame — the pipeline loop died on its own (crash, not an environment limit)`. Tất cả mutation đã revert.
7. **Số CPU ghi bằng `Get-Process .CPU` delta** (tổng CPU-seconds của process) thay vì `psutil.cpu_percent` của M3 — ít nhạy contention hơn, nhưng là giá trị trung bình cửa sổ 50 s, không phải mẫu tức thời.
8. **Cleanup sau đo:** App, Core, sidecar, Notepad đã đóng hết (0 tiến trình ReTran còn lại).

### Lệnh reproduce

```powershell
# --- 0. Build + fixture cửa sổ thật
dotnet build "ReTran Project.slnx"
Set-Content "$env:TEMP\m4-perf-fixture.txt" -Value @(
  'RETRAN M4 PERF FIXTURE'
  'The quick brown fox jumps over the lazy dog.'
  'Hello world, this is a translation pipeline test.'
  'Overlay annotation line three.'
)
Start-Process notepad "$env:TEMP\m4-perf-fixture.txt"
$hwnd = '0x{0:X}' -f (Get-Process notepad | Select-Object -First 1).MainWindowHandle   # session-specific, derive lại

# --- 1. Bối cảnh: background CPU (confounder)
$s = (Get-Counter '\Processor(_Total)\% Processor Time' -SampleInterval 2 -MaxSamples 5).CounterSamples | ForEach-Object { $_.CookedValue }
"bg CPU: $($s -join ', ') %"

# --- 2. Latency CLI `translate` (Google) x10
$exe = "ReTran.Core\bin\Debug\net10.0-windows\ReTran.Core.exe"
1..10 | ForEach-Object { $sw=[Diagnostics.Stopwatch]::StartNew(); & $exe translate "hello world" --dst vi --src en; $sw.Stop(); "$([math]::Round($sw.Elapsed.TotalMilliseconds,1)) ms" ; Start-Sleep 3 }

# --- 3. Pipeline serve scripted (probe tương đương %TEMP%\m4-perf-serve.ps1 trong báo cáo task)
#     spawn --serve, core.ping, core.start {source:{kind:"window",hwnd},translate:{provider:"google",src:"auto",dst:"vi"}},
#     reply translate.request_cache = {hits:{},misses:[texts]}, ghi timestamp mọi frame/request/put, cuối cùng core.stop.
#     $env:PYTHONUTF8 = '1'   # BẮT BUỘC — xem ghi chú 5
#     => ping ~100 ms · core.start→frame đầu ~12,9-13,1 s · chu kỳ ~7,1-8,0 s · 0-2 request cache

# --- 4. CPU/RAM khi pipeline chạy (per-process, 50 s)
#     m4-perf-cpu.ps1: Get-CimInstance Win32_Process lọc ReTran.Core.exe + python.exe có cmdline 'retran_core',
#     Get-Process .CPU / WorkingSet64 / PeakWorkingSet64 trước & sau 50 s
Get-Process ReTran.Core, python -ErrorAction SilentlyContinue | Select-Object Id, ProcessName, CPU, WorkingSet64, PeakWorkingSet64

# --- 5. E2E qua UI thật (App phải chạy với PYTHONUTF8=1, xem ghi chú 5)
$env:PYTHONUTF8 = '1'
Start-Process "ReTran.App\bin\Debug\net10.0-windows10.0.19041.0\win-x64\ReTran.App.exe"
# trang Điều khiển: chọn nguồn (Màn hình / Cửa sổ) -> Bắt đầu -> badge "● Đang chạy" -> Dừng -> badge "■ Đang dừng"
# overlay/OBS feed:
curl.exe -sN --max-time 45 http://127.0.0.1:17863/events    # SSE {"boxes":[{x,y,w,h,t}...]}
Invoke-WebRequest http://127.0.0.1:17863/overlay -UseBasicParsing | Select-Object StatusCode
# trang Cài đặt -> Lưu cài đặt -> kiểm tra file:
Get-Content "$env:LOCALAPPDATA\ReTran\settings.json"
# dọn: Stop-Process ReTran.App, ReTran.Core, notepad + python sidecar

# --- Machine info
Get-CimInstance Win32_Processor; Get-CimInstance Win32_ComputerSystem; Get-CimInstance Win32_VideoController
```

---

## OCR GPU + HDR capture (2026-10-19)

### Bối cảnh đo

- User báo "dịch và OCR không hoạt động" trên máy dev (RTX 5060 Ti, 2 monitor **HDR**, session remote).
- Hai nguyên nhân gốc đo được:
  1. `ScreenCaptureSource` bỏ qua desktop HDR — DXGI duplication trả `R16G16B16A16_Float`, không có frame BGRA → source chết sau 5 s chờ frame đầu (`capture screen` CLI timeout).
  2. `paddlepaddle` trên Windows là bản **CPU-only** (`is_compiled_with_cuda() == False`) → inference ~25 s/khung, vượt `OcrPipeline.Timeout` 30 s khi máy có tải → mọi chu kỳ bị "cycle skipped".
- Fix: GDI BitBlt fallback (`ScreenCaptureSource`) + `paddlepaddle-gpu==3.3.1` từ index chính thức `paddlepaddle.org.cn/packages/stable/cu129` (Blackwell sm_120 cần CUDA ≥ 12.8; PyPI chỉ có `paddlepaddle-gpu` 2.6.2) + `nvidia-cudnn-cu12==9.9.0.52` (wheel Windows của paddle **không** bundle cuDNN) + đăng ký `site-packages/nvidia/*/bin` vào DLL search path trong `paddle_engine._create` + sidecar warmup fire-and-forget khi core `--serve` khởi động.

### Số liệu — OCR một ảnh fixture (cửa sổ thật 1424×745, 124 text box)

| Đường chạy | Thời gian |
| --- | --- |
| CPU `paddlepaddle 3.3.1` (trước) | 25 060 ms |
| GPU `paddlepaddle-gpu 3.3.1` cu129 (sau) | **1 304 ms** (19×) |
| Lần gọi đầu tiên incl. CUDA context init | ~30,5 s (warmup che trước khi pipeline chạy) |
| `capture screen` GDI 1920×1080 (PNG encode inline) | ~1 s/frame; 638 frame trong loop 122 s |

Máy: RTX 5060 Ti, CC 12.0, driver API 13.4 / runtime 12.9.

### Pipeline serve end-to-end (scripted stdio, notepad fixture, google auto→vi)

- `core.start` → `frame.annotated` đầu **+0,9 s**; `frame.translated` đầu **+6,6 s** (boxes = 84); chu kỳ OCR ~1 s; `translate.request_cache` round-trip OK.
- **Chưa đo với game thật** (chỉ desktop + notepad) và **chưa đo VRAM** sidecar — hai số này còn thiếu so với budget AGENTS.md.

### Lệnh reproduce (session-scoped)

Scripts đo nằm trong `%TEMP%\opencode\` của session: `warmup_probe4.ps1` (sidecar trực tiếp: ping → dummy → ảnh thật, in `elapsed_ms`) và `pipeline_test6/7.ps1` (core `--serve`, trả `translate.request_cache`, đếm `frame.annotated`/`frame.translated`). Derive lại theo mô tả nếu không còn file.

---

## M5 — Camera ảo + Preview (2026-10-19)

### Bối cảnh đo

| Thành phần | Giá trị | Nguồn |
| --- | --- | --- |
| CPU | Intel Core i5-13400F, 10 cores / 16 logical processors | `Win32_Processor` |
| GPU | NVIDIA GeForce RTX 5060 Ti (CC 12.0, driver API 13.4 / runtime 12.9) | `Win32_VideoController` + log paddle |
| Nguồn capture | **màn hình 0** 1920×1080 (HDR → đường GDI fallback), **game Reverse: 1999 đang render** (GPU ~8 %) | UI app + `Get-Process` + `\GPU Engine` |
| OBS | 32.2.2, canvas 1920×1080@60, source DShow tên `'OCR'` = device **ReTran Camera** (log mở device `13:17:31`); phiên này **không** stream/record | `%APPDATA%\obs-studio\logs` |
| Nền máy | 79–88 % CPU (Taskmgr, NVIDIA Broadcast, RustDesk, Docker, Brave, Avast…). Số CPU dưới đây là **CPU-seconds per-process** (ít nhạy contention hơn wall-clock) | `Get-Counter \Processor(_Total)` |
| Thời lượng | 2 cửa sổ liên tiếp: 279,4 s và 129,8 s, sampler 1 Hz | CSV `%TEMP%\opencode\perf_samples*.csv` |

GATE Task 4 (user, 2026-10-19): PASS cả 4 mục — OBS thấy khung thật + box + bản dịch; Stop giữ khung cuối; Start lại có khung mới; kill app → OBS đen ≤1 s, device vẫn trong danh sách, mở lại app → sống.

### Số đo (app + core + OCR, pipeline chạy, camera phát 8,5 fps)

| Process | CPU avg / max (%16 luồng) | CPU avg (1 core) | RAM avg / max | VRAM max |
| --- | --- | --- | --- | --- |
| ReTran.App | 3,05 / 5,47 | 0,49 core | 325 / 373 MB | 43 MB |
| ReTran.Core | 11,56 / 17,09 | 1,85 core | 923 / 1803 MB | 0 |
| OCR sidecar (cả 2 process) | 7,81 / 10,94 | 1,25 core | 1996 / 2025 MB | 362 MB |
| OBS (preview 1080p60 + source camera) | 5,24 / 7,32 | 0,84 core | 244 MB | 1869 MB |
| **Tổng app+core+ocr** | **22,42 / 33,50 %** | **3,59 core** | **3244 / 4116 MB** | **405 MB** |

- Camera ảo (đếm từ `seq` shared memory): **8,48–8,58 fps**.
- RAM Core **sawtooth 586 → 1803 → 586 MB** (cấp phát buffer lớn theo khung, không phải leak).
- Sidecar là **2 process**: trampoline venv ~4 MB (`.Path` khớp filter) + interpreter thật ~2 GB (`CommandLine` khớp) — lọc process bằng `.Path` sẽ **đo thiếu** CPU sidecar (bài học đo).
- Chưa tính vào tổng: process con **WebView2** (`msedgewebview2.exe`) của app + các process con khác.

### Đối chiếu budget

| Budget | Đo được | Kết luận |
| --- | --- | --- |
| Tổng CPU < 8 % (16 luồng) | 22,42 % avg / 33,50 % max | **FAIL (2,8×)** |
| Tổng RAM < 500 MB | 3244 MB avg / 4116 MB max | **FAIL (6,5×)** |
| OCR VRAM < 1 GB | 362 MB | PASS |
| Annotator ≤ 10 ms/khung | **~63 ms CPU/khung** (0,41 core ÷ 6,52 khung/s chênh A−B); wall-clock ~117 ms/khung so với timer 100 ms | **FAIL (~6×)** |
| IPC `frame.annotated` ≤ 1,5 MB/s | **2,58–3,05 MB/s** (306–364 KB/khung × 8,5 fps) | **FAIL (~2×)** |
| UI/camera ~10 fps | 8,5 fps | PASS (≈) |
| Capture < 2 % CPU | chưa tách riêng khỏi Core (Core tổng 11,6 %) | chưa kết luận |
| Camera filter CPU trong OBS | chưa tách được (OBS tổng 0,84 core) | chưa kết luận |

### A/B — chi phí nằm ở đâu (Core scripted `--serve`, cùng nguồn màn hình, không app)

Cơ chế cần biết: annotate loop chạy theo `CoreConfig.CaptureFps` (**10**, đọc lúc Core khởi động); tham số `captureFps` của `core.start` **đã được nối vào capture source** (T5, 2026-10-21) — nhịp **annotate** vẫn theo config đọc lúc khởi động. (Lịch sử: lúc đo A/B dưới đây tham số này **mới chỉ validate, chưa nối** — capture luôn 10 fps.)

| Lượt | Cấu hình | box/khung | annotated fps | IPC MB/s | KB/khung | Core CPU avg / max (1 core) | Core RAM avg / max |
| --- | --- | --- | --- | --- | --- | --- | --- |
| A | annotate 10 fps, all-miss | — | 8,52 | 2,58 | 306,5 | 73,4 / 112,4 % | 452 / 774 MB |
| B | annotate 2 fps, all-miss | — | 2,00 | 0,59 | 281,3 | 32,5 / 41,6 % | 369 / 529 MB |
| X | annotate 10 fps, màn hình đổi liên tục (game render) | — | 8,48 | 3,05 | 363,6 | 85,1 / 104,6 % | 473 / 788 MB |
| Y | annotate 10 fps, **all-hit** (mô phỏng cache app có sẵn) | — | 8,42 | 2,61 | 314,4 | 83,4 / 102,6 % | 379 / 498 MB |
| Z | annotate 10 fps, màn hình giàu chữ (Notepad 260 dòng, maximize) | — | 8,48 | 2,71 | 323,7 | 81,3 / 98,9 % | 377 / 530 MB |
| W | annotate 10 fps, **có đếm box** | **76,9** (max 84) | 8,78 | 2,93 | 337,6 | 80,8 / 102,8 % | 369 / 546 MB |

- **Đường annotate ≈ 0,41 core ở 8,5 fps** (A − B = 40,9 điểm ÷ 6,52 khung/s ⇒ **~63 ms CPU/khung**) và tạo 2,58 MB/s ⇒ vượt cả budget IPC lẫn budget 10 ms/khung.
- Suy ra phần còn lại: B = 32,5 điểm (gồm 2 khung annotate/s) ⇒ **≈ 0,2 core** cho capture loop + chu kỳ OCR + IO.
- Lượt B giữ nguyên số `frame.translated` (170 vs 178) ⇒ A/B tách đúng đường annotate, không đụng chu kỳ OCR.
- X (màn hình động) và Z (màn hình giàu chữ) **không** làm Core tăng vọt: 0,85 / 0,81 core — dải 0,73–0,85 core cho mọi trạng thái màn hình đã thử.
- Y (cache all-hit) **không** làm chu kỳ OCR dày lên: `cache_requests` 0,77/s so với 1,05/s ở X ⇒ chu kỳ bị chặn bởi OCR (~1 s/chu kỳ), không bởi bước dịch.
- W đếm được **~77 box/khung** trên màn hình thật (game + cửa sổ app/chat) — dùng để hiệu chỉnh mô hình chi phí bên dưới.

### Mô hình chi phí annotate (micro-benchmark GDI+)

Tái lập đúng thân `FrameAnnotator.Annotate` (downscale 1920×1080 → 1280×720, vẽ N box với 9 lượt `DrawString`/box, JPEG q70, base64) bằng PowerShell + System.Drawing, lấy ảnh chụp màn hình thật làm nguồn, 5 lần/N:

| Bước | 0 box | 50 box | 150 box |
| --- | --- | --- | --- |
| downscale (`DrawImage`) | 9,7 | 8,5 | 8,3 ms |
| **vẽ box + text (9 lượt/box)** | 6,8 | 22,9 | **54,8 ms** |
| JPEG q70 encode | 7,1 | 5,6 | 4,7 ms |
| base64 | 3,6\* | 0,3 | 0,4 ms |
| **tổng** | **27,1** | **37,3** | **68,2 ms** |
| JPEG KB | 47,9 | 212,3 | 387,2 KB |

\* 3,6 ms là JIT lần đầu của `ToBase64String`; các lượt sau ~0,3–0,4 ms ⇒ base64 không đáng kể.

- **Vẽ box/text ≈ 0,32 ms/box** (9 lượt `DrawString`/box: 8 lượt viền đen + 1 lượt chữ trắng) — ở màn hình thật (W: 77 box) chiếm ~25 ms/khung.
- Chi phí **cố định ~44 ms/khung**: downscale (~8,5) + JPEG (~5) + copy BGRA full-res vào `Bitmap` theo từng dòng (`Marshal.Copy`, 1080 dòng) + dựng chuỗi JSON (~338 KB → ~700 KB UTF-16) + ghi pipe + GC.
- Mô hình khớp W: 44 + 0,32×77 ≈ 69 ms/khung = đúng số suy từ đo ((80,8 − 20) ÷ 8,78).

### Chênh lệch app-driven vs scripted — kết luận

Core khi app chạy **1,85 core** (218 ms/khung) so với **0,73–0,85 core** (~92 ms/khung) khi scripted. Đã **loại** bằng thực nghiệm: cache hit (Y), màn hình động (X), mật độ chữ trên màn hình (Z), sidecar (process riêng, không tính vào CPU Core). Phần chênh khớp với hai yếu tố chưa tách được riêng:

1. **Nhiều box hơn khi app chạy**: màn hình lúc đo chứa *chính preview của app và preview OBS* (đã vẽ bản dịch) nên OCR bắt được cả text gốc lẫn text dịch; mô hình 0,32 ms/box ⇒ ~200 box ≈ +40 ms/khung.
2. **Contention**: cửa sổ app-driven chạy khi nền 79–88 % CPU (thêm app + WebView2 + preview OBS 60 fps), so với 59–71 % ở các lượt scripted; đường annotate là memory-bound (copy 8 MB + GDI+ + JPEG + chuỗi lớn) nên CPU-seconds tăng theo mức tranh chấp cache/memory.

Cả hai đều trỏ về **cùng chỗ sửa** (giảm khối lượng vẽ mỗi khung + giảm copy/chuỗi/transport), không phải capture hay OCR.

### Ghi chú / hạn chế đo

1. **Thiếu VRAM cho Core/App đo bằng counter `GPU Process Memory`** — Core/App ở 0 (chỉ OBS/sidecar hiện), nên VRAM thật của app (D3D/WebView) có thể cao hơn số 43 MB.
2. **`captureFps` đã được nối vào capture source** (T5, 2026-10-21; lúc đo A/B dưới đây **chưa nối** — xem trên) — nhịp annotate vẫn theo `CoreConfig.CaptureFps` đọc lúc khởi động; A/B dưới đây chỉ tách được annotate.
3. **Google 429** vẫn là blocker của dòng dịch (như M4): scripted all-miss liên tục fail `translate failed ... HTTP 429`.
4. **PASS/FAIL ở đây so với budget AGENTS.md §Performance** (< 8 % CPU, < 500 MB RAM, ≤10 ms/khung, ≤1,5 MB/s). Không mục nào PASS ở CPU/RAM/annotate/IPC ⇒ **cần tradeoff được duyệt hoặc fix trước khi coi M5 "ship"** — chi tiết hướng fix ở báo cáo session.
5. Số đo cũ (M4) **không so chéo tuyệt đối** được: M4 đo CPU `paddlepaddle` (25 s/khung, gần như không đốt Core) còn M5 đo GPU paddle (1,3 s/khung, chu kỳ dày hơn nhiều).
6. **Nội dung màn hình không được kiểm soát giữa các lượt** (màn hình thật của user: game, cửa sổ chat, OBS preview…). Đây là lý do W đếm box để hiệu chỉnh mô hình; muốn so tuyệt đối phải cố định nội dung màn hình.
7. **Đường gửi ảnh cho OCR lúc đo dùng PNG full-res base64** (`BgraPngEncoder.ToPngBase64`, `OcrLoop.cs` — dòng 206 ở bản trước T4, nay :215) — encode PNG 1920×1080 tốn kém hơn JPEG nhiều lần. **Đã fix (T4, 2026-10-21): giờ gửi JPEG q85** (`BgraJpegEncoder.ToJpegBase64`), sidecar `decode_image_b64` nhận cả PNG lẫn JPEG.

### Lệnh reproduce (session-scoped)

- `%TEMP%\opencode\perf_sample.ps1` / `perf_sample2.ps1` — sampler CPU/RAM/VRAM + fps camera từ `seq` (bản 2 lọc sidecar bằng `CommandLine` của CIM).
- `%TEMP%\opencode\ab_annotate.ps1` — A/B annotate (`-Single -SingleLabel ... -CacheMode miss|hit`): spawn Core `--serve`, trả cache, đếm frame/byte/box (`frame.translated`), đo Core CPU/RAM.
- `%TEMP%\opencode\screen_activity.ps1` — hash ảnh chụp màn hình 2 s/lần + GPU util của game + CPU máy (đối chứng "màn hình có đổi không").
- `%TEMP%\opencode\annotate_bench.ps1` — micro-benchmark GDI+ tái lập `FrameAnnotator` (downscale / vẽ N box / JPEG / base64).
- CSV thô: `%TEMP%\opencode\perf_samples.csv`, `perf_samples2.csv`, `ab_annotate_*.csv`.

> **Ghi chú (2026-10-21):** các CSV của lượt M5 (19/10) **đã bị dọn cùng `%TEMP%`** — đường dẫn ở danh sách trên chỉ còn giá trị mô tả phương pháp, derive lại theo mô tả nếu cần; CSV lượt 20/10 còn trong `%TEMP%\opencode`; **CSV T6c/T6d/T6e (21/10 — nguồn bảng trước→sau của §M5-fix) nằm cạnh probe script trong SDD workspace**: `.superpowers/sdd/2026-10-19-pipeline-perf-fix/probe_T6{c,d,e}_*.csv`. Script đo mới nằm trong SDD workspace + bench project (xem §M5-fix — Lệnh reproduce).

---

## M5-fix — sau tối ưu (2026-10-21)

### Bối cảnh đo

- **Máy:** như §M5 (i5-13400F 10c/16t, RTX 5060 Ti, `paddlepaddle-gpu` cu129). Nền máy vẫn không idle (user app đang chạy) — số CPU ghi theo CPU-seconds per-process như M5.
- **Điều kiện probe scripted:** annotate 10 fps, cache all-miss, settle 40 s + measure 60 s (**bỏ 15 s đầu**); spawn `ReTran.Core --serve` như lượt W của M5.
- **Màn hình:** Notepad 260 dòng maximize — **khác** lượt W 19/10 (màn hình game+chat), nên `boxes_avg` thấp hơn (63,1 vs 76,9); so sánh CPU giữa trước/sau cần đọc kèm benchmark theo box bên dưới, không so chéo box tuyệt đối.
- **Benchmark code thật:** project riêng `annotbench` (Debug, reference `ReTran.Core`, gọi thẳng `FrameAnnotator.Annotate`), frame synthetic 1920×1080, 20 reps.
- **App-driven chưa đo lại — pending user game session:** số app-driven cũ (Core 1,85 core / 923 MB) ở bảng §M5 chỉ là **mốc trước fix**, chưa có số sau fix để so.

### Trước → sau (scripted)

| Chỉ số | W — trước fix (19/10, màn hình game+chat) | T6c — sau fix (21/10) | T6e — lặp lại |
| --- | --- | --- | --- |
| `boxes_avg` (box/khung) | 76,9 | 63,1 | 63 |
| annotated | 8,78 fps | 391 frame @ 8,77 fps | 391 @ 9,0 fps |
| Core CPU avg / max (% 1 core) | 80,8 / 102,8 | **46,0 / 57,4** | **45,5 / 64,0** |
| Core RAM avg / max (MB) | 369 / 546 | **247 / 330** | 251 / 321 |
| `ann_line_KB_avg` | 337,6 | **0,1** | 0,1 |
| `rpc_MBps` (stdout) | 2,93 | **0,058** | 0,063 |
| `ann_w`×`ann_h` | 1920×1080 (bug: báo khung nguồn) | **1280×720** | 1280×720 |
| preview MMF `Local\ReTran.Preview.V1` | — | seq 1744, 1280×720, **JPEG 154 KB, magic `FF D8` OK** | 157 513 B, magic OK |
| `translated` / `cache_requests` | — | 171 / 2 | 178 / 1 |
| sidecar (process/RAM) | 1,25 core / ~2 GB / 362 MB VRAM (app-driven 19/10, không đo lại) | 2 process / ~2,0 GB | 2 process / ~1,73 GB |

A/B post-fix (T6c 10 fps vs T6d 2 fps: 46,0 % vs 11,0 %, 8,77 vs 1,72 fps, **cùng nội dung màn hình — 63 box = 63 box**) cho slope ≈ 4,9 điểm/khung ≈ 49 ms/khung — slope so sánh được nhờ cùng nội dung, nhưng **bị thổi phồng** bởi chênh tần chu kỳ OCR giữa hai lượt (3,9 vs 2,3 chu kỳ/s); số ms/khung chính xác dùng benchmark code thật bên dưới.

### Benchmark code thật (Debug, frame synthetic 1920×1080, 20 reps/N, avg / p50 / min)

| Snapshot | avg | p50 | min | JPEG |
| --- | --- | --- | --- | --- |
| `null` (không vẽ box) | 18,98 ms | 16,95 | 14,89 | 263,2 KB |
| 0 box | 21,96 ms | 21,91 | 17,34 | 263,2 KB |
| **63 box** | **37,59 ms** | 38,25 | 29,56 | 291,6 KB |
| 150 box | 48,38 ms | 45,37 | 37,50 | 307,8 KB |
| 300 box | 86,40 ms | 79,41 | 61,12 | 314,0 KB |

- **Sàn GDI+ đo được ≈ 19–22 ms cố định/khung:** downscale ~9 ms + JPEG ~5 ms + dest/ToArray — không giảm thêm được nếu giữ GDI+ + JPEG 1280-wide.
- **Reconciliation (trước vs sau):** pre-fix ≈ 37,6 (post-fix) **+ ~24** (vẽ 9 lượt `DrawString` @77 box: 33 ms so với pill 9 ms) **+ ~5** (copy BGRA + dựng JSON/base64 + ghi pipe) ≈ **66–68 ms** — khớp baseline đo được 63–69 ms/khung (M5: A/B ~63 ms, suy từ W ~69 ms).

### Đối chiếu budget (scripted; camera/VRAM không đo lại round này)

| Budget | Đo được | Kết luận |
| --- | --- | --- |
| IPC `frame.annotated` ≤ 1,5 MB/s | **0,058 MB/s** (2,93 → 0,058) | **PASS** — JPEG khung giờ qua MMF `Local\ReTran.Preview.V1`, stdio chỉ còn notify `{seq,w,h}` |
| Annotate ≤ 10 ms/khung (budget cũ) | **37,6 ms @63 box** | **FAIL (3,8×)** — sàn GDI+ 19–22 ms cố định; DoD plan (≤ 27 ms) cũng **miss** |
| Annotate — revision **≤ 40 ms/khung @ ~60 box** (benchmark code thật, Debug; user duyệt in principle 2026-10-21) | 37,6 ms @63 box | **PASS** theo revision **đề xuất** — không phải pass theo DoD cũ (≤ 27 ms, miss); revision đã ghi vào AGENTS.md |
| Core CPU scripted (target plan ≤ 0,55 core) | **0,455–0,46 core** (0,81 → −43 %) | **PASS** |
| Core RAM khi probe | max **321–330 MB** (546 → −40 %) | **PASS** (thấp hơn baseline rõ rệt) |
| Tổng CPU < 8 % / RAM < 500 MB | sidecar Paddle **~1,25 core / ~2 GB** (app-driven 19/10, không đo lại) | **vẫn FAIL** — nguyên nhân duy nhất còn lại là sidecar (open item 2026-10-19: chờ user quyết ONNX Runtime hay giữ Paddle) |
| Camera ~10 fps / OCR VRAM < 1 GB | 8,5–9 fps / 362 MB | không đổi (không đo lại round này) |

### Ghi chú / hạn chế đo

1. **Gotcha vận hành probe (2026-10-21):** redirect stderr của Core rồi đọc lười (`ReadToEndAsync` trong probe) làm **stall load model Paddle** của sidecar trong môi trường này — sidecar kẹt ~416 MB, **0 chu kỳ OCR trong 120 s**. Probe chạy được **kế thừa** stderr của Core. Harness Core tự viết phải drain stderr bằng reader event-based (`BeginErrorReadLine`) hoặc kế thừa stderr.
2. **Chênh A/B vs benchmark code thật:** slope A/B post-fix (≈49 ms/khung) bị thổi phồng bởi chênh tần chu kỳ OCR giữa hai lượt (3,9 vs 2,3 chu kỳ/s) — benchmark code thật (37,6 ms @63 box) là số/khung chính thức.
3. **App-driven chưa đo lại (pending user session):** cần mở App + game + OBS + camera thật ≥ 2 phút × 2 cửa sổ để đo lại sau fix (kỳ vọng Core ≤ 1,2 core theo DoD plan) và nhờ user xác nhận pill trên preview/camera bằng mắt.
4. **Google 429** vẫn là blocker của nhánh dịch thành công (như M4/M5) — `translated` ở bảng trên là số notification `frame.translated`, không phải bản dịch thành công.
5. **37,6 ms @63 box là upper-bound bảo thủ:** lượt benchmark chính thức đo dưới tải nền cao (min 29,56 ms); chạy lại cùng code (21/10) được **17,83 ms** @63 box (min 15,89) — coi 37,6 ms là trần, không phải số điển hình của máy.
6. **Reconciliation và cả hai verdict budget annotate ở trên (FAIL 3,8× / PASS theo revision ≤ 40 ms) đều dựa trên upper-bound 37,6 ms này** — đọc kèm ghi chú 5.

### Lệnh reproduce (M5-fix)

- Probe (đo) + probe chẩn đoán stall stderr: `Tools/Perf/probe_after.ps1`, `Tools/Perf/probe_diag.ps1` — hướng dẫn + điều kiện đo xem `Tools/Perf/README.md`.
- CSV thô T6c/T6d/T6e: `Tools/Perf/data/probe_T6{c,d,e}_*.csv` (nguồn bảng trước→sau ở trên; kèm `probe_T6b_*.csv` — bằng chứng run bị stall stderr). CSV khác của round fix 20–21/10 cũng nằm trong `Tools/Perf/data/`.
- Benchmark code thật: `Tools/Perf/annotbench/` — `dotnet run -c Debug --project Tools/Perf/annotbench` (reference `ReTran.Core`).
- Script `%TEMP%\opencode\` cũ của M5 (các script **gốc 2026-10-19** của lượt M5, khác các probe đã promote vào `Tools/Perf/` ở trên) **đã bị dọn 2026-10-21** (xem ghi chú ở mục reproduce của §M5).

---

## Annotate style v2 — tick + pill theo mockup (2026-10-22)

Đổi cách vẽ box ở **cả** preview/camera ảo (Core) và overlay trên game (App): tick teal
`#4FD8C4` 4 góc + pill tối phủ kín lòng box (inset 4 trái/trên/dưới, sát phải), chữ `#F3EEDD`.
Cỡ chữ scale theo **chiều cao box** (`clamp(0.5 × boxH, 12, 40) × FontScale`, thu nhỏ tới 9 px),
wrap tối đa 2 dòng; font cache theo cỡ nguyên 9–40 px.

### Benchmark code thật (Debug, frame synthetic 1920×1080, 20 reps/N)

| Snapshot | Trước (baseline 22/10) | Sau | Δ |
| --- | --- | --- | --- |
| 0 box | 11,95 ms | 11,65 ms | −0,3 ms |
| **63 box** | **19,37 ms** | **16,79 ms** | **−2,6 ms (−13 %)** |
| 150 box | 24,07 ms | 22,38 ms | −1,7 ms |
| 300 box | 35,78 ms | 30,61 ms | −5,2 ms |

- Budget annotate **≤ 40 ms/khung @ ~60 box**: **PASS** (16,8 ms @63 box).
- Nhanh hơn chủ yếu nhờ font cache + không tạo `Font`/format mới mỗi khung; chi phí tick + pill
  bo góc nằm trong nhiễu.
- Chưa đo app-driven/overlay thật trong game (cần user mở game) — số trên là benchmark code thật,
  cùng phương pháp với §M5-fix.

---

## M1 capture baseline

(chưa đo — ghi tại milestone có capture loop chạy thật)

---

## OCR model A/B — PP-OCRv5 mobile vs PP-OCRv6 (2026-10-25)

### Bối cảnh đo

- **Máy:** như §M5 (i5-13400F 10c/16t; RTX 5060 Ti — `nvidia-smi`: 16311 MiB). Stack xác minh lúc đo: `paddleocr 3.7.0` + `paddlepaddle-gpu 3.4.0` **CUDA build** (`is_compiled_with_cuda() → True`) + `paddlex 3.7.2`, `numpy 2.3.5`.
- **Bench:** `Tools/Perf/ocrbench/bench.py` — chạy đúng handler sản xuất `make_spot_handler(PaddleOcrEngine(det, rec))` qua đường base64 `{image}` (decode PNG + downscale 1280 + inference đều nằm trong `elapsed_ms` mà sidecar báo mỗi chu kỳ). Mỗi cặp model chạy **một process riêng** (A/B sạch, không chia sẻ VRAM/kết quả); **1 lượt warm-up bỏ qua** (nạp model + init CUDA) trước khi tính giờ — số dưới đây là steady-state.
- **Frames:** 24 PNG 1920×1080 chụp màn hình 0 thật bằng `ReTran.Core.exe capture screen` trong 28,6 s (màn HDR → đường GDI fallback như §OCR GPU); 7 nội dung khác nhau (SHA1). Nội dung = desktop thật của user lúc đo: cửa sổ terminal/agent đang soạn lệnh export Godot/Android (text kỹ thuật tiếng Anh), UI tiếng Việt, taskbar/tray — **không cố định nội dung**, đây là đo thực địa.
- **Model cache:** v5 mobile có sẵn sẵn trong `~/.paddlex/official_models`; v6 small tải lần đầu **30,1 MB trong warm-up** (không tính vào số).
- **Nền máy:** khá rảnh so với các đợt đo trước (M2–M5: 42–96%): CPU nền 4,4–9,3% trước khi chụp frame, 3–15% quanh các run bench — không có game/OBS.

### Số liệu (24 khung, steady-state sau 1 warm-up)

| Cặp (det + rec) | Warm-up (bỏ qua) | min | median | mean | max | spots/khung | VRAM (delta `nvidia-smi`) |
| --- | --- | --- | --- | --- | --- | --- | --- |
| v5 mobile (`PP-OCRv5_mobile_det` + `en_PP-OCRv5_mobile_rec`) | 13,2 s | 196 | **213,0 ms** | 212,8 | 245 | **81,0** | +369 MiB |
| **v6 small — mặc định** (`PP-OCRv6_small_det` + `PP-OCRv6_small_rec`) | 27,1 s (gồm tải 30,1 MB) | 338 | **352,5 ms** | 355,1 | 390 | **58,2** | +707 MiB |
| v6 tiny (`PP-OCRv6_tiny_det` + `PP-OCRv6_tiny_rec`) | 5,6 s | 212 | **226,0 ms** | 227,6 | 245 | 74,0 | +425→505 MiB |

Chất lượng text trên **cùng một dòng UI tiếng Việt** (frame_01; text thật: "Tiếp tục nâng cấp bản dịch"):

| Cặp | Text nhận được | Nhận xét |
| --- | --- | --- |
| v5 mobile (rec en) | `Tiép tyc nang cap ban dich d:` | méo tiếng Việt hoàn toàn — rec en không hỗ trợ `vi` |
| v6 small | `Tiép tuc nâng cáp bàn djch d:` | gần đúng hơn nhiều, vẫn sai dấu ở vài chữ |
| v6 tiny | `Tiép tuc nâng cáp bân dich d` | tương tự v6 small, nhiễu ký tự hơi nhiều hơn |

Text kỹ thuật tiếng Anh: v6 small sạch nhất — v5 đọc `andzoid`, `LASTExITCoDE`; v6 tiny có lỗi ghép ký tự (`jlexport_presets.cfg` thay vì `export_presets.cfg`). Spot/khung thấp hơn của v6 small (58,2 vs 81,0) = det chọn lọc hơn, bớt box rác/fragment ⇒ giảm tải đường annotate + diff translation downstream.

### Kích thước request OCR — shm vs base64 (trên chính bộ 24 frame này)

| Đường | Kích thước request/khung | Nguồn |
| --- | --- | --- |
| `{image}` PNG base64 (đường bench) | **271 125 B (~265 KB)** mean | đo trong bench (PNG 198,6 KB → base64) |
| `{seq,width,height}` shm (đường production) | **36 B** | đo trong bench |
| Tham chiếu: JPEG base64 thời T4 | ~200 KB | e2e Task-8 (`8665f6e`), nội dung khác |
| Tham chiếu: pin test C# | params < 128 B cho khung 1080p | `RunAsync_SpotParams_AreSeqWidthHeight_NotImage` |

Request OCR qua shm nhỏ hơn ~7 500× so với PNG-base64 trên nội dung này. (Con số "~490 KB" ước tính khi lập kế hoạch không tái hiện trên desktop này — kích thước base64 phụ thuộc nội dung; máy này PNG 1080p chỉ 198,6 KB/khung.)

### Đối chiếu budget

| Budget | Đo được | Kết luận |
| --- | --- | --- |
| OCR ~3 fps (≤ ~333 ms/chu kỳ) | v5 mobile 213 ms median → **~4,7 fps**; v6 tiny 226 ms → **~4,4 fps**; v6 small 352,5 ms → **~2,8 fps** | v5 mobile / v6 tiny **PASS**; v6 small **≈ PASS** (thấp hơn mục tiêu ~3 fps khoảng 6% — đọc kèm hạn chế 1–2) |
| OCR VRAM < 1 GB | v5 mobile +369 MiB · v6 small +707 MiB · v6 tiny +425–505 MiB | **PASS** cả ba (xấp xỉ — hạn chế 3) |
| (tham chiếu) e2e shm Task-8, cặp v6 small, ít chữ | steady 261 ms/chu kỳ | transport shm không phải nút cổ chai |

**Verdict:** cặp mặc định **v6 small** đạt VRAM và đạt xấp xỉ ~3 fps trên nội dung dày chữ (58 box/khung); chậm hơn v5 mobile ~1,66× nhưng đổi lại đọc được text đa ngôn ngữ có dấu (v5-en méo hoàn toàn tiếng Việt) và box sạch hơn (58,2 vs 81,0 spots/khung). Không có lý do đổi mặc định; nếu cần ~4,4 fps thì **v6 tiny** là phương án giữa (chất lượng text hơi kém hơn v6 small, vẫn đọc được tiếng Việt tốt hơn hẳn v5-en).

### Ghi chú / hạn chế đo (đọc trước khi dùng số)

1. **Nội dung không kiểm soát** — desktop thật (terminal Godot/Android + UI tiếng Việt + taskbar). Ba cặp chạy trên **cùng một bộ 24 PNG** nên A/B là so sánh đúng trên cùng pixel; nhưng spot/khung khác nhau theo model (81/58/74) nên `elapsed_ms` là chi phí thực của từng cặp trên nội dung này, không phải "cùng một việc" — không khái quát hoá cho nội dung khác (mật độ chữ và số box quyết định).
2. **Đường `{image}` khác đường production shm:** bench tính decode PNG + downscale 1280 trong `elapsed_ms`; production shm gửi BGRA full-res 1920×1080 **không downscale** ⇒ det chạy trên ảnh lớn hơn. Tham chiếu chéo: e2e Task-8 (đường shm, cặp v6 small, ít box) steady 261 ms/chu kỳ. Không chạy A/B trên đường shm vì cần C# writer chạy đồng thời.
3. **VRAM là delta `nvidia-smi --query-gpu=memory.used` toàn GPU** quanh lúc nạp model — driver này **không hỗ trợ per-process** (`--query-computed-apps` bị từ chối với "Option not recognized", hành vi WDDM); số có thể dính nhiễu từ process GPU khác trong ~30 s run, nhưng after_warmup = after_loop với v5/v6 small nên nhiễu thấp.
4. **Nền 3–15% CPU** — thấp hơn hẳn mọi đợt đo trước (M2–M5: 42–96%); số này gần quiet-machine hơn, nhưng vẫn không phải máy trống tuyệt đối.
5. `elapsed_ms` là `int` ms (làm tròn xuống phía sidecar) — mỗi khung chỉ chính xác đến 1 ms; median/mean trên 24 khung thì đủ mượt.
6. Chất lượng text chỉ so bằng mắt trên vài dòng anchor (không có ground-truth/WER) — kết luận chất lượng là định tính, không định lượng.
7. **Quyền riêng tư (25/10/2026):** cột `texts` (OCR nguyên văn desktop thật của user) đã bị xoá khỏi các CSV bench đã commit — text thô chỉ còn ở local trong log run (`data/bench_*.log`, không commit); bản cũ chứa text vẫn còn trong git history.

### Lệnh reproduce

```powershell
# 1) Chụp ≥20 khung thật (Core exe Debug; màn HDR tự rơi vào GDI fallback — đúng cảnh báo trong stderr)
1..24 | ForEach-Object {
  & "ReTran.Core\bin\Debug\net10.0-windows\ReTran.Core.exe" capture screen --monitor 0 `
    --out ("Tools\Perf\ocrbench\data\frame_{0:D2}.png" -f $_) | Out-Null
  Start-Sleep -Milliseconds 750
}
# 2) Mỗi cặp một process riêng; warm-up 1 lượt tự bỏ qua (v6 small lần đầu tự tải 30,1 MB)
uv run --project ReTran.OCR python Tools/Perf/ocrbench/bench.py --data Tools/Perf/ocrbench/data `
  --det PP-OCRv5_mobile_det --rec en_PP-OCRv5_mobile_rec --label v5_mobile `
  --csv Tools/Perf/ocrbench/bench_v5_mobile_20261025.csv
uv run --project ReTran.OCR python Tools/Perf/ocrbench/bench.py --data Tools/Perf/ocrbench/data `
  --det PP-OCRv6_small_det --rec PP-OCRv6_small_rec --label v6_small `
  --csv Tools/Perf/ocrbench/bench_v6_small_20261025.csv
uv run --project ReTran.OCR python Tools/Perf/ocrbench/bench.py --data Tools/Perf/ocrbench/data `
  --det PP-OCRv6_tiny_det --rec PP-OCRv6_tiny_rec --label v6_tiny `
  --csv Tools/Perf/ocrbench/bench_v6_tiny_20261025.csv
# CSV per-frame (image, elapsed_ms, spot_count — cột texts đã bỏ vì quyền riêng tư, xem ghi chú 7)
# Log run đầy đủ có text (local, không commit): Tools/Perf/ocrbench/data/bench_*.log
```

---

## OCR engine settings v2 — mặc định mới + chi phí reload (2026-11-01)

### Bối cảnh đo

- **Máy/stack:** như §OCR model A/B (`paddleocr 3.7.0` + `paddlepaddle-gpu 3.4.0` CUDA build + `paddlex 3.7.2`).
  Nền máy lúc đo **bận hơn** đợt 25/10: ComfyUI giữ ~1,5 GB VRAM, CPU toàn máy ~66 % — số tuyệt đối
  vì vậy cao hơn; so sánh hợp lệ là **A/B/A cùng kiểu process** trên cùng bộ 24 PNG.
- **Annotate:** `Tools/Perf/annotbench` — gọi thẳng `FrameAnnotator.Annotate` (Debug), frame synthetic
  1920×1080, 20 reps/N.
- **OCR:** `Tools/Perf/ocrbench/bench.py` — đúng handler sản xuất qua đường base64, warm-up 1 lượt bỏ qua.
- **A/B engine cũ ↔ mới:** "cũ" = `PaddleOCR` chỉ nhận 2 tên model + 3 cờ orientation `false` và
  `predict()` không kwarg (đúng engine trước Task 5); "mới" = defaults của `OcrConfig` (Task 5).
  Chạy old → new → old, mỗi lượt một process riêng.

### Số liệu

Annotate (ngân sách ≤ 40 ms/khung @ ~60 box):

| Snapshot | avg | p50 | min | JPEG |
| --- | --- | --- | --- | --- |
| `null` (không vẽ box) | 14,70 ms | 14,72 | 12,07 | 263,2 KB |
| 0 box | 12,45 ms | 12,30 | 10,49 | 263,2 KB |
| **63 box** | **19,39 ms** | 16,85 | 15,42 | 261,8 KB |
| 150 box | 23,48 ms | 23,26 | 19,75 | 255,8 KB |
| 300 box | 32,99 ms | 32,29 | 30,15 | 247,7 KB |

OCR (24 khung, median `elapsed_ms`; tổng spots = **1 397** ở cả ba lượt, cùng nội dung):

| Lượt | Warm-up (bỏ qua) | min | median | mean | max |
| --- | --- | --- | --- | --- | --- |
| cũ #1 | 13,4 s | 387 | **439,5 ms** | 441,2 | 547 |
| **mới (defaults Task 5)** | 18,3 s | 440 | **482,0 ms** | 513,2 | 745 |
| cũ #2 | 14,0 s | 443 | **481,0 ms** | 486,6 | 571 |

- **A/B/A parity:** 439,5 → 482,0 → 481,0 ms; lượt "mới" nằm đúng giữa hai lượt cũ
  (chênh 0,2–9,7 %, trong nhiễu của máy đang bận) ⇒ **không regression** do đổi default/đường config.
- **VRAM:** delta `nvidia-smi memory.used` quanh lượt mới **+877 MiB** (< 1 GB).
- **Budget:** annotate **PASS** (19,4 ms @63 box); VRAM **PASS**; OCR 482 ms ⇒ ~2,1 fps
  **dưới budget ~3 fps trong lượt đo này**, nhưng engine cũ trên cùng máy/cùng khung cũng 439–481 ms
  — ảnh hưởng của tải nền, không phải thay đổi settings. CSV: `Tools/Perf/ocrbench/bench_default_new_20261101.csv`.

### oneDNN + `device=cpu` (bug Paddle#77340)

- Đo thật: `device=cpu` + `enable_mkldnn=true` ⇒ sidecar chết ngay inference đầu:
  `NotImplementedError: (Unimplemented) ConvertPirAttribute2RuntimeAttribute not support
  [pir::ArrayAttribute<pir::DoubleAttribute>] (…onednn_instruction.cc:118)`.
  Engine cũ (trước Task 5) crash y hệt ⇒ lỗi **có từ trước**, không phải regression của settings surface.
- `enable_mkldnn=false` + `device=cpu` chạy được ⇒ **default đổi thành `false`** (user duyệt 2026-11-01).
  PaddleX tự tắt mkldnn khi chạy GPU nên đường GPU không đổi.
- E2E `core.start` với `device:"cpu"` + default mới: schema trả `enable_mkldnn.default = false`,
  sidecar sống, 2 khung đầu có **57 / 80 box** sau **33,2 s** (gồm nạp model CPU lần đầu).

### Chi phí đổi tham số reload khi idle

- Tham số nhóm R (constructor) đổi lúc pipeline **dừng** ⇒ `ocr.config.set` reset predictor;
  lần `spot()` kế tiếp phải nạp lại model. Đo trong 3 run bench: warm-up (nạp model + init GPU +
  inference đầu) **13,4–18,3 s** — thấp hơn ước tính ~27 s trong spec (upper bound bảo thủ).
- Trong luồng bình thường user không thấy: warmup của `core.start` đã trả chi phí này trước khi
  pipeline chạy. Chỉ lộ ra nếu đổi tham số R khi idle rồi gọi `ocr.spot` trực tiếp (script/CLI).

### Tải model ngoài catalog khi bật orientation/unwarping (ngoại lệ có chủ đích)

- Cache ReTran (`%LOCALAPPDATA%\ReTran\models`) chỉ có 4 model det/rec; bật lần đầu
  `use_doc_orientation_classify` / `use_doc_unwarping` / `use_textline_orientation` kéo theo
  PaddleX tải `PP-LCNet_x1_0_doc_ori`, `PP-LCNet_x1_0_textline_ori`, `UVDoc` — **không** nằm trong
  catalog model của app.
- Trong lúc tải, mỗi `spot()` có timeout 30 s; sidecar bận tải nên timeout liên tiếp và preview đứng
  vài phút. Đây là ngoại lệ tạm thời **có chủ đích** (không phải regression budget), đã ghi trong
  tooltip UI.

### Lệnh reproduce

```powershell
# annotate (Debug, code thật)
dotnet run -c Debug --project Tools/Perf/annotbench
# OCR với defaults mới (warm-up tự bỏ qua; CSV có texts — nhớ bỏ cột trước khi commit)
uv run --project ReTran.OCR python Tools/Perf/ocrbench/bench.py --data Tools/Perf/ocrbench/data `
  --det PP-OCRv6_small_det --rec PP-OCRv6_small_rec --label default_new `
  --csv "$env:TEMP\bench_default_new_20261101.csv"
# Lượt "cũ" tái lập bằng PaddleOCR(2 tên model + 3 cờ false) và predict() không kwarg (cùng bộ frame).
# CPU + oneDNN: core.start với ocr.params = {"device":"cpu"}; schema phải trả enable_mkldnn.default = false.
```

### Chi phí LineGrouper — gộp nhiều dòng trước dịch (plan 2026-11-01)

- `LineGrouper.Group` chạy **trong chu kỳ OCR có sẵn** của Core (`OcrPipeline`, giữa spot của sidecar và bước diff new-text) ⇒ **không thêm đường nóng** (không thread/loop mới); chỉ chạy khi `ocr.mergeLines: true`.
- Độ phức tạp O(n log n) theo số dòng (sort thứ tự đọc + scan nhóm mở, số nhóm mở nhỏ — ở mật độ màn hình thật ~60 box/khung chi phí không đáng kể).
- Đo unit test (`LineGrouperTests.ManyLinesTwoColumns_GroupsPerColumn_Fast`): **300 dòng** (2 cột × 150) **< 5 ms** — budget ghim trong test, có lượt warm-up trước để loại JIT.
- Tác dụng tích cực: text nhiều dòng liền kề gộp thành 1 block ⇒ `new_texts` tính theo block thay vì theo dòng ⇒ khi màn hình ổn định, **translation requests giảm** (cùng cơ chế diff-based đã đo ở M4: nội dung không đổi ⇒ không request thêm).
- Không chạy lại annotbench: đường annotate vẫn vẽ ≤ số box như trước (mỗi block gộp là 1 box thay vì N dòng thành viên), chi phí theo box giữ nguyên như bảng annotate phía trên.

---

## Tray icon + close-to-tray — footprint (2026-11-03)

### Cấu phần thêm vào (đọc từ code đã merge, plan `settings-checkbox-tray`)

| Thành phần | Chi phí thêm vào process App | Nguồn code |
|---|---|---|
| `Win32TrayHost` | **1 message-only window** (class `ReTranTray`, parent `HWND_MESSAGE`) tạo trên **chính UI thread** — không process mới, không thread mới | `Win32TrayHost.EnsureWindow` |
| `TrayIconSource` | **1 HICON 32×32** vẽ một lần bằng GDI+ (bitmap nguồn 32×32 BGRA ≈ **4 KB**), dùng font cache sẵn có của `BoxAnnotationStyle` — không load font mới | `TrayIconSource` |
| Menu ngữ cảnh | Dựng **theo yêu cầu** (mỗi cú click chuột phải: 3 record + 3 tra i18n), không loop | `TrayIconService.BuildMenu`, WndProc của host |
| Balloon lỗi (`AppNotifier`) | Chỉ bắn khi có lỗi; cooldown 3 s tính bằng **timestamp so sánh**, không timer | `AppNotifier.Notify` |
| Close-to-tray (`AppWindowBridge`) | **1 event handler** `AppWindow.Closing`; không polling | `AppWindowBridge.Attach` |
| Icon lifecycle | `Start()` chỉ chạy từ hook `OnWindowCreated` của window chính (ordinal 0); `Dispose` (DI teardown) gỡ icon + DestroyIcon | `MauiProgram` hook, `TrayIconService.Dispose` |

- **Không timer, không redraw định kỳ, không shared memory mới, không IPC mới:** toàn bộ đường tray chạy theo event (callback `Shell_NotifyIcon`, `Closing`, click). Không có loop nền nào mới trong App.
- **Không đụng đường nóng:** capture/OCR/annotate giữ nguyên như §M5-fix. Tray không thêm frame nào vào pipeline.
- **Tradeoff có chủ đích:** ẩn window xuống tray **không** giải phóng RAM App/Core/sidecar — đó chính là mục tiêu của tính năng (pipeline vẫn dịch trong lúc window ẩn). Ngân sách RAM của plan này là **footprint của riêng tầng tray**, không phải của pipeline.

### Số đo

**Chưa đo số trong session này** (disclosure): tray là tính năng desktop tương tác (icon, balloon, bấm X, menu) — cần mở app thật để đo trước/sau, và plan không bắt buộc số cho mục này. Kỳ vọng khi đo để đối chiếu:

- **CPU:** đóng góp ≈ 0 khi không có sự kiện (không timer, message-only window không paint). Mốc so sánh hợp lệ: §M4 mục C — App idle **0,08 CPU-s / 0,2% 1 core**.
- **RAM:** thêm ~4 KB bitmap icon + HICON handle + menu dựng tạm mỗi cú click (phát sinh rồi GC). Không đổi RSS pipeline.
- **Hành vi có chủ đích cần thấy khi đo:** sau khi bấm X, CPU App **giảm** (WebView/preview không paint) trong khi Core + sidecar vẫn chạy như §M5-fix.

### Lệnh đo (khi user mở app)

```powershell
# App chạy, tray icon đã hiện; sample per-process rồi so với baseline §M4 C / §M5-fix
Get-Process ReTran.App | Select-Object Id, CPU, WorkingSet64, PeakWorkingSet64
Start-Sleep 60
Get-Process ReTran.App | Select-Object Id, CPU, WorkingSet64, PeakWorkingSet64
# CPU delta / 60 s = contribution khi không có sự kiện tray (kỳ vọng ~0)
# Bấm X (ẩn xuống tray) rồi đo lại 60 s: kỳ vọng CPU App giảm, Core/sidecar không đổi.
```

---

## Menu nổi (floating menu) — footprint (2026-11-11)

### Cấu phần thêm vào (đọc từ code đã commit, plan `2026-11-02-floating-menu`)

| Thành phần | Chi phí thêm vào process App | Nguồn code |
|---|---|---|
| Cửa sổ menu | **1 layered window thứ hai** (class `ReTranMenu`) trên **chính worker thread STA `ReTranOverlayHost`** của overlay host — message pump dùng chung với box overlay; **không process mới, không thread thứ hai** | `Win32OverlayHost.CreateMenu/ShowMenu/DrawMenu`, `Pump` |
| Surface bitmap | **một `Bitmap` 32bpp PArgb cho mỗi cỡ window**, tái sử dụng suốt tuổi thọ service (host tiêu thụ bất đồng bộ trên worker thread nên không tạo/dispose theo từng lần vẽ). Trạng thái mặc định **336×510 px = 685.440 B ≈ 0,65 MB**; chip thu gọn 60×60 ≈ 14 KB | `FloatingMenuService.GetSurface`, `FloatingMenuLayout.WindowSize` |
| Nhịp vẽ | Snapshot `MenuState` (record) — **chỉ vẽ khi khác khung đã vẽ thật**; throttle **leading-edge 66 ms ⇒ trần ~15 fps**; **không trailing timer, không loop redraw** | `FloatingMenuService.RequestRedraw` + `DefaultRedrawInterval` |
| Nguồn số | `RunStats` singleton **dùng chung** với rail thống kê trang điều khiển — một công thức fps duy nhất cho toàn app; menu không tự đếm frame | `RunStats`, `Home.razor`, `FloatingMenuService.BuildState` |
| RPC | `core.list_sources` **chỉ** khi mở hàng Nguồn (`OpenSourceListAsync` là caller duy nhất **trong menu**; `Home.razor` cũng gọi một lần khi tải trang); không poll | `FloatingMenuService.OpenSourceListAsync` |
| Z-order | Menu tự đặt `HWND_TOPMOST` trong `ShowMenu` và trong lúc kéo; box overlay chèn **sau** hwnd menu ngay trong lần `SetWindowPos` nó vẫn gọi — **không có timer re-assert z-order mới** | `Win32OverlayHost.BoxInsertAfter/ShowMenu`, menu WndProc |
| Start-up | `FloatingMenuService.Start()` chạy từ hook `OnWindowCreated` của window chính (sau `TrayIconService.Start()`), trong `try` riêng — lỗi menu không giết app và không bị ghi vào log của tray | `MauiProgram` |

- **Thread:** bản thân menu không có thread nào. Worker thread STA `ReTranOverlayHost` (của overlay host, đã tồn tại từ plan overlay) nay được khởi động ngay từ `Start()` của menu qua `CreateMenu()` — trước đây chỉ khi bật overlay; **vẫn đúng một thread cho cả box lẫn menu**.
- **Steady-state khi menu đang hiện** (pipeline chạy, nội dung không đổi): `RunStats` phát `Changed` **tối đa 4 lần/giây** (throttle leading-edge 250 ms, tính cả lần thử của tick threadpool 1 s); mỗi lần phát đi qua `RequestRedraw` → **một lần `AppSettingsService.Load()` (đọc `settings.json` vài trăm byte) + dựng record + so sánh**. Số không đổi ⇒ **không** render GDI+, **không** `UpdateLayeredWindow`, mốc throttle không dời. Render thật chỉ xảy ra khi state thật đổi (fps đổi theo cửa sổ đo 1 s, số box/dòng đổi theo khung overlay ~3 fps) hoặc người dùng bấm. `RunStats` có timer 1 s (threadpool, không phải thread riêng của menu); bản thân menu không có timer.
- **Cỡ surface theo trạng thái** (tính từ hằng số `FloatingMenuLayout` — `PanelWidth 320`, `ShadowMargin 8`, `RowHeight 44`, `StatsBlockHeight 92`, `ErrorRowHeight 18`; chưa đo trên process thật): mặc định **336×510 ≈ 0,65 MB** · mở vùng thống kê **336×602 ≈ 0,77 MB** · mở danh sách nguồn (2 màn hình + 8 cửa sổ) + thống kê + dòng lỗi **336×1060 ≈ 1,4 MB**. Surface cache theo cỡ nên vài cỡ cùng tồn tại; tổng footprint tầng menu cỡ **~1 MB**.
- **Ngân sách AGENTS.md (UI/overlay 10–15 fps):** **không xấu đi** — menu không có redraw định kỳ; trần 66 ms (~15 fps) chỉ bị chạm khi state đổi liên tục, và đường overlay box + OBS feed giữ nguyên như §M5-fix / §Annotate style v2. Menu không thêm frame nào vào pipeline capture/OCR, không đụng stdio IPC (chỉ một RPC khi mở hàng Nguồn).
- **Tradeoff có chủ đích:** ẩn menu dùng `HideMenu` (không destroy window) để hiện lại nhanh — trả giá bằng một window handle + các surface đã cache, không phải CPU.

### Số đo (disclosure — chưa đo trong session wiring này)

Số ở bảng trên là **hằng số / geometry lấy từ code đã commit**, không phải số đo process. Delta CPU/RAM của App khi menu hiện cần mở app thật (smoke 7 mục của plan, do controller chạy) — task DI wiring này chưa chạy app. Mốc so sánh hợp lệ: §M4 mục C (App idle **0,08 CPU-s / 0,2% 1 core**, RSS 200,4 MB) và §M5 (App **0,49 core / 325 MB** khi pipeline chạy).

Kỳ vọng khi đo thật: CPU App ≈ không đổi khi không tương tác với menu (chỉ có tick 1 s của `RunStats` + tối đa ~4 lần đọc `settings.json`/giây); RAM tăng ≈ 0,65 MB cho surface mặc định, thêm ~0,1–0,8 MB khi mở vùng thống kê / danh sách nguồn (thêm theo cỡ window, không tăng theo thời gian).

### Lệnh đo (khi mở app có menu nổi)

```powershell
# App chạy, menu nổi hiện; sample per-process rồi so với baseline §M4 C / §M5
Get-Process ReTran.App | Select-Object Id, CPU, WorkingSet64, PeakWorkingSet64
Start-Sleep 60
Get-Process ReTran.App | Select-Object Id, CPU, WorkingSet64, PeakWorkingSet64
# CPU delta / 60 s = contribution khi menu hiện mà không có tương tác (kỳ vọng ~0)
# Mở vùng thống kê + danh sách nguồn rồi đo lại WorkingSet: kỳ vọng tăng cỡ ~1 MB và giữ nguyên, không leo dần.
```

---

## Ngưỡng gộp dòng + gate OBS (2026-11-12)

### Cấu phần thêm vào (đọc từ code đã commit, plan `2026-11-04-merge-thresholds-obs-gate-and-floating-menu`)

| Thành phần | Chi phí thêm vào process App | Nguồn code |
|---|---|---|
| Ngưỡng gộp 3 số | Ba `double` trong struct `MergeThresholds` (**value-type** — đi theo struct trong `core.start`, không cấp phát, không state machine mới); phía App là helper thuần `OcrMergeThresholds` (parse/validate, không I/O) + 3 dòng số trong Settings sheet | `ReTran.Core` (`MergeThresholds`, `LineGrouper`), `ReTran.App/Services/OcrMergeThresholds.cs` |
| Gate OBS | `OverlayVisibility.ShouldShowObs` **tính lại tại mỗi lần đọc** (không cache snapshot, **không timer, không thread**); `OverlayFeedServer` bỏ ngay event khung **tại gate** khi overlay ẩn — bộ đếm `seq` không chạy — và mỗi lần chuyển sang ẩn phát **đúng một** payload `{"boxes":[]}` để OBS xoá scene; gate đọc lại dưới cùng lock queue payload nên frame thua race bị drop, không tiêu số seq | `ReTran.App/Core/OverlayVisibility.cs`, `ReTran.App/Services/OverlayFeed/OverlayFeedServer.cs` |
| `OverlayState.Clear()` | Xoá snapshot + một `Changed` (raise ngoài lock, idempotent) trên mọi đường Stop; mỗi phiên Stop phát đúng một payload xoá qua gate ở trên | `ReTran.App/Core/OverlayState.cs` + call sites trong `PipelineController` |

- **`LineGrouper` không đổi số phép tính:** ngưỡng chỉ đổi *giá trị so sánh* trong vòng lặp gộp đã có — đối chiếu mục đã đo **§Chi phí LineGrouper** (dòng 921): `LineGrouperTests.ManyLinesTwoColumns_GroupsPerColumn_Fast` — **300 dòng (2 cột × 150) < 5 ms** (có warm-up trước để loại JIT). Không thêm đường nóng nào vào chu kỳ OCR.
- **Traffic SSE khi overlay ẩn = 0 B/khung:** không broadcast khi ẩn (seq đứng yên), tổng traffic chỉ còn **một payload xoá mỗi transition ẩn** (vài chục byte/transition) — so với mốc đã đo §M2/M5 (8 khung/45 s, **2.550 B/khung** trên `/events`, ~0,17 fps do nhịp OCR giới hạn): gate chỉ **giảm** traffic, không đổi đường nóng.
- **Ngân sách AGENTS.md không xấu đi:** không process/thread/timer mới; chi phí gate là một phép đọc + so sánh boolean bên trong broadcast vốn đã có; ba ngưỡng là value-type thuần.

### Số đo (disclosure)

Mục này là **mô tả code đã commit**, không phải số đo process mới — các mốc so sánh nêu trên (§Chi phí LineGrouper, §M2/M5 `:408`,`:421`) là số đo thật đã có trong file. Smoke tương tác cho phần ngưỡng/OBS nằm trong **Task 24 Step 2** của plan (controller chạy trên máy thật).

---

## M4-batch — số request dịch theo batch (2026-11-14)

- Với `N` text mới và mỗi chunk chứa tối đa `K` text, số HTTP request giảm từ **N** xuống **⌈N/K⌉** (mỗi chunk một request). Ngân sách chunk dùng `GoogleWebTranslator.MaxBatchUrlLength = 1800`, đo trên **độ dài chuỗi join đã escape**: hai text dài 900 ký tự escape thành 1803 ký tự nên bị tách; 12 dòng điển hình tạo URL dài ≈ **1.474 ký tự**.
- Đường dịch một text giữ nguyên; lưu lượng stdio/shared memory không đổi.
- Nếu mapping kết quả lệch, batch rơi về dịch từng text (tối đa quay lại **N** request). Lỗi HTTP làm hỏng cả batch và không retry, giữ nguyên ngữ nghĩa M4.
- Xác minh ngày 2026-11-14: build solution thành công (0 error); full suite **769/769 test pass**, 0 failed, 0 skipped.

---

## Overlay text fit theo lòng box (2026-11-14)

### Bối cảnh đo

- **A/B tách nhiễu (cùng phiên máy, chạy liền nhau):** "cũ" = worktree tạm ở `0f05633` (trước Task 1 của plan overlay-text-fit — thuật toán fit còn trần 2/4 dòng); "mới" = `70bc6a7`.
- `Tools/Perf/annotbench`, build **Debug**, frame synthetic 1920×1080, 20 reps/N (đúng lệnh dùng ở các mục annotate trước).

### Số đo (avg ms/khung)

| Snapshot | Cũ `0f05633` | Mới `70bc6a7` (2 lượt) | JPEG cũ → mới |
| --- | --- | --- | --- |
| `null` | 15,73 | 15,36 / 17,32 | 263,2 KB |
| 0 box | 16,18 | 14,70 / 16,92 | 263,2 KB |
| **63 box** | **23,85** | **25,42 / 27,34** | 261,8 → 275,3 KB |
| 150 box | 31,16 | 37,16 / 41,64 | 255,8 → 285,8 KB |
| 300 box | 50,82 | 68,85 / 69,37 | 247,7 → 297,8 KB |

- **Budget:** **đạt** — 63 box ≈ 25–27 ms ≤ 40 ms; delta so với code cũ ≈ **+1,6 ms (~+7 %)** tại cùng mật độ, nằm trong biên độ nhiễu của máy đang bận (baseline `null` giữa hai lượt đã lệch 1–2 ms).
- Delta tăng theo mật độ (+19 % @150, +36 % @300) khớp đúng phần **chữ được vẽ nhiều hơn**, không phải chi phí thuật toán fit: không còn trần 2/4 dòng nên các box từng bị cắt "…" nay vẽ trọn bản dịch (JPEG @300 box +20 %), còn đường truncate ít hơn trước (chỉ khi tràn viewport). Số bước binary search không đổi.

### Overlay OBS (`overlay.js`)

- Thêm **1 phép đo layout mỗi box** trên một element đo ẩn tái sử dụng (set `width`/`fontSize`, đọc `offsetHeight`) + cap chữ scale theo canvas `40 × max(0,5; w/1280)` — ≤ ~60 box × 10–15 fps, trong ngân sách browser source; không network/timer mới.
- `node --check` pass; checklist mắt thường deferred cho user như các mục trước.

### Lệnh reproduce

```powershell
dotnet run -c Debug --project Tools/Perf/annotbench
# A/B: git worktree add --detach <temp> 0f05633
#      dotnet run -c Debug --project <temp>\Tools\Perf\annotbench
```

---

## LLM provider — GGUF local + API OpenAI-compatible (2026-11-14)

### Cơ chế (đọc từ code đã commit — VRAM/RAM chờ smoke thật)

- **Local (`llama-server`)**: **lazy start ở lượt dịch đầu tiên** (không chặn `core.start`); model nạp VRAM một lần theo vòng đời **process Core**; dòng lệnh `-m <gguf> --host 127.0.0.1 --port <trống> -c 4096 -ngl 99 --jinja`, port lấy tại runtime nên không đụng process khác; kill cả cây tiến trình khi Core thoát (**crash để lại orphan — kill tay được**).
- **Request**: v1 **per-text** (mỗi text = 1 `POST /v1/chat/completions`, batch để sau cùng đường Google); timeout **300 s** (nâng 2026-11-15 từ 120 s — máy flavor CPU sinh chậm; chỗ nối Core tạo `HttpClient` với `Timeout.InfiniteTimeSpan` để trần đúng bằng hằng số, không bị mặc định 100 s của .NET chặn trước); sampling `temperature 0.7 / top_p 0.6 / max_tokens 4096`; `top_k 20 / repeat_penalty 1.05` chỉ gửi ở mode local.
- **Model**: 12 quant GGUF 1.8B/7B (unsloth Hy-MT2) — kích thước file theo spec §0: 1.8B UD-Q4_K_XL **1,17 GB** (Q4_K_M 1,13 / Q5_K_M 1,30 / Q6_K 1,47 / Q8_0 1,91 / UD-Q3_K_XL 0,99); 7B UD-Q4_K_XL **4,78 GB** (Q4_K_M 4,62 / Q5_K_M 5,37 / Q6_K 6,16 / Q8_0 7,98 / UD-Q3_K_XL 3,96). Tải nền có marker `.partial`, xoá marker khi xong; state ở `%LOCALAPPDATA%\ReTran\llm\{models,runtime}`.
- **Runtime llama.cpp**: zip release GitHub (bản cpu nhỏ; bản cuda vài trăm MB + cudart khi release có) → `runtime/<tag>/`. **Không nằm trong zip release** — wizard setup tải tự động theo flavor máy (cuda/cpu, poll `llm.runtime.status`), Settings giữ Kiểm tra/Tải/Cập nhật.
- **VRAM/RAM khi chạy**: **chưa đo — deferred cho user smoke**. Dự kiến 1.8B Q4 ≈ 1,2–1,5 GB VRAM, 7B Q4 ≈ 5–5,5 GB (spec §0). LLM local **vượt budget OCR (< 1 GB VRAM)** theo thiết kế: **opt-in** — user tự chọn provider `llm`; UI mục LLM đã cảnh báo "ngoài budget OCR". Không đo process mới trong session wiring này (pattern disclosure như các mục trước).
- Xác minh 2026-11-14: build solution **0 error**; full suite **861/861** pass, 0 failed, 0 skipped (1 flake SSE `OverlayFeedServerTests` gặp 1 lần trong full run — pass khi chạy isolated, đã biết từ trước).

### Checklist smoke (deferred — user)

1. Máy mới hoặc Cài đặt → "Chạy lại setup": wizard chạy qua bước **"Đang tải runtime llama.cpp…"** → Done; kiểm tra `%LOCALAPPDATA%\ReTran\llm\runtime\<tag>\llama-server.exe` tồn tại.
2. Cài đặt → **LLM**: mode Local → chọn bản runtime (CUDA/CPU) → **Tải runtime** nếu cần → **Tải** `Hy-MT2-1.8B-UD-Q4_K_XL` → **Đặt** (hiện "Đang dùng").
3. Đổi provider sang **LLM** → Start: lượt dịch ĐẦU chờ model load (vài giây, `llama-server` spawn), chữ dịch hiện; mở Task Manager ghi **VRAM/RAM của `llama-server.exe`** vào đây.
4. Sửa System/User prompt → **Khôi phục mặc định**; user prompt bỏ mất `{source_text}` → sheet chặn lưu kèm thông báo.
5. Mode **API** với endpoint thật (nếu có): nhập baseUrl/key/model → Start → dịch chạy qua endpoint.
6. Khi pipeline DỪNG: **Xoá** một model không dùng → file biến mất; nút Xoá trên model "Đang dùng" bị chặn.
7. Dừng app giữa chừng khi `llama-server` đang chạy → tiến trình con bị kill theo; nếu Core crash (kill cứng) → kiểm tra còn orphan `llama-server.exe` không (kỳ vọng: có thể còn, kill tay).

---

## Settings/Setup reliability — LLM Start progress + OCR medium (2026-11-23)

### Phạm vi và cách đo

- Code implementation tới `c186679`; `ReTran.Core` **Release**. Smoke dùng một console harness tạm (`AssemblyName=ReTran.Tests` để truy cập internal) host chính `JsonRpcServer`, `LlmRpcHandlers`, `LlmServerRpc`, `LlamaRuntimeManager` và `LlamaServerSlot` của assembly Release. Đây là test process/RPC/model thật của các lớp mới, **không phải** E2E `ReTran.Core Program`, App UI hay game.
- Lý do không chạy `Program` với `LOCALAPPDATA` giả: trên Windows, `Environment.GetFolderPath(LocalApplicationData)` trong process Core vẫn resolve profile thật dù env `LOCALAPPDATA` của process đã đổi. Chạy App/Core thật lúc này có thể ghi settings/DB/log thật nên bị chặn bởi yêu cầu cô lập; không sửa product code chỉ để thêm test hook.
- Fixture duy nhất: `C:\Users\trucn\AppData\Local\Temp\opencode\retran-task6-20261123-c186679`. GGUF và runtime được **copy** sang fixture; model copy có cùng SHA-256 với nguồn (`95EB5378451187E05BC4BF15F62B0C68CD91FD6ABF8CE4C79FE357D42C4EE2A2`). Không tải/xoá/sửa model, runtime, `settings.json` hoặc `setup.json` thật; không dừng process có sẵn.
- Kết quả dùng runtime **b12532**. Runtime active thật đang là `b12556` nhưng thiếu `llama-server.exe`; không repair state thật. `b12546` cũng được thử từ bản copy nhưng không healthy (mục blocker bên dưới).
- “Cold” dưới đây là lần nạp đầu thành công trong process mới với `b12532`, **không purge OS file/CUDA cache** và sau các lần thử runtime khác; không phải cold-disk benchmark. “Warm” là process mới ngay sau lần cold, cùng fixture. N=1 mỗi loại.
- Không có game/OBS trong phép đo; không đo model hàng trăm GB, stall 10 phút hay gaming budget.

### Local 1.8B — health, RAM và Stop

Model `Hy-MT2-1.8B-UD-Q4_K_XL.gguf`, 1.169.028.064 byte; poll `llm.server.status` mục tiêu ~500 ms.

| Metric | Cold process, b12532 | Warm process, b12532 |
| --- | ---: | ---: |
| `llm.server.start` accepted round-trip | 37,269 ms | 39,336 ms |
| Spawn đầu tiên quan sát được | 233,984 ms | 247,953 ms |
| Start → `state=ready` | **59.653,449 ms (59,653 s)** | **2.224,786 ms (2,225 s)** |
| Status RT trong load: count / mean / p95 / max | 86 / 0,527 / 1,351 / 3,957 ms | 4 / 0,957 / 1,481 / 1,481 ms |
| WorkingSet llama-server sau ready-poll | 1.653.047.296 B (**1.576,5 MiB**) | 1.635.549.184 B (**1.559,8 MiB**) |
| PeakWorkingSet llama-server | 1.959.243.776 B (**1.868,5 MiB**) | 1.635.549.184 B (**1.559,8 MiB**) |
| `llm.server.stop` round-trip | 299,470 ms | 322,162 ms |
| Process con biến mất sau Stop | 189,365 ms | 156,669 ms |

- Cả hai lần đều trả accepted trước health, status đọc được trong load, `progressAvailable=true` và byte high-water không lùi. Tuy nhiên IO counter chỉ đạt **18.241.534 / 1.169.028.064 byte** khi cold ready và **512 byte** khi warm ready. Nó không phản ánh phần model nạp qua đường memory-mapped/cache; ready mới là tín hiệu 100%, không được diễn giải IO counter này là byte weights tuyệt đối.
- Cancel thật ở RPC: accepted 39,702 ms; process xuất hiện 286,763 ms; gửi Stop lúc vẫn `loading` ở **815,520 ms**; Stop trả `stopped` sau **139,632 ms**, process con thoát sau **179,343 ms**. Không cần force-kill; không có llama-server/Core/App sót lại sau smoke.

### Overhead poll khi ready (22 request trong ~10 s mỗi lượt)

| Metric | Cold | Warm |
| --- | ---: | ---: |
| Window / request count | 10,124 s / 22 | 10,164 s / 22 |
| Status RT mean / p95 / max | **0,814 / 3,580 / 4,592 ms** | **0,755 / 2,147 / 2,230 ms** |
| Request + response wire bytes/s | 175,137 + 496,765 = **671,902 B/s** | 173,064 + 489,086 = **662,150 B/s** |
| CPU toàn harness trong window | 0,000 CPU-s (dưới resolution của sample) | 0,296875 CPU-s = **2,921 % một core / 0,183 % 16 luồng** |
| CPU llama-server trong cùng window | 0,03125 CPU-s | 0,000 CPU-s |

CPU là của **toàn harness** (không tách được riêng handler status khỏi JIT/GC/background work), không phải overhead thuần của một request và không gồm App/WebView. Wire rate chỉ tính các dòng JSON-RPC status, không phải toàn bộ IPC khi pipeline chạy.

### OCR medium — RPC remount và inference

Fixture OCR có source/cache nhân bản; chạy qua `uv run --frozen`, venv sẵn có, `PYTHONDONTWRITEBYTECODE=1`. Ban đầu sidecar active `small/small`; `ocr.models.set(medium/medium)` hoàn tất **0,097 ms**. `ocr.models.list` ngay sau đó (mô phỏng lần Settings mount/sync lại trong cùng sidecar) trả **1,470 ms**, `active` và đúng hai `inUse` đều là medium.

- GPU: model det/rec medium đều load từ cache nhưng `ocr.spot` fail vì **`cudnn64_9.dll` error 126**; không cài hoặc sửa dependency trong Task 6.
- CPU (`device=cpu`, `enable_mkldnn=false`): `ocr.spot` thật **4.825 ms**, 2 spots trên fixture 960×240; `ocr.models.list` sau inference vẫn `medium/medium` (**3,386 ms**).
- Đây là bằng chứng RPC/model thật, **không phải** smoke nút Applying trong App hay Settings Razor remount.

### Blocker/chưa kiểm chứng của round này

1. `b12546`: lần đầu không ready sau 240 s; lần kiểm có samples vẫn `loading` sau 90 s tại 18.241.534 byte IO, WorkingSet 1.895.280.640 B (1.807,5 MiB), status vẫn phản hồi dưới 1 ms ở các sample cuối. Đã Stop/dọn process, **không chờ stall window 600 s** và không kết luận đây là stall timeout của code.
2. Runtime active thật `b12556` thiếu `llama-server.exe`; đường chạy với state thật vì thế chưa được smoke. Chỉ dùng bản sao `b12532` hợp lệ, không sửa active state.
3. Chưa kiểm chứng popup Home/floating menu, nút Hủy trên UI, Start Google/API không preload bằng App thật, Setup Applying và Settings Razor remount. Các hành vi này có automation trong full suite nhưng không được thay bằng tuyên bố E2E UI.
4. Không đo game + streaming, model hàng trăm GB, HTTP timeout thật hoặc stall 600 s thật; các trường hợp controlled fake nằm trong test suite, không lặp bằng real wait/download.

Raw JSON/CSV/stderr và hai harness tạm nằm trong fixture `%TEMP%` nêu trên; report đầy đủ ở `.superpowers/sdd/2026-11-21-settings-setup-reliability/task-6-report.md`.

---

## OBS overlay parity — annotate + Chromium/OBS Browser Source (2026-12-03)

### Phạm vi và commit đo

- Commit code/assets: `69b79b02ffba530bd6d74b651806da99ea364cdd` (`docs: mark OBS verification task complete`). Mẫu T017 chạy ở `780f85f`, trước commit docs-only `69b79b0`; production assets không đổi giữa hai commit này.
- Benchmark dùng `FrameAnnotator` thật, synthetic BGRA 1920×1080, 3 warm-up + 20 reps/N, build **Debug**. Browser dùng nguyên `ReTran.App/wwwroot/overlay-feed/overlay.js` và `overlay.css` tại commit đo.
- Không sửa production behavior, không tối ưu để làm số đẹp và không loại mẫu nào khỏi bảng. Máy dev không được cô lập khỏi tải nền; các số dưới đây không phải quiet-machine baseline.

### Annotate 63 box — tất cả mẫu T017/T018

Lệnh chạy từ repo root cho mỗi mẫu T018 (không `-c Release`, output xác nhận `Debug build`):

```powershell
dotnet run --project "Tools/Perf/annotbench/annotbench.csproj"
```

| Mẫu | avg (ms/khung) | p50 (ms) | min (ms) | So budget avg ≤40 ms |
| --- | ---: | ---: | ---: | --- |
| T017, đã báo trong `task-17-report.md` | 39.93 | 35.91 | 34.10 | PASS sát ngưỡng (+0.07 ms headroom) |
| T018 run 1 | 31.42 | 30.89 | 29.16 | PASS |
| T018 run 2 | 66.25 | 69.53 | 46.92 | **FAIL** |
| T018 run 3 | 54.29 | 58.22 | 36.82 | **FAIL** |
| T018 run 4 | 34.36 | 31.90 | 30.55 | PASS |
| T018 run 5 | 44.10 | 39.82 | 33.96 | **FAIL** |

- Năm mẫu T018 có avg trải **31.42–66.25 ms**; **3/5 vượt 40 ms**. Tính cả T017 thì **3/6 mẫu vượt**. Do đó **không xác nhận được gate annotate ổn định ≤40 ms**; mẫu T017 39.93 ms không được dùng như bằng chứng ổn định.
- Đây là kết quả đo biến động thật, không phải số đã chọn lọc hay làm tròn để pass. Cần một defect/investigation riêng nếu muốn tối ưu hoặc đổi production; mọi fix phải có tests/review và đo lại variance.
- Log T017: `%LOCALAPPDATA%\Temp\opencode\obs-overlay-parity-tests\annotbench.log`. Log T018: `%LOCALAPPDATA%\Temp\opencode\obs-overlay-parity-t018\annotbench-t018-run{1..5}.log`.

### A/B diagnosis — baseline `42fb3d7` so với feature (2026-12-03)

- Baseline `42fb3d7` chạy trong detached worktree riêng; feature chạy tại `7b9a4e5` (docs-only sau production `69b79b0`). Cả hai forced rebuild **Debug**, .NET SDK 10.0.404, 0 warnings/0 errors, output và TEMP/TMP riêng; không sửa user master checkout.
- Mười cặp A/B dùng cùng exact `dotnet run --project "Tools/Perf/annotbench/annotbench.csproj"`, pair lẻ baseline→feature và pair chẵn feature→baseline. Tất cả 20/20 run exit 0; không loại sample.

| Thống kê 63-box run averages | Baseline | Feature |
| --- | ---: | ---: |
| Mean | 36.357 ms | 33.054 ms |
| Median | 29.575 ms | 29.105 ms |
| Min–max | 27.70–67.07 ms | 27.67–50.54 ms |
| Runs avg >40 ms | 2/10 | 1/10 |

- Paired delta feature−baseline: mean **−3.303 ms**, median **+0.065 ms**; mỗi bên nhanh hơn **5/10 pairs**. Mean bị kéo bởi baseline outliers; paired distribution không cho thấy feature regression.
- CPU toàn máy trước/sau tương quan với avg63 ở **r=0.709** cho 20 runs (baseline 0.805, feature 0.569). Cả hai bên đều có outliers khi tải tăng; đây là quan sát tương quan, không phải attribution nhân quả cho một process.
- Hot-path chỉ thêm `if (snapshot.CornerTicks)` trước `DrawTicks`, default `true`; benchmark và phần drawing còn lại giống nhau. Probe 63-box cho JPEG **byte-identical** 281.931 byte, SHA-256 `9A7100E9ACB536F2F894A9FB3747344ACF8248AA37F59437F7CC7D2BC5FEBBE0` ở cả hai commits.
- Kết luận giới hạn: **không phát hiện regression lớn do feature và loại trừ stale build/input mismatch cho A/B này**. Evidence ủng hộ time-varying host contention/scheduling làm latency dao động; không loại trừ delta nhỏ dưới noise floor và không chứng minh budget trong mọi môi trường.
- Raw commands/logs/JSON: `%LOCALAPPDATA%\Temp\opencode\obs-overlay-parity-t018-diagnosis\evidence\` (`ab-runs.json`, `ab-summary.json`, `build-order.json`, `hash-comparison.json` và từng `ab-run-*.log`). Toàn bộ 20 mẫu avg/p50/min được giữ trong `task-18-report.md`.

### Bounded quiet-window verification (2026-12-03)

- Không kill, đổi priority hay thao tác lên unrelated workloads. Quiet admission được chốt trước khi chạy: 7 samples CPU 1 giây, yêu cầu **mean ≤35% và max ≤50%**. Window 16:39:02–16:39:10 (+07) có samples `26.04, 33.53, 30.70, 30.43, 28.75, 35.89, 45.98` ⇒ **mean 33.05%, max 45.98%, admitted**.
- Chạy current feature `7b9a4e5`, Debug, exact command ở trên; tối đa năm batch, dừng ngay khi có ba avg63 liên tiếp ≤40 ms. Mọi batch đều được giữ, kể cả batch fail đầu window.

| Batch | Start (+07) | avg63 (ms) | p50 (ms) | min (ms) | CPU trước→sau | Kết quả / chuỗi PASS |
| ---: | --- | ---: | ---: | ---: | --- | --- |
| 1 | 16:42:55.431 | **40.56** | 31.44 | 26.01 | 28.70→29.09% | **FAIL** / 0 |
| 2 | 16:43:12.293 | **27.42** | 27.43 | 26.69 | 28.69→42.68% | PASS / 1 |
| 3 | 16:43:30.015 | **28.95** | 28.35 | 26.42 | 21.82→17.69% | PASS / 2 |
| 4 | 16:43:48.741 | **27.88** | 27.79 | 26.51 | 20.41→35.14% | PASS / 3 |

- Cả 4/4 batch exit 0; batch 5 **không chạy** vì tiêu chí dừng đã đạt. Ba kết quả liên tiếp **27.42 / 28.95 / 27.88 ms** xác lập **VERIFIED cho bounded quiet window này**. Batch 1 40.56 ms vẫn là FAIL và không bị loại; các mẫu variance trước ở bảng trên cũng được giữ nguyên.
- Đây không phải tuyên bố budget pass dưới tải cao hoặc game + streaming. Phạm vi pass chỉ là ba batch liên tiếp trong window với admission và load observations đã ghi.
- Raw evidence: `%LOCALAPPDATA%\Temp\opencode\obs-overlay-parity-t018-quiet\evidence\` (`quiet-admission.json`, `quiet-batches.json`, `quiet-outcome.json`, `quiet-batch-{1..4}.{log,json}`, `quiet-console.log`). Runner: `%LOCALAPPDATA%\Temp\opencode\obs-overlay-parity-t018-quiet\invoke-quiet.ps1`.

### Chromium thật — computed style và renderer acceptance

- Browser: **Chrome/Chromium 156.0.8078.76**, headless, điều khiển bằng CDP với profile riêng trong TEMP. Chỉ `EventSource` được fake để phát payload xác định; DOM renderer, CSS, font-fit, resize/RAF đều là production assets thật. CSS và JS đều trả HTTP 200.
- Reference frame 1920×1080, viewport 1000×1000, box normalized `(0.5,0.5,0.5,0.5)`:

| Check | Kết quả đo |
| --- | --- |
| Box rect | **`(500,500,500,281.25)`** — đúng reference, trong ±1 px |
| Pill rect | `(504,504,496,273.25)`; actual inset trái/trên/phải/dưới = `4/4/0/4` px |
| Computed pill | `left=4px`, `top=4px`, `right=0px`, `bottom=4px`, `inset=4px 0px 4px 4px` |
| Alignment | `text-align:left`, `align-items:flex-start`, `justify-content:flex-start` |
| Default ticks / text | 4 tick; `Xin chào` |

- Resize cùng payload 1000×1000 → 800×600: box **`(400,300,400,225)`**, `messageCount` vẫn **1**. Viewport 16:9 1280×720: box **`(640,360,640,360)`**, vẫn `messageCount=1`.
- Resize về 640×640 với payload mới nhất frame 1280×720: box **`(160,230,320,180)`**, text `Mới nhất`, không còn text `Cũ`; `messageCount=3` đúng số payload đã phát.
- `cornerTicks=false` → **0 tick**; explicit `true` → **4 tick**; field vắng → **4 tick**. Pill rect, text và computed style giữ nguyên giữa ba payload.
- Mọi checkpoint đều `invalidStyles=[]`, rects hữu hạn; không có `NaN`/`Infinity` trong inline style. `consoleErrors=[]`, `pageErrors=[]`; tổng hợp `allPass=true`.
- Ảnh: `chromium-reference.png`, `chromium-latest-resize.png`, `chromium-ticks-off.png`, `chromium-ticks-default.png`. Raw JSON: `chromium-evidence.json`; tất cả nằm trong thư mục evidence T018 nêu trên. **Đây là Chromium evidence, không tự thân là OBS manual acceptance.**

Lệnh chạy (harness session-scoped ngoài repo):

```powershell
$evidence = Join-Path $env:LOCALAPPDATA "Temp\opencode\obs-overlay-parity-t018"
node "$evidence\browser-server.cjs" "$PWD\ReTran.App\wwwroot\overlay-feed" 49318
node "$evidence\chromium-acceptance.cjs"
```

### OBS proper — Browser Source + SSE thật + screenshot pixel checks

- OBS desktop **33.0.3**, `obs-browser` 2.27.6 / CEF 150.0.7871.287, WebSocket 5.7.6. Chạy từ bản sao **portable** trong `%LOCALAPPDATA%\Temp\opencode\obs-overlay-parity-t018\obs-portable`; profile `T018`, config và logs nằm dưới bản portable này, không dùng scene collection/settings OBS thật của user.
- Browser Source thật trỏ tới HTTP server phục vụ nguyên production assets. Khác harness Chromium, đường OBS dùng **SSE `/events` thật**, payload được thay bằng HTTP POST; không fake `EventSource`. Scene/input được tạo và resize qua OBS WebSocket; ảnh lấy bằng `GetSourceScreenshot` ở đúng kích thước source.
- `GetVersion`, `GetInputSettings`, kích thước video 1000×1000@30 và một SSE client đều được xác nhận. Request-level `requestPass=true`; resize không có payload mới giữ `payloadWrites=1`, `eventWrites=1`.

| OBS screenshot | Kết quả pixel/render thật |
| --- | --- |
| Reference 1000×1000 | 4 connected teal components, 176 px; extents `(500,500)…(999,780)` ⇒ box raster 500×281 px, khớp `(500,500,500,281.25)` ±1 px. Pill/text đều hiện |
| Resize 800×600, không payload mới | 4 components; extents `(400,300)…(799,524)` ⇒ 400×225 px; `payloadWrites/eventWrites` vẫn `1/1` |
| Latest payload + resize 640×640 | 4 components; extents `(160,230)…(479,409)` ⇒ 320×180 px; text `Mới nhất` |
| `cornerTicks=false` | **0 teal pixel / 0 component**; pill và text vẫn hiện |
| Explicit `true` và field vắng | Mỗi trường hợp **176 teal pixel / 4 components**, cùng extents `(160,230)…(479,409)` |

- Off/on có **0 pixel khác nhau ngoài bốn vùng tick 12×12**; pill/text không đổi. Ảnh explicit-on và missing-flag byte-identical (SHA-256 `F88B4F7E…B415`). Pixel analyzer trả `referencePass/resizePass/latestPass/offPass/onPass/missingPass/obsPixelPass=true`.
- Raw evidence: `obs-evidence.json`, `obs-pixel-evidence.json`, `obs-reference.png`, `obs-resize.png`, `obs-latest-resize.png`, `obs-ticks-{off,on,missing}.png` trong thư mục evidence T018.

Lệnh chính của acceptance OBS (sau khi copy installation vào TEMP và tạo profile/config portable):

```powershell
node "$evidence\obs-server.cjs" "$PWD\ReTran.App\wwwroot\overlay-feed" 49321
& "$evidence\obs-portable\bin\64bit\obs64.exe" --portable --multi --disable-updater `
  --disable-shutdown-check --disable-missing-files-check --profile T018 `
  --websocket_port 49320 --websocket_ipv4_only --websocket_debug
node "$evidence\obs-acceptance.cjs"
& "$evidence\analyze-obs-images.ps1"
```

### Giới hạn còn lại

1. Annotate là micro-benchmark synthetic với tải nền không kiểm soát, không phải đo app-driven game + streaming. Các mẫu variance vượt budget được giữ nguyên; A/B không ủng hộ regression lớn do feature nhưng không xóa những failures đó. Quiet-window VERIFIED chỉ áp cho ba batch liên tiếp trong window đã ghi (batch 1 vẫn 40.56 ms FAIL), không suy ra pass dưới tải cao, mọi quiet window khác hoặc game + streaming.
2. Chromium chạy headless với SSE fake; OBS proper chạy desktop với SSE thật nhưng screenshot nền đen, chưa composite lên game. Không stream/record và không đo CPU/RAM/VRAM trong task này.
3. Không chạy checklist OBS thủ công bằng thao tác UI, không kiểm chứng độ trễ tương tác trên stream/record. Những mục manual đó vẫn **chưa chạy**; evidence ở đây là Chromium tự động và **OBS proper tự động qua WebSocket + rendered screenshots**, không được mở rộng thành manual/game acceptance.
4. OBS/Chrome test processes và SSE server đã được đóng sau khi lấy evidence; không cài package mới và không thay đổi user OBS configuration.

## US2 Settings/Appearance — runtime smoke và focused perf (2026-12-09)

### Phạm vi và môi trường

- Code: BASE `1e9fd9f` + fix selection state của `SettingsPanel` được commit cùng evidence này. App chạy **MAUI Blazor Hybrid/WebView2 thật**, không phải Razor fixture hay browser-hosted copy.
- Host: Windows 11 build 26300, i5-13400F (16 logical CPUs). Verification chạy trong **Windows Sandbox** Windows 11 Enterprise build 26100, cấu hình 8 GB, cùng CPU ảo hóa; .NET runtime 10.0.15, Node 24.22.1, WebView2 `Edg/158.0.4370.61`.
- Binary/runtime/WebView2 được map **read-only**; chỉ thư mục evidence được map ghi. `settings.json`, `setup.json`, wallpaper assets, WebView profile và SQLite đều nằm trong profile `WDAGUtilityAccount` của sandbox. CDP loopback chỉ mở cho process này qua HKLM policy **trong sandbox** (WebView2 ≥150 bỏ env flag khi host elevated). Không đọc/ghi settings hay wallpaper của user thật.
- Không chạy game, capture hay streaming; Core chỉ `serve` idle, không Start pipeline, không local LLM. Off/no-wallpaper được đo trong một sandbox mới (`perf-off1`); ba wallpaper modes được đo trong sandbox trước đó (`perf4`). Vì khác process/sandbox, **không suy ra A/B RSS hay CPU tuyệt đối giữa hai môi trường này**.
- Runtime matrix trước đo đã kiểm chứng Off/Transparent/Frosted ± wallpaper, Light/Dark/System, mọi Appearance control, prepared blur, close→reopen/MainLayout reload, native expanded/chip clipping/hit-test/drag, save/import/delete rollback và process restart. Off strength 0↔100 được so với Main Window tạm ẩn để loại backdrop; hai native frame ổn định có cùng SHA-256.

### WebView + process workload thật

Mỗi mode có **6 giây workload**, toggle `WallpaperFade` qua Blazor `change` ở khoảng **16 commit/s** theo rAF thực đo. Sampler lấy App/Core/toàn bộ WebView children mỗi 250 ms; thời gian wall của sampler gồm setup/teardown là 8,761–11,387 s (23 samples/mode), dài hơn workload. CPU dưới đây là **% của một logical core**, không phải % toàn máy; `0,0000` là dưới độ phân giải của mẫu, không khẳng định CPU tuyệt đối bằng 0.

| Mode | Revision trước→sau | rAF p50 / p95 / p99 (ms) | Long tasks | App CPU | Core CPU | WebView CPU | RSS cuối App+Core+WebView (MiB) | Prepared/temp |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Off, no wallpaper (`perf-off1`) | 0→96 | 31,3 / **31,8** / 32,3 | 0 | 0,3567% | 0,0000% | 0,1783% | 664,98 | 0/0 |
| Off + wallpaper (`perf4`) | 611→708 | 31,3 / **31,8** / 32,2 | 0 | 1,0573% | 0,0000% | 0,0000% | 709,77 | 2/0 |
| Transparent + wallpaper (`perf4`) | 709→806 | 31,2 / **31,7** / 32,1 | 0 | 0,5489% | 0,0000% | 0,0000% | 698,57 | 2/0 |
| Frosted + wallpaper, blur 8 (`perf4`) | 807→903 | 31,3 / **31,8** / 32,1 | 0 | 1,4434% | 0,0000% | 0,0000% | 658,13 | 2/0 |

CDP `Performance.getMetrics` lấy sau forced GC; `HeapProfiler` sampling interval 16 KiB. Sampled allocation không phải tổng allocation toàn process.

| Mode | Sampled JS allocation (B) | Live JS heap delta sau GC (B) | Script (ms) | Recalc style (ms) | Layout (ms) |
| --- | ---: | ---: | ---: | ---: | ---: |
| Off, no wallpaper | 16.408 | 59.008 | 170,49 | 319,84 | 0 |
| Off + wallpaper | 17.304 | 21.236 | 189,54 | 373,90 | 0 |
| Transparent + wallpaper | 17.304 | 3.720 | 189,54 | 380,68 | 0 |
| Frosted + wallpaper | 16.536 | 564 | 177,35 | 361,04 | 0 |

Cả bốn mẫu đều `FailedSamples=0`; không có uncaught `Runtime.exceptionThrown`. Các số này chỉ mô tả workload/commit burst trong sandbox, **không phải p95 gate 15 fps trên game và không phải memory-delta gate ≤64 MiB**.

### Native cache/renderer fixture — allocation và cache behavior

Harness tạm ngoài repo gọi production `WallpaperRenderCache` với in-memory prepared PNG 1920×1080 (19.556 B), `NullLogger`, Debug/.NET 10.0.15. Đây là **renderer fixture**, không phải native-window/game measurement. `DrawImage` dùng lại một frame surface; mỗi lease được dispose ngay sau draw.

| Phép đo | N | OpenRead | p50 / p95 / avg (ms) | Allocation | Ghi chú |
| --- | ---: | ---: | ---: | ---: | --- |
| Panel 320×494 ready-hit + draw | 1.000 | **0** | 0,9761 / **1,6062** / 1,0697 | 989,2 KiB total (~1.013 B/iter) | Không reopen/decode/blur mỗi frame; RSS +5,08 MiB do GC/process noise |
| Off/no wallpaper | 1.000 | **0** | 0,0003 / **0,0014** / 0,0015 | 894,5 KiB total (~916 B/iter) | Không asset/cache open; RSS +0,01 MiB |
| Panel replacements theo revision | 24 | 24 | 55,804 / **63,445** / 56,668 | 14,63 MiB total | Max 63,528 ms; revision/size mới mới prepare |
| 1920×1080 ready-hit + draw | 100 | **0** | 17,2083 / **34,7582** / 19,8290 | 102,6 KiB total | Không reopen/prepare trong 100 draws |
| 1920×1080 replacements | 8 | 8 | 473,385 / **716,074** / 505,892 | 63,334 MiB total | Max 716,074 ms; không phải final 1080p acceptance |

Tổng fixture có 37 `OpenRead`; Off và Transparent đều request blur **0**. Sau forced GC: managed 176,5 KiB, RSS 39,83 MiB. Prepared files trong real app được giữ tối đa **2/asset**, `tmp=0` sau mọi mẫu hợp lệ. Không có per-frame full-image blur trong ready-hit loop; replacements vẫn trả chi phí decode/spatial prepare rõ ràng như bảng trên.

### Lệnh đo chính (session-scoped)

```powershell
# Real MAUI/WebView/native trong disposable Windows Sandbox.
WindowsSandbox.exe "$env:LOCALAPPDATA\Temp\opencode\retran-task10-runtime3\Task10.wsb"
# bootstrap trong sandbox: ReTran.App.exe + HKLM CDP policy chỉ cho ReTran.App.exe
# request.json = {"id":"perf4","action":"perf"}
C:\node\node.exe C:\Task10\runner.mjs
powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\Task10\sample-processes.ps1 `
  -Label perf4-frosted-wall -DurationMs 6500

# Off/no-wallpaper trong sandbox mới.
WindowsSandbox.exe "$env:LOCALAPPDATA\Temp\opencode\retran-task10-runtime4\Task10.wsb"
# request.json = {"id":"perf-off1","action":"perf-off"}
C:\node\node.exe C:\Task10\runner.mjs

# Native cache fixture; project tạm ngoài repo, dependency closure từ App Debug output.
dotnet "$env:LOCALAPPDATA\Temp\opencode\retran-task10-nativebench\bin\Debug\net10.0-windows10.0.19041.0\NativeBench.dll" `
  "$env:LOCALAPPDATA\Temp\opencode\retran-task10-runtime\Task10\wallpaper-1920.png" `
  "$env:LOCALAPPDATA\Temp\opencode\retran-task10-nativebench\nativebench.json"
```

Raw evidence: `%LOCALAPPDATA%\Temp\opencode\retran-task10-runtime{2,3,4}\Evidence\` (runtime matrix, `perf-mode-*.json`, `perf-sample-*.json`, native screenshots) và `%LOCALAPPDATA%\Temp\opencode\retran-task10-nativebench\nativebench.json`.

### Failed samples và giới hạn

1. `perf1` là pilot hợp lệ ở ~8 commit/s nhưng summary của sampler bỏ nhóm một phần tử do scalar `.Count`; raw per-process rows vẫn đầy đủ. Script đã sửa và các mẫu chính ở trên dùng summary mới ở ~16 commit/s.
2. `perf2` và `perf3`: Off/no-wallpaper hoàn tất, nhưng Off+wallpaper **không tạo được sample** vì picker giữ cùng file và không phát `change` khi upload lặp. `perf4` sau khi reset input value đã đo được cả ba wallpaper modes. Riêng `perf4-off-nowall` có **sampler timeout**; không được tính là pass. `perf-off1` trong sandbox mới là mẫu Off/no-wallpaper hợp lệ duy nhất dùng ở bảng chính.
3. Native fixture có hai failed setup attempts trước số đo: thiếu reference GDI+/.NET 10 và thiếu `Microsoft.WindowsAppRuntime.dll`; không có số đo nào được lấy từ hai lần đó. Kết quả trên là lần chạy sau khi copy đủ dependency closure. Các sandbox đầu không mở được CDP vì elevated-host policy và các phiên hết hạn khoảng một giờ cũng được giữ trong task report, không tính là app performance failures.
4. Không có game + streaming, không capture/OCR workload, không OBS/session parity và không quiet-window admission. Blur **8 vẫn là candidate**; số liệu focused này không kết luận final blur acceptance, ngưỡng T016, tổng RAM <500 MB hay ngân sách toàn hệ thống.

## US3 Settings/Appearance — T016 cross-surface/runtime và blur ladder (2026-12-11)

### Phạm vi và môi trường

- Code production tại `7006c8537eede7d4e77a564fe6014ff5cd80556d`; phần chưa commit chỉ gồm test/perf harness và tài liệu. Không có production edit sau HEAD này.
- Fixture 1920×1080, 60 boxes, revision golden 42 dùng production Core `FrameAnnotator`, native `Win32OverlayHost` và overlay browser renderer. Fixture peer không chạy capture/OCR/translation thật và không tạo game/scene backdrop blur.
- Runtime chạy trong disposable Windows Sandbox Windows 11 Enterprise 26100, 8 GB, 16 logical CPUs, .NET runtime 10.0.16, WebView2 159.0.4402.55, OBS 33.0.3 + obs-websocket 5.7.6. Networking của sandbox bị disable; App, Core fixture, native overlay và OBS Browser Source đều là process thật.
- Đây là **quiet sandbox fixture**, không phải game + streaming, không composite lên game và không đo tổng RAM/VRAM của hệ thống hoặc OCR sidecar.

### Cross-surface và runtime correctness

Bản `cross-surface.json` ban đầu có `allPassed=true` cho cả bốn modes, nhưng review xác định oracle chỉ kiểm bốn góc, revision/count/JPEG size nên không đủ chứng minh full-mask/pixel parity. Không dùng kết quả cũ để chốt; oracle đầy đủ và kết quả mới nằm ở fix round phía dưới. Browser/OBS không được suy từ golden GDI+.

`result-correctness4.json` có `ok=true`, **20/20 checks pass** cho legacy payload → Off, empty frame clear, exact immutable session bytes, SSE whitelist, replace/remove giữ session, late OBS reload, next Start dùng revision mới, square 1080×1080 và missing/corrupt fallback. Hai native checks trong bản này là false-positive vì `PrintWindow(0)` trả cùng opaque bitmap cho legacy/Frosted; chúng không còn được tính là native parity/alpha evidence.

Các failed samples trước đó được giữ và phân loại như sau:

1. `correctness` ban đầu không Start được vì `appearancebench` có transitive Windows App SDK auto-bootstrap chạy trước managed `Main` trong sandbox. `diagnose15` ghi process sống nhưng không vào `RunFixtureCoreAsync`, không trace, không response và có Bootstrap modules. `diagnose17` sau khi tắt bootstrap cho toàn ProjectReference chain có đúng DLL hash, không Bootstrap modules, managed trace đầy đủ và `core.ping=pong`. Đây là lỗi harness, không phải production JSON-RPC.
2. `correctness2` fail missing-source vì harness tái dùng revision 5 của square session; Core evidence đúng `hasWallpaper=true` từ immutable copy còn retained. `correctness3` tạo revision mới trước khi xóa source và missing/corrupt đều pass. Assertion fallback không đổi.
3. `correctness2` và `correctness3` chụp OBS ngay sau remove/recreate Browser Source nên ảnh đen. `correctness4` giữ ảnh immediate đen nhưng ảnh settled có wallpaper (`nonBlackSamples=2295`, `coloredSamples=658`) và pass. `reloadSource()` không chờ page render; đây là race của harness, không phải mất session copy.

### Renderer fixture với matched legacy warm baseline

Mỗi số Core dưới đây tổng hợp ba batch liên tiếp; cột native cũ là **450 off-screen `DrawFrame` calls/mode**, không phải real layered-window worker/presentation. Memory delta là `max(0, currentWarm - matchedLegacyWarm)` sau forced GC **trong cùng process**, chỉ là microbenchmark và không chứng minh actual App+Core steady retained memory.

| Mode | Core avg (ms) | Core p95 (ms) | Off-screen DrawFrame p95 (ms) | Appearance CPU delta (logical core @10 fps) | Working-set delta (bytes) | Kết quả microbenchmark |
| --- | ---: | ---: | ---: | ---: | ---: | --- |
| Off/no-wallpaper, blur 0 | 14,9759 | 19,3855 | **11,1054** | -0,0608 | 208.896 | PASS |
| Off+wallpaper, blur 8 | 21,9879 | 28,7725 | **23,8662** | 0,1561 | 26.267.648 | PASS |
| Transparent+wallpaper, blur 8 | 20,2810 | 25,0243 | **24,3187** | 0,1249 | 26.058.752 | PASS |
| Frosted+wallpaper, blur 8 | 20,9628 | 25,6957 | **22,5974** | 0,0969 | 26.349.568 | PASS |

Cache có byte bound rõ: tối đa hai App content surfaces 16.588.800 bytes, hai Core surfaces 7.372.800 bytes, Core source RGBA 8.294.400 bytes, tối đa hai prepared variants/asset và current+previous session copies. Session PNG limit 67.108.864 bytes. Các delta âm trong CPU/runtime sampling được giữ nguyên như noise, không diễn giải thành mức tiết kiệm do feature.

### Initial runtime screenshot-proxy ladder — failed samples được giữ nguyên

Ban đầu harness dùng p95 của **100 requests `GetSourceScreenshot` 1920×1080** ở nhịp mục tiêu 10 fps làm proxy cho OBS renderer. Số này gồm Browser Source render, PNG encode và WebSocket transport; nó **không phải pure JavaScript draw time**. Core có ba batch liên tiếp/mode, WebView có 384 rAF samples/mode ở mục tiêu 15 fps.

| Blur | Core avg range (ms) | WebView rAF p95 range (ms) | Full PNG p95: Off no wall / Off+wall / Transparent / Frosted (ms) | CPU delta max | App+Core RSS endpoint delta (bytes) | Proxy kết luận |
| ---: | ---: | ---: | --- | ---: | --- | --- |
| 8 | 15,4342–26,7108 | 31,6–31,7 | 98,3392 / **104,2396** / **130,3676** / **108,4786** | 0,2397 | 0 / 27.889.664 / 33.386.496 / 49.278.976 | **FAIL proxy** |
| 4 | 15,6575–24,0970 | 31,6–31,7 | 93,9896 / **100,3891** / 97,9104 / **106,7263** | 0,2199 | 0 / -18.489.344 / -28.237.824 / -51.126.272 | **FAIL proxy** |
| 2 | 21,1554–31,9302 | 31,7 | **109,2027** / **112,8634** / **103,0892** / **123,9833** | 0,3861 | 0 / **74.788.864** / 53.063.680 / 49.856.512 | **FAIL proxy + RSS endpoint** |

- Các runtime CPU deltas đều ≤0,5 logical core; Core và WebView đều nằm trong ngưỡng. OBS decoded+GPU estimate là 24.883.200 bytes/mode, dưới 64 MiB.
- Runtime RSS là chênh lệch endpoint của các mode chạy tuần tự, không phải matched warm baseline. Giá trị âm ở blur 4 là process/GC noise và không chứng minh memory saving.
- Off/no-wallpaper cũng fail full-PNG proxy ở loạt blur 2 dù blur không được sử dụng. Đây là tín hiệu background/transport variance, không phải bằng chứng riêng blur làm chậm renderer.
- Không có background game/streaming load admission. Không xóa hoặc chọn lại các batch `perf1`, `perf-blur4`, `perf-blur2`; chúng là failed screenshot-proxy samples, không còn được gọi là direct-renderer measurements.

### Root cause của screenshot-proxy: PNG encode/scale; script+layout vẫn dưới 100 ms

User chọn điều tra đường OBS mà **không đổi ngưỡng 100 ms**. Harness mở CEF CDP loopback trong disposable sandbox, đo Browser Source khi không có screenshot load và bọc native `EventSource.onmessage` bằng test-only injected probe. `scriptMs` gồm JSON/payload + DOM render; `script+layoutMs` thêm forced style/layout. Probe không sửa production file và không bao toàn bộ GPU paint/raster.

`obs-latency-obs-latency2.json` có 105 render samples/mode, không probe error và không long task >50 ms:

| Mode | Script p95 (ms) | Script+layout p95 / max (ms) | Full PNG p95 (ms) | PNG 960×540 p95 (ms) | JPEG full p95 (ms) |
| --- | ---: | ---: | ---: | ---: | ---: |
| Off/no-wallpaper | 17,70 | **20,20 / 25,20** | 100,3976 | 38,1128 | 41,9723 |
| Frosted, blur 8 | 23,00 | **29,10 / 34,30** | 139,5804 | 44,0616 | 51,6531 |

`obs-latency1` bổ sung đối chứng: full PNG p95 115,1065/116,8948 ms, PNG half 34,7030/34,8179 ms, JPEG full 42,3322/46,4209 ms; `JSON.parse` p95 khoảng 1 ms. `SaveSourceScreenshot` p95 140,6715/162,7954 ms, chậm hơn Get vì còn file I/O. Trong cửa sổ 10 giây không screenshot, `TaskDuration` là 2,6217 s Off và 3,3004 s Frosted (~26/33 ms mỗi frame). Vì vậy failed proxy bị chi phối bởi **full-size PNG encode/scale**. Kết luận được giới hạn ở steady-state script+layout và WebSocket/base64 parse; probe **không đo GPU paint/raster và không bao async wallpaper decode/onload render**, nên không phải end-to-end Browser Source acceptance.

### Corrected steady-state script+layout acceptance — blur 8 (không phải end-to-end OBS)

Ngưỡng **100 ms không đổi**. Phép đo được sửa từ screenshot-transport proxy sang Browser Source `script+layout p95`, yêu cầu ít nhất 100 samples và không probe error. Full-PNG latency vẫn được đo 20 mẫu/mode và giữ trong JSON như transport diagnostic; nó không bị xóa hoặc ghi thành pass.

`result-perf-render8c.json` có `ok=true`, mỗi mode có **125 OBS render samples**, ba Core batches liên tiếp và 384 WebView rAF samples:

| Mode | Core avg của 3 batches (ms) | OBS script+layout p95 (ms) | Full-PNG diagnostic p95 (ms) | WebView rAF p95 (ms) | App+Core CPU delta |
| --- | --- | ---: | ---: | ---: | ---: |
| Off/no-wallpaper | 16,5496 / 19,4487 / 27,5502 | **25,70 PASS** | 95,8358 | 31,70 PASS | 0 |
| Off+wallpaper | 26,3177 / 23,8550 / 22,8387 | **22,30 PASS** | 107,5853 | 31,70 PASS | 0,0824 PASS |
| Transparent+wallpaper | 23,9598 / 23,5120 / 23,3389 | **21,90 PASS** | 103,1680 | 31,70 PASS | 0,0610 PASS |
| Frosted+wallpaper | 24,6895 / 23,0053 / 24,4073 | **21,70 PASS** | 105,6367 | 31,70 PASS | 0,0648 PASS |

- OBS decoded+GPU estimate vẫn 24.883.200 bytes/mode, dưới 64 MiB. Matched legacy warm delta trong bảng renderer chỉ là microbenchmark; actual App+Core memory acceptance phải đọc fix round phía dưới, không được suy ra từ con số này.
- Sequential RSS endpoint của `perf-render8c` là 0 / 53.661.696 / 30.093.312 / -6.094.848 bytes. Riêng Off+wallpaper từng có các endpoint -18.489.344 / 27.889.664 / 74.788.864 / 80.166.912 bytes qua các run, trong khi matched warm delta ổn định 26.267.648 bytes. Biên độ endpoint lớn hơn gate và không tương quan mode, nên nó chỉ là diagnostic; raw vẫn nằm trong `performance-perf-render8c-summary.json`.
- `perf-render8` giữ một failed RSS-endpoint proxy (80.166.912 bytes) dù direct-renderer checks đều pass. `perf-render8b` bị upload timeout và CEF cleanup giữ Node tới timeout; upload probe sau đó thành công, cleanup đã sửa, và `perf-render8c` là run đầy đủ hợp lệ. Không tính run bị interrupt là pass.

**Quyết định trước review (đã thu hồi):** bản ban đầu từng ghi blur 8 px vượt toàn bộ gates. Independent review bác native correctness/performance và memory evidence nên kết luận đó không còn hiệu lực. Blur 8 vẫn là candidate; đọc fix round phía dưới. Các failed 4/2 screenshot-proxy samples vẫn được giữ. Đây vẫn là quiet fixture, **không phải game + streaming pass**, không bao GPU paint/raster end-to-end và không thay đổi open item tổng RAM OCR sidecar.

Raw evidence: `%LOCALAPPDATA%\Temp\opencode\appearance-task16\cross-surface.json`, `renderer-*.json`, `runtime\result-correctness{2,3,4}.json`, `runtime\result-perf1.json`, `runtime\result-perf-blur4.json`, `runtime\result-perf-blur2.json`, `runtime\result-perf-render8{,b,c}.json`, `runtime\obs-latency-obs-latency{1,2}.json`, `runtime\performance-*`, `runtime\core\core-session-*.json` và toàn bộ OBS/native PNG cùng thư mục. Các file `response-diagnose*.log*` giữ cả những probe bị timeout/lỗi thu evidence; chúng không được tính là application performance failures.

### T016 fix round 1 (2026-12-12): native oracle thật và memory gate chưa đạt

#### Root causes đã xác định

1. **Bốn native-parity failures ban đầu là capture-oracle failure, không phải bằng chứng production render failure.** `result-native-parity1.json`…`4.json` đều `ok=false`, response exit 1. Cả legacy và mọi Frosted attempt có cùng SHA-256 `64940725289855ADA26C0ABB36C770BD90E6D0D9039F08FFBAEAC57EBB8DF20F`, `Alpha00=255`, `NonTransparentSamples=4940`, `ColoredSamples=0`; active revision lần lượt 2/2/2/6. Nguyên nhân là `PrintWindow(0)` trên layered window trả opaque bitmap không dùng được cho style hay alpha.
2. Đổi tối thiểu sang `PW_RENDERFULLCONTENT` (`PrintWindow` flags 2) làm style oracle hoạt động trên cùng production App/native surface: `native-parity5` `ok=true`, response exit 0; legacy SHA-256 `ADE79CEF…B06`, Frosted `DADD7476…FE8`, Frosted `ColoredSamples=320`. `native-parity6` lặp lại trên production HEAD sạch cũng `ok=true`, exit 0; legacy `0B9997F3…660D`, Frosted `9481C449…A46A`, `ColoredSamples=466`, `AlphaChannelUsable=false`. Alpha vẫn 255 nên các batch này **chỉ chứng minh style**, không chứng minh alpha ngoài pill.
3. Các lỗi tiếp theo là harness/oracle, được giữ riêng khỏi production:
   - `native-window-frosted8-1`: không có JSON; `native-window-frosted8-2`: Sandbox còn binary cũ không có action; không có số đo hợp lệ.
   - `native-window-frosted8-3`: overlay nằm sau backdrop; style/legacy/empty cùng hash, worker p95 20,1955 ms, không pass.
   - `native-window-frosted8-4`…`7`: composite còn App/native surface khác xen vào, `missingChanges=53058`, `outsideChanges=0`; p95 lần lượt 20,5211 / 22,8850 / 18,6597 / 18,0333 ms. Không dùng các batch này làm alpha evidence.
   - `native-window-frosted8-8`: native-only JSON đạt alpha/style/p95 30,7091 ms nhưng bootstrap trả `exitCode=null`; lỗi response bookkeeping, được sửa trước ladder2 và không tính là response pass hoàn chỉnh.
   - Toàn bộ `native-window-ladder…` đợt 1 bị readiness race: capture trước async wallpaper load. `native-window-ladder8-off-wall`, `native-window-ladder4-off-wall`, `native-window-ladder2-off-wall` có `styleLegacyDifferentPixels=0`, `allPassed=false`; p95 lần lượt 18,1849 / 19,2177 / 18,2632 ms. Các mode khác trong cùng ladder cũng không dùng làm final evidence vì oracle thiếu readiness wait.

#### Real layered-window alpha/style/worker oracle

Oracle mới chạy production `Win32OverlayHost` trong **native-only Sandbox**, không khởi động App, OBS hoặc WebView. `ReTranMenu` làm nền đen/trắng ngay dưới `ReTranOverlay`; chỉ đọc BGRA trong đúng bounds của overlay và không lưu ảnh. Union các pixel đổi giữa empty/style trên hai nền được so với toàn bộ expected alpha mask. `outsideChanges=0` và `missingChanges=0` là bắt buộc. Sau khi chờ đúng `_wallpaperCache.IsReady`, mỗi batch cũng đo 150 lần `host.Draw` → worker drain ngay sau `UpdateLayeredWindow`, target 15 fps.

`native-window-ladder2-*`: **12/12 batches đạt alpha/style/native worker p95**, với response exit 0. Off/no-wallpaper giữ legacy (`styleLegacyDifferentPixels=0`); Off+wallpaper đổi 211.606 pixels so với legacy; Transparent/Frosted đổi 438.297 pixels. Mỗi batch đều có full outside-pill alpha mask sạch.

| Blur | Off/no-wallpaper p95 (ms) | Off+wallpaper p95 (ms) | Transparent p95 (ms) | Frosted p95 (ms) |
| ---: | ---: | ---: | ---: | ---: |
| 8 | 10,8700 | 18,3615 | 18,0014 | 21,6727 |
| 4 | 11,2173 | 28,0651 | 17,4930 | 25,7613 |
| 2 | 10,4246 | 18,1938 | 18,7130 | 17,7230 |

Đây là real layered worker/presentation evidence, thay cho kết luận native p95 từ off-screen `DrawFrame`. Các hashes style theo blur cũng khác nhau; không suy blur ladder từ cùng một bitmap.

#### Cross-surface oracle và retention

- `AppearanceCrossSurfaceGateTests` RED vì các oracle chưa tồn tại, sau đó GREEN: `allPassed` giờ phụ thuộc full alpha mask so với legacy, exact Core↔native 1280×720 pixel comparison, geometry/font-fit/tick equality và style-specific output; Off/no-wallpaper phải exact legacy pixels, các wallpaper modes phải khác legacy. Không còn pass từ corners hoặc JPEG/file size.
- `AppearanceRetentionSmokeTests` RED vì smoke chưa tồn tại, sau đó GREEN. Real `AppWallpaperStore` + `OverlayState` + `OverlayFeedServer` chạy A→B→C với replace/remove và raw stalled HTTP response: late A bytes giữ exact sau replace/remove, chỉ B/C còn readable sau eviction, A vẫn tồn tại khi start+scene leases đã release nhưng OBS còn lease, physical copies **3→2** sau đóng OBS socket. Các unit tests được cite đúng phạm vi: `SessionCopies_RetainOnlyCurrentAndPrevious_AndRejectEvictedReads`, `SessionCopyEviction_DefersDeleteUntilSceneSessionAndObsReferencesFinish`, `Wallpaper_CompletedResponse_ReleasesStreamForDeferredDelete` và `Wallpaper_StalledResponse_ReleasesRetiredCopyWithoutBlockingPublisherOrCleanup`; smoke mới nối chúng thành một integration sequence thay vì chỉ gọi store riêng lẻ.

#### Memory instrumentation và gate chưa đạt

- Off/no-wallpaper không còn dùng hằng claims: harness đếm thật `sessionCopiesCreated=0` và `wallpaperCacheRequests=0` tại filesystem/cache-call boundaries, `assetAndCacheWorkPassed=true`. Renderer có ba matched legacy/current windows sau GC trong cùng process, nhưng vẫn đánh dấu `actualAppCoreRetainedMemoryProven=false` và `noSteadyGrowthProven=false`.
- `appcore-memory-fix1` đo ba matched actual App+Core windows/mode ở 10 fps. Raw RSS chỉ là diagnostic; process private deltas (bytes) như sau:

| Mode | Window 1 | Window 2 | Window 3 | Matched private gate |
| --- | ---: | ---: | ---: | --- |
| Off/no-wallpaper | 2.932.736 | 12.771.328 | -7.393.280 | ≤64 MiB, nhưng post-GC unproven |
| Off+wallpaper | **113.008.640** | 27.516.928 | **65.363.968** | **FAIL: 2/3 windows >64 MiB** |
| Transparent | 25.755.648 | 48.578.560 | 54.095.872 | ≤64 MiB, nhưng post-GC unproven |
| Frosted | 43.343.872 | 2.195.456 | 52.326.400 | ≤64 MiB, nhưng post-GC unproven |

Không có full-GC/steady-retained proof trong actual App process nên mọi post-GC acceptance vẫn `unproven`; riêng Off+wallpaper còn có matched private delta vượt ngưỡng. **Không chốt blur 8 px vượt toàn bộ gates và không đánh dấu T016 hoàn thành.** Native ladder không bù được memory failure.

OBS giữ ngưỡng **100 ms** và kết quả steady-state script+layout trước đó. Không mở rộng thành end-to-end OBS gate: **GPU paint/raster và async wallpaper decode/onload render vẫn nằm ngoài probe**. Không có game + streaming, total-system-memory/VRAM, real OCR sidecar hoặc total App+Core+OBS memory acceptance claim.

Raw fix-round JSON/text evidence nằm trong `%LOCALAPPDATA%\Temp\opencode\appearance-task16\runtime`: `result-native-parity{1,2,3,4,5,6}.json`, `native-window-*.json`, `response-native-window-*.json`, `appcore-memory-appcore-memory-fix1.json` và `perf-sample-appcore-memory-fix1-*.json`; cùng `%LOCALAPPDATA%\Temp\opencode\appearance-task16-fix1\cross-surface.json`, `retention-smoke.json` và `renderer-off-nowall-blur0.json`.

### T016 memory follow-up (2026-12-12): post-GC oracle hợp lệ, blur 8 đạt

Phần này **thay thế trạng thái BLOCKED ở fix round đầu** nhưng không xóa `appcore-memory-fix1` hay các batch lỗi sau đó. Hai mẫu Off+wallpaper >64 MiB trong `appcore-memory-fix1` không còn được diễn giải là production regression: oracle cũ đo cả import/normalize/decode và GC settling, đồng thời có predicate baseline sai.

#### Accounting và harness root causes

- Raw `appcore-memory-fix1` xác nhận `currentPrivateStart - baselinePrivateEnd` của Off+wallpaper là **89.067.520 / 4.558.848 / 40.890.368 bytes**, và growth trong chính current windows là **23.941.120 / 22.958.080 / 24.473.600 bytes**. Như vậy delta 113.008.640 và 65.363.968 bytes bao gồm import/normalize/decode và GC settling, không chỉ steady Appearance cache/retained memory. Không xóa hoặc hạ các con số này thành “noise”.
- `gc8-1` fail `EBUSY` vì probe đọc command bằng `FileShare.Read`; probe đã đổi sang `FileShare.ReadWrite|Delete`.
- `gc8-2` chứng minh Off/no-wallpaper post-GC pass rồi dừng ở Off+wallpaper. Các batch `gc8-3`…`gc8-6` là debug timeouts, không phải production memory failures: predicate dùng `mode=off-wall` cho cả **baseline Off/no-wallpaper**, nên chờ `wallpaperUrl` không bao giờ tồn tại. `effectiveMode = side === 'baseline' ? 'off-nowall' : mode` sửa đúng boundary. Upload cũng chờ busy/disabled kết thúc và appearance settings ổn định năm lần đọc, thay vì assetId+delay.

#### Cơ chế post-GC thật, compiled out ở default/Release

`AppearanceMemoryProbe` chỉ được compile khi `RetranAppearanceMemoryProbe=true`, trong output probe riêng. Nó phản hồi command `collect` bằng full `GC.Collect` + `WaitForPendingFinalizers` + `GC.Collect`, rồi ghi managed retained, `PrivateBytes64`, `WorkingSet64`, allocated bytes và generation counts của chính App/Core process. Không có hot-path logging. Core fixture dùng cùng probe trong assembly test-only. Default App unit test xác nhận type vắng mặt; Release reflection sau solution build trả `probeType=null`, `probeSample=null`.

Mỗi window chờ effective SSE revision, rồi lấy các cặp mẫu cho tới khi **hai post-GC managed totals liên tiếp chênh ≤1 MiB**, có một SSE frame mới giữa hai lần đo. Chỉ khi cả start và end đều stable mới đặt `postGcRetainedMemoryProven=true`. Private/WorkingSet được đọc ngay sau cùng full-GC point nên unmanaged cache cũng nằm trong số đo; acceptance không dựa vào process-private delta một chiều. Ba matched baseline/current windows/mode vẫn bắt buộc và ngưỡng **64 MiB không đổi**.

#### Blur 8 — `appcore-memory-gc8-8`, response exit 0

| Mode | Window | Managed delta (bytes) | Post-GC private delta (bytes) | Proven/stable |
| --- | ---: | ---: | ---: | --- |
| Off/no-wallpaper | 1 | 8.771.440 | 2.818.048 | yes |
| Off/no-wallpaper | 2 | -1.392 | -282.624 | yes |
| Off/no-wallpaper | 3 | 142.928 | -458.752 | yes |
| Off+wallpaper | 1 | 10.238.816 | 23.285.760 | yes |
| Off+wallpaper | 2 | -82.584 | 10.665.984 | yes |
| Off+wallpaper | 3 | -40.960 | 6.578.176 | yes |
| Transparent | 1 | -341.504 | 1.961.984 | yes |
| Transparent | 2 | -46.304 | 5.537.792 | yes |
| Transparent | 3 | -442.960 | -2.830.336 | yes |
| Frosted | 1 | 2.098.040 | 6.492.160 | yes |
| Frosted | 2 | -2.477.120 | 2.707.456 | yes |
| Frosted | 3 | 1.906.232 | 12.660.736 | yes |

Cả bốn mode đều `memoryGateStatus=pass`, mọi start/end `stable=true`, mọi post-GC private delta đều dưới 64 MiB. `gc8-7-offwall` là focused GREEN trước đó với private deltas 38.825.984 / -7.716.864 / 4.313.088 bytes. Vì blur 8 đạt, **không chạy hạ 4/2 theo ladder rule**. Native ladder 8→4→2 trước đó vẫn giữ nguyên.

`gc8-8` không phải long-run leak proof hay game + streaming admission. Số đo có thể chứa overhead của probe được opt-in, không chứng minh mọi unmanaged allocation ngoài process hoặc total system RAM/VRAM. OBS vẫn chỉ có steady-state script+layout với GPU paint/raster và async wallpaper decode/onload exclusions. Raw original `appcore-memory-fix1`, debug batches `gc8-1`…`gc8-6`, focused `gc8-7` và full `gc8-8` đều được giữ trong `%LOCALAPPDATA%\Temp\opencode\appearance-task16\runtime`.

### T016 fix round 2 (2026-12-12): native gate đúng fixture 1920×1080

Các p95 10,8700–21,6727 ms ở 1280×720 từ fix round trước **không còn được dùng làm SC-008 acceptance**; chúng chỉ là diagnostic history. `NativeBenchmarkViewport` giờ trỏ trực tiếp `FrameWidth/FrameHeight = 1920×1080`. Regression `NativeWindowBenchmark_UsesSc008Required1920x1080Fixture` ban đầu fail `CS0117` vì chưa có contract này, sau đó pass. Regression `NativeCaptureTiles_Cover1080pWhenDesktopIs1536x864` được thêm khi batch 1080p đầu cho thấy capture vượt display.

Batch `native-window-1080p8-*` đầu là **capture-oracle failure**, không phải production alpha failure: cả bốn có `outsideChanges=0`, `missingChanges=200337`, style đúng và p95 16,7187 / 30,8148 / 36,4434 / 35,7005 ms. Missing samples có x>1520 và các hàng y≥864 ngoài display. Bốn response exit 2 được giữ; metrics cũng được lưu trong `native-window-1080p8-offscreen-failures.json`, ghi rõ đây là preservation summary chứ không phải raw file gốc sau khi tiled evidence thay tên output.

Oracle không bỏ pixel hoặc nới full-mask assertion: cả overlay và backdrop được di chuyển qua bốn tile 960×540, `DwmFlush` giữa các tile, ghép đủ BGRA 1920×1080 rồi mới so `outsideChanges=0` và `missingChanges=0`. Worker timing vẫn 150 samples/mode ở 15 fps và không chạy trong capture path. `native-window-1080p8-tiled2-*` có response exit 0 cho cả bốn modes; desktop metadata lúc đo là 1520×823 nên tiling vẫn bắt buộc.

| Mode | Viewport / samples | Outside / missing | Style delta vs legacy (pixels) | Worker+`UpdateLayeredWindow` p95 (ms) | Max (ms) |
| --- | --- | ---: | ---: | ---: | ---: |
| Off/no-wallpaper | 1920×1080 / 150 | 0 / 0 | 0 | **25,3542** | 35,5296 |
| Off+wallpaper, blur 8 | 1920×1080 / 150 | 0 / 0 | 914.258 | **39,5005** | 46,5794 |
| Transparent+wallpaper, blur 8 | 1920×1080 / 150 | 0 / 0 | 1.063.636 | **37,1224** | 47,8036 |
| Frosted+wallpaper, blur 8 | 1920×1080 / 150 | 0 / 0 | 1.063.636 | **35,7284** | 43,0510 |

Tất cả đều `allPassed=true`, full-alpha/style đạt và p95 dưới ngưỡng **66,7 ms**. Vì blur 8 đạt toàn bộ native gates ở 1080p, **không chạy hạ 4/2 theo ladder rule**. Raw final files là `runtime/native-window-{mode}-blur8-1920x1080.json`; chúng chứa tile metadata. Focused test cuối là **3/3** (`AppearanceNativeWindowOracleTests`). Đây là evidence riêng cho fixture correction, không phải tuyên bố full-suite mới.

### Full verification và self-contained publish

- C# isolated TEMP/TMP: **1653 total, 0 errors/failed, 2 OCR environment skips**. Hai real-sidecar tests bị skip vì Paddle/venv/model unavailable; `ServeM4IntegrationTests` pass qua environment fallback và không được tính là real-sidecar coverage. Failed sample đầu T022 (**1650 total, 1 failed**) được giữ trong report: `UiProjectBoundaryTests` null/uninitialized gate failure, đã sửa bằng lifecycle-safe snapshot và live re-read sau init; failed sample này không được tính là accepted.
- Node: **120/120 pass** — 92 renderer cases, một real Chromium composite/alpha case và 27 UI/DOM/oracle cases (theme/settings/appearance/OBS probes).
- `ReTran.UI/vite-project`: `npm ci` và `npm run build` pass. Lockfile vẫn báo **2 high-severity findings** thuộc Vite/source-map-js toolchain; không chạy `npm audit fix` hoặc đổi dependency. Vite native-config và runtime-font warnings được giữ trong log.
- Release solution: **0 errors**, 360 warnings, gồm analyzer/WinRT/xUnit warnings và `NU1903` cho `Microsoft.Extensions.Validation 10.0.0`; không tự nâng package để che warning.
- Clean self-contained App + Core publish theo release workflow pass. `Test-ReleasePackage.ps1` xác nhận **719 App payload hashes không đổi** sau Core merge, RCL assembly/static assets/runtime/OCR/LLM payload đầy đủ, `ReTran.Core.exe capture list-monitors` exit 0 và Updater no-args usage exit 1. Fixture peer publish gặp `NETSDK1152` do MAUI resizetizer trùng assets; không đổi project, dùng `dotnet build` framework-dependent cho riêng peer với .NET map trong Sandbox.
- T021 published acceptance `result-correctness-publish3.json` (**20/20 checks**) vẫn được giữ. T022 bổ sung `result-t022-obs.json` với `ok=true`, **19/19 checks** trên real Release App + OBS: immutable session bytes, revision validation, initial/late OBS loads, loopback-only network, independent natural PNG dimensions, replace/remove retention và deferred cleanup. `result-t022-native-menu.json` có **4/4 checks**: menu ẩn, collapsed 60×60 với `HTCLIENT=1`, expand 336×510 rồi collapse 60×60 đúng process.
- Modal-priority fixture `modal-runtime9/runtime-result.json` có `ok=true`, **36 assertions**, zero external requests và zero cleanup failures: Settings→LLM/Update Now/setup rerun nhả focus, không hai interactive traps, không stale seen write và auto What’s New quay lại sau khi gate nhả. Đây là Debug runtime-smoke fixture, không phải pristine Setup/UpdateModal acceptance. `runtime12` cũng xác nhận deep-link, Profiles và native menu.
- Language persistence có clean-restart PASS riêng tại `clean-restart9/clean-restart-result.json`: **4/4 checks**, App PID **7584 → 8612**, cleanup complete. English được chọn qua Settings UI thật; trước restart, sau normal WebView reload và sau relaunch đều có `retran.lang=en`, shell/Settings text `Settings` và English `aria-pressed=true`. Native Exit chọn đúng popup `#32768` thuộc PID 7584, rect **(760,411)-(993,505)**, click item 4 tại **(876,493)**; App và sáu fixture WebView children exit, isolated user-data-dir được giữ nguyên. Final cleanup của PID 8612 và bảy WebView children cũng pass qua cùng native Exit path. Không taskkill, storage rewrite, external network hoặc screenshots/images.
- Các language attempts trước không bị che: `runtime13` dùng `taskkill /T /F` nên là forced-kill sample không hợp lệ cho clean restart; `clean-restart3` pass English + normal reload nhưng `WM_CLOSE` không thoát PID 4704; `clean-restart4`–`clean-restart8` là các harness corrections cho message-only tray/keyboard/`MN_GETHMENU`/UIA, với UIA `itemCount=0`, không được tính là clean-restart acceptance hay product failure. Chỉ native tray Exit bằng `GetWindowRect` + click item 4 của `clean-restart9` được chấp nhận.
- Các failed samples trước đây và failed orchestration T022 được giữ nguyên trong `.superpowers/sdd/tasks/task-22-fix-report.md`. Release offline tái vào Setup vì thiếu OCR artifacts; **không tạo `.venv` giả** để che exclusion. Native-menu/modal evidence dùng Debug runtime-smoke control với `setup=complete`, còn OBS correctness dùng Release thật.

Evidence T022 nằm dưới `%LOCALAPPDATA%\Temp\opencode\retran-task22-c9cc6c8188be40b5ad49ded4475ed578\` và report tại `.superpowers/sdd/tasks/task-22-fix-report.md`. Các gate **blur 8 quiet-Sandbox/fixture** đã chấp nhận trước đây giữ nguyên phạm vi; wave này không nâng chúng thành game + streaming pass, tổng **RAM <500 MB**, real OCR sidecar pass hay GPU paint/raster end-to-end pass. Vẫn chưa có pristine Setup/UpdateModal acceptance; hai OCR skips không được tính là real-sidecar coverage.

---

## T029 — D3D11 hook, repository fixture 60 giây (2026-12-18)

> **SUPERSEDED / REJECTED TIMING EVIDENCE:** phần gốc này chỉ còn giá trị audit lịch sử. Detour p50/p95 **0,0005 / 0,5979 ms** và readback p50/p95 **16,1004 / 18,7575 ms** từ run `063826` không còn được chấp nhận vì sampler cũ ghép duration/completion theo thứ tự poll và thiếu coherent multi-field publication. Kết quả và methodology được thay thế bằng **T029 fix round 1** ngay bên dưới; không dùng các timing cũ cho acceptance hay percentile.

### Phạm vi, máy và cấu hình

- Driver: `Tools/Perf/Hook/Measure-Hook.ps1 -Mode Windowed -Seconds 60`. Run lịch sử `063826` có status `MEASURED`, window **60,0243077 s**, nhưng timing đã bị supersede như cảnh báo trên. Chỉ `d3d11_fixture.exe` windowed **640×360 BGRA8**, swapchain tạo trước injection, capture **10 fps** được inject bằng hook thật; không chạy exclusive.
- Fixture chạy bản **Release**; Core chạy bản **Debug**. SHA-256 của `retran_hook.dll` là `9AA7A7B7C61FE6C1F25F1BBE8F50B49F26061C43471BAAED852D5A3F229FA0D9`, khớp Cargo output, Core output và bản harness inject.
- Máy: **13th Gen Intel Core i5-13400F, 16 logical processors**, RAM 68.475.105.280 B; **NVIDIA GeForce RTX 5060 Ti**, driver `32.0.16.2147`; Windows 11 Pro for Workstations. Tải nền không được cô lập hay chuẩn hoá thành quiet machine.
- “Core” dưới đây là **process harness .NET tạm riêng** chạy thật `ReTran.Core.HookSessionManager` + `HookCaptureSource`, dispose mọi frame nhận được. Nó **không phải `ReTran.Core.exe`**, không có OCR/annotation/translation/App/WebView. Không App hoặc real OCR sidecar nào được start; vì vậy tổng CPU chỉ là **subset fixture + Core harness**, không phải tổng budget App + Core + sidecar.
- Baseline FPS dùng một process fixture riêng, **1.200 frame không hook**, cùng kích thước; elapsed bắt đầu sau `FIXTURE_READY` và gồm report/close cuối. Đây không phải phép đo before/after đồng thời trên cùng process.

### CPU, latency, drops và FPS

CPU là `Process.TotalProcessorTime` delta chia window thực; cột “% 1 logical” là một logical processor, cột “% 16 logical” là chuẩn hoá toàn máy bằng cách chia 16. Controller, build, baseline và resource sampler bị loại khỏi attribution.

| Process / tổng được đo | CPU-s | % 1 logical | % 16 logical |
| --- | ---: | ---: | ---: |
| Fixture + native detour | 8,46875 | 14,1089% | **0,881804%** |
| Core capture harness | 1,31250 | 2,18661% | **0,136663%** |
| **Subset fixture + Core** | 9,78125 | 16,2955% | **1,018468%** |
| App / real sidecar | không có | không đo | **OPEN** |

| Metric | Kết quả | Phương pháp / giới hạn |
| --- | ---: | --- |
| Detour duration p50 / p95 | **0,0005 / 0,5979 ms** | QPC 10 MHz, nearest-rank; **3.841/3.842 samples (99,973972%), 1 missed** |
| Readback latency p50 / p95 | **16,1004 / 18,7575 ms** | **551/551 completions**, 0 missed, 0 pair error |
| Dropped capture ticks | **0** | control delta 0 → 0 |
| Fixture FPS baseline → hooked | **64,082434 → 64,024062** | delta **−0,091088%**; detour-call delta / 60,0243077 s cho hooked FPS |
| Core frames nhận và dispose | **555** | 0 frame validation error; không dùng số này làm FPS chuẩn vì elapsed harness gồm start/stop |

Detour duration là **wall time QPC của capture work trước original `Present`**, không phải CPU time và không gồm thời gian original `Present`. Sampler chỉ lấy duration của detour đã hoàn tất và có một `Present` start tiếp theo trong window; các eligible call bị miss được giữ trong sổ sách và coverage phải ≥99%. Readback latency đi từ submission QPC trong slot tới completion QPC sau native Map/copy/publication, nên gồm cả chờ tới lần poll `Present` tiếp theo; không phải thời gian GPU copy thuần. Percentile dùng nearest-rank trên actual control data, không suy từ model.

### RAM, VRAM và mapping sizes

Resource sampler ghi **28 samples** trong window; counter GPU là `\GPU Process Memory(*)\Local Usage`, `Dedicated Usage` và `Shared Usage`, cộng theo PID/LUID. Không có PID instance nghĩa là **unavailable**, không phải 0.

| Process | Working set mean / max | PeakWorkingSet max | GPU local mean / max | GPU dedicated max | GPU shared max |
| --- | ---: | ---: | ---: | ---: | ---: |
| Fixture | **49.622.893,7 / 49.717.248 B** (47,32 / 47,41 MiB) | 51.560.448 B (49,17 MiB) | **13.459.309,7 / 13.459.456 B** (12,84 MiB) | 13.459.456 B | 4.567.040 B |
| Core capture harness | **40.107.008 / 42.893.312 B** (38,25 / 40,91 MiB) | 42.913.792 B (40,93 MiB) | **unavailable** — không có PID instance | unavailable | unavailable |

| Mapping | Kích thước |
| --- | ---: |
| Control | **256 B** |
| Frame header / mỗi slot header | **128 B / 64 B** |
| Stride 640×360 BGRA | **2.560 B** |
| Slot stride | **921.664 B** |
| Frame mapping, 3 slots | **2.765.120 B** (2,64 MiB) |

### Budget và mọi mục chưa đo

- Gate dừng của driver dùng `% 16 logical`: Core-harness capture-path proxy **0,136663% < 2%**, subset fixture+Core **1,018468% < 8%**, nên run này không phát sinh `BREACH`. Driver sẽ trả status `BREACH` và exit 2 nếu proxy ≥2% hoặc subset ≥8%.
- **Capture <2% vẫn OPEN**, không phải PASS: CPU native detour nằm trong fixture không thể tách khỏi renderer bằng process counter; 0,136663% chỉ là proxy toàn Core harness. Tổng **App + Core + sidecar <8% cũng OPEN** vì App và sidecar vắng mặt.
- **Tổng RAM <500 MB: OPEN** — chỉ có hai process ở bảng, không App/real sidecar; không cộng peak rồi gọi là total RAM acceptance.
- **Game + streaming: OPEN** — user chưa chỉ định offline game; không real game, streaming hoặc external provider. **Real sidecar: OPEN** — không start/đo. **OBS GPU raster: OPEN** — không OBS, không screenshot/raster probe.
- **Exclusive acceptance T019/T027: OPEN** — không chạy exclusive và không suy ra kết quả từ windowed run này.
- FPS delta −0,09% là hai process khác nhau trên máy có tải nền không kiểm soát, không phải bằng chứng “hook không ảnh hưởng FPS”. Các số trên chỉ mô tả fixture/cấu hình/window này.

### Raw evidence và reproduce

Thư mục run hợp lệ: `%LOCALAPPDATA%\Temp\opencode\retran-hook\perf-windowed-20261218-063826-01044189e3e246b69be0f85ae1c577b9\`.

- `summary.json`: toàn bộ summary, budget/open statuses và 11 measurement assertions pass.
- `machine.json`, `baseline.json`, `baseline-fixture-report.json`, `measured-fixture-report.json`.
- `sampler-result.json`, `detour-timings.json`, `readback-timings.json`, `control-snapshots.json`: actual control/slot timing evidence.
- `process-samples.json`: hai CPU boundaries phủ window; `resource-samples.json`: 28 RAM/GPU samples.
- `harness-ready.json`, `harness-final.json`, `harness-build.log`, `harness-stdout.log`, `harness-stderr.log`: process ownership, frame counts và cleanup.

```powershell
pwsh -NoLogo -NoProfile -File "Tools/Perf/Hook/Measure-Hook.ps1" -Mode Windowed -Seconds 60
# Deterministic checks, không injection:
pwsh -NoLogo -NoProfile -File "Tools/Perf/Hook/Measure-Hook.ps1" -SelfTest
```

Hai driver iterations trước run hợp lệ bị loại, không dùng làm số: run `060812` có GPU sampler timeout và 46 missed detours; run `062828` có 4 missed detours và bị oracle 100% ban đầu loại. Oracle hiện tại yêu cầu coverage ≥99%, đối soát `samples + missed = eligible` và luôn công bố missed/coverage. Run chính ở trên có 1 missed được công bố và toàn bộ output/raw files đã được driver đọc lại, kiểm schema, percentile, mapping, tổng CPU và trạng thái OPEN.

---

## T029 fix round 1 — coherent completed-call timing (2026-12-18)

> **SUPERSEDED BY FIX ROUND 2:** run `092710` trong section này không còn là accepted timing evidence. Oracle của nó vẫn chấp nhận snapshot có `Calls > Completed` hoặc `Latest > CompletedReadbacks`, nên có thể ghép timing N+1 vào completion N trong paused-writer window. Chỉ giữ section làm audit; methodology và số accepted mới nằm ở **T029 fix round 2**.

### Protocol và oracle thay thế

- `LastPresentCompletedSequence` ở **offset 168** là sequence của detour call đã hoàn tất. Native tăng `detour_calls` khi vào detour, nhưng chỉ store duration ở 144 trước rồi **release-store** sequence 168 sau capture. Sampler acquire-read sequence trước/sau duration, yêu cầu duration/calls/session ổn định qua hai lần đọc; thay đổi bị discard/retry và sequence gap thành `missed`.
- `LastReadbackSequence` ở **offset 176** bằng frame sequence. Sau frame publication, native store completion QPC ở 152 → release sequence 176 → release-increment `completed_readbacks` 136. Chỉ `publish` trả sequence thật mới ghi metrics. Sampler yêu cầu `completed_readbacks == LastReadbackSequence == slot.Sequence`, timestamp/counter/sequence/session và slot sequence ổn định qua hai lần đọc. Counter/sequence/timestamp thay đổi, duplicate completion hoặc generation change không được ghép thành sample.
- Initial timing counters cũng được acquire bằng stable readers, không còn snapshot 256-byte không đồng nhất ở boundary. Final drain chỉ chấp nhận stable counters. Không còn ngưỡng coverage 99% che drops: **detour `samples + misses + in_flight = final_call_delta`**, **readback `samples + misses = final_completion_delta`**; nearest-rank chỉ chạy trên samples đã chứng minh thuộc một completed call. Bytes **184–255** vẫn reserved-zero.
- Deterministic regressions cover pre/during/post capture, payload/counter/sequence/timestamp/session changes, duplicate completion, sequence gaps và tail in-flight/final accounting. Rust layout và managed reattach tests xác nhận metrics extension được chấp nhận còn reserved tail nonzero bị reject.

### Run lịch sử `092710` — superseded, chỉ giữ audit

- Command: `pwsh -NoLogo -NoProfile -File Tools/Perf/Hook/Measure-Hook.ps1 -Mode Windowed -Seconds 60`; kết quả **`MEASURED`**, exit 0, **11/11 assertions pass**, window **60,0812172 s**.
- Cùng máy i5-13400F 16 logical / RTX 5060 Ti như phần T029 gốc. Fixture Release windowed 640×360 BGRA8, capture 10 fps; Core harness Debug. Hook SHA-256 mới **`90758BE5D257051B5A10CEF7288D861B2A0E8680AD7726B54318ED110C33FE6F`**, khớp Cargo/staged/Core output.
- Không game thật, exclusive, App, real OCR sidecar, external provider, OBS, streaming hoặc screenshots. Background không được quiet-window chuẩn hoá.

| Process / subset | CPU-s | % 1 logical | % 16 logical |
| --- | ---: | ---: | ---: |
| Fixture + native detour | 9,12500 | 15,187775% | **0,949236%** |
| Core capture harness | 1,25000 | 2,080517% | **0,130032%** |
| **Fixture + Core subset** | 10,37500 | 17,268292% | **1,079268%** |

| Metric | Kết quả accepted | Accounting / methodology |
| --- | ---: | --- |
| Detour p50 / p95 | **0,0005 / 0,6251 ms** | 3.705 coherent samples, nearest-rank |
| Detour misses / in-flight / discarded reads | **16 / 0 / 0** | **3.705 + 16 + 0 = 3.721 final call delta** |
| Readback p50 / p95 | **16,1793 / 25,1699 ms** | 551 coherent samples, nearest-rank |
| Readback misses / protocol errors / discarded reads | **0 / 0 / 0** | **551 + 0 = 551 final completion delta** |
| Dropped capture ticks | **0** | control delta 0 → 0 |
| Fixture FPS baseline → hooked | **63,335920 → 61,932833** | delta **−2,215310%**, vẫn là hai process riêng, không claim zero-overhead |
| Core frames nhận/dispose | **557** | 0 validation errors |

Detour duration vẫn là QPC wall time của capture work trước original Present, không phải CPU time. Readback latency gồm submission→native Map/copy/publication completion và có thể gồm chờ tới Present poll tiếp theo. Các timing cũ `063826` và run protocol-correct nhưng initial-boundary chưa stable `091947` đều **không** được trộn hay dùng để làm trung bình với bảng này.

### RAM/VRAM/mapping và OPEN gates

Resource sampler có **26 samples**. Fixture WorkingSet mean/max **49.481.500,4 / 50.438.144 B**, PeakWorkingSet max **50.991.104 B**. Core harness WorkingSet mean/max **40.237.890,4 / 41.930.752 B**, peak **43.024.384 B**. Fixture GPU Local/Dedicated mean=max **13.455.360 B**, Shared max **3.649.536 B**; Core không có PID GPU instance nên VRAM **unavailable**, không phải 0.

Mapping giữ nguyên: control **256 B**, frame header **128 B**, slot header **64 B**, stride **2.560 B**, slot stride **921.664 B**, frame mapping 3 slots **2.765.120 B**.

- Core-harness capture proxy **0,130032% < 2%** và measured fixture+Core subset **1,079268% < 8%**, nên không có `BREACH`. **Capture <2% vẫn OPEN** vì native in-fixture CPU không tách khỏi renderer; **full App+Core+sidecar <8% và total RAM <500 MB vẫn OPEN** vì thiếu App/sidecar.
- **Game + streaming, real sidecar, OBS GPU raster và exclusive T019/T027: OPEN.** Số này chỉ áp cho repository windowed fixture/run nêu trên.

### Raw evidence và rejected audit

Superseded raw directory (audit only): `%LOCALAPPDATA%\Temp\opencode\retran-hook\perf-windowed-20261218-092710-fc5f041ca6a54faf94f981c012d19f67\`.

- `summary.json`, `sampler-result.json`, `detour-timings.json`, `readback-timings.json`, `control-snapshots.json` chứa coherent samples và final accounting.
- `machine.json`, `baseline.json`, hai fixture reports, `process-samples.json`, `resource-samples.json` và harness logs giữ nguyên machine/process evidence.

Các thư mục trước **chỉ là rejected audit, không phải accepted evidence**: `060812` (sampler timeout/46 misses), `062828` (4 misses/oracle cũ), `063826` (race trong timing oracle), `091947` (initial control boundary chưa dùng stable reader). Không xoá raw runs và không dùng lại timing của chúng.

---

## T029 fix round 2 — reject in-flight timing snapshots (2026-12-18)

### Paused-writer oracle

- Detour chỉ được sample khi **`DetourCalls == LastPresentCompletedSequence`**. Nếu completion N chưa được account và call N+1 đã store duration nhưng chưa release sequence, snapshot `Calls=N+1 / Completed=N / Duration=N+1` bị reject. Nó không bao giờ được gán cho N; sau release, N+1 được sample đúng một lần và N trở thành explicit miss nếu sampler đã bỏ lỡ nó.
- Readback yêu cầu **`LatestPublishedSequence == CompletedReadbacks == LastReadbackSequence == slot.Sequence`**. Native `SharedFrameMap.publish` release Latest trước khi `complete_readback` store completion QPC; debug assertion kiểm tra precondition này. Snapshot `Latest=N+1 / Counter=Sequence=N / CompletionQPC=N+1` bị reject ngay cả khi mọi field đứng yên qua cả hai lần đọc.
- Cả `ReadStable*` lẫn `Observe` đều có in-flight guards. Regression đúng paused-writer state không mutate field nào giữa reads, sau đó release N+1 và chứng minh sample đúng một lần. Final reconciliation giữ detour `samples + misses + in_flight = call_delta`, readback `samples + misses = completion_delta` và `samples + misses + in_flight = latest_delta`.
- Run `092710` bị **supersede** vì oracle vẫn chấp nhận in-flight snapshots; timing `0,0005 / 0,6251 ms` và `16,1793 / 25,1699 ms` của nó không còn được dùng cho acceptance.

### Accepted run — `111702`

- Command: `pwsh -NoLogo -NoProfile -File Tools/Perf/Hook/Measure-Hook.ps1 -Mode Windowed -Seconds 60`; **`MEASURED`**, exit 0, **11/11 assertions**, window **60,0241398 s**.
- Fixture/window và máy giữ nguyên các run trước. Hook SHA-256 **`977BC67A1FF2185C49E19445CE93D2957DC4C56E4F6E601DC98AD72FB272EAA1`** khớp Cargo/staged/Core output. Không game thật, exclusive, App, real sidecar, external provider, OBS, streaming hoặc screenshots.

| Process / subset | CPU-s | % 1 logical | % 16 logical |
| --- | ---: | ---: | ---: |
| Fixture + native detour | 11,109375 | 18,508179% | **1,156761%** |
| Core capture harness | 1,281250 | 2,134558% | **0,133410%** |
| **Fixture + Core subset** | 12,390625 | 20,642736% | **1,290171%** |

| Metric | Accepted result | Accounting |
| --- | ---: | --- |
| Detour p50 / p95 | **0,0004 / 0,3900 ms** | 3.828 coherent completed samples, nearest-rank |
| Detour misses / in-flight / discarded reads | **33 / 0 / 0** | **3.828 + 33 + 0 = 3.861 call delta** |
| Readback p50 / p95 | **15,9188 / 18,2637 ms** | 552 coherent completed samples, nearest-rank |
| Readback misses / in-flight / protocol errors / discarded | **0 / 0 / 0 / 0** | **552 + 0 = 552 completion delta; 552 + 0 + 0 = 552 latest delta** |
| Dropped capture ticks | **0** | control delta 0 → 0 |
| FPS baseline → hooked | **64,244362 → 64,324120** | delta **+0,124149%**, hai process riêng; không suy ra hook tăng FPS |
| Core frames nhận/dispose | **557** | 0 validation errors |

Resource sampler có **27 samples**. Fixture WorkingSet mean/max **49.617.481,1 / 50.540.544 B**, PeakWorkingSet max **51.261.440 B**. Core WorkingSet mean/max **40.073.947,4 / 41.791.488 B**, peak **42.946.560 B**. Fixture GPU Local/Dedicated mean=max **13.455.360 B**, Shared max **3.633.152 B**; Core VRAM **unavailable** vì không có PID instance.

Mapping giữ nguyên: control **256 B**, frame mapping **2.765.120 B**, slot stride **921.664 B**, stride **2.560 B**, frame header **128 B**, slot header **64 B**. Core-harness capture proxy **0,133410% < 2%** và measured subset **1,290171% < 8%** không gây `BREACH`; capture/full App+Core+sidecar/total RAM vẫn **OPEN**. Game + streaming, real sidecar, OBS GPU raster và exclusive T019/T027 vẫn **OPEN**.

Accepted raw directory: `%LOCALAPPDATA%\Temp\opencode\retran-hook\perf-windowed-20261218-111702-dc59c85acb8647d3a603b98bc65ea151\`. `summary.json`, `sampler-result.json`, `detour-timings.json`, `readback-timings.json`, `control-snapshots.json`, process/resource samples và harness logs là accepted evidence duy nhất cho timing hiện tại. Mọi raw run trước, gồm `092710`, chỉ còn là rejected/superseded audit và không được trộn với bảng này.

---

## T006 — Result-box jitter baseline và candidate constants (2026-12-22)

### Phạm vi

- Harness test-only: `ReTran.Tests/Perf/ResultStabilityHarness.cs`. **Không** có production code thay đổi; `ResultBoxTracker` chưa tồn tại đến T007.
- Fixture xác định: 25 khung tĩnh 1920×1080 cùng text `RETRAN T006 STATIC RESULT`, mỗi khung có quad detector dao động nhỏ theo công thức sine/cosine cố định; 25 khung moving-text cùng text, dịch 16 px/khung; 25 khung duplicate-text với **hai box cùng text** ở hai vị trí khác nhau.
- Đường đo: raw = axis-aligned bounding box của quad theo pixel; normalized = `SpotGeometry.NormalizeQuad` của production; normalized rounded = làm tròn từng thành phần về 1/1000 như candidate output. Delta là **giá trị tuyệt đối từng trục giữa hai khung liên tiếp** (24 mẫu/bộ), percentile dùng nearest-lower index `floor((n-1)q)` như harness perf hiện có.
- Annotate gọi thẳng `FrameAnnotator.Annotate` thật, 60 box, frame synthetic 1920×1080, build **Debug**, 3 lần warm-up rồi 20 mẫu. Không chạy OCR sidecar, không có game/OBS/streaming; **không** dùng số này cho T032 hay native Core/OCR acceptance.

### Máy và môi trường

| Thành phần | Giá trị |
| --- | --- |
| OS | Microsoft Windows 11 Pro for Workstations, build 26300, 64-bit |
| CPU | Intel 13th Gen Core i5-13400F, 10 cores / 16 logical processors |
| RAM | 68.475.105.280 bytes (~63,8 GiB) |
| GPU | NVIDIA GeForce RTX 5060 Ti, driver `32.0.16.2147` — **không dùng trong phép đo này** |
| SDK | `dotnet --version` → `11.0.101`; project target `net10.0-windows10.0.19041.0` |
| Base | `f828def0a7f3edbade3ac52d72f1a25ed41b1295` |
| Tải nền | Không cô lập; cửa sổ 5 mẫu quanh các lần chạy harness: mean **37,55%**, max **42,04%** CPU toàn máy |

### Baseline jitter tĩnh (24 delta/khung liên tiếp)

**Raw pixel delta — min / p50 / p95 / max:**

| Trục | Min | P50 | P95 | Max |
| --- | ---: | ---: | ---: | ---: |
| X | 0,0314789554 px | 0,3195616391 px | 0,6313918218 px | 0,6816433957 px |
| Y | 0,0105705135 px | 0,2298307554 px | 0,3927309517 px | 0,4190053232 px |
| W | 0,0073750254 px | 0,3278232842 px | 0,6561665927 px | 0,9757715191 px |
| H | 0,0405066710 px | 0,3264499746 px | 0,6412115983 px | 0,8763458362 px |

**Normalized delta (chưa làm tròn) — min / p50 / p95 / max:**

| Trục | Min | P50 | P95 | Max |
| --- | ---: | ---: | ---: | ---: |
| X | 0,0000163952893 | 0,0001664383537 | 0,0003288499072 | 0,0003550226019 |
| Y | 0,0000097875125 | 0,0002128062550 | 0,0003636397701 | 0,0003879678918 |
| W | 0,0000038411591 | 0,0001707412939 | 0,0003417534337 | 0,0005082143329 |
| H | 0,0000375061769 | 0,0003022684950 | 0,0005937144429 | 0,0008114313298 |

**Normalized rounded 1/1000 — min / p50 / p95 / max:** cả bốn trục X/Y/W/H đều **0 / 0 / 0,001 / 0,001**. Làm tròn một mình tạo bậc 0,001 khi quad nhiễu vượt biên làm tròn; đây là baseline để T007 so sánh, không phải kết quả stabilization.

### Duplicate text, moving text và annotate ~60 box

| Metric | Kết quả | Ghi chú |
| --- | --- | --- |
| Duplicate-text ambiguity | **25/25 khung** | Mỗi khung có hai box cùng text ở hai vị trí khác nhau |
| Duplicate-text merge (current normalized flow) | **0** | Flow hiện tại giữ hai box riêng; T007 phải giữ metric này = 0 |
| Moving-case lag p50 / p95 / max | **0 / 7,1054273576×10⁻¹⁵ / 7,1054273576×10⁻¹⁵ cycle** | xấp xỉ 0; raw normalized box bám ground truth 16 px/khung |
| Annotate run 1 | avg **34,86345 ms**, p50 31,8344, p95 **48,7248**, min 27,085, max 51,5639; JPEG 79.925 B | 20 mẫu, 60 box, Debug |
| Annotate run 2 | avg **30,98227 ms**, p50 27,5908, p95 **43,269**, min 25,4093, max 56,235; JPEG 79.925 B | 20 mẫu, 60 box, Debug |
| Annotate run 3 | avg **45,050145 ms**, p50 34,2847, p95 **118,8976**, min 26,4586, max 160,016; JPEG 79.925 B | 20 mẫu, 60 box, Debug; có contention nền |

Ba lượt annotate đều giữ nguyên fixture/JPEG nhưng thời gian dao động mạnh theo tải nền. **Chưa thể tuyên bố gate avg ≤40 ms ổn định**: 2/3 lượt avg dưới 40 ms, 1/3 vượt; cả 3 lượt p95 vượt 40 ms. Số này chỉ là baseline microbenchmark trên máy đang chạy nền, không phải quiet-machine hay game+streaming acceptance.

### Candidate constants (chỉ ghi nhận cho T007)

| Hằng số | Giá trị |
| --- | --- |
| `SampleWindow` | `5` |
| `EmaAlpha` | `0.35` |
| `MissGraceCycles` | `3` |
| `MinIoU` | `0.12` |
| `TextSimilarity` | `0.80` |
| `SnapCenterDistanceRatio` | `0.18` của đường chéo candidate box |
| `SnapSizeRatio` | `0.30` |
| Normalized output | làm tròn về **1/1000** |

### Acceptance criteria cho T007

1. **Static jitter:** p95 từng trục của stabilized box phải giảm ít nhất 50% so với normalized baseline ở trên và đồng thời ≤0,0005; max từng trục ≤0,001.
2. **Moving text:** lag p95 ≤2 cycle (tương ứng ≤32 px với bước 16 px/khung của fixture) và max ≤3 cycle.
3. **Duplicate text:** không bao giờ gộp; `DuplicateMergeEvents = 0` trong 25/25 khung ambiguity.
4. **Annotate:** avg ≤40 ms/frame tại ~60 box; p95 phải được ghi kèm vì biến động tải nền đã được ghi nhận ở baseline này. T007 chỉ được đổi candidate constants khi có evidence chạy lại harness.

### Hạn chế

1. Đây là synthetic detector quads, không phải OCR thật; PaddleOCR sidecar không khả dụng trong phiên này nên không đo được detector jitter ngoài thực tế và không được tuyên bố T032.
2. Không có `ResultBoxTracker`/`ResultFrameComposer` nên chưa có số stabilized; các criterion trên là ngưỡng để T007 triển khai và chạy lại, không phải kết quả đã đạt.
3. Annotate là GDI+/CPU trên máy có tải nền không kiểm soát; không phải app-driven, game+streaming, OBS hay total-footprint measurement.
4. Moving lag chỉ mô phỏng chuyển động đều 16 px/khung; chưa đại diện cho game UI tăng tốc, quay camera hoặc occlusion.
5. Raw evidence nằm ở `%LOCALAPPDATA%\Temp\opencode\retran-t006\` (`run-1.json`, `run-2.json`, `run-3.json`, `result-stability-t006.json`, `full-suite.log`, `full-suite-2.log`); các file này không được commit.

### Lệnh reproduce

```powershell
$evidence = "C:\Users\trucn\AppData\Local\Temp\opencode\retran-t006"
$testTemp = "C:\Users\trucn\AppData\Local\Temp\opencode\retran-t006-tests"
New-Item -ItemType Directory -Force $evidence, $testTemp | Out-Null
$env:RETRAN_T006_EVIDENCE = $evidence
$env:TEMP = $testTemp
$env:TMP = $testTemp
dotnet build "ReTran.Tests/ReTran.Tests.csproj" --nologo -p:WindowsAppSdkBootstrapInitialize=false
dotnet "ReTran.Tests/bin/Debug/net10.0-windows10.0.19041.0/ReTran.Tests.dll" `
  -class "ReTran.Tests.Perf.ResultStabilityHarness" -noAutoReporters -noLogo -noColor
```

---

## T007 — Result-box stabilizer và composer seam (2026-12-23)

### Phạm vi và quyết định hằng số

- `ResultFrameComposer` là seam public duy nhất `Compose`; `ResultBoxTracker` giữ matching/smoothing/grace/rounding ở nội bộ và mỗi phiên/full session có một composer riêng, nên track không sống qua source replacement hoặc session end.
- `OcrLoop.RunAsync` nhận composer tùy chọn ở cuối signature và compose trước khi gọi sink; không có composer thì result nguyên trạng được chuyển tiếp như trước.
- Geometry ổn định được đánh giá **trước khi làm tròn** theo ruling của controller; output wire/annotation sau đó vẫn làm tròn mỗi thành phần về 1/1000. Vì vậy p95 ≤ 0,0005 không được suy từ delta đã quantize 0,001.
- Harness T006 được mở rộng thay vì tạo hệ đo song song: nó chạy chính `ResultBoxTracker`, ghi cả delta pre-rounding và final rounded, thêm duplicate cross-frame track identity và kiểm tra moving lag/ground-truth center hữu hạn.
- ứng viên T006 `EmaAlpha=0,35`, `SnapCenterDistanceRatio=0,18` thất bại evidence tĩnh: X pre-rounding p95 là `0,0002590519657967305`, không giảm ít nhất 50% từ `0,0003288499071904538`; do đó `EmaAlpha` hạ xuống `0,10`. Một lần chạy lại riêng với `EmaAlpha=0,10`, `SnapCenterDistanceRatio=0,18` trên cùng fixture moving 16 px thất bại với lag p95/max `3,33` cycle, vượt ngưỡng 2/3; bằng chứng này là căn cứ độc lập để hạ `SnapCenterDistanceRatio` xuống `0,04`. Các hằng số khác giữ nguyên: `SampleWindow=5`, `MissGraceCycles=3`, `MinIoU=0,12`, `TextSimilarity=0,80`, `SnapSizeRatio=0,30`, round 1/1000.

### Jitter tĩnh: baseline so với stabilized

Cùng 25 khung/24 delta như T006. Cột “Giảm” là mức giảm của p95; acceptance chỉ áp dụng cho bảng **pre-rounding**.

| Trục | Normalized baseline p95 | Stabilized pre-rounding p95 | Giảm | Stabilized pre-rounding max |
| --- | ---: | ---: | ---: | ---: |
| X | 0,0003288499071904538 | 0,00011078548965143264 | 66,3% | 0,0002590519657967305 |
| Y | 0,00036363977012845994 | 0,00015537087476183430 | 57,3% | 0,00016111441278240934 |
| W | 0,00034175343367742750 | 0,00012730034607383311 | 62,8% | 0,00019692083496880564 |
| H | 0,00059371444285966080 | 0,00019963261857597336 | 66,4% | 0,0008114313298477616 |

Distribution pre-rounding đầy đủ (min / p50 / p95 / max):

- X: `0 / 0,00005970288156725845 / 0,00011078548965143264 / 0,0002590519657967305`
- Y: `0 / 0,00010118706239889419 / 0,00015537087476183430 / 0,00016111441278240934`
- W: `0 / 0,000040211883979845986 / 0,00012730034607383311 / 0,00019692083496880564`
- H: `0 / 0,00011925237070793682 / 0,00019963261857597336 / 0,0008114313298477616`

Final rounded 1/1000 chỉ là quantization của output, không phải acceptance pre-rounding:

- X: `0 / 0 / 0 / 0,001`
- Y: `0 / 0 / 0 / 0,001`
- W: `0 / 0 / 0 / 0`
- H: `0 / 0 / 0,001 / 0,001`

### Duplicate, moving và annotate ~60 box

- Duplicate ambiguity: **25/25 khung**; frame-local merge: **0**; cross-frame track identity loss: **0**. Test riêng giữ hai ID ổn định cho hai vị trí cùng text qua toàn bộ 25 khung. Harness metric giờ đối chiếu số track phát được với số spot đầu vào của từng text group mỗi khung; regression `ValidateDuplicateTrackIdentity_RejectsCollapsedGroup` chứng minh group bị collapse sẽ fail thay vì bị bỏ qua.
- Candidate moving rerun (`EmaAlpha=0,10`, `SnapCenterDistanceRatio=0,18`) thất bại: lag p95/max `3,33 / 3,33` cycle; đây là evidence riêng cho ngưỡng `0,04`.
- Final stabilized moving lag p50 / p95 / max: **0 / 7,1054273576×10⁻¹⁵ / 7,1054273576×10⁻¹⁵ cycle**; ngưỡng là p95 ≤2 và max ≤3. Vì bước 16 px có tỷ lệ ~0,0492 > 0,04, fixture này đi qua snap branch; nó không chứng minh sustained EMA dưới ngưỡng snap.
- Annotate vẫn gọi trực tiếp `FrameAnnotator.Annotate` thật, 60 box, Debug, 3 warm-up, 20 mẫu; không OCR sidecar, không game/OBS/streaming.

| Run | Avg | P50 | P95 | Min | Max | JPEG |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 27,155785 ms | 25,3118 ms | 34,9193 ms | 17,7983 ms | 50,7577 ms | 79.925 B |
| 2 | 24,562840 ms | 24,4008 ms | 26,1152 ms | 23,5061 ms | 26,5563 ms | 79.925 B |
| 3 | 25,148910 ms | 24,5806 ms | 27,7944 ms | 23,8263 ms | 28,5612 ms | 79.925 B |

Cửa sổ CPU quanh ba run có 4 mẫu: mean **20,65%**, max **26,85%**, thấp hơn T006 (mean 37,55%, max 42,04%). Điều kiện đo này tốt hơn baseline nên cả avg và p95 đều ≤40 ms trong ba run; đây chỉ là microbenchmark GDI+/CPU, không phải acceptance game+streaming hay T032.

### Verify và blocker

- New tracker/composer: **8/8 passed**.
- Focused affected classes (`ResultBoxTrackerTests`, `ResultFrameComposerTests`, `TranslateCycleSinkTests`, `OcrLoopCliTests`, `OcrLoopTests`, `PipelineHostTests`): **150 total, 0 failed, 1 skipped**; skip là PaddleOCR real-sidecar không khả dụng và không tính là pass.
- Full C# suite run 1: **1935 total, 1 failed, 2 skipped, 2 not run**; fail là `LineGrouperTests.ManyLinesTwoColumns_GroupsPerColumn_Fast` vượt budget 5 ms đúng 5 ms. Class isolated: **28/28 passed**.
- Full C# suite run 2: **1935 total, 1 failed, 2 skipped, 2 not run**; fail là `GoogleWebTranslatorTests.Translate_SlowerThanTimeout_ThrowsTimeout` nhận `FormatException` thay vì `TimeoutException`. Class isolated: **15/15 passed**. Hai failure đều không thuộc vùng T007 và đã được cô lập lại, nhưng full suite vẫn không có run sạch nào.
- PaddleOCR remains unavailable; no package installed and no skip counted as pass.

### Fix round 1 (2026-12-23)

- Candidate moving rerun với production tracker, `EmaAlpha=0,10` và tạm đặt `SnapCenterDistanceRatio=0,18`: harness fail đúng một test với `Stabilized moving lag p95 3.3299999999999983 / max 3.3299999999999983 exceeds 2 / 3 cycles`; sau đó khôi phục `0,04`.
- Final harness sau khi khôi phục: **7/7 passed**. Run mới ghi average **31,51433 ms**, p95 **39,8001 ms**, p50 29,4952 ms, min 23,7527 ms, max 56,909 ms; static/moving/duplicate số quyết định không đổi.
- Focused affected classes + harness: **157 total, 0 failed, 1 skipped**; skip PaddleOCR không tính pass.
- Full C# suite sau fix: **1936 total, 0 errors, 0 failed, 2 skipped, 2 not run, exit 0**. Hai skip vẫn là real-sidecar PaddleOCR; không tính là pass.
- Minor rounding mismatch giữa harness và production được controller defer sang final whole-branch review; round này không sửa.

### Lệnh reproduce

```powershell
$evidence = "C:\Users\trucn\AppData\Local\Temp\opencode\retran-t007"
$testTemp = "C:\Users\trucn\AppData\Local\Temp\opencode\retran-t007-tests"
New-Item -ItemType Directory -Force $evidence, $testTemp | Out-Null
$env:RETRAN_T006_EVIDENCE = $evidence
$env:TEMP = $testTemp
$env:TMP = $testTemp
dotnet build "ReTran.Tests/ReTran.Tests.csproj" --nologo -p:WindowsAppSdkBootstrapInitialize=false
dotnet "ReTran.Tests/bin/Debug/net10.0-windows10.0.19041.0/ReTran.Tests.dll" `
  -class "ReTran.Tests.Perf.ResultStabilityHarness" -noAutoReporters -noLogo -noColor
```

Raw evidence: `%LOCALAPPDATA%\Temp\opencode\retran-t007\` (`result-stability-t006.json`, `run-1.json`, `run-2.json`, `run-3.json`, `cpu-samples.json`, `full-suite.log`, `full-suite-2.log`) và `%LOCALAPPDATA%\Temp\opencode\retran-t007-fix1\` (harness final `result-stability-t006.json`, `full-suite.log`); các file này không được commit. Candidate moving rerun fail trước khi ghi JSON nên chỉ được lưu là command/output trong báo cáo T007.

---

## T010 — Release 2 parity và performance gate (2026-12-24)

### Phạm vi và quyết định harness

- Không sửa production behavior. T010 chỉ sửa hai test harness và ghi evidence: `AppearanceVerificationHarness.CrossSurface.cs` chuyển metadata/style oracle từ pill-grow/`InnerRect` sang full-cover exact-box; `ResultStabilityHarness.cs` thêm phép đo production `ResultFrameComposer` với adaptive style tắt/bật trên cùng fixture ~60 box, rồi chạy lại batch annotate hiện có. Không tạo hệ đo song song.
- Fixture composition dùng frame 1920×1080, 60 box, nền trắng/box đen để sampler đi qua nhánh màu hợp lệ; 3 lần warm-up rồi 20 mẫu. Harness kiểm tra adaptive bật phải phát ít nhất một cặp màu và adaptive tắt không phát cặp màu nào.
- Cross-surface harness vẫn ghi ảnh golden vào thư mục evidence tạm; lượt chạy direct đã đọc xong JSON số liệu rồi xóa toàn bộ thư mục, còn gate test tự xóa root trong `finally`. Không giữ/chia sẻ screenshot mới.

### Máy và môi trường

| Thành phần | Giá trị |
| --- | --- |
| OS | Microsoft Windows 11 Pro for Workstations, build 10.0.26300, 64-bit |
| CPU | Intel 13th Gen Core i5-13400F, 10 cores / 16 logical processors |
| RAM | 68.475.105.280 bytes (~63,8 GiB) |
| GPU | NVIDIA GeForce RTX 5060 Ti, driver `32.0.16.2147`; không dùng trong phép đo này |
| SDK/runtime | `dotnet --version` → `11.0.101`; harness báo .NET `10.0.16`, 16 logical processors, 64-bit |
| Node/npm | Node `v24.22.1`, npm `12.0.1` |
| Base/branch | `9b24ff89abcaf950f88e866fa37ede90359a5a52` / `runtime-control-result-experience` |

### Cross-surface parity

Harness direct chạy bốn material mode hiện có, mỗi mode 60 box, output 1280×720. `alpha outside/missing` đếm pixel khác mask legacy; `changed from legacy` đếm pixel đổi so với rendering không appearance.

| Mode | Wallpaper | Core/native khác nhau | Alpha outside / missing / legacy transparent | Changed từ legacy (Core = Native) | Kết quả |
| --- | --- | ---: | --- | ---: | --- |
| Off | Không | 0 | 0 / 0 / 613.068 | 0 = 0 | PASS |
| Off | Có | 0 | 0 / 0 / 613.068 | 289.073 = 289.073 | PASS |
| Transparent | Có | 0 | 0 / 0 / 613.068 | 288.919 = 288.919 | PASS |
| Frosted | Có | 0 | 0 / 0 / 613.068 | 288.919 = 288.919 | PASS |

Các ô còn lại của ma trận được chạy bằng harness/test có sẵn, không tạo fixture song song:

- Transparent/Frosted không wallpaper: `FrameAnnotatorTests.GlassWithoutWallpaper_AdjustsOnlyBaseSurfaceAlpha`, `Win32OverlayHostRenderTests.GlassWithoutWallpaper_AdjustsOnlyBaseSurfaceAlpha` và Node `transparent/frosted without wallpaper uses native base alpha and never creates an image`.
- Adaptive style bật/tắt: `ResultFrameComposerTests.AdaptiveStyleTrue_EmitsValidatedSampledColors`, `AdaptiveStyleFalse_EmitsNoColorFields_EvenWhenInputContainsThem` và validation mới trong `ResultStabilityHarness.MeasureComposition`.
- Static/moving/duplicate text: `ResultStabilityHarness`; số quyết định không đổi: static pre-rounding p95 X/Y/W/H `0,00011078548965143264 / 0,0001553708747618343 / 0,00012730034607383311 / 0,00019963261857597336`, moving lag p95/max `7,1054273576×10⁻¹⁵`, duplicate ambiguity 25/25, merge/identity event 0.
- Color/full-cover parity ba surface: `FrameAnnotatorTests.DrawBoxes_FullBoxCoversSourceAndUsesSampledColorPair`, `Win32OverlayHostRenderTests.DrawBoxes_CorePreviewAndNativeShareRectAndColorForOneFixture`, Node `full-cover sampled colors use the same stable box as preview and native` và Chromium `real Chromium composites the revisioned layer, rounds corners and preserves transparent outside alpha`.

Focused matrix C# gồm tám class liên quan: **135 total, 0 errors, 0 failed, 0 skipped**. Full Node suite: **122/122 pass**. Chromium screenshot tạm do chính test xóa trong `finally`.

### Stabilizer + sampler và annotate ~60 box

Mỗi hàng là 3 warm-up + 20 mẫu. “Combined avg” là avg của stabilizer+sampler cộng avg annotate; không cộng p95 vì p95 của hai đoạn độc lập không xấp xỉ p95 của tổng.

**Window A — không ghi được CPU sample đồng thời** (lần chạy đầu; giữ đủ số liệu, không được xem là controlled background evidence):

| Run | Stabilizer-only avg / p95 | Stabilizer+sampler avg / p95 | Combined avg | Annotate avg / p95 | Annotate min / max |
| --- | ---: | ---: | ---: | ---: | ---: |
| 1 | 11,692655 / 16,4526 ms | 11,599915 / 17,7231 ms | 43,120890 ms | 31,520975 / 35,3615 ms | 28,4470 / 40,6277 ms |
| 2 | 13,127025 / 15,6778 ms | 18,437240 / 23,4862 ms | 58,456255 ms | 40,019015 / 53,3836 ms | 29,7248 / 56,1625 ms |
| 3 | 11,971730 / 16,7876 ms | 11,200240 / 18,7218 ms | 39,090245 ms | 27,890005 / 29,8219 ms | 26,6469 / 31,9323 ms |

**Window B — có 9 CPU sample đồng thời** (chạy lại bằng `Start-Process` + `Get-Counter`; cả hai window đều được giữ):

| Run | CPU samples (3 mẫu/run) | Stabilizer-only avg / p95 | Stabilizer+sampler avg / p95 | Combined avg | Annotate avg / p95 | Annotate min / max |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 19,6789 / 26,7541 / 20,3616 % | 5,434965 / 7,1958 ms | 5,775195 / 8,7419 ms | 20,660875 ms | 14,885680 / 15,2283 ms | 14,1529 / 15,2705 ms |
| 2 | 37,1248 / 19,4799 / 16,6262 % | 5,028195 / 6,3432 ms | 6,282005 / 9,3806 ms | 20,560135 ms | 14,278130 / 14,8502 ms | 13,8921 / 14,8798 ms |
| 3 | 30,3145 / 22,6609 / 18,5799 % | 4,870405 / 5,8644 ms | 5,584330 / 8,2597 ms | 19,802040 ms | 14,217710 / 14,4669 ms | 13,8337 / 14,7512 ms |

Tất cả six run có JPEG 78.336 B. Chín mẫu CPU của Window B: mean **23,509%**, min **16,6262%**, max **37,1248%**. Window A không có mẫu đồng thời nên không suy ra tải nền từ số timing.

### Initial verdict gate (superseded by the controlled protocol below)

- **Annotate-only average gate ≤40 ms:** 5/6 run đạt; Window A run 2 là **40,019015 ms**, vượt 0,019015 ms. Vì vậy không thể tuyên bố gate ổn định trên toàn bộ evidence đã ghi.
- **Nếu gate được hiểu là stabilizer+sampler+annotate:** Window A run 1/run 2 là **43,120890 / 58,456255 ms**, đều vượt; Window B đạt 19,802040–20,660875 ms. Cách hiểu rộng này cũng không đạt ổn định.
- P95 đã được ghi cho từng đoạn và từng run. Không sửa production constant/renderer để “chạy lại tới khi xanh”; kết quả fail được giữ và báo là gate blocked/concerned.
- So với T007 (annotate avg 24,562840–31,514330 ms, p95 26,1152–39,8001 ms), Window B nhanh hơn rõ nhưng Window A chậm hơn và có một avg vượt ngưỡng; nguyên nhân khác biệt môi trường chưa được xác lập, nên không chọn window thuận lợi để tuyên bố pass.

### Suite/build và skip

- Full C#: **1959 total, 0 errors, 0 failed, 2 skipped, 2 not run, 62,696 s**.
- Skip không tính pass: `OcrLoop_RealSidecar_FakeSource_EmitsTwoJsonLines` và `Ocr_RealSidecar_EndToEnd_PrintsSpotsJson` — PaddleOCR import/model warm-up không khả dụng.
- `ServeM4IntegrationTests...` được runner báo PASS nhưng output ghi `SKIPPED (env): ... sidecar not available`; không tính là real OCR verification. Hai case “Not Run” không được console nêu tên.
- Full Node: **122 tests, 122 pass, 0 fail, 0 skip**.
- Frontend `npm run build`: exit 0; còn warning có sẵn về `__dirname` trong Vite config và các font URL resolution lúc build.
- Release solution build: **0 errors, 399 warnings**; warning là backlog analyzer/WinRT/xUnit hiện có.
- Không cài PaddleOCR/tạo `.venv`, không chạy manual game, không claim T032 hay game+streaming acceptance.

### Lệnh chính

```powershell
# Harness/focused matrix
dotnet build "ReTran.Tests/ReTran.Tests.csproj" --nologo -p:WindowsAppSdkBootstrapInitialize=false -clp:ErrorsOnly
dotnet "ReTran.Tests/bin/Debug/net10.0-windows10.0.19041.0/ReTran.Tests.dll" -class "RetranCore.Tests.FrameAnnotatorTests" -class "ReTran.Tests.Win32OverlayHostRenderTests" -class "ReTran.Tests.OverlayLayoutTests" -class "ReTran.Tests.OverlayFeedServerTests" -class "RetranCore.Tests.ResultFrameComposerTests" -class "RetranCore.Tests.GameResultStyleSamplerTests" -class "ReTran.Tests.Perf.AppearanceCrossSurfaceGateTests" -class "ReTran.Tests.Perf.ResultStabilityHarness" -noAutoReporters -noLogo -noColor

# Full C#
dotnet "ReTran.Tests/bin/Debug/net10.0-windows10.0.19041.0/ReTran.Tests.dll" -noAutoReporters -noLogo -noColor -longRunning 30

# Full Node / frontend / Release
node --test "ReTran.Tests/Overlay/overlay-renderer.test.cjs" "ReTran.Tests/Overlay/overlay-browser.test.cjs" "ReTran.Tests/Overlay/published-acceptance-oracle.test.mjs" "ReTran.Tests/Overlay/obs-dom-probe.test.mjs" "ReTran.UI/vite-project/tests/theme-manager.test.mjs" "ReTran.UI/vite-project/tests/settings-modal.test.mjs" "ReTran.UI/vite-project/tests/appearance.test.mjs"
npm run build # từ ReTran.UI/vite-project
dotnet build "ReTran Project.slnx" -c Release
```

Raw evidence tạm: `%LOCALAPPDATA%\Temp\opencode\retran-t010-perf\`, `retran-t010-perf-cpu\`, `retran-t010-cross-surface\` (đã xóa sau khi đọc số liệu), `retran-t010-fullsuite\`, `retran-t010-node\`, `retran-t010-frontend\`, `retran-t010-release\`; không commit các file này.

---

## T010 follow-up — controlled six-batch protocol (2026-12-24)

### Ruling và gate binding

- Tổng avg của stabilizer+sampler và annotate chỉ là **diagnostic**, không phải gate mới.
- Gate binding được đo riêng từng rendering segment: **mỗi batch phải có annotate-only avg ≤40 ms và stabilizer+sampler avg ≤40 ms**. Không cộng p95 của hai đoạn tuần tự.
- Window A/B ở trên được giữ nguyên làm evidence lịch sử. Window A vẫn thiếu CPU sample đồng thời nên không được dùng làm controlled evidence; Window B có nine samples.
- Protocol mới gồm sáu batch; mỗi batch là một `dotnet` test-host process mới, isolated `TEMP`/`TMP`, một test method và `-parallelMode none`.

### Binary state và harness switch

Build test project một lần trước protocol:

```powershell
dotnet build "ReTran.Tests/ReTran.Tests.csproj" --nologo -p:WindowsAppSdkBootstrapInitialize=false -clp:ErrorsOnly
```

Kết quả: **0 errors, 399 warnings**. Git HEAD tại thời điểm build: `ecf0b06bbef8f0c56cee2321f7f774088105da22`; working tree chứa thay đổi harness chưa commit của follow-up này. SHA256 của `ReTran.Tests.dll`: `8A9A6EB9F635CB1B137DA94FCCC75C4D13601776BF00B4C8D9ECA77E8FC4C011`.

`ResultStabilityHarness.Baseline_MeasuresAndWritesRequiredEvidence` có test-only switch `RETRAN_T010_ORDERED=ordered`. Khi bật, nó ghi `result-stability-t010-protocol.json` với thứ tự:

1. annotate-only trước mọi composer work trong process;
2. stabilizer-only;
3. stabilizer+sampler;
4. annotate sau composer.

Mỗi segment ghi distribution, GC generation counts, allocated bytes, private/working set và total processor time trước/sau. Đường đo production không đổi; chỉ harness được mở rộng.

Driver tạm: `%LOCALAPPDATA%\Temp\opencode\retran-t010-protocol\invoke-batch.ps1`, SHA256 `ECF80B6FBC442873F87ED0C5F35F82AC25A5E5A034CA321A222D8A78C92D8DA3`. Driver không dùng `Start-Job`/`Receive-Job`; nó gọi `Get-Counter` trực tiếp, ghi `cpu-samples.json`, đọc lại và yêu cầu ít nhất seven samples trước khi ghi summary.

Lệnh gọi Batch 1:

```powershell
& "C:\Users\trucn\AppData\Local\Temp\opencode\retran-t010-protocol\invoke-batch.ps1" `
  -Batch 1 `
  -Root "C:\Users\trucn\AppData\Local\Temp\opencode\retran-t010-controlled" `
  -Repository "D:\Code\ReTran Project" `
  -Dll "ReTran.Tests/bin/Debug/net10.0-windows10.0.19041.0/ReTran.Tests.dll" `
  -BinaryHash "8A9A6EB9F635CB1B137DA94FCCC75C4D13601776BF00B4C8D9ECA77E8FC4C011" `
  -GitHead "ecf0b06bbef8f0c56cee2321f7f774088105da22"
```

Batches 2–6 dùng cùng script/arguments với `-Batch 2..6`, chạy tuần tự; mỗi lần đều là fresh test-host process.

### Sáu kết quả controlled

Mỗi hàng: 3 warm-up + 20 mẫu cho từng distribution. CPU là eight samples/batch: 3 trước, 2 trong và 3 sau.

| Batch | Process wall | CPU avg / min / max | Annotate-only avg / p95 | Stabilizer-only avg / p95 | Stabilizer+sampler avg / p95 | Annotate sau composer avg / p95 | Sau − trước |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 2046.411 ms | 17.2701 / 9.2584 / 25.5816 % | 14.415795 / 15.5021 ms | 7.530400 / 9.6081 ms | 7.264220 / 10.4854 ms | 14.831730 / 17.6209 ms | +0.415935 ms |
| 2 | 2038.539 ms | 21.1172 / 9.5679 / 32.0664 % | 15.301475 / 15.9059 ms | 5.380975 / 7.1867 ms | 5.433650 / 8.1253 ms | 14.793325 / 15.6477 ms | −0.508150 ms |
| 3 | 2015.856 ms | 16.1183 / 11.1114 / 25.1570 % | 14.905055 / 15.3223 ms | 4.797890 / 5.8381 ms | 6.007110 / 10.0785 ms | 16.184395 / 22.4907 ms | +1.279340 ms |
| 4 | 2010.379 ms | 21.8266 / 12.2758 / 45.6221 % | 15.790030 / 17.8469 ms | 5.112945 / 6.4257 ms | 5.800800 / 8.2020 ms | 18.326625 / 22.7103 ms | +2.536595 ms |
| 5 | 2020.693 ms | 18.1294 / 11.5466 / 26.6480 % | 14.657745 / 15.4544 ms | 7.369710 / 8.8983 ms | 7.587580 / 10.8642 ms | 15.259700 / 18.0368 ms | +0.601955 ms |
| 6 | 2030.630 ms | 15.7555 / 11.1412 / 19.3729 % | 15.294215 / 18.2497 ms | 7.879685 / 9.7552 ms | 8.712740 / 12.8946 ms | 14.744950 / 15.4221 ms | −0.549265 ms |

Tất cả six batches exit 0. JPEG luôn 78.336 B. Aggregate:

- Annotate-only avg: min **14.415795 ms**, max **15.790030 ms**, mean **15.060719 ms**; p95 range **15.3223–18.2497 ms**.
- Stabilizer+sampler avg: min **5.433650 ms**, max **8.712740 ms**, mean **6.801017 ms**; p95 range **8.1253–12.8946 ms**.
- Stabilizer-only p95 range: **5.8381–9.7552 ms**.
- Annotate sau trừ trước: mean **+0.629402 ms**, range **−0.549265 đến +2.536595 ms**.
- 48 CPU samples: mean **18.3695%**, min **9.2584%**, max **45.6221%**; phase means before/during/after là **16.2697 / 24.1229 / 16.6337%**.

### CPU persistence proof

Mỗi batch có `cpu-samples.json` riêng, đọc lại thành công và chứa đúng 3 before + 2 during + 3 after samples:

| Batch | Bytes | SHA256 |
| ---: | ---: | --- |
| 1 | 1408 | `052417DB4003B514BEB20D1699FEC435894A5398EDB9E1DA9AFFA42EAB661CA5` |
| 2 | 1409 | `45F1FBB8306F1A8F114ACD95DC01C36A7730AA1BEF1E67E190311A909BC46F15` |
| 3 | 1408 | `A2407BFF6B404773165E5079519D2161A948F0F4135D0A547FFFA9A2564A38E7` |
| 4 | 1410 | `646F0FB0E6DB40CF1163F6C5BED3F1DD3967A33B299812F2774601F3E3E679BB` |
| 5 | 1408 | `2A08727F81647AECC1EA387CB8C08B1A7F87BC239095D2558F4BE2107466FD73` |
| 6 | 1410 | `04AF55A42B490D08558C70D9703D2242FDA0CD2F490877FA13CE00C52DB3CF4A` |

### Root-cause của Window A/B variance

- Ordered probe cùng binary loại giả thuyết **prior composer work/GC/order** là nguyên nhân chính: annotate sau composer chỉ chậm hơn annotate trước trung bình **0.629 ms**, cực đại **2.537 ms**; cả hai đều xa ngưỡng 40 ms.
- Annotate trước composer ghi nhận xấp xỉ cùng lượng allocation (**22.470–22.477 MiB**) và GC delta **1/1/1**; annotate sau composer ghi nhận **22.365–22.370 MiB** và **0/0/0**. Sampler ghi nhận **32.075–32.114 MiB** và thường **3/1/0**. Private/working set delta trong summary bằng 0. Không có dấu hiệu composer để lại GC pressure đủ lớn làm annotate chậm như Window A.
- Window B (annotate avg 14.217710–14.885680 ms) phù hợp với controlled protocol (14.415795–15.790030 ms). Window A (27.890005–40.019015 ms) chậm hơn xấp xỉ 1.9–2.6 lần nhưng không có CPU sample đồng thời.
- Kết luận có bằng chứng: variance không đến từ thứ tự composer/GC trong test host. Nguyên nhân còn lại nằm ở môi trường/tải nền hoặc trạng thái máy thời điểm Window A, nhưng không thể xác định chính vì CPU evidence đã mất do `Start-Job`/`Receive-Job` path. Đây là methodology defect đã được ghi rõ và không được sửa bằng cách bỏ run.

### Final gate verdict

- **PASS theo corrected controlled protocol:** 6/6 annotate-only avg ≤40 ms và 6/6 stabilizer+sampler avg ≤40 ms.
- P95 đã được ghi cho từng segment, không dùng median/best-of/cherry-picking.
- Verdict **BLOCKED** ban đầu được thay thế bằng PASS của protocol có kiểm soát này; Window A/B vẫn được giữ làm historical evidence và Window A vẫn bị đánh dấu thiếu controlled CPU evidence.
- Không sửa production behavior/constants để chạy lại.

### Verify sau harness follow-up

- Full C#: **1959 total, 0 errors, 0 failed, 2 skipped, 2 not run, 60.866 s**.
- Full Node: **122 tests, 122 pass, 0 fail, 0 skip, 9.2305 s**.
- Frontend build: **exit 0**, vẫn còn các font/Vite config warnings có sẵn.
- Release solution build: **0 errors, 399 warnings, 16.84 s**.
- PaddleOCR vẫn unavailable; hai skip không tính pass. Không chạy game/streaming/T032.

Raw evidence controlled: `%LOCALAPPDATA%\Temp\opencode\retran-t010-controlled\`, `%LOCALAPPDATA%\Temp\opencode\retran-t010-controlled-fullsuite\`, `retran-t010-controlled-node\`, `retran-t010-controlled-frontend\`, `retran-t010-controlled-release\`; không commit các file này.

---

## ONNX-OCR — engine in-process C# (2026-12-29)

### Phạm vi và máy đo

- **Đối tượng:** `ReTran.Core.Ocr.Onnx.OnnxOcrEngine` — engine ONNX in-process (det + rec, batch ≤ 8, CTC decode) đã wire sau cờ `ocrEngine: "onnx"` trong `%LOCALAPPDATA%\ReTran\core\config.json` (sidecar Python vẫn là mặc định). Benchmark: `Tools/Perf/onnxocrbench/` (project console mới, KHÔNG nằm trong slnx — pattern `annotbench`), gọi thẳng `engine.Spot`, **không qua RPC/shared memory**.
- **Máy:** i5-13400F (10C/16T), RTX 5060 Ti, Windows 11 build 26300, .NET 10.0.16. Bench build **Release** (khớp methodology spike Task 0; khác annotbench vốn ghim Debug để khớp binary probe). Tải nền **không cô lập** — số có biến động giữa các run, ghi rõ ở từng bảng.
- **Model:** `PP-OCRv6_small_det` (`inference.onnx` 9.880.512 B) + `PP-OCRv6_small_rec` (21.159.378 B) — ONNX chính thức HF `PaddlePaddle/*_onnx`, **cùng byte với model spike Task 0** (size xác minh khi copy); staged tại `%TEMP%\opencode\retran-onnx-bench-models\<name>\inference.onnx|inference.yml`. Bench có đường tự download qua `OnnxModelManager` + `HuggingFaceOnnxModelDownloader` khi model thiếu (network được phép cho tool đo) — run chính thức dùng model staged, **đường download không được exercise** trong lần này.
- **Frame synthetic** (System.Drawing, chữ trắng nền đen, ASCII, render một lần rồi đo lại frame đó):
  - `main1080` 1920×1080 + `main1440` 2560×1440: **12 dòng**, width thực đo 52→712 px (font 24–36 px) — batch rec đầu tiên gom 8 box width 52–712 px, zero-pad về maxW ⇒ **exercise đúng scenario carry Task 6 review #1** (box ngắn cạnh box dài trong cùng batch).
  - `smalltext` 1280×720: **6 dòng 16–20 px**, width 85–349 px — det vẫn downscale ~0,575 về DetMaxSide 736 nên nearest-neighbor resize được exercise (carry #5).
- **Protocol:** warm 3 + đo 10 (mỗi EP × frame); p50 = `times[reps/2]` (upper median — cùng convention annotbench). 3 run độc lập cùng models/frames; bảng chính thức = run `t11` (`--ep both`), run `t11dml` (`--ep dml`) cho số RAM "1 cặp" sạch của DML.

### Latency / frame (avg / p50 / min / max ms; boxes = spots/khung)

| EP | Frame | avg | p50 | min | max | boxes/khung |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| CPU | main1080 1920×1080 | 3589,2 | 3569,2 | 3250,9 | 4201,9 | 12,0 |
| CPU | main1440 2560×1440 | 3434,7 | 3373,7 | 3103,5 | 4011,7 | 12,0 |
| CPU | smalltext 1280×720 | 2327,1 | 2266,9 | 2068,6 | 2676,0 | 6,0 |
| **DML** | **main1080 1920×1080** | **253,0** | **254,4** | **242,6** | **267,5** | **12,0** |
| DML | main1440 2560×1440 | 240,7 | 241,0 | 238,2 | 244,9 | 12,0 |
| DML | smalltext 1280×720 | 154,7 | 155,0 | 150,7 | 156,9 | 6,0 |

- **Biến giữa 3 run (DML main1080 p50): 377,6 / 254,4 / 275,3 ms**; CPU main1080 p50: 3473,0 / 3569,2 ms. Run chính thức (254,4) là lượt máy tương đối rảnh; dưới tải nền cao p50 vượt 333 ms — đọc kèm mục Đối chiếu budget.
- **DML 1440p ≈ 1080p** (241 vs 253 ms): det input bị cap ở DetMaxSide 736 (cùng kích thước tensor ở cả hai độ phân giải) và crop rec cắt từ frame gốc theo cỡ chữ nên không đổi — độ phân giải frame không phải đòn bẩy latency; số box/mật độ chữ mới là.
- Spike Task 0 đo ~29 ms/khung là **1 box hẹp** (rec 1 crop 320 px); frame 12 box này có 2 batch rec (8 + 4 crop, width tới ~690 px) ⇒ 240–380 ms là số thực của nội dung dày chữ, không mâu thuẫn spike.
- CPU EP ~2,3–3,6 s/khung (~0,3–0,4 fps) — chỉ đủ làm **fallback** khi DirectML lỗi (engine tự fallback kèm warning), không phải đường production.
- Cold: lần `Spot` đầu gồm load 2 session + compile kernel DML (bench warm absorb; **chưa đo riêng** — khác sidecar có warmup fire-and-forget khi `core.start`; đường onnx chưa có warmup tương đương — known gap).

### Batch padding nhiều dòng (carry Task 6 review #1)

Frame main (12 dòng, batch đầu = 8 box width **52–712 px** zero-pad về maxW 712):

| EP | Frame | Vẽ | Tìm được | Non-empty | Exact text |
| --- | --- | ---: | ---: | ---: | ---: |
| CPU | main1080 | 12 | 12 | 12 | 11 |
| DML | main1080 | 12 | 12 | 12 | 11 |
| CPU/DML | main1440 | 12 | 12 | 12 | 11 |
| CPU/DML | smalltext | 6 | 6 | 6 | 3 |

- **Không có text rỗng bất thường** — dấu hiệu pad sai (box ngắn trong batch wide bị CTC đọc thành rỗng/rác) **không xuất hiện**: box ngắn nhất 52 px pad lên 712 px vẫn decode exact (`OK`, `Inventory`, `HP 85 / 100`… đúng trên cả hai EP).
- Dòng duy nhất lệch (cả hai EP, cùng một kiểu garbage): `The quick brown fox jumps over the lazy dog` → `he quic rw   v  l g` — **lỗi rec chất lượng trên dòng dài nhất, không phải lỗi padding** (nếu pad sai thì các box ngắn cùng batch sẽ vỡ trước; chúng exact). CPU và DML cho cùng kết quả từng dòng ⇒ nhất quán EP.
- Verdict: **padding zero-pad hoạt động đúng** trên frame ≥8 box width khác nhau.

### Small-text accuracy (carry Task 6 review #5) + so chéo Paddle

Cùng frame `smalltext` (6 dòng 16–20 px), ONNX dùng nearest-neighbor resize cho det; Paddle sidecar (cùng cặp model v6 small, `device=cpu` + `enable_mkldnn=false` vì Paddle#77340 — đường bilinear của PaddleOCR) là reference:

| Dòng (vẽ) | ONNX CPU = DML | Paddle reference |
| --- | --- | --- |
| `quick brown` | ✓ exact | ✓ exact (0,978) |
| `The lazy dog sleeps` | ✓ exact | ✓ exact (0,999) |
| `Pack my box with five dozen liquor jugs` | ✗ `Pack my bx wit five ozen liquor jugs` | ✓ exact (0,987) |
| `HP 100 / 100` | ✗ `HP 100 /100` | ~`HP 100/100` (mất 1 space) |
| `Press any key` | ✓ exact | ✓ exact (0,999) |
| `sphinx of black quartz, judge my vow` | ✗ `sphinx of black quarz,jge my vow` | ✓ exact (0,987) |

- **Parity CPU vs DML: 6/6 dòng giống hệt nhau** ⇒ chênh lệch chất lượng **không phải do execution provider**.
- **ONNX 3/6 exact vs Paddle 5/6 exact (+1 variant space)** trên chữ 16–20 px: nearest-neighbor resize (downscale ~0,575) làm mất chi tiết nét chữ → rec đoán sai ký tự. Đây là **hạn chế thật của engine hiện tại với chữ nhỏ**, ghi nhận để đối chiếu khi cân nhắc bilinear resize cho det (việc riêng — ngoài scope task này). Với chữ cỡ UI thường 24–36 px (frame main) ảnh hưởng nhỏ: 11/12 exact.
- Đường GPU sidecar (`ReTran.Core.exe ocr`) **không chạy được** trên máy này: `cudnn64_9.dll` error 126 (blocker đã ghi từ 2026-11-23, §Settings/Setup reliability) — không cài/sửa dependency theo scope; cross-check dùng đường CPU của chính sidecar (cùng model, cùng resize pipeline của Paddle).
- Paddle CPU wall 7,6 s gồm load model — **không phải** số throughput; so throughput sidecar vẫn là §OCR model A/B (v6 small GPU median 352,5 ms).

### RAM (GetProcessMemoryInfo/psapi — cùng API `Get-Process`; đọc sau full GC, steady-state sau 39 lần Spot)

| Stage | private MB | workingSet MB | peak WS MB |
| --- | ---: | ---: | ---: |
| baseline (chưa có session) | 61,8 | 89,8 | 89,8 |
| **1 cặp CPU (det+rec, CPU EP)** | **622,7** | **441,7** | 585,5 |
| **1 cặp DML (run riêng `--ep dml`)** | **1034,2** | **564,4** | 749,3 |
| Giữ cả 2 cặp (upper bound) | 1251,3 | 835,4 | 888,0 |

- **Dự kiến của spike ("dưới 265 MB với 4 session") đã lộ rõ là optimistic**: số đo sau khi arena inference đã phình (steady-state), trong khi spike đo ngay sau load. Ngoài ra run đầu của bench chứng minh `Process.PrivateMemorySize64` **bị cache** (62,5 MB giống hệt mọi stage) — phải đọc live bằng psapi hoặc `Process` instance mới; bench đã dùng psapi.
- So mục tiêu **< 500 MB RAM**: CPU pair workingSet 441,7 **PASS** nhưng private 622,7 **FAIL**; DML pair workingSet 564,4 **FAIL** (sát) + private 1034,2 **FAIL**. So với sidecar Paddle GPU ~2 GB (§M5-fix / §OCR model A/B) thì in-process nhẹ hơn ~2–3,5×, nhưng **chưa đạt mục tiêu RAM** — nguyên nhân: arena ORT CPU + allocator DML staging trong process; hướng xử lý (SessionOptions arena/thread tuning, IOBinding) là việc riêng sau khi engine thành mặc định.
- VRAM **chưa đo trực tiếp** (driver này không có per-process GPU counter — hạn chế đã ghi §OCR model A/B note 3); weights det 9,9 + rec 21,2 MB + activation ⇒ về mặt cấu trúc rất xa mức 1 GB (spike ghi nhận), nhưng đây là suy luận, không phải số đo.

### GC pressure / MB mỗi frame (carry Task 6 review #2)

`GC.GetAllocatedBytesForCurrentThread` trên 10 frame đo (managed allocation, thread gọi — không tính native/GPU):

| Frame | MB/frame | Ghi chú |
| --- | ---: | --- |
| main1080 | **39,90** | giống hệt CPU và DML |
| main1440 | **39,69** | giống hệt CPU và DML |
| smalltext | **21,05** | giống hệt CPU và DML |

- Allocation **không phụ thuộc EP** — toàn bộ nằm ở đoạn managed chung: `PrepareDetInput` (float[] det input), `detOut.ToArray`, crop `byte[]`, batch tensor `float[B×3×48×maxW]`, và `recOut.ToArray` (lớn nhất — tỉ lệ batch × seq × 18710 classes). Estimate của review Task 6 (~24 MB rec + 1,4 MB batch + 2,2 MB detOut ≈ 27,6 MB trên frame của họ) cùng bậc với 39,9 MB ở đây — frame này có dòng rộng hơn (712 px).
- Đây là **baseline để đối chiếu sau tối ưu** (giảm `recOut.ToArray`/batch fill là ứng viên số một khi cần); chưa tối ưu trong task này.

### Đối chiếu budget (AGENTS.md)

| Budget row | Budget | Measured (ONNX in-process, Release, máy có tải nền) | Verdict |
| --- | --- | --- | --- |
| OCR throughput | ~3 fps (≤ ~333 ms/khung) | DML: p50 **241–275 ms** lượt máy rảnh (~3,6–4,1 fps), p50 377,6 ms lượt nền cao; CPU EP: 2,3–3,6 s | **DML ≈ PASS biên** (đạt khi máy tương đối rảnh, vượt dưới tải nền); **CPU EP FAIL** (chỉ fallback) |
| OCR VRAM | < 1 GB | chưa đo trực tiếp (hạn chế driver); weights ~31 MB + activation | **chưa kết luận** (suy luận: rất xa 1 GB) |
| Tổng RAM (phần OCR) | < 500 MB | CPU pair: WS 441,7 / private 622,7 MB; DML pair: WS 564,4 / private 1034,2 MB | **FAIL private (cả 2 EP); WS: CPU PASS, DML FAIL sát** — nhẹ hơn sidecar ~2 GB nhưng chưa đạt target; open item tối ưu arena/allocator |
| Annotate/IPC/capture | (không đổi bởi task này) | — | N/A — benchmark này chỉ đo tầng OCR |

**Đọc chung:** engine in-process đạt tốc độ gần budget trên DML với frame dày chữ (12 box) và nhất quán EP về chất lượng; điểm chưa đạt là **RAM** (private bytes vượt target trên cả hai EP) và **chữ nhỏ 16–20 px** (NN resize thua Paddle reference 3/6 vs 5/6 exact). Cả hai là đầu vào cho các task tối ưu/sửa resize tương lai — không che, không làm tròn.

### Cách bật engine (flag) + known gaps

- **Bật:** sửa tay `%LOCALAPPDATA%\ReTran\core\config.json` thành `{"ocrEngine": "onnx"}` (case-insensitive; **không có toggle UI trong đợt này**). Mặc định `"sidecar"`. Tuỳ chọn thêm `"onnxModelsDir"` (null = `<modelsRoot>/official_onnx`, cùng rule với `Program.DefaultOnnxModelsDir`).
- **Wizard** khi cờ onnx: bỏ qua probe venv/uv + paddle `official_models` và bypass cổng GPU compute-capability (`SetupOcrEngine.IsOnnx` đọc `core\config.json`; wizard không bao giờ ghi file cấu hình).
- **Known gaps (việc riêng tương lai):** (1) `ArtifactsPresent` **chưa probe model onnx tồn tại** (model nằm thư mục riêng `official_onnx`, bước tải của wizard bỏ qua); (2) preselection màn det/rec **vẫn quét paddle `official_models`**; (3) chưa có warmup fire-and-forget cho đường onnx (lần Spot đầu trả chi phí load session + compile DML); (4) chưa có toggle UI.

### Hạn chế đo (đọc trước khi dùng số)

1. **Frame synthetic một tĩnh** — đo lại cùng frame (nội dung không đổi); số thực tế sẽ khác theo mật độ/độ rộng chữ thật (mô hình chi phí: số box và width crop quyết định, không phải độ phân giải frame).
2. **Tải nền không cô lập** — DML main1080 p50 dao động 254–378 ms qua 3 run; verdict throughput ghi theo dải, không chọn run đẹp nhất.
3. **Matched/exact theo normalization** (trim + lowercase + gộp space) — OCR lỗi dấu câu/space tính là không exact (ví dụ `HP 100 /100`); Ground-truth là text đã vẽ.
4. **RAM = process bench** (gồm ~30 MB frame/bitmap + runtime .NET) — xấp xỉ footprint tầng OCR trong Core thật (Core cũng giữ frame BGRA ~8 MB ở 1080p); không cộng dồn App/WebView.
5. **MB/frame chỉ tính managed allocation thread gọi** — native ORT/DML staging không nằm trong số này.
6. **VRAM không đo được per-process** trên driver này (xem §OCR model A/B note 3).
7. Run đầu tiên (label `t11`, 04:59) có **số RAM sai** (Process counter cache — 62,5 MB mọi stage); run đó bị loại khỏi số RAM, latency/padding/alloc của nó nhất quán với run chính thức. CSV run lỗi **không** được commit.

### Lệnh reproduce

```powershell
# 1) Models: staged sẵn tại %TEMP%\opencode\retran-onnx-bench-models\<PP-OCRv6_small_det|_rec>\
#    (copy từ spike %TEMP%\opencode\retran-onnx-spike\det|rec, đổi tên theo catalog) — HOẶC bỏ
#    --models-dir để bench tự download về %LOCALAPPDATA%\ReTran\models\official_onnx (network OK).
# 2) Bench chính thức (cả 2 EP + parity + RAM stages; --png-dir xuất frame cho cross-check):
dotnet run -c Release --project Tools/Perf/onnxocrbench -- `
  --models-dir "C:\Users\trucn\AppData\Local\Temp\opencode\retran-onnx-bench-models" `
  --label t11 --png-dir "C:\Users\trucn\AppData\Local\Temp\opencode\retran-onnx-bench-png"
# 3) RAM "1 cặp" sạch của DML (run riêng, không giữ cặp CPU):
dotnet run -c Release --project Tools/Perf/onnxocrbench -- `
  --models-dir "C:\Users\trucn\AppData\Local\Temp\opencode\retran-onnx-bench-models" `
  --label t11dml --ep dml
# 4) Cross-check Paddle (accuracy reference chữ nhỏ — script throwaway, venv read-only):
$env:PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK = "True"
$env:PADDLE_PDX_CACHE_HOME = "D:\Code\ReTran Project\ReTran.OCR\models"
uv run --frozen --project ReTran.OCR python "C:\Users\trucn\AppData\Local\Temp\opencode\retran-onnx-bench-png\paddle_crosscheck.py"
#    (script: PaddleOCR v6 small det+rec, device="cpu", enable_mkldnn=False — Paddle#77340;
#     đường GPU sidecar bị chặn cudnn64_9.dll error 126 từ 2026-11-23, không sửa dependency)
```

CSV chính thức: `Tools/Perf/data/onnxocrbench_t11_20261229_050822.csv` (cả 2 EP, run chính thức) và `Tools/Perf/data/onnxocrbench_t11dml_20261229_051057.csv` (RAM cặp DML). Run lỗi RAM (04:59) không commit.

---

## ONNX-OCR update — rec dynamic width + det bilinear (2026-12-30)

### Điều gì thay đổi

Hai fix parity với reference Paddle, sau khi probe từng-crop xác nhận bằng chứng (`RETRAN_REC_PROBE`, code tạm đã xoá):

1. **Rec dynamic width (fix chính).** `OcrRecDecode.CropWarp` cũ nén cứng mọi crop về ≤ 320 px (`MaxRecWidth`); probe xác nhận 8/12 dòng main1080 bị nén (nặng nhất 708×37 → 320, squeeze 2,87×). Reference Paddle (`resize_norm_img` trong predict) **không bao giờ nén**: batch tensor được **mở rộng** theo `max_wh_ratio` lớn nhất của batch (`imgW = int(imgH * max_wh_ratio)`, khởi đầu từ ratio danh nghĩa 320/48), crop giữ aspect rồi pad phải. Fix: `CropWarp` nhận `maxOutW` (mặc định 320 giữ hành vi cũ cho caller khác), engine truyền cap 4096 (chỉ chống quad suy biến) + giữ sàn batch width ở 320 như reference.
2. **Det bilinear resize.** `PrepareDetInput` đổi nearest-neighbor → bilinear pixel-center (đúng đường `INTER_LINEAR` của Paddle; frame 1:1 giữ nguyênExact nhờ mapping pixel-center). Riêng nó không cải thiện smalltext (3/6 → 3/6) nhưng sửa đúng lệch với reference, chi phí 0 — giữ lại.

### Số đo sau fix (label `recdyn`, cùng máy/protocol §ONNX-OCR 2026-12-29, models tự re-download cùng byte)

| EP | Frame | avg | p50 | min | max | exact |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| DML | main1080 | 342,4 | **343,8** | 315,9 | 376,8 | 11/12 |
| DML | main1440 | 381,1 | 379,8 | 352,0 | 426,4 | 11/12 |
| DML | smalltext | 205,7 | 201,6 | 194,3 | 231,9 | **5/6** |
| CPU | main1080 | 1073,7 | 1068,7 | 986,1 | 1163,9 | 11/12 |
| CPU | smalltext | 596,4 | 616,7 | 480,1 | 738,2 | 5/6 |

- **Smalltext 3/6 → 5/6 exact — hết mất ký tự giữa từ** (`Pack my bx wit five ozen…` và `sphinx of black quarz,jge my vow` cũ giờ exact); đạt **parity với Paddle sidecar reference (5/6)**. Mismatch còn lại duy nhất: `HP 100 / 100` → `HP 100 /100` (thiếu 1 space — Paddle reference cũng mất space tương tự) — lỗi chính tả mức dấu câu của rec, không phải preprocessing.
- main1080/main1440 giữ 11/12; mismatch duy nhất `HP 85 / 100` → `HP 85／ 100` (fullwidth slash) — không đổi so với t11.
- Parity CPU vs DML: **6/6 dòng smalltext giống hệt nhau** (như t11).
- **Latency tăng ~90–130 ms so với t11/bilinear** (DML main1080 p50 254→344 ms): rec batch tensor giờ rộng thật (dòng 712 px → crop ~920 px thay vì nén 320) + CTC seq dài hơn. Đây là giá của correctness; vẫn quanh budget ~3 fps (333 ms) — p50 344 ms hơi vượt (~3%), trong dải biến động đã ghi của t11 (254–378). Không tối ưu thêm trong đợt này.
- RAM trong run này (`cpu_pair` private 1041,8 MB) **không so sánh được** với bảng t11 — models re-download trong run làm phình stage; số RAM chính thức vẫn là bảng §ONNX-OCR 2026-12-29, mục tiêu <500 MB vẫn FAIL (open item).
- Alloc: main1080 95,0 MB/frame (t11: 39,9) — tăng theo batch tensor/`recOut.ToArray` rộng hơn; vẫn là ứng viên tối ưu số một khi cần.

### Kết luận

Nguyên nhân gốc chữ nhỏ mất ký tự đã chốt: **nén width crop rec về 320** (không phải det resize, không phải EP). Chữ cỡ 16–20 px giờ ngang parity sidecar; det bilinear là fix parity phụ. Hai mục mở từ t11 giữ nguyên: RAM <500 MB, wizard probe onnx.

CSV: `Tools/Perf/data/onnxocrbench_recdyn_20261230_123446.csv`.
