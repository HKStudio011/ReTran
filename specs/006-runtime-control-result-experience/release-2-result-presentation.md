# Release 2 — Result Box Ổn Định và Bám Game

> Implement with `subagent-driven-development` or `executing-plans`. Complete T006–T010 before Release 3. Release 2 uses the Release 1 session lifecycle but does not require new UI controls.

**Goal:** Make result boxes cover the original text, keep position/size stable across OCR frames, and optionally use background/text colors sampled from the captured game area across preview, native overlay and OBS.

**Architecture:** One Core-side `ResultFrameComposer` module sits between OCR spot output and `TranslateCycleSink`. It owns temporal box matching/smoothing and optional pixel sampling behind a small interface, then publishes one enriched box list to the existing annotation snapshot and `frame.translated` path. All three renderers consume the same full-cover geometry and optional colors instead of implementing stabilization separately.

## Module Design

### `ReTran.Core/Serve/Results/ResultFrameComposer.cs` (create)

Public seam only:

```csharp
public interface IResultFrameComposer
{
    JsonObject Compose(Frame frame, JsonObject spotResult, ResultCompositionOptions options);
}

public sealed record ResultCompositionOptions(
    bool AdaptiveStyle,
    ResultStabilizationOptions? Stabilization = null);
```

The implementation orchestrates two internal pieces and returns the same `{spots:[...]}` shape plus optional per-spot `backgroundColor`/`textColor` strings. It is session-scoped, not global, because tracks must not survive source replacement.

### `ResultBoxTracker.cs` (create, internal)

Stateful matching and smoothing. Initial candidate constants, to be adjusted only with recorded 20–30-frame evidence:

- `SampleWindow = 5`
- `EmaAlpha = 0.35`
- `MissGraceCycles = 3`
- `MinIoU = 0.12`
- `TextSimilarity = 0.80`
- `SnapCenterDistanceRatio = 0.18` of the candidate box diagonal
- `SnapSizeRatio = 0.30`
- normalized output rounded to 1/1000 to avoid subpixel noise

Matching score combines normalized-text similarity and geometry. Duplicate text in different places remains separate tracks. New boxes appear immediately; missing boxes survive the grace period; large movement/text change snaps instead of sliding through the screen.

### `GameResultStyleSampler.cs` (create, internal)

Stateless sampling logic plus a bounded per-track style cache:

- Background: median/dominant color from a 2–6 px ring outside the stable box, clamped to frame bounds.
- Foreground: robust dark/light cluster inside the box selected against the background by luminance distance.
- Contrast gate: emit colors only when WCAG contrast is at least 4.5; otherwise return no color and renderers use the existing fixed palette.
- Refresh a track style every 10 cycles or immediately after a geometry snap; cache is bounded by active tracks.
- Never read pixels outside the supplied captured frame or allocate per rendered pixel without bound.

### Wire and state contracts

- `core.start` optional `result.gameStyle` boolean; default false for old callers/settings.
- `AnnotBox`, `OverlayBox` and `DrawBox` gain optional trailing `BackgroundColor`/`TextColor` strings.
- `frame.translated` and OBS payload boxes may include `"backgroundColor":"#RRGGBB"` and `"textColor":"#RRGGBB"`; old payloads remain valid.
- `AppSettings.ResultGameStyle` defaults to false so existing files keep current colors. Full-cover geometry and stabilization are always on.

## Tasks

### Task T006: Measurement baseline and threshold evidence

**Files:**
- Create: `ReTran.Tests/Perf/ResultStabilityHarness.cs`
- Modify: `Docs/performance.md`
- Test: existing `ReTran.Tests/Perf` patterns

**Consumes:** current OCR box flow; no production behavior change.

- [ ] **Step 1: Build deterministic jitter fixture**

Create 20–30 synthetic consecutive frames containing the same static text with small detector quad variations, plus one moving-text case and one duplicate-text case. Reuse existing frame/pixel helpers; do not add a package.

- [ ] **Step 2: Record raw and normalized baselines**

Run the harness and record: per-axis box delta min/p50/p95/max, duplicate-text confusion, moving-case lag and annotate time at ~60 boxes. Write the numbers and environment into `Docs/performance.md` before choosing final constants.

- [ ] **Step 3: Record candidate constants and acceptance criteria**

`ResultBoxTracker` does not exist until T007, so this task only records the proposed constants and the acceptance criteria they must satisfy: static p95 jitter materially reduced, moving text within the recorded lag threshold, duplicate text never merged, and annotate ≤40 ms/frame. T007 implements and reruns the harness against those values.

