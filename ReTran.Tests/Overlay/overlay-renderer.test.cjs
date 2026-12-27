"use strict";

const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");

const overlayPath = `${__dirname}/../../ReTran.App/wwwroot/overlay-feed/overlay.js`;
const overlaySource = fs.readFileSync(overlayPath, "utf8");

const REFERENCE_BOX = {
  x: 0.5,
  y: 0.5,
  w: 0.5,
  h: 0.5,
  text: "HELLO",
  translated: "Xin chào",
  paragraph: false,
};

const FALLBACK_BOX = {
  x: 0.1,
  y: 0.2,
  w: 0.3,
  h: 0.25,
  text: "FALLBACK",
  translated: "Toàn viewport",
  paragraph: false,
};

class FakeElement {
  constructor(tagName, nodeType = 1) {
    this.tagName = tagName.toUpperCase();
    this.nodeType = nodeType;
    this.style = { cssText: "" };
    this.className = "";
    this._textContent = "";
    this.children = [];
    this.parentNode = null;
    this.offsetHeight = 0;
  }

  get textContent() {
    return this._textContent + this.children.map((child) => child.textContent).join("");
  }

  set textContent(value) {
    for (const child of this.children) child.parentNode = null;
    this.children = [];
    this._textContent = String(value);
  }

  get firstChild() {
    return this.children[0] || null;
  }

  appendChild(child) {
    if (child.nodeType === 11) {
      for (const fragmentChild of [...child.children]) {
        this.appendChild(fragmentChild);
      }
      return child;
    }

    if (child.parentNode) {
      child.parentNode.removeChild(child);
    }
    child.parentNode = this;
    this.children.push(child);
    return child;
  }

  removeChild(child) {
    const index = this.children.indexOf(child);
    if (index < 0) {
      throw new Error("Fake DOM cannot remove a node that is not a child.");
    }
    this.children.splice(index, 1);
    child.parentNode = null;
    return child;
  }
}

function createRenderer(viewportWidth = 1000, viewportHeight = 1000) {
  const stage = new FakeElement("div");
  stage.id = "stage";

  const document = {
    body: new FakeElement("body"),
    getElementById(id) {
      return id === "stage" ? stage : null;
    },
    createElement(tagName) {
      return new FakeElement(tagName);
    },
    createDocumentFragment() {
      return new FakeElement("#document-fragment", 11);
    },
  };
  document.body.appendChild(stage);

  const listeners = new Map();
  const animationFrames = new Map();
  const images = [];
  let nextAnimationFrameId = 1;

  class FakeImage {
    constructor() {
      this.onload = null;
      this.onerror = null;
      this.naturalWidth = 0;
      this.naturalHeight = 0;
      this.src = "";
      images.push(this);
    }
  }

  function addEventListener(type, listener) {
    if (!listeners.has(type)) {
      listeners.set(type, new Set());
    }
    listeners.get(type).add(listener);
  }

  function removeEventListener(type, listener) {
    listeners.get(type)?.delete(listener);
  }

  function requestAnimationFrame(callback) {
    const id = nextAnimationFrameId++;
    animationFrames.set(id, callback);
    return id;
  }

  function cancelAnimationFrame(id) {
    animationFrames.delete(id);
  }

  const window = {
    innerWidth: viewportWidth,
    innerHeight: viewportHeight,
    document,
    addEventListener,
    removeEventListener,
    requestAnimationFrame,
    cancelAnimationFrame,
    Image: FakeImage,
  };

  class FakeEventSource {
    constructor(url) {
      this.url = url;
      this.onmessage = null;
      this.onerror = null;
      window.eventSource = this;
    }

    emit(payload) {
      if (typeof this.onmessage !== "function") {
        throw new Error("The renderer did not subscribe to EventSource messages.");
      }
      const data = typeof payload === "string" ? payload : JSON.stringify(payload);
      this.onmessage({ data });
    }
  }

  window.EventSource = FakeEventSource;

  const context = {
    window,
    document,
    EventSource: FakeEventSource,
    Image: FakeImage,
    addEventListener,
    removeEventListener,
    requestAnimationFrame,
    cancelAnimationFrame,
    console: { log() {}, warn() {}, error() {} },
  };
  vm.runInNewContext(overlaySource, context, { filename: overlayPath });

  if (!window.eventSource) {
    throw new Error("The renderer did not create its EventSource.");
  }

  return {
    stage,
    window,
    source: window.eventSource,
    images,
    succeedImage(index, width = 400, height = 200) {
      const image = images[index];
      assert.ok(image, `expected image ${index} to exist`);
      image.naturalWidth = width;
      image.naturalHeight = height;
      assert.equal(typeof image.onload, "function", "image load handler must be installed");
      image.onload();
    },
    failImage(index) {
      const image = images[index];
      assert.ok(image, `expected image ${index} to exist`);
      assert.equal(typeof image.onerror, "function", "image error handler must be installed");
      image.onerror();
    },
    resize(width, height) {
      window.innerWidth = width;
      window.innerHeight = height;
      for (const listener of [...(listeners.get("resize") || [])]) {
        listener({ type: "resize" });
      }
    },
    pendingAnimationFrameCount() {
      return animationFrames.size;
    },
    flushAnimationFrame() {
      const callbacks = [...animationFrames.values()];
      animationFrames.clear();
      for (const callback of callbacks) {
        callback(0);
      }
    },
  };
}

