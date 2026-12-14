# Contracts: Settings modal, Appearance và What’s New

- [appearance-ui.md](appearance-ui.md): AppSettings additions, UI adapter contracts, pure rules, JS exports và Settings/What’s New state APIs.
- [capture-appearance.md](capture-appearance.md): `core.start`, `frame.translated`, `OverlayFrame`, OBS payload và loopback wallpaper endpoint.

## Compatibility invariants

- Missing/invalid appearance → Off; missing corner-tick behavior giữ nguyên từ `002-obs-overlay-parity`.
- Không filesystem path trong `OverlayFrame`, SSE payload hoặc browser URL.
- Không image bytes trong `core.start`, `frame.translated` hoặc SSE.
- Settings revisions không thay snapshot session đang chạy.
- Existing public C# APIs có behavior thay đổi phải có bilingual XML docs; internal/private helpers chỉ document khi non-obvious.
