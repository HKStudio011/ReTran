import assert from "node:assert/strict";
import test from "node:test";

import {
  isEmptyObsScene,
  isLegacyObsScene,
  isWallpaperObsScene,
} from "../../Tools/Perf/appearance/obs-dom-probe.mjs";

function scene(overrides = {}) {
  return {
    href: "http://127.0.0.1:17863/overlay",
    stageChildren: 60,
    stageBackground: "rgba(0, 0, 0, 0)",
    boxes: 60,
    legacyPills: 0,
    materialPills: 59,
    pillTexts: 59,
    ticks: 240,
    wallpaperLayers: Array.from({ length: 59 }, () => ({
      url: "url(\"/appearance/wallpaper?revision=42\")",
      width: 1920,
      height: 1080,
    })),
    textFilters: ["none"],
    ...overrides,
  };
}

test("legacy OBS DOM probe requires the complete legacy scene and no wallpaper", () => {
  const legacy = scene({
    legacyPills: 60,
    materialPills: 0,
    pillTexts: 0,
    wallpaperLayers: [],
  });
  assert.equal(isLegacyObsScene(legacy), true);
  assert.equal(isLegacyObsScene(scene({ ...legacy, boxes: 59 })), false);
  assert.equal(isLegacyObsScene(scene({ ...legacy, ticks: 239 })), false);
  assert.equal(isLegacyObsScene(scene({
    ...legacy,
    wallpaperLayers: [{ url: "http://127.0.0.1:17863/appearance/wallpaper?revision=42", width: 1920, height: 1080 }],
  })), false);
});

test("wallpaper OBS DOM probe rejects stale revisions and incomplete material scenes", () => {
  assert.equal(isWallpaperObsScene(scene(), 42), true);
  assert.equal(isWallpaperObsScene(scene(), 41), false);
  assert.equal(isWallpaperObsScene(scene({ pillTexts: 58 }), 42), false);
  assert.equal(isWallpaperObsScene(scene({ wallpaperLayers: [] }), 42), false);
  assert.equal(isWallpaperObsScene(scene({ textFilters: ["blur(2px)"] }), 42), false);
  assert.equal(isWallpaperObsScene(scene({
    wallpaperLayers: scene().wallpaperLayers.map((layer, index) => index === 0
      ? { ...layer, url: "url(\"https://example.invalid/appearance/wallpaper?revision=42\")" } : layer),
  }), 42), false);
  assert.equal(isWallpaperObsScene(scene({
    wallpaperLayers: scene().wallpaperLayers.map((layer, index) => index === 0 ? { ...layer, width: 0 } : layer),
  }), 42), false);
});

test("empty OBS DOM probe proves stale boxes and wallpaper were cleared", () => {
  const empty = scene({
    stageChildren: 0,
    boxes: 0,
    legacyPills: 0,
    materialPills: 0,
    pillTexts: 0,
    ticks: 0,
    wallpaperLayers: [],
    textFilters: [],
  });
  assert.equal(isEmptyObsScene(empty), true);
  assert.equal(isEmptyObsScene(scene({ ...empty, stageChildren: 1 })), false);
  assert.equal(isEmptyObsScene(scene({ ...empty, boxes: 1 })), false);
  assert.equal(isEmptyObsScene(scene({
    ...empty,
    wallpaperLayers: [{ url: "http://127.0.0.1:17863/appearance/wallpaper?revision=42", width: 1920, height: 1080 }],
  })), false);
});