function payload(boxes, dimensions = { frameWidth: 1920, frameHeight: 1080 }) {
  return {
    seq: 1,
    ...dimensions,
    cornerTicks: true,
    boxes,
  };
}

function boxes(renderer) {
  return renderer.stage.children.filter((child) =>
    child.className.split(/\s+/).includes("box"),
  );
}

function onlyBox(renderer) {
  const renderedBoxes = boxes(renderer);
  assert.equal(renderedBoxes.length, 1, "expected exactly one rendered box");
  return renderedBoxes[0];
}

function ticks(element) {
  const matches = [];
  for (const child of element.children) {
    if (child.className.split(/\s+/).includes("tick")) {
      matches.push(child);
    }
    matches.push(...ticks(child));
  }
  return matches;
}

function pill(box) {
  const renderedPill = box.children.find((child) =>
    child.className.split(/\s+/).includes("pill"),
  );
  assert.ok(renderedPill, "rendered box must contain its pill");
  return renderedPill;
}

function boxText(box) {
  return pill(box).textContent;
}

function styleLength(element, property, viewportLength) {
  const raw = String(element.style[property] ?? "").trim();
  assert.ok(raw.length > 0, `${property} must be set`);
  const unit = raw.endsWith("%") ? "%" : raw.endsWith("px") ? "px" : "";
  const numericText = unit ? raw.slice(0, -unit.length) : raw;
  const value = Number(numericText);
  assert.ok(Number.isFinite(value), `${property} must be finite; got ${raw}`);
  return unit === "%" ? (value * viewportLength) / 100 : value;
}

function geometry(renderer, box) {
  return {
    x: styleLength(box, "left", renderer.window.innerWidth),
    y: styleLength(box, "top", renderer.window.innerHeight),
    width: styleLength(box, "width", renderer.window.innerWidth),
    height: styleLength(box, "height", renderer.window.innerHeight),
  };
}

function assertGeometry(renderer, box, expected, tolerance = 1) {
  const actual = geometry(renderer, box);
  for (const property of ["x", "y", "width", "height"]) {
    assert.ok(
      Math.abs(actual[property] - expected[property]) <= tolerance,
      `${property}: expected ${expected[property]} ±${tolerance}px, got ${actual[property]}px`,
    );
  }
}

test("16:9 frame in a square viewport preserves the reference box aspect ratio", () => {
  const renderer = createRenderer(1000, 1000);
  renderer.source.emit(payload([REFERENCE_BOX]));

  assertGeometry(renderer, onlyBox(renderer), {
    x: 500,
    y: 500,
    width: 500,
    height: 281.25,
  });
});

const COLORED_FIXTURE = {
  x: 0.1,
  y: 0.1,
  w: 0.3,
  h: 0.1,
  text: "HELLO",
  translated: "Xin chào",
  paragraph: false,
  backgroundColor: "#123456",
  textColor: "#FEDCBA",
};

test("full-cover sampled colors use the same stable box as preview and native", () => {
  const renderer = createRenderer(640, 360);
  renderer.source.emit(payload([COLORED_FIXTURE], {
    frameWidth: 640,
    frameHeight: 360,
  }));

  const box = onlyBox(renderer);
  assertGeometry(renderer, box, { x: 64, y: 36, width: 192, height: 36 });
  assert.equal(pill(box).style.background, "#123456");
  assert.equal(pill(box).style.color, "#FEDCBA");
  assert.equal(boxText(box), COLORED_FIXTURE.translated);
});

test("sampled material colors keep the glass alpha policy", () => {
  const renderer = createRenderer(640, 360);
  renderer.source.emit(appearancePayload([COLORED_FIXTURE], appearanceWithoutWallpaper({
    glass: "transparent",
    strength: 60,
  }), {
    frameWidth: 640,
    frameHeight: 360,
  }));

  const box = onlyBox(renderer);
  assert.equal(pill(box).style.background, "rgba(18, 52, 86, 0.6980392156862745)");
  assert.equal(materialText(box).style.color, "#FEDCBA");
});

test("incomplete or malformed sampled colors keep the fixed palette", () => {
  const renderer = createRenderer(640, 360);
  renderer.source.emit(payload([{
    ...COLORED_FIXTURE,
    textColor: undefined,
  }], {
    frameWidth: 640,
    frameHeight: 360,
  }));

  assert.equal(pill(onlyBox(renderer)).style.background, undefined);
  assert.equal(pill(onlyBox(renderer)).style.color, undefined);
});

test("text that cannot fit truncates inside the exact stable box", () => {
  const renderer = createRenderer(1000, 1000);
  const measureElement = renderer.window.document.body.children.find(
    (child) => child !== renderer.stage,
  );
  Object.defineProperty(measureElement, "offsetHeight", {
    get() { return Number.parseFloat(this.style.fontSize) * 6; },
  });
  const paragraph = {
    ...COLORED_FIXTURE,
    x: 0,
    y: 0,
    w: 0.2,
    h: 0.05,
    translated: "A result text that cannot fit at the minimum font size",
  };
  renderer.source.emit(appearancePayload([paragraph], appearanceWithoutWallpaper({
    glass: "transparent",
    strength: 60,
  }), {
    frameWidth: 1000,
    frameHeight: 1000,
  }));

  const box = onlyBox(renderer);
  const renderedPill = pill(box);
  assertGeometry(renderer, box, { x: 0, y: 0, width: 200, height: 50 });
  assertStylePixels(renderedPill, "width", 200);
  assertStylePixels(renderedPill, "height", 50);
  assert.equal(renderedPill.style.fontSize, "9px");
  assert.ok(boxText(box).endsWith("…"));
  assert.ok(boxText(box).length < paragraph.translated.length);
});

