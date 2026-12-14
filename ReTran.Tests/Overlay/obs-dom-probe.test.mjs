import assert from "node:assert/strict";
import test from "node:test";

import {
  hasOnlyExpectedHttpOrigin,
  isEmptyObsScene,
  isExpectedWallpaperDecode,
  isLegacyObsScene,
  isWallpaperNetworkComplete,
  isWallpaperObsScene,
} from "../../Tools/Perf/appearance/obs-dom-probe.mjs";

const fadeMask = "linear-gradient(to right, rgba(0, 0, 0, 0) 0%, rgb(0, 0, 0) 12%, rgb(0, 0, 0) 88%, rgba(0, 0, 0, 0) 100%)";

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
      opacity: "0.25",
      backgroundSize: "1920px 1080px",
      backgroundPosition: "0px 0px",
      maskImage: fadeMask,
      x: 0,
      y: 0,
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
  assert.equal(isWallpaperObsScene(scene({ legacyPills: 1 }), 42), false);
  for (const [property, value] of [
    ["opacity", "0.5"],
    ["backgroundSize", "cover"],
    ["backgroundPosition", "10px 0px"],
    ["maskImage", "none"],
    ["x", -1],
    ["y", 1],
    ["height", 1079],
  ]) {
    assert.equal(isWallpaperObsScene(scene({
      wallpaperLayers: scene().wallpaperLayers.map((layer, index) => index === 0
        ? { ...layer, [property]: value } : layer),
    }), 42), false, `${property} must have an independent negative control`);
  }
});

test("wallpaper network oracle requires exact loopback response and loading completion", () => {
  const url = "http://127.0.0.1:17863/appearance/wallpaper?revision=42";
  const response = { requestId: "wallpaper", response: {
    url, status: 200, mimeType: "image/png", remoteIPAddress: "127.0.0.1", remotePort: 17863,
  } };
  const finished = { requestId: "wallpaper", encodedDataLength: 195443 };
  const events = [
    { method: "Network.responseReceived", params: response },
    { method: "Network.loadingFinished", params: finished },
  ];
  assert.equal(isWallpaperNetworkComplete(events, url), true);
  assert.equal(isWallpaperNetworkComplete(events.slice(0, 1), url), false);
  assert.equal(isWallpaperNetworkComplete(events, url.replace("42", "41")), false);
  assert.equal(isWallpaperNetworkComplete([
    { method: "Network.responseReceived", params: { ...response, response: { ...response.response, status: 404 } } },
    events[1],
  ], url), false);
  assert.equal(isWallpaperNetworkComplete([
    events[0],
    { method: "Network.loadingFinished", params: { ...finished, encodedDataLength: 0 } },
  ], url), false);
  assert.equal(isWallpaperNetworkComplete([
    { method: "Network.responseReceived", params: { ...response, response: { ...response.response, mimeType: "text/html" } } },
    events[1],
  ], url), false);
  assert.equal(isWallpaperNetworkComplete([
    { method: "Network.responseReceived", params: { ...response, response: { ...response.response, remoteIPAddress: "192.0.2.1" } } },
    events[1],
  ], url), false);
  assert.equal(isWallpaperNetworkComplete([
    { method: "Network.responseReceived", params: { ...response, response: { ...response.response, remotePort: 17864 } } },
    events[1],
  ], url), false);
});

test("OBS network oracle rejects every external HTTP origin", () => {
  const local = url => ({ method: "Network.responseReceived", params: { response: { url } } });
  assert.equal(hasOnlyExpectedHttpOrigin([
    local("http://127.0.0.1:17863/overlay"),
    local("http://127.0.0.1:17863/appearance/wallpaper?revision=42"),
  ], "http://127.0.0.1:17863"), true);
  assert.equal(hasOnlyExpectedHttpOrigin([
    local("http://127.0.0.1:17863/overlay"),
    local("https://example.com/tracker"),
  ], "http://127.0.0.1:17863"), false);
  assert.equal(hasOnlyExpectedHttpOrigin([], "http://127.0.0.1:17863"), false);
});

test("wallpaper decode oracle requires closed createImageBitmap natural dimensions", () => {
  const decoded = { status: 200, type: "image/png", width: 1920, height: 1080, closed: true };
  assert.equal(isExpectedWallpaperDecode(decoded, 1920, 1080), true);
  assert.equal(isExpectedWallpaperDecode({ ...decoded, width: 1919 }, 1920, 1080), false);
  assert.equal(isExpectedWallpaperDecode({ ...decoded, height: 1079 }, 1920, 1080), false);
  assert.equal(isExpectedWallpaperDecode({ ...decoded, closed: false }, 1920, 1080), false);
  assert.equal(isExpectedWallpaperDecode({ ...decoded, status: 404 }, 1920, 1080), false);
  assert.equal(isExpectedWallpaperDecode({ ...decoded, type: "text/html" }, 1920, 1080), false);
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