- [ ] **Step 4: Review and commit**

Commit harness/evidence only, e.g. `test(results): measure OCR box jitter baseline`.

### Task T007: Stabilizer and Core composer seam

**Files:**
- Create: `ReTran.Core/Serve/Results/ResultFrameComposer.cs`
- Create: `ReTran.Core/Serve/Results/ResultBoxTracker.cs`
- Modify: `ReTran.Core/Cli/OcrLoop.cs`
- Modify: `ReTran.Core/Serve/PipelineHost.cs`
- Modify: `ReTran.Core/Serve/AnnotationSnapshot.cs`
- Modify: `ReTran.Core/Serve/TranslateCycleSink.cs`
- Test: `ReTran.Tests/Results/ResultBoxTrackerTests.cs`
- Test: `ReTran.Tests/Results/ResultFrameComposerTests.cs`
- Test: `ReTran.Tests/TranslateCycleSinkTests.cs`
- Test: `ReTran.Tests/OcrLoopCliTests.cs`

- [ ] **Step 1: Write failing tracker/composer tests**

Add tests for:
- `SameText_SmallQuadJitter_StableBoxWithinMeasuredTolerance`
- `DuplicateText_DifferentLocations_RemainSeparateTracks`
- `MovingText_FollowsWithoutExcessLag`
- `LargeJumpOrTextChanged_SnapsInsteadOfSmoothing`
- `MissingBox_SurvivesGraceThenExpires`
- `SourceReplacement_DoesNotReusePreviousTracks`
- `Composer_PreservesSpotTextScoreAndParagraphShape`
- `OcrLoop_WithComposer_PublishesStableBoxesToSink`

- [ ] **Step 2: Run focused RED**

```powershell
dotnet test --project "ReTran.Tests/ReTran.Tests.csproj" --filter-class "ResultBoxTrackerTests" --filter-class "ResultFrameComposerTests"
```

- [ ] **Step 3: Implement minimum composer/tracker**

Use T006 final constants. Keep the public interface limited to `Compose`; matching, smoothing, grace and rounding stay internal. `PipelineHost` creates one composer per session. `OcrLoop.RunAsync` gains an optional composer parameter and composes before invoking the sink, preserving the current result when no composer is supplied.

- [ ] **Step 4: Run focused GREEN and rerun the T006 harness**

Run the new tests plus `TranslateCycleSinkTests`, `OcrLoopCliTests` and `PipelineHostTests`. Rerun `ResultStabilityHarness` against the implemented tracker; if measured behavior misses the T006 acceptance criteria, adjust the constants, rerun the harness and record the evidence before commit.

- [ ] **Step 5: Review and commit**

Commit only T007 files, e.g. `feat(core): stabilize result boxes across frames`.

### Task T008: Game style sampling and setting

**Files:**
- Create: `ReTran.Core/Serve/Results/GameResultStyleSampler.cs`
- Modify: `ReTran.Core/Serve/Results/ResultFrameComposer.cs`
- Modify: `ReTran.Core/Serve/PipelineHost.cs`
- Modify: `ReTran.Core/Serve/AnnotationSnapshot.cs`
- Modify: `ReTran.Core/Serve/TranslateCycleSink.cs`
- Modify: `ReTran.UI/Contracts/IAppSettingsStore.cs`
- Modify: `ReTran.UI/Components/Shared/SettingsPanel.razor`
- Modify: `ReTran.UI/Services/I18nStrings.cs`
- Test: `ReTran.Tests/Results/GameResultStyleSamplerTests.cs`
- Test: `ReTran.Tests/AppSettingsServiceTests.cs`
- Test: `ReTran.Tests/Architecture/UiSettingsContractTests.cs`
- Test: `ReTran.Tests/TranslateCycleSinkTests.cs`

- [ ] **Step 1: Write failing sampler/settings tests**

Add tests for:
- solid background and high-contrast foreground extraction;
- gradient/noisy background fallback without throwing;
- low-contrast pair rejected;
- style cache bounded and refreshed after snap;
- `ResultGameStyle` round-trip with old settings defaulting to false;
- disabled style emits no color fields;
- enabled style passes `#RRGGBB` values through snapshot and `frame.translated`.

- [ ] **Step 2: Run focused RED**