const dimensionFallbackCases = [
  {
    name: "both dimensions missing",
    value: payload([FALLBACK_BOX], {}),
  },
  {
    name: "height missing",
    value: payload([FALLBACK_BOX], { frameWidth: 1920 }),
  },
  {
    name: "zero width",
    value: payload([FALLBACK_BOX], { frameWidth: 0, frameHeight: 1080 }),
  },
  {
    name: "zero height",
    value: payload([FALLBACK_BOX], { frameWidth: 1920, frameHeight: 0 }),
  },
  {
    name: "negative width",
    value: payload([FALLBACK_BOX], { frameWidth: -1920, frameHeight: 1080 }),
  },
  {
    name: "negative height",
    value: payload([FALLBACK_BOX], { frameWidth: 1920, frameHeight: -1080 }),
  },
  {
    name: "non-finite width",
    value: `{"seq":1,"frameWidth":1e309,"frameHeight":1080,"cornerTicks":true,"boxes":[${JSON.stringify(FALLBACK_BOX)}]}`,
  },
  {
    name: "non-finite height",
    value: `{"seq":1,"frameWidth":1920,"frameHeight":1e309,"cornerTicks":true,"boxes":[${JSON.stringify(FALLBACK_BOX)}]}`,
  },
];

for (const dimensionCase of dimensionFallbackCases) {
  test(`invalid frame dimensions use the full viewport: ${dimensionCase.name}`, () => {
    const renderer = createRenderer(800, 600);
    renderer.source.emit(dimensionCase.value);

    assertGeometry(renderer, onlyBox(renderer), {
      x: 80,
      y: 120,
      width: 240,
      height: 150,
    });
  });
}

test("out-of-frame and negative coordinates clamp like the native overlay", () => {
  const renderer = createRenderer(1000, 500);
  renderer.source.emit(
    payload([
      { ...REFERENCE_BOX, x: 0.95, y: -0.1, w: 0.2, h: 0.3, translated: "Clamped right" },
      { ...REFERENCE_BOX, x: -0.2, y: 0.2, w: 0.1, h: 0.1, translated: "Clamped left" },
    ]),
  );

  const renderedBoxes = boxes(renderer);
  assert.equal(renderedBoxes.length, 2);
  assertGeometry(renderer, renderedBoxes[0], {
    x: 900,
    y: 0,
    width: 44.444444,
    height: 150,
  });
  assertGeometry(renderer, renderedBoxes[1], {
    x: 55.555556,
    y: 100,
    width: 88.888889,
    height: 50,
  });
});

test("boxes with no area after clamping are skipped", () => {
  const renderer = createRenderer(1000, 500);
  renderer.source.emit(
    payload([
      { ...REFERENCE_BOX, x: 1, y: 0.5, w: 0.1, h: 0.1 },
      { ...REFERENCE_BOX, x: 0.2, y: 1, w: 0.1, h: 0.1 },
      { ...REFERENCE_BOX, x: 0.2, y: 0.2, w: 0, h: 0.1 },
      { ...REFERENCE_BOX, x: 0.2, y: 0.2, w: 0.1, h: 0 },
      { ...REFERENCE_BOX, x: 0.2, y: 0.2, w: -0.1, h: 0.1 },
      { ...REFERENCE_BOX, x: 0.2, y: 0.2, w: 0.1, h: -0.1 },
    ]),
  );

  assert.equal(boxes(renderer).length, 0);
});

test("malformed JSON keeps the previous scene", () => {
  const renderer = createRenderer(800, 600);
  renderer.source.emit(payload([FALLBACK_BOX], {}));

  renderer.source.emit("{not valid JSON");

  const keptBox = onlyBox(renderer);
  assert.equal(boxText(keptBox), FALLBACK_BOX.translated);
  assertGeometry(renderer, keptBox, { x: 80, y: 120, width: 240, height: 150 });
});

function nonFiniteGeometryPayload(property) {
  return JSON.stringify(payload([REFERENCE_BOX])).replace(
    `"${property}":0.5`,
    `"${property}":1e309`,
  );
}

const missingGeometryBox = { ...REFERENCE_BOX };
delete missingGeometryBox.x;

const malformedStructureCases = [
  { name: "null root", value: "null" },
  { name: "array root", value: "[]" },
  { name: "string root", value: '"not a payload"' },
  { name: "number root", value: "42" },
  { name: "null boxes", value: { ...payload([REFERENCE_BOX]), boxes: null } },
  { name: "object boxes", value: { ...payload([REFERENCE_BOX]), boxes: {} } },
  { name: "string boxes", value: { ...payload([REFERENCE_BOX]), boxes: "invalid" } },
  { name: "null box entry", value: payload([null]) },
  { name: "array box entry", value: payload([[]]) },
  { name: "string box entry", value: payload(["invalid"]) },
  { name: "non-finite x", value: nonFiniteGeometryPayload("x") },
  { name: "non-finite y", value: nonFiniteGeometryPayload("y") },
  { name: "non-finite w", value: nonFiniteGeometryPayload("w") },
  { name: "non-finite h", value: nonFiniteGeometryPayload("h") },
  {
    name: "numeric-string geometry",
    value: payload([{ ...REFERENCE_BOX, x: "0.5" }]),
  },
  { name: "missing geometry", value: payload([missingGeometryBox]) },
];

