# Khảo sát nguồn tải model ONNX cho PP-OCR (ReTran)

> Ngày: 2026-12-28. Mục đích: chuẩn bị chuyển OCR sidecar (Paddle format) sang ONNX in-process trong C#.
> Mọi URL dưới đây đã được fetch/xác minh trực tiếp trong phiên này (trừ các mục ghi rõ "chưa xác minh").
> Trạng thái dự án lúc khảo sát: paddleocr 3.7 / paddlex 3.7.2, model Paddle format tải qua paddlex `official_models`.

## 1. Tóm tắt kết luận

1. **15/17 model trong catalog đã có ONNX CHÍNH THỨC** trên HuggingFace org `PaddlePaddle`, repo dạng `{model}_onnx`, license **Apache-2.0** trên từng repo. Chỉ `chinese_cht_PP-OCRv3_mobile_rec` là **không có** ONNX chính thức.
2. Danh sách ONNX chính thức trùng khớp với `ONNX_SUPPORTED_MODELS` trong source paddlex (`paddlex/inference/utils/official_models.py`) — tức đây chính là nguồn mà paddleocr/paddlex dùng khi chạy `engine="onnxruntime"`.
3. **Nguồn cộng đồng uy tín: RapidOCR (RapidAI)** — model zoo ONNX trên ModelScope (`RapidAI/RapidOCR`), có đủ det/rec PP-OCRv6 (tiny/small/medium) + rec PP-OCRv5 multilingual + chinese_cht v3. License: `python/MODEL_LICENSES.md` tuyên bố **mọi model đăng ký trong `default_models.yaml` đều Apache-2.0** (gồm cả bản convert ONNX), cho phép thương mại.
4. **Paddle-format chính thức** (nguồn đang dùng): BOS CDN `https://paddle-model-ecology.bj.bcebos.com/paddlex/official_inference_model/paddle3.0.0/{model}_infer.tar` + repo HF `PaddlePaddle/{model}`.
5. **paddle2onnx 2.1.0** (Apache-2.0) hỗ trợ định dạng Paddle 3.x (`model.json` + `.pdiparams` — đúng định dạng v6 được publish), nhưng pin `PaddlePaddle == 3.0.0` (issue #1653). Với 15/17 model **không cần tự convert** vì ONNX chính thức đã có; chỉ chinese_cht v3 là có thể phải tự convert (hoặc dùng ONNX của RapidOCR).
6. **License: mọi nguồn dùng được cho app thương mại** — toàn bộ Apache-2.0.
7. Lưu ý kiến trúc: PP-OCRv6 rec là 1 model đa ngôn ngữ (ch/en/japan + ~46 ngôn ngữ Latin) — **không thay thế được** các rec v5 cho korean/cyrillic/arabic/th/ta/te/devanagari/el/eslav; nhưng **chinese_cht có route trong v6 small/medium rec** (theo routing RapidOCR) → có thể bỏ hẳn model v3 này khi chuyển v6.

## 2. Bảng theo từng model

Quy ước URL (pattern đã xác minh từng mẫu, không phải đoán):

- **ONNX chính thức (HF):** `https://huggingface.co/PaddlePaddle/{model}_onnx` — license `apache-2.0` trên từng repo (xác minh qua HF API `author=PaddlePaddle&search=onnx` + 2 trang model trực tiếp). File trong repo: `inference.onnx` + `inference.yml` (+ `inference.json` ở một số repo v6).
- **ONNX cộng đồng (RapidOCR, ModelScope):** `https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/...` — license Apache-2.0 theo `MODEL_LICENSES.md`.
- **Paddle chính thức (BOS):** `https://paddle-model-ecology.bj.bcebos.com/paddlex/official_inference_model/paddle3.0.0/{model}_infer.tar` — pattern lấy từ source paddlex `official_models.py`; đã HEAD-check 200 OK cho `PP-OCRv6_small_det` (10.055.680 B) và `chinese_cht_PP-OCRv3_mobile_rec` (11.325.440 B).
- **Paddle chính thức (HF):** `https://huggingface.co/PaddlePaddle/{model}` — xác minh tồn tại qua HF API cho nhóm v5 rec; badge trên card v6 trỏ về cùng pattern.

### 2.1 Nhóm PP-OCRv6 (det + rec)

| Model | ONNX chính thức (URL + license) | ONNX cộng đồng (URL + license) | Paddle-format chính thức (URL) | Ghi chú |
| --- | --- | --- | --- | --- |
| PP-OCRv6_tiny_det | https://huggingface.co/PaddlePaddle/PP-OCRv6_tiny_det_onnx — Apache-2.0 (71.836 downloads) | RapidOCR: `.../resolve/v3.10.0/onnx/PP-OCRv6/det/PP-OCRv6_det_tiny.onnx` (1.829.618 B, SHA256 `f42c0fbd…`) — Apache-2.0 | BOS `…/paddle3.0.0/PP-OCRv6_tiny_det_infer.tar` + HF `PaddlePaddle/PP-OCRv6_tiny_det` | 0,43M params; card chính thức có hướng dẫn chạy `engine="onnxruntime"` |
| PP-OCRv6_small_det | https://huggingface.co/PaddlePaddle/PP-OCRv6_small_det_onnx — Apache-2.0 (124.646 downloads) | RapidOCR: `.../onnx/PP-OCRv6/det/PP-OCRv6_det_small.onnx` (9.929.594 B, SHA256 `090f04ab…`) — Apache-2.0 | BOS `…/PP-OCRv6_small_det_infer.tar` (HEAD 200 OK) + HF `PaddlePaddle/PP-OCRv6_small_det` | det mặc định cho các cặp legacy trong ReTran |
| PP-OCRv6_medium_det | https://huggingface.co/PaddlePaddle/PP-OCRv6_medium_det_onnx — Apache-2.0 (31.933 downloads) | RapidOCR: `.../onnx/PP-OCRv6/det/PP-OCRv6_det_medium.onnx` (62.119.454 B, SHA256 `92078b73…`) — Apache-2.0 | BOS `…/PP-OCRv6_medium_det_infer.tar` + HF `PaddlePaddle/PP-OCRv6_medium_det` | tier chính xác nhất (86,2 Hmean) |
| PP-OCRv6_tiny_rec | https://huggingface.co/PaddlePaddle/PP-OCRv6_tiny_rec_onnx — Apache-2.0 (42.337 downloads) | RapidOCR: `.../onnx/PP-OCRv6/rec/PP-OCRv6_rec_tiny.onnx` (4.489.813 B, SHA256 `e16e242d…`) — Apache-2.0 | BOS `…/PP-OCRv6_tiny_rec_infer.tar` + HF `PaddlePaddle/PP-OCRv6_tiny_rec` | Đa ngôn ngữ (trừ japan theo routing RapidOCR) |
| PP-OCRv6_small_rec | https://huggingface.co/PaddlePaddle/PP-OCRv6_small_rec_onnx — Apache-2.0 (144.059 downloads) | RapidOCR: `.../onnx/PP-OCRv6/rec/PP-OCRv6_rec_small.onnx` (21.234.383 B, SHA256 `6f327246…`) — Apache-2.0 | BOS `…/PP-OCRv6_small_rec_infer.tar` + HF `PaddlePaddle/PP-OCRv6_small_rec` | 1 model đa ngôn ngữ: ch, chinese_cht, en, japan + Latin |
| PP-OCRv6_medium_rec | https://huggingface.co/PaddlePaddle/PP-OCRv6_medium_rec_onnx — Apache-2.0 (37.141 downloads) | RapidOCR: `.../onnx/PP-OCRv6/rec/PP-OCRv6_rec_medium.onnx` (76.629.984 B, SHA256 `eef44482…`) — Apache-2.0 | BOS `…/PP-OCRv6_medium_rec_infer.tar` + HF `PaddlePaddle/PP-OCRv6_medium_rec` | Như trên, tier cao nhất |

Nguồn xác minh: HF API (`…/api/models?author=PaddlePaddle&search=onnx`), trang card `PP-OCRv6_tiny_det_onnx`, HF API tree `…/PP-OCRv6_tiny_det_onnx/tree/main` (thấy `inference.onnx` 1.780.590 B + `inference.yml` + `inference.json`), ModelScope API files (revision `v3.10.0`), README PaddleOCR (v6 = 50 ngôn ngữ thống nhất, release 3.7.0 ngày 11/06/2026).

### 2.2 Nhóm legacy rec PP-OCRv5 multilingual (9 model — đều `mobile`)

Tất cả đều có đủ 3 nguồn. Pattern:

- ONNX chính thức: `https://huggingface.co/PaddlePaddle/{lang}_PP-OCRv5_mobile_rec_onnx` — Apache-2.0 (từng repo được liệt kê trong kết quả HF API, tag `license:apache-2.0`).
- ONNX cộng đồng: `https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/rec/{lang}_PP-OCRv5_rec_mobile.onnx` — Apache-2.0 (file + SHA256 xác minh qua ModelScope API).
- Paddle chính thức: BOS `…/paddle3.0.0/{lang}_PP-OCRv5_mobile_rec_infer.tar` + HF `https://huggingface.co/PaddlePaddle/{lang}_PP-OCRv5_mobile_rec` — Apache-2.0 (xác minh tồn tại qua HF API).

| Model | Kích thước ONNX (RapidOCR, B) | Ghi chú |
| --- | --- | --- |
| korean_PP-OCRv5_mobile_rec | 13.488.748 | v6 rec KHÔNG có route korean → vẫn cần model này |
| cyrillic_PP-OCRv5_mobile_rec | 8.074.092 | v6 không route cyrillic |
| arabic_PP-OCRv5_mobile_rec | 8.023.828 | v6 không route arabic |
| th_PP-OCRv5_mobile_rec | 7.915.294 | v6 không route th |
| ta_PP-OCRv5_mobile_rec | 7.909.926 | v6 không route ta |
| te_PP-OCRv5_mobile_rec | 7.923.102 | v6 không route te |
| devanagari_PP-OCRv5_mobile_rec | 7.940.361 | v6 không route devanagari |
| el_PP-OCRv5_mobile_rec | 7.832.350 | v6 không route el |
| eslav_PP-OCRv5_mobile_rec | 7.911.802 | v6 không route eslav |

Det cho các cặp legacy dùng `PP-OCRv6_small_det` (đã có đủ nguồn ở bảng 2.1).

### 2.3 chinese_cht_PP-OCRv3_mobile_rec (duy nhất KHÔNG có ONNX chính thức)

| Nguồn | Kết quả |
| --- | --- |
| ONNX chính thức | **Không tìm thấy.** Không có trong `ONNX_SUPPORTED_MODELS` của paddlex; HF search `author=PaddlePaddle&search=onnx` không có repo `chinese_cht_PP-OCRv3_mobile_rec_onnx`. |
| ONNX cộng đồng | RapidOCR: `https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv4/rec/chinese_cht_PP-OCRv3_rec_mobile.onnx` (11.152.536 B, SHA256 `779656d0…`) — Apache-2.0. Đây là model RapidOCR route cho `chinese_cht` ở mặc định v4. |
| Paddle chính thức | BOS `…/paddle3.0.0/chinese_cht_PP-OCRv3_mobile_rec_infer.tar` (HEAD 200 OK, 11.325.440 B) + HF `https://huggingface.co/PaddlePaddle/chinese_cht_PP-OCRv3_mobile_rec` (Apache-2.0). |
| Ghi chú | Có repo ONNX từ cá nhân/tổ chức nhỏ trên HF (`cycloneboy/chinese_cht_PP-OCRv3_rec_infer` không có license tag; `tobiichioriguchi/chinese_cht_PP-OCRv3_mobile_rec_onnx`, `itextresearch/itext-…` Apache-2.0) — **không rõ người duy trì, không khuyến nghị**. Theo routing RapidOCR, v6 small/medium rec nhận `chinese_cht` → cân nhắc bỏ model v3 này entirely khi đã lên v6. |

## 3. paddle2onnx — khả năng tự convert

- Repo chính thức: https://github.com/PaddlePaddle/Paddle2ONNX — **Apache-2.0**, 947 stars. Version mới nhất (branch develop, file `VERSION_NUMBER`): **2.1.0**.
- Đầu vào hỗ trợ: định dạng Paddle 3.x — `model_name.json` (structure) + `model_name.pdiparams` (params), tức PIR/static-graph 3.0. README yêu cầu `PaddlePaddle == 3.0.0`, `onnxruntime >= 1.10.0`; opset 7–19 (mặc định 9, tự nâng khi cần).
- Model v6 được publish đúng dạng này (BOS serving thư mục `paddle3.0.0/`), nên **về lý thuyết convert được**; không tìm thấy issue mở nào báo lỗi convert riêng cho PP-OCRv6 (search `PP-OCRv6` trong issues chỉ trả về 1 kết quả: [#1653](https://github.com/PaddlePaddle/Paddle2ONNX/issues/1653) — than phiền paddle2onnx chưa theo kịp paddle 3.3, chỉ pin 3.0.0). **Chưa chạy thử thực tế** trong phiên này.
- Con đường chính thức được PaddleOCR docs chỉ dẫn (không phải gọi paddle2onnx trực tiếp): cài plugin qua PaddleX rồi convert — https://paddlepaddle.github.io/PaddleOCR/latest/en/version3.x/inference_deployment/others/obtaining_onnx_models.html :
  ```bash
  paddlex --install paddle2onnx
  paddlex --paddle2onnx --paddle_model_dir <dir> --onnx_model_dir <dir> --opset_version 7
  ```
- Kết luận thực dụng: **15/17 model không cần paddle2onnx** (ONNX chính thức sẵn, cùng nguồn paddlex dùng). Chỉ chinese_cht v3 (định dạng Paddle 2.x `.pdmodel`) là có thể phải convert — nhưng RapidOCR đã có ONNX sẵn (Apache-2.0) nên tự convert chỉ là phương án dự phòng.
- Lưu ý khi implement C#: model rec cần **dictionary/charset**. Repo ONNX chính thức kèm `inference.yml` (+ `inference.json`); cần kiểm tra charset nằm trong file config này hay phải lấy từ repo PaddleOCR khi parse đầu ra CTC. Chưa xác minh chi tiết này.

## 4. License — dùng thương mại được không?

| Nguồn | License | Thương mại | Bằng chứng |
| --- | --- | --- | --- |
| PaddleOCR (repo + model gốc Baidu) | Apache-2.0 | ✅ | https://github.com/PaddlePaddle/PaddleOCR/blob/main/LICENSE |
| HF org `PaddlePaddle` (mọi repo `_onnx`/paddle/safetensors đã tra) | Apache-2.0 (tag từng repo) | ✅ | HF API + card `PP-OCRv6_tiny_det_onnx` |
| BOS CDN (`paddle-model-ecology.bj.bcebos.com`) | Không kèm license file; model gốc Apache-2.0 | ✅ | Pattern từ source paddlex chính thức |
| RapidOCR — code | Apache-2.0 | ✅ | https://github.com/RapidAI/RapidOCR/blob/main/LICENSE |
| RapidOCR — model artifacts (ONNX/MNN/Paddle/Torch, v3/v4/v5/v6, mọi model trong `default_models.yaml`) | Apache-2.0, tuyên bố rõ "not restricted to non-commercial use"; yêu cầu giữ attribution/notice khi redistribute | ✅ | https://github.com/RapidAI/RapidOCR/blob/main/python/MODEL_LICENSES.md |
| paddle2onnx | Apache-2.0 | ✅ | https://github.com/PaddlePaddle/Paddle2ONNX (LICENSE) |
| Microsoft ONNX Model Zoo (onnx/models) | — | — | **Deprecated 01/07/2025, không có PP-OCR**; đã chuyển sang huggingface.co/onnxmodelzoo — không phải nguồn cho caso này |
| Sdcb/PaddleOCR (github.com/sdcb/PaddleOCR) | Apache-2.0 (nhưng repo hiện là fork stale của PaddleOCR release/2.4, 1 star) | — | Không có ONNX cho v5/v6 ở đây; không dùng làm nguồn model |

Tóm lại: toàn bộ nguồn khuyến nghị đều Apache-2.0 → **ReTran dùng thương mại được**, với nghĩa vụ giữ copyright/notice khi phân phối model kèm app (chuẩn Apache-2.0).

## 5. Chưa xác minh / không tìm thấy

1. **ONNX chính thức cho `chinese_cht_PP-OCRv3_mobile_rec`: không tồn tại** (dẫn chứng: thiếu trong `ONNX_SUPPORTED_MODELS` của paddlex; không có repo `PaddlePaddle/*_onnx` tương ứng trong HF API search).
2. **paddle2onnx convert v6 thực tế: chưa chạy thử** (không cài paddle/paddle2onnx trong phiên này). Không có issue mở báo lỗi v6, nhưng đây mới là "không có bằng chứng ngược", chưa phải chứng minh chuyển được.
3. **BOS cũng host bundle ONNX chính thức** `…/paddle3.0.0/tmp/PP-OCRv6_tiny_det_onnx.tar` (HEAD 200 OK, 1.792.000 B — pattern thấy trong README dự án AIwork4me/ppocrv6_onnx). Đã verify đúng 1 file; các file còn lại (`PP-OCRv6_*_rec_0515_onnx.tar`, small/medium, nhóm v5) **chưa verify từng URL**; đường dẫn con `tmp/` trông không ổn định lâu dài → ưu tiên nguồn HF `_onnx`.
4. **SWHL trên HuggingFace**: hiện chỉ còn 5 repo tổng hợp (ví dụ `SWHL/RapidOCR`, Apache-2.0), không còn model zoo ONNX per-model như giai đoạn trước — model zoo của RapidOCR đã dời hẳn về **ModelScope** (`https://www.modelscope.cn/models/RapidAI/RapidOCR/files`). Không dùng HF SWHL làm nguồn tải.
5. **oar-ocr (github.com/GreatV/oar-ocr)**: project cộng đồng phát hành ONNX phẳng (v6 + v5 multilingual + chinese_cht v3) kèm dict (`ppocrv6_dict.txt` 18.708 ký tự / `ppocrv6_tiny_dict.txt` 6.904) trên GitHub Releases/ModelScope — docs chi tiết nhưng **chưa thẩm định license từng artifact**; chỉ dùng tham khảo.
6. **monkt/paddleocr-onnx (HF)**: redistribution v5/v3, README ghi Apache-2.0, nhưng không rõ người duy trì → không khuyến nghị, chỉ ghi nhận.
7. **Sdcb.PaddleOCR (NuGet/.NET)**: không kiểm tra trong phiên này (repo github trùng tên hiện là fork stale); nếu sau này muốn binding .NET sẵn thì cần khảo sát riêng.
8. Nội dung `inference.yml`/`inference.json` trong repo ONNX chính thức (charset/dict, preprocessing params): **chưa mở file** để xác nhận — cần làm khi implement parser C#.

## Spike 2026-12-28 (ONNX in-process verification)

Throwaway console (ONNX Runtime 1.24.4, DirectML package, net11.0) chạy thật 2 model ONNX chính thức v6 small, frame synthetic 1280x720 BGRA (4 dòng chữ trắng nền đen), det 1312x736 (min-side 736), rec crop 48x320:

- **File đã tải (kích thước thật):** det `inference.onnx` 9.880.512 B; rec `inference.onnx` 21.159.378 B; cả hai repo kèm `inference.yml` + `inference.json` (det yml 885 B, rec yml 150.579 B, json ~200 KB).
- **Charset/dict (chốt câu hỏi mục 3.8 ở trên):** nằm **inline trong `inference.yml`** của rec, khóa `PostProcess.character_dict` (mục cuối file, dòng 44–18751 = **18.708 entries**, khớp với `ppocrv6_dict.txt` 18.708 của oar-ocr). Det yml không có dict. `inference.json` là dump graph PIR (không phải config đẹp); không có khóa `use_space_char` trong yml → decode CTC chuẩn PaddleOCR: `chars = [blank(0)] + dict + [space]` = 18.710 = đúng chiều cuối output rec `[1, seq, 18710]`.
- **Khóa pre/post det (yml):** `DBPostProcess`, `thresh: 0.2`, `box_thresh: 0.45`, `unclip_ratio: 1.4`, `max_candidates: 3000`; `NormalizeImage` mean `[0.485,0.456,0.406]`, std `[0.229,0.224,0.225]`, `scale: 1./255.`, img_mode BGR, order hwc; `DetResizeForTest: null` (dùng default PaddleOCR, không có max side ghi trong yml — trt dynamic cho thấy input lên tới 3x4000x4000, min 3x32x32).
- **Khóa pre/post rec (yml):** `RecResizeImg` `image_shape: [3,48,320]` (cao 48, rộng 320, batch dynamic tới 8, trt rộng tới 3200); `CTCLabelDecode` (+ gtc_encode NRTRLabelEncode). Mean/std rec **không có trong yml** → dùng default PaddleOCR (mean/std 0.5, scale 1/255) — đã decode ra text đúng.
- **Tensor:** cả 2 model input tên **`x`**, output tên **`fetch_name_0`**. det: in `-1,3,-1,-1` → out `-1,1,-1,-1` (prob map, range 0..1). rec: in `-1,3,48,-1` → out `-1,-1,18710` (CTC logits).
- **Số đo ms (Release, warm 3 + đo 10 det / 20 rec, 5060 Ti):**

| Giai đoạn | CPU EP | DirectML EP |
| --- | --- | --- |
| det 1x3x736x1312 | 1316,9 ms | 20,4 ms |
| rec 1x3x48x320 (1 crop) | 203,8 ms | 8,6 ms |
| det+rec mỗi khung | ~1,5 s | ~29 ms |

- **Post-process C# thuần:** sigmoid-free (output đã là prob), threshold 0.2 → flood fill → đếm đúng 4 vùng text; crop vùng lớn nhất decode ra `HP 85 / 100` (các ký tự ASCII đúng; lỗi chèn `'` quanh chữ số do spike parse yml dict bằng StartsWith("  - ") thô — entry quote đơn trong YAML chưa unescape đúng; production phải dùng YAML parser thật, đây không phải lỗi model).
- **RAM process (Release, private bytes):** sau khi load 4 session (det DML + rec DML + det CPU + rec CPU) = **265 MB**; sau khi dispose = 290 MB (baseline). Production chỉ giữ 1 cặp session trên 1 EP → dự kiến dưới 265 MB, đạt mục tiêu < 500 MB. VRAM chưa đo trực tiếp (weights det 9,9 MB + rec 21,2 MB + activation — rất xa mức 1 GB).
- **DirectML:** load + chạy OK không cần driver đặc biệt; warning "some nodes assigned to CPU" (shape ops) — vô hại. CPU EP hoạt động nhưng quá chậm cho det full-frame ở mức 3 fps.
- **Go/No-go: GO.** det+rec = ~29 ms/khung trên DirectML (~34 fps tiềm năng, budget 3 fps), RAM private 265 MB ngay cả khi giữ 4 session, không cần sidecar Python. Điều kiện: dùng DirectML EP (Windows in-box), parse yml bằng YAML parser thật để lấy dict + thresh.

## Benchmark kết quả — Task 11 (2026-12-29)

Model ONNX chính thức v6 small (det `inference.onnx` 9.880.512 B + rec 21.159.378 B — **cùng byte với spike**, size xác minh khi staged cho bench) được bench in-process qua `Tools/Perf/onnxocrbench` (Release; CPU EP vs DirectML EP; frame synthetic 12 dòng width 52–712 px @ 1080p/1440p + frame chữ nhỏ 16–20 px):

- **Latency (warm 3 + đo 10):** DML p50 **241–275 ms/khung** (frame 12 box; ~3,6–4,1 fps khi máy tương đối rảnh; 377,6 ms dưới tải nền cao — đạt biên budget ~3 fps); CPU EP **2,3–3,6 s/khung** (chỉ fallback). Số ~29 ms của spike là 1 box hẹp; với 12 box (2 batch rec, crop tới ~690 px) số thực là 240–380 ms.
- **RAM (psapi live, sau full GC, steady-state sau 39 inference):** 1 cặp CPU private **622,7** / WS **441,7 MB**; 1 cặp DML private **1034,2** / WS **564,4 MB**. Dự kiến "dưới 265 MB với 4 session" của spike là **optimistic** (đo ngay sau load, trước khi arena inference phình; hơn nữa `Process.PrivateMemorySize64` bị cache — phải đọc psapi). **Chưa đạt mục tiêu <500 MB** — open item tối ưu arena/allocator ORT/DML.
- **Batch padding (carry Task 6 review #1):** 12/12 box tìm được, 12/12 non-empty, 11/12 exact trên cả hai EP; box ngắn nhất 52 px zero-pad lên 712 px vẫn decode exact → **zero-padding đúng**.
- **Small text (carry #5):** parity CPU ≡ DML **6/6** nhưng chỉ **3/6 exact** so với reference Paddle (bilinear) **5/6** trên cùng frame — nearest-neighbor resize det làm giảm chất lượng rec chữ 16–20 px. Hạn chế thật, ghi nhận cho việc bilinear resize tương lai (không phải lỗi EP).
- **GC pressure (carry #2):** **39,9 MB/frame** managed @1080p/12 box — giống hệt trên cả hai EP (allocation nằm ở pre/post-process managed: `PrepareDetInput`, `detOut.ToArray`, batch fill, `recOut.ToArray`) — baseline đối chiếu sau tối ưu.

Bảng đầy đủ + điều kiện đo + lệnh reproduce: `Docs/performance.md` §ONNX-OCR. CSV chính thức: `Tools/Perf/data/onnxocrbench_t11_20261229_050822.csv` (cả 2 EP) + `onnxocrbench_t11dml_20261229_051057.csv` (RAM cặp DML sạch). Cross-check Paddle chạy đường CPU (`device=cpu`, Paddle#77340) vì đường GPU sidecar bị chặn `cudnn64_9.dll` error 126 từ 2026-11-23.
