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
    this.textContent = "";
    this.children = [];
    this.parentNode = null;
    this.offsetHeight = 0;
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
  let nextAnimationFrameId = 1;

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

test("font fit measures the inner rectangle after the native 4px inset", () => {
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
  assert.equal(pill.style.fontSize, "30px");
  assert.ok(
    Math.abs(measurements[0].width - 174.3) < 0.001,
    `first measurement must use the 196px inner width minus horizontal padding; got ${measurements[0].width}px`,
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