for (const malformedCase of malformedStructureCases) {
  test(`malformed structure preserves the latest valid scene through resize: ${malformedCase.name}`, () => {
    const renderer = createRenderer(1000, 1000);
    renderer.source.emit(
      payload([{ ...REFERENCE_BOX, translated: "Last valid payload" }]),
    );
    const validBox = onlyBox(renderer);

    assert.doesNotThrow(
      () => renderer.source.emit(malformedCase.value),
      `${malformedCase.name} must be rejected without throwing`,
    );
    assert.strictEqual(
      onlyBox(renderer),
      validBox,
      `${malformedCase.name} must not clear or replace the valid scene`,
    );

    renderer.resize(800, 600);
    renderer.flushAnimationFrame();

    const resizedBox = onlyBox(renderer);
    assert.equal(boxText(resizedBox), "Last valid payload");
    assertGeometry(renderer, resizedBox, { x: 400, y: 300, width: 400, height: 225 });
  });
}

test("a valid empty payload clears the previous scene", () => {
  const renderer = createRenderer();
  renderer.source.emit(payload([REFERENCE_BOX]));

  renderer.source.emit({
    seq: 2,
    frameWidth: 0,
    frameHeight: 0,
    cornerTicks: true,
    boxes: [],
  });

  assert.equal(boxes(renderer).length, 0);
});

test("a valid empty payload stays empty after resize", () => {
  const renderer = createRenderer();
  renderer.source.emit(payload([REFERENCE_BOX]));
  renderer.source.emit(payload([]));

  renderer.resize(800, 600);
  renderer.flushAnimationFrame();

  assert.equal(boxes(renderer).length, 0);
});

test("resize renders the latest valid payload without waiting for another SSE event", () => {
  const renderer = createRenderer(1000, 1000);
  renderer.source.emit(
    payload([{ ...REFERENCE_BOX, translated: "Old payload" }], {
      frameWidth: 1000,
      frameHeight: 1000,
    }),
  );
  renderer.source.emit({
    ...payload([{ ...REFERENCE_BOX, translated: "Latest valid payload" }]),
    seq: 2,
  });
  renderer.source.emit("{malformed after the latest valid payload");

  renderer.resize(800, 600);
  renderer.flushAnimationFrame();

  const box = onlyBox(renderer);
  assert.equal(boxText(box), "Latest valid payload");
  assertGeometry(renderer, box, { x: 400, y: 300, width: 400, height: 225 });
});

test("a resize burst keeps one pending RAF and renders the final viewport geometry", () => {
  const renderer = createRenderer(1000, 1000);
  renderer.source.emit(payload([REFERENCE_BOX]));

  renderer.resize(1200, 900);
  renderer.resize(640, 480);
  renderer.resize(800, 600);

  assert.equal(renderer.pendingAnimationFrameCount(), 1);
  renderer.flushAnimationFrame();

  assert.equal(renderer.pendingAnimationFrameCount(), 0);
  assertGeometry(renderer, onlyBox(renderer), {
    x: 400,
    y: 300,
    width: 400,
    height: 225,
  });
});

test("font fit measures the full stable box before font padding", () => {
  const renderer = createRenderer(1000, 1000);
  const measureElement = renderer.window.document.body.children.find(
    (child) => child !== renderer.stage,
  );
  assert.ok(measureElement, "renderer must create its text measurement element");

  const measurements = [];
  Object.defineProperty(measureElement, "offsetHeight", {
    get() {
      const fontSize = Number.parseFloat(this.style.fontSize);
      measurements.push({
        fontSize,
        width: Number.parseFloat(this.style.width),
      });
      return fontSize * 6;
    },
  });

  renderer.source.emit(
    payload(
      [{ ...REFERENCE_BOX, x: 0, y: 0, w: 0.2, h: 0.2, translated: "Six lines" }],
      { frameWidth: 1000, frameHeight: 1000 },
    ),
  );

  const pill = onlyBox(renderer).children.find((child) =>
    child.className.split(/\s+/).includes("pill"),
  );
  assert.ok(pill, "rendered box must contain its pill");
  assert.equal(pill.style.fontSize, "31px");
  assert.ok(
    Math.abs(measurements[0].width - 178.3) < 0.001,
    `first measurement must use the 200px box width minus horizontal padding; got ${measurements[0].width}px`,
  );
});

test("cornerTicks=false removes ticks without changing the rendered box", () => {
  const enabledRenderer = createRenderer(1000, 1000);
  enabledRenderer.source.emit(payload([REFERENCE_BOX]));
  const enabledBox = onlyBox(enabledRenderer);

  const disabledRenderer = createRenderer(1000, 1000);
  disabledRenderer.source.emit({
    ...payload([REFERENCE_BOX]),
    cornerTicks: false,
  });
  const disabledBox = onlyBox(disabledRenderer);

  assert.equal(ticks(disabledBox).length, 0);
  assert.deepEqual(
    geometry(disabledRenderer, disabledBox),
    geometry(enabledRenderer, enabledBox),
  );
  assert.deepEqual(pill(disabledBox).style, pill(enabledBox).style);
  assert.equal(boxText(disabledBox), boxText(enabledBox));
  assert.equal(boxText(disabledBox), REFERENCE_BOX.translated);
});

