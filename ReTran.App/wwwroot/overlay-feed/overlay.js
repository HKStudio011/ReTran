/*
 * ReTran OBS overlay page script.
 * Subscribes to the SSE feed at /events and renders one absolutely-positioned
 * element per translated box, using the 0-1 coordinates sent by the server.
 * Font size follows the same rule as the native overlays: the largest size
 * whose wrapped block fits the box interior (no line cap; the pill grows
 * downward when even the floor size does not fit) — spec 2026-11-13.
 * No external network resources: everything is served by the same loopback server.
 */
(function () {
  "use strict";

  // Mirror of BoxAnnotationStyle constants (Core/App): change all three together.
  // Bản sao hằng số BoxAnnotationStyle (Core/App): sửa thì sửa cả ba nơi.
  var INSET_PX = 4;
  var MIN_FONT_PX = 9;
  var MAX_FONT_PX = 40;
  var FONT_HEIGHT_RATIO = 0.5;
  var FONT_FAMILY = "'Segoe UI', system-ui, sans-serif";

  function padX(px) { return Math.max(4, px * 0.35); }
  function padY(px) { return Math.max(2, px * 0.12); }

  var stage = document.getElementById("stage");

  /* One hidden element re-used for every measurement (mirrors MeasureBlock + PadY). */
  var measureEl = document.createElement("div");
  measureEl.style.cssText =
    "position:absolute;left:-10000px;top:0;visibility:hidden;white-space:pre-wrap;" +
    "word-wrap:break-word;font-family:" + FONT_FAMILY + ";line-height:1.15;";
  document.body.appendChild(measureEl);

  function measureHeight(text, px, innerWidth) {
    measureEl.style.width = Math.max(1, innerWidth - 2 * padX(px)) + "px";
    measureEl.style.fontSize = px + "px";
    measureEl.textContent = text;
    return measureEl.offsetHeight;
  }

  function fits(text, px, innerWidth, innerHeight) {
    return measureHeight(text, px, innerWidth) + 2 * padY(px) <= innerHeight + 0.5;
  }

  /*
   * Largest size (floor..cap) whose wrapped block fits the inner width/height — no line cap.
   * The cap scales with the canvas width like the native viewport scale (40 × max(0.5, w/1280)).
   */
  function fitFont(text, innerWidth, innerHeight, boxHeightPx) {
    var cap = Math.max(20, MAX_FONT_PX * Math.max(0.5, window.innerWidth / 1280));
    var high = Math.round(Math.max(12, Math.min(cap, FONT_HEIGHT_RATIO * boxHeightPx)));
    if (fits(text, high, innerWidth, innerHeight)) return high;

    var low = MIN_FONT_PX, best = low;
    var from = low + 1, to = high - 1;
    while (from <= to) {
      var mid = (from + to) >> 1;
      if (fits(text, mid, innerWidth, innerHeight)) { best = mid; from = mid + 1; }
      else { to = mid - 1; }
    }
    return best;
  }

  function clearStage() {
    while (stage.firstChild) {
      stage.removeChild(stage.firstChild);
    }
  }

  function tick(name) {
    var el = document.createElement("span");
    el.className = "tick " + name;
    return el;
  }

  /* Native OverlayLayout.ContentRect: preserve frame aspect or use the full viewport as fallback. */
  function contentRect(payload, viewWidth, viewHeight) {
    var frameWidth = payload.frameWidth;
    var frameHeight = payload.frameHeight;
    if (!Number.isFinite(frameWidth) || !Number.isFinite(frameHeight) ||
        frameWidth <= 0 || frameHeight <= 0) {
      return { x: 0, y: 0, w: viewWidth, h: viewHeight };
    }

    var scale = Math.min(viewWidth / frameWidth, viewHeight / frameHeight);
    var width = frameWidth * scale;
    var height = frameHeight * scale;
    return {
      x: (viewWidth - width) / 2,
      y: (viewHeight - height) / 2,
      w: width,
      h: height,
    };
  }

  function clamp(value, min, max) {
    return Math.max(min, Math.min(value, max));
  }

  /* Map and clamp exactly like native OverlayLayout; null means the box has no drawable area. */
  function renderBox(box, content, viewWidth, viewHeight, cornerTicks) {
    var right = content.x + content.w;
    var bottom = content.y + content.h;
    var x = clamp(content.x + box.x * content.w, content.x, right);
    var y = clamp(content.y + box.y * content.h, content.y, bottom);
    var width = Math.min(box.w * content.w, right - x);
    var height = Math.min(box.h * content.h, bottom - y);
    if (width <= 0 || height <= 0) return null;

    var el = document.createElement("div");
    el.className = "box";
    el.style.left = (x / viewWidth * 100) + "%";
    el.style.top = (y / viewHeight * 100) + "%";
    el.style.width = (width / viewWidth * 100) + "%";
    el.style.height = (height / viewHeight * 100) + "%";

    var text = box.translated ? box.translated : box.text;
    var innerWidth = Math.max(1, width - INSET_PX);
    var innerHeight = Math.max(1, height - 2 * INSET_PX);
    var fontPx = fitFont(text, innerWidth, innerHeight, height);

    var pill = document.createElement("div");
    pill.className = "pill";
    pill.style.fontSize = fontPx + "px";
    pill.style.padding = padY(fontPx) + "px " + padX(fontPx) + "px";
    pill.textContent = text;
    el.appendChild(pill);

    if (cornerTicks !== false) {
      el.appendChild(tick("t1"));
      el.appendChild(tick("t2"));
      el.appendChild(tick("t3"));
      el.appendChild(tick("t4"));
    }
    return el;
  }

  var latestPayload = null;
  var pendingResize = null;

  /* Both SSE and resize render the latest valid payload through this one path. */
  function render() {
    clearStage();
    if (!latestPayload) return;

    var boxes = latestPayload.boxes || [];
    var viewWidth = window.innerWidth;
    var viewHeight = window.innerHeight;
    var content = contentRect(latestPayload, viewWidth, viewHeight);
    var fragment = document.createDocumentFragment();
    for (var i = 0; i < boxes.length; i++) {
      var el = renderBox(boxes[i], content, viewWidth, viewHeight, latestPayload.cornerTicks);
      if (el) fragment.appendChild(el);
    }
    stage.appendChild(fragment);
  }

  function isValidPayload(payload) {
    if (payload === null || typeof payload !== "object" || Array.isArray(payload) ||
        !Array.isArray(payload.boxes)) {
      return false;
    }

    for (var i = 0; i < payload.boxes.length; i++) {
      var box = payload.boxes[i];
      if (box === null || typeof box !== "object" || Array.isArray(box) ||
          !Number.isFinite(box.x) || !Number.isFinite(box.y) ||
          !Number.isFinite(box.w) || !Number.isFinite(box.h)) {
        return false;
      }
    }
    return true;
  }

  /* Each valid event replaces the whole scene; malformed JSON or structure leaves it untouched. */
  function onMessage(event) {
    var payload;
    try {
      payload = JSON.parse(event.data);
    } catch (error) {
      return;
    }

    if (!isValidPayload(payload)) return;
    latestPayload = payload;
    render();
  }

  window.addEventListener("resize", function () {
    if (pendingResize !== null) return;
    pendingResize = window.requestAnimationFrame(function () {
      pendingResize = null;
      render();
    });
  });

  var source = new EventSource("/events");
  source.onmessage = onMessage;

  /* Debug aid for the OBS smoke test: SSE errors are otherwise invisible in a browser source. */
  source.onerror = function (event) {
    console.warn("ReTran overlay: SSE /events error — EventSource reconnects automatically.", event);
  };
})();