```powershell
dotnet test --project "ReTran.Tests/ReTran.Tests.csproj" --filter-class "GameResultStyleSamplerTests" --filter-class "AppSettingsServiceTests"
```

- [ ] **Step 3: Implement minimum sampler/setting**

Sample from the captured `Frame` only. Validate emitted colors as six-digit hex. Add the Settings toggle under Overlay with VI/EN copy stating that geometry/stability remain active and colors apply to the current/next session according to the Release 1 replacement behavior.

- [ ] **Step 4: Run focused GREEN**

Run sampler, settings, sink and controller contract tests.

- [ ] **Step 5: Review and commit**

Commit only T008 files, e.g. `feat(results): sample game-matched result colors`.

### Task T009: Full-cover rendering on all surfaces

**Files:**
- Modify: `ReTran.Core/Serve/FrameAnnotator.cs`
- Modify: `ReTran.Core/Serve/BoxAnnotationStyle.cs`
- Modify: `ReTran.App/Services/OverlayWindow/BoxAnnotationStyle.cs`
- Modify: `ReTran.App/Services/OverlayWindow/Win32OverlayHost.cs`
- Modify: `ReTran.App/Services/OverlayWindow/OverlayLayout.cs`
- Modify: `ReTran.App/Core/OverlayState.cs`
- Modify: `ReTran.App/Core/PipelineController.cs`
- Modify: `ReTran.App/Services/OverlayFeed/OverlayFeedServer.cs`
- Modify: `ReTran.App/wwwroot/overlay-feed/overlay.js`
- Modify: `ReTran.App/wwwroot/overlay-feed/overlay.css`
- Test: `ReTran.Tests/FrameAnnotatorTests.cs`
- Test: `ReTran.Tests/Overlay/Win32OverlayHostRenderTests.cs`
- Test: `ReTran.Tests/Overlay/OverlayLayoutTests.cs`
- Test: `ReTran.Tests/Overlay/OverlayFeedServerTests.cs`
- Test: `ReTran.Tests/Overlay/overlay-renderer.test.cjs`

- [ ] **Step 1: Write failing full-cover/color tests**

Require:
- drawn rounded rect equals the stable OCR box, not an inset pill;
- original text region is covered before translation is drawn;
- text that cannot fit at the floor size truncates inside the exact box instead of growing outside it;
- sampled colors are used when present and fixed palette remains the fallback;
- old payloads without colors still render;
- preview, native and OBS use the same box rect and color for one fixture frame.

- [ ] **Step 2: Run focused RED**

Run the five test files above.

- [ ] **Step 3: Implement minimum renderer change**

Replace `InnerRect` usage with the full box in all three renderers. Keep rounded corners, existing font measurement and corner-tick setting. Apply per-box colors only when both values are valid; otherwise use current fill/text/border. Preserve wallpaper clipping and appearance order. Regenerate tracked frontend build assets.

- [ ] **Step 4: Run focused GREEN**

Run all listed .NET and Node renderer tests.

- [ ] **Step 5: Review and commit**

Commit only T009 files, including regenerated `wwwroot/build`, e.g. `feat(results): cover source text with stable result boxes`.

### Task T010: Release 2 parity and performance gate

**Files:**
- Modify: `Docs/performance.md`
- Modify: `ReTran.Tests/Perf/AppearanceVerificationHarness.CrossSurface.cs` only if the shared fixture needs the new fields
- Modify: this `tasks.md`

- [ ] Run cross-surface fixture for Off/Transparent/Frosted with and without wallpaper, adaptive style on/off, static and moving text.
- [ ] Verify outside-box alpha, full-cover geometry and color parity between Core preview, native overlay and OBS.
- [ ] Measure stabilizer + sampler cost at ~60 boxes and rerun annotate batches; keep ≤40 ms/frame and record p95 jitter before/after.
- [ ] Run full C# and Node suites, frontend build and Release solution build.
- [ ] Record environment skips and any manual game test not run; do not claim T032 or game+streaming acceptance.
- [ ] Review and commit documentation/evidence only if production files are already committed.

## Release 2 Acceptance

- Result boxes cover the original OCR region and keep its stable position/size on all three surfaces.
- Same static text no longer produces the measured per-frame box drift beyond the recorded tolerance.
- Moving UI is followed without unacceptable lag; duplicate text remains separate.
- Adaptive colors are optional, contrast-safe and fall back cleanly.
- Old payloads/settings remain compatible.
- Performance evidence is recorded before release.