const missingCornerTicksPayload = payload([REFERENCE_BOX, FALLBACK_BOX]);
delete missingCornerTicksPayload.cornerTicks;

const cornerTickEnabledCases = [
  {
    name: "missing cornerTicks defaults to four ticks per rendered box",
    value: missingCornerTicksPayload,
  },
  {
    name: "explicit cornerTicks=true renders four ticks per rendered box",
    value: payload([REFERENCE_BOX, FALLBACK_BOX]),
  },
];

for (const tickCase of cornerTickEnabledCases) {
  test(tickCase.name, () => {
    const renderer = createRenderer(1000, 1000);
    renderer.source.emit(tickCase.value);

    const renderedBoxes = boxes(renderer);
    assert.equal(renderedBoxes.length, 2);
    for (const box of renderedBoxes) {
      assert.equal(ticks(box).length, 4);
    }
  });
}

function appearance(overrides = {}) {
  return {
    revision: 3,
    glass: "off",
    strength: 60,
    fit: "fill",
    opacity: 40,
    fade: false,
    wallpaperUrl: "/appearance/wallpaper?revision=3",
    ...overrides,
  };
}

function appearanceWithoutWallpaper(overrides = {}) {
  const value = appearance(overrides);
  delete value.wallpaperUrl;
  return value;
}

function appearancePayload(boxes, value, dimensions = { frameWidth: 1920, frameHeight: 1080 }) {
  return { ...payload(boxes, dimensions), appearance: value };
}

function descendantsWithClass(element, className) {
  const matches = [];
  for (const child of element.children) {
    if (child.className.split(/\s+/).includes(className)) matches.push(child);
    matches.push(...descendantsWithClass(child, className));
  }
  return matches;
}

function wallpaper(box) {
  const layers = descendantsWithClass(box, "wallpaper");
  assert.equal(layers.length, 1, "expected exactly one wallpaper layer in the pill");
  return layers[0];
}

function materialText(box) {
  const texts = descendantsWithClass(box, "pill-text");
  assert.equal(texts.length, 1, "expected exactly one unfiltered material text element");
  return texts[0];
}

function assertStylePixels(element, property, expected, tolerance = 0.001) {
  const raw = String(element.style[property] ?? "");
  assert.ok(raw.endsWith("px"), `${property} must be a pixel value; got ${raw}`);
  const actual = Number.parseFloat(raw);
  assert.ok(
    Math.abs(actual - expected) <= tolerance,
    `${property}: expected ${expected}px ±${tolerance}, got ${actual}px`,
  );
}

function assertBaseAlpha(element, expected) {
  const match = String(element.style.background).match(
    /^rgba\(5, 12, 14, ([0-9.]+)\)$/,
  );
  assert.ok(match, `material pill must set its native base fill; got ${element.style.background}`);
  assert.ok(
    Math.abs(Number(match[1]) - expected) < 0.000001,
    `expected base alpha ${expected}, got ${match[1]}`,
  );
}

function sceneSnapshot(element) {
  return {
    tagName: element.tagName,
    className: element.className,
    style: { ...element.style },
    text: element._textContent,
    children: element.children.map(sceneSnapshot),
  };
}

test("missing appearance and valid Off without wallpaper keep the exact legacy scene", () => {
  const legacy = createRenderer(1000, 1000);
  legacy.source.emit(payload([REFERENCE_BOX]));

  const off = createRenderer(1000, 1000);
  off.source.emit(appearancePayload([REFERENCE_BOX], appearanceWithoutWallpaper()));

  assert.deepEqual(sceneSnapshot(off.stage), sceneSnapshot(legacy.stage));
  assert.equal(off.images.length, 0);
  assert.equal(descendantsWithClass(off.stage, "wallpaper").length, 0);
});

const malformedAppearanceCases = [
  null,
  [],
  "frosted",
  42,
  appearance({ revision: -1 }),
  appearance({ revision: 1.5 }),
  appearance({ glass: "blur" }),
  appearance({ strength: -1 }),
  appearance({ strength: 101 }),
  appearance({ fit: "repeat" }),
  appearance({ opacity: -1 }),
  appearance({ opacity: 101 }),
  appearance({ fade: "true" }),
];

for (const [index, malformed] of malformedAppearanceCases.entries()) {
  test(`malformed appearance ${index} falls back to Off and never fetches`, () => {
    const legacy = createRenderer(1000, 1000);
    legacy.source.emit(payload([REFERENCE_BOX]));
    const renderer = createRenderer(1000, 1000);

    renderer.source.emit(appearancePayload([REFERENCE_BOX], malformed));

    assert.deepEqual(sceneSnapshot(renderer.stage), sceneSnapshot(legacy.stage));
    assert.equal(renderer.images.length, 0);
  });
}

const rejectedWallpaperUrls = [
  "/appearance/wallpaper?revision=2",
  "/appearance/wallpaper?revision=3&path=other",
  "/other/wallpaper?revision=3",
  "https://example.invalid/appearance/wallpaper?revision=3",
  "//example.invalid/appearance/wallpaper?revision=3",
  "data:image/png;base64,AAAA",
  "C:\\appearance\\3.png",
  3,
  null,
];

for (const url of rejectedWallpaperUrls) {
  test(`invalid or revision-mismatched wallpaper URL has no image layer: ${String(url)}`, () => {
    const renderer = createRenderer();
    renderer.source.emit(appearancePayload([REFERENCE_BOX], appearance({ wallpaperUrl: url })));

    assert.equal(renderer.images.length, 0);
    assert.equal(descendantsWithClass(renderer.stage, "wallpaper").length, 0);
    assert.equal(descendantsWithClass(renderer.stage, "pill").length, 1);
  });
}

test("Off plus wallpaper caches one revisioned image and preserves geometry across decode", () => {
  const renderer = createRenderer(1000, 1000);
  const value = appearancePayload([REFERENCE_BOX], appearance());
  renderer.source.emit(value);

  assert.equal(renderer.images.length, 1);
  assert.equal(renderer.images[0].src, "/appearance/wallpaper?revision=3");
  assert.equal(descendantsWithClass(renderer.stage, "wallpaper").length, 0);
  assertGeometry(renderer, onlyBox(renderer), { x: 500, y: 500, width: 500, height: 281.25 });
  assertBaseAlpha(pill(onlyBox(renderer)), 222 / 255);

  renderer.succeedImage(0);

  assert.equal(wallpaper(onlyBox(renderer)).style.backgroundImage,
    'url("/appearance/wallpaper?revision=3")');
  assertGeometry(renderer, onlyBox(renderer), { x: 500, y: 500, width: 500, height: 281.25 });
  renderer.source.emit({ ...value, seq: 2 });
  renderer.resize(1000, 1000);
  renderer.flushAnimationFrame();
  assert.equal(renderer.images.length, 1, "same revision must reuse its one decoded image");
});

test("failed or pending-delete wallpaper keeps base geometry and is not retried per frame", () => {
  const renderer = createRenderer(1000, 1000);
  const value = appearancePayload([REFERENCE_BOX], appearance());
  renderer.source.emit(value);
  const before = sceneSnapshot(renderer.stage);

  renderer.failImage(0);
  const legacy = createRenderer(1000, 1000);
  legacy.source.emit(payload([REFERENCE_BOX]));
  assert.deepEqual(sceneSnapshot(renderer.stage), sceneSnapshot(legacy.stage),
    "Off with an unavailable wallpaper must return to the exact native legacy base path");
  renderer.source.emit({ ...value, seq: 2 });
  renderer.resize(800, 600);
  renderer.flushAnimationFrame();

  assert.equal(renderer.images.length, 1);
  assert.equal(descendantsWithClass(renderer.stage, "wallpaper").length, 0);
  assert.equal(boxText(onlyBox(renderer)), REFERENCE_BOX.translated);
  assertGeometry(renderer, onlyBox(renderer), { x: 400, y: 300, width: 400, height: 225 });
  assert.ok(before.children.length > 0, "positive control must render a base pill before failure");
});

for (const glass of ["transparent", "frosted"]) {
  test(`${glass} without wallpaper uses native base alpha and never creates an image`, () => {
    const renderer = createRenderer(1000, 1000);
    renderer.source.emit(appearancePayload(
      [REFERENCE_BOX],
      appearanceWithoutWallpaper({ glass, strength: 60 }),
    ));

    assert.equal(renderer.images.length, 0);
    assertBaseAlpha(pill(onlyBox(renderer)), 155 / 255);
    assert.equal(materialText(onlyBox(renderer)).textContent, REFERENCE_BOX.translated);
    assert.equal(descendantsWithClass(renderer.stage, "wallpaper").length, 0);
  });
}

const fitCases = [
  { fit: "fill", size: [1125, 562.5], position: [-62.5, 0] },
  { fit: "fit", size: [1000, 500], position: [0, 31.25] },
  { fit: "stretch", size: [1000, 562.5], position: [0, 0] },
];

for (const fitCase of fitCases) {
  test(`${fitCase.fit} uses hand-derived content crop rather than an independent pill image`, () => {
    const renderer = createRenderer(1000, 1000);
    renderer.source.emit(appearancePayload(
      [REFERENCE_BOX],
      appearance({ fit: fitCase.fit, opacity: 100 }),
    ));
    renderer.succeedImage(0, 400, 200);

    const layer = wallpaper(onlyBox(renderer));
    // Content is (0,218.75,1000,562.5); the final box starts at (500,500).
    assertStylePixels(layer, "left", -500);
    assertStylePixels(layer, "top", -281.25);
    assertStylePixels(layer, "width", 1000);
    assertStylePixels(layer, "height", 562.5);
    const [width, height] = layer.style.backgroundSize.split(" ").map(Number.parseFloat);
    assert.ok(Math.abs(width - fitCase.size[0]) < 0.001);
    assert.ok(Math.abs(height - fitCase.size[1]) < 0.001);
    const [x, y] = layer.style.backgroundPosition.split(" ").map(Number.parseFloat);
    assert.ok(Math.abs(x - fitCase.position[0]) < 0.001);
    assert.ok(Math.abs(y - fitCase.position[1]) < 0.001);
  });
}

test("wallpaper opacity and edge fade belong to the shared content layer", () => {
  const renderer = createRenderer(1000, 1000);
  renderer.source.emit(appearancePayload(
    [REFERENCE_BOX],
    appearance({ opacity: 40, fade: true }),
  ));
  renderer.succeedImage(0);

  const layer = wallpaper(onlyBox(renderer));
  assert.equal(layer.style.opacity, "0.4");
  const gradient = "linear-gradient(to right, transparent 0%, #000 12%, #000 88%, transparent 100%)";
  assert.equal(layer.style.maskImage, gradient);
  assert.equal(layer.style.webkitMaskImage, gradient);
  assert.equal(layer.style.maskSize, "100% 100%");
  assert.equal(layer.style.webkitMaskSize, "100% 100%");
});

test("adjacent pills continue one content crop and one cached image", () => {
  const adjacent = [
    { ...REFERENCE_BOX, x: 0.1, y: 0.2, w: 0.2, h: 0.2, translated: "A" },
    { ...REFERENCE_BOX, x: 0.3, y: 0.2, w: 0.2, h: 0.2, translated: "B" },
  ];
  const renderer = createRenderer(1000, 1000);
  renderer.source.emit(appearancePayload(adjacent, appearance({ fit: "stretch" }), {
    frameWidth: 1000,
    frameHeight: 1000,
  }));
  renderer.succeedImage(0, 40, 20);

  const renderedBoxes = boxes(renderer);
  const first = wallpaper(renderedBoxes[0]);
  const second = wallpaper(renderedBoxes[1]);
  assertStylePixels(first, "left", -100);
  assertStylePixels(second, "left", -300);
  assert.equal(first.style.top, second.style.top);
  assert.equal(first.style.backgroundSize, second.style.backgroundSize);
  assert.equal(first.style.backgroundPosition, second.style.backgroundPosition);
  assert.equal(renderer.images.length, 1);
});

test("material render order is base, wallpaper, border/ticks, then unfiltered text", () => {
  const renderer = createRenderer(1000, 1000);
  renderer.source.emit(appearancePayload([REFERENCE_BOX], appearance()));
  renderer.succeedImage(0);

  const box = onlyBox(renderer);
  const renderedPill = pill(box);
  assert.ok(renderedPill.className.split(/\s+/).includes("material"));
  assert.equal(renderedPill.children[0].className, "wallpaper");
  assert.equal(renderedPill.children[1].className, "pill-text");
  assert.ok(box.children.indexOf(renderedPill) < box.children.indexOf(ticks(box)[0]));
  assert.equal(materialText(box).textContent, REFERENCE_BOX.translated);
});

test("paragraph truncation keeps the wallpaper mapped to the exact OCR box", () => {
  const renderer = createRenderer(1000, 1000);
  const measureElement = renderer.window.document.body.children.find(
    (child) => child !== renderer.stage,
  );
  Object.defineProperty(measureElement, "offsetHeight", {
    get() { return Number.parseFloat(this.style.fontSize) * 6; },
  });
  const paragraph = {
    ...REFERENCE_BOX,
    x: 0,
    y: 0,
    w: 0.2,
    h: 0.05,
    paragraph: true,
    translated: "A paragraph that is truncated inside its OCR box",
  };
  renderer.source.emit(appearancePayload([paragraph], appearance({ fit: "stretch" }), {
    frameWidth: 1000,
    frameHeight: 1000,
  }));
  renderer.succeedImage(0, 40, 20);

  const box = onlyBox(renderer);
  const renderedPill = pill(box);
  assert.equal(renderedPill.style.fontSize, "9px");
  assertStylePixels(renderedPill, "height", 50);
  assertStylePixels(wallpaper(box), "top", 0);
  assert.ok(materialText(box).textContent.endsWith("…"));
});

const noPillCases = [
  {
    name: "empty text",
    box: { ...REFERENCE_BOX, text: "", translated: "" },
    legacyText: "",
    legacyFontSize: "31px",
    legacyPadding: "3.7199999999999998px 10.85px",
  },
  {
    name: "whitespace text",
    box: { ...REFERENCE_BOX, text: " ", translated: "   " },
    legacyText: "   ",
    legacyFontSize: "31px",
    legacyPadding: "3.7199999999999998px 10.85px",
  },
  {
    name: "tiny box",
    box: { ...REFERENCE_BOX, x: 0.1, y: 0.1, w: 0.005, h: 0.009, translated: "X" },
    legacyText: "X",
    legacyFontSize: "12px",
    legacyPadding: "2px 4.199999999999999px",
  },
];

function assertFixedLegacyPill(box, expected) {
  const renderedPill = pill(box);
  assert.equal(box.className, "box");
  assert.equal(renderedPill.className, "pill");
  assert.equal(boxText(box), expected.legacyText);
  assert.deepEqual({ ...renderedPill.style }, {
    cssText: "",
    fontSize: expected.legacyFontSize,
    padding: expected.legacyPadding,
  });
  assert.equal(renderedPill.children.length, 0, "legacy pill owns text directly, without layers");
  assert.deepEqual(ticks(box).map((tick) => tick.className), [
    "tick t1",
    "tick t2",
    "tick t3",
    "tick t4",
  ]);
  assert.equal(descendantsWithClass(box, "wallpaper").length, 0);
  assert.equal(descendantsWithClass(box, "pill-text").length, 0);
}

for (const appearanceSource of ["missing appearance", "valid Off without wallpaper"]) {
  for (const edgeCase of noPillCases) {
    test(`${appearanceSource} preserves fixed legacy pill behavior for ${edgeCase.name}`, () => {
      const renderer = createRenderer(1000, 1000);
      renderer.source.emit(appearanceSource === "missing appearance"
        ? payload([edgeCase.box])
        : appearancePayload([edgeCase.box], appearanceWithoutWallpaper()));

      assertFixedLegacyPill(onlyBox(renderer), edgeCase);
      assert.equal(renderer.images.length, 0);
    });
  }
}

for (const edgeCase of noPillCases) {
  test(`failed Off wallpaper preserves fixed legacy pill behavior for ${edgeCase.name}`, () => {
    const renderer = createRenderer(1000, 1000);
    renderer.source.emit(appearancePayload([edgeCase.box], appearance()));
    renderer.failImage(0);

    assertFixedLegacyPill(onlyBox(renderer), edgeCase);
    assert.equal(renderer.images.length, 1, "failed revision must remain a bounded fallback marker");
  });
}

for (const noPillCase of noPillCases.filter((item) => item.name !== "tiny box")) {
  for (const glass of ["off", "transparent", "frosted"]) {
    test(`${glass} ${noPillCase.name} retains four ticks without a pill or wallpaper`, () => {
      const renderer = createRenderer(1000, 1000);
      const value = glass === "off"
        ? appearance({ fit: "stretch" })
        : appearanceWithoutWallpaper({ glass });
      renderer.source.emit(appearancePayload([noPillCase.box], value));

      const box = onlyBox(renderer);
      assert.equal(descendantsWithClass(box, "pill").length, 0);
      assert.equal(descendantsWithClass(box, "wallpaper").length, 0);
      assert.equal(ticks(box).length, 4);
    });
  }
}

test("tiny material box now covers the full stable rectangle", () => {
  const renderer = createRenderer(1000, 1000);
  const tiny = { ...REFERENCE_BOX, x: 0.1, y: 0.1, w: 0.005, h: 0.009, translated: "X" };
  renderer.source.emit(appearancePayload([tiny], appearanceWithoutWallpaper({ glass: "transparent" }), {
    frameWidth: 1000,
    frameHeight: 1000,
  }));

  const box = onlyBox(renderer);
  assertGeometry(renderer, box, { x: 100, y: 100, width: 5, height: 9 });
  assert.equal(descendantsWithClass(box, "pill").length, 1);
  assert.equal(ticks(box).length, 4);
});

test("wallpaper resize stays coalesced, remaps content and does not reload", () => {
  const renderer = createRenderer(1000, 1000);
  renderer.source.emit(appearancePayload([REFERENCE_BOX], appearance({ fit: "stretch" })));
  renderer.succeedImage(0);

  renderer.resize(1200, 900);
  renderer.resize(640, 480);
  renderer.resize(800, 600);
  assert.equal(renderer.pendingAnimationFrameCount(), 1);
  renderer.flushAnimationFrame();

  assertGeometry(renderer, onlyBox(renderer), { x: 400, y: 300, width: 400, height: 225 });
  const layer = wallpaper(onlyBox(renderer));
  assertStylePixels(layer, "left", -400);
  assertStylePixels(layer, "top", -225);
  assertStylePixels(layer, "width", 800);
  assertStylePixels(layer, "height", 450);
  assert.equal(renderer.images.length, 1);
});

test("empty appearance frames clear without a wallpaper request or cache growth", () => {
  const renderer = createRenderer(1000, 1000);
  const value = appearancePayload([REFERENCE_BOX], appearance());
  renderer.source.emit(value);
  assert.equal(renderer.images.length, 1);

  renderer.source.emit(appearancePayload([], appearance()));
  assert.equal(boxes(renderer).length, 0);
  assert.equal(renderer.images.length, 1, "an empty frame must not request a new image");
  renderer.resize(800, 600);
  renderer.flushAnimationFrame();
  assert.equal(boxes(renderer).length, 0);

  renderer.source.emit({ ...value, seq: 3 });
  assert.equal(renderer.images.length, 1, "the same revision survives an empty clear");
  renderer.succeedImage(0);
  assert.equal(descendantsWithClass(renderer.stage, "wallpaper").length, 1);
});

test("only the newest revision load can publish and the active image cache is bounded", () => {
  const renderer = createRenderer(1000, 1000);
  renderer.source.emit(appearancePayload([REFERENCE_BOX], appearance()));
  const staleLoad = renderer.images[0].onload;
  renderer.source.emit(appearancePayload([REFERENCE_BOX], appearance({
    revision: 4,
    wallpaperUrl: "/appearance/wallpaper?revision=4",
  })));
  assert.equal(renderer.images.length, 2);

  renderer.images[0].naturalWidth = 400;
  renderer.images[0].naturalHeight = 200;
  staleLoad();
  assert.equal(descendantsWithClass(renderer.stage, "wallpaper").length, 0);
  renderer.succeedImage(1);
  assert.equal(wallpaper(onlyBox(renderer)).style.backgroundImage,
    'url("/appearance/wallpaper?revision=4")');

  renderer.source.emit(appearancePayload([REFERENCE_BOX], appearance()));
  assert.equal(renderer.images.length, 3, "only the superseded active entry may be replaced");
  renderer.succeedImage(2);
  renderer.source.emit(appearancePayload([REFERENCE_BOX], appearance()));
  assert.equal(renderer.images.length, 3, "returning frames must not append cache entries");
});

test("non-contract payload fields cannot trigger image bytes or arbitrary requests", () => {
  const renderer = createRenderer();
  const value = appearanceWithoutWallpaper({
    sourceUrl: "https://example.invalid/source.png",
    path: "C:\\appearance\\3.png",
    bytes: "AAAA",
    image: "data:image/png;base64,AAAA",
  });
  renderer.source.emit(appearancePayload([REFERENCE_BOX], value));

  assert.equal(renderer.images.length, 0);
  assert.equal(descendantsWithClass(renderer.stage, "wallpaper").length, 0);
  assert.equal(renderer.source.url, "/events");
});
