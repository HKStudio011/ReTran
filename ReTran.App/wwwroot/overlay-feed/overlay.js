/*
 * ReTran OBS overlay page script.
 * Subscribes to the SSE feed at /events and renders one absolutely-positioned
 * element per translated box, using the 0-1 coordinates sent by the server.
 * Font size follows the same rule as the native overlays: the largest size
 * whose wrapped block fits the full result box. Text that cannot fit at the
 * floor size is truncated inside that exact box.
 * No external network resources: everything is served by the same loopback server.
 */
(function () {
  "use strict";

  // Mirror of BoxAnnotationStyle constants (Core/App): change all together.
  // Bản sao hằng số BoxAnnotationStyle (Core/App): sửa thì sửa cùng lúc.
  var MIN_FONT_PX = 9;
  var MAX_FONT_PX = 40;
  var FONT_HEIGHT_RATIO = 0.5;
  var FONT_FAMILY = "'Segoe UI', system-ui, sans-serif";
  var FADE_MASK = "linear-gradient(to right, transparent 0%, #000 12%, #000 88%, transparent 100%)";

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

  function truncateToFit(text, px, innerWidth, innerHeight) {
    var lineHeight = px * 1.15;
    var maxLines = Math.max(1, Math.floor((innerHeight - 2 * padY(px)) / lineHeight));
    var low = 0, high = text.length, best = 0;
    while (low <= high) {
      var mid = (low + high) >> 1;
      var candidate = prefix(text, mid) + "…";
      var measured = measureHeight(candidate, px, innerWidth);
      var lines = Math.max(1, Math.round(measured / lineHeight));
      if (measured + 2 * padY(px) <= innerHeight + 0.5 && lines <= maxLines) {
        best = mid;
        low = mid + 1;
      } else {
        high = mid - 1;
      }
    }
    return best >= text.length ? text : prefix(text, best) + "…";
  }

  function prefix(text, length) {
    var cut = Math.min(length, text.length);
    if (cut > 0 && cut < text.length && /[\uD800-\uDBFF]/.test(text.charAt(cut - 1))) cut--;
    return text.slice(0, cut).replace(/\s+$/, "");
  }

  function isValidColor(value) {
    return typeof value === "string" && /^#[0-9A-F]{6}$/i.test(value);
  }

  function sampledColors(box) {
    return isValidColor(box.backgroundColor) && isValidColor(box.textColor)
      ? { background: box.backgroundColor, text: box.textColor }
      : null;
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

  function offAppearance() {
    return {
      revision: 0,
      glass: "off",
      strength: 60,
      fit: "fill",
      opacity: 25,
      fade: true,
      wallpaperUrl: null,
    };
  }

  function isIntegerInRange(value, minimum, maximum) {
    return Number.isSafeInteger(value) && value >= minimum && value <= maximum;
  }

  /* Only the exact server-issued relative URL is authorized; all other payload fields are ignored. */
  function normalizeAppearance(value) {
    if (typeof value === "undefined") return offAppearance();
    if (value === null || typeof value !== "object" || Array.isArray(value) ||
        !isIntegerInRange(value.revision, 0, 2147483647) ||
        !isIntegerInRange(value.strength, 0, 100) ||
        !isIntegerInRange(value.opacity, 0, 100) ||
        (value.glass !== "off" && value.glass !== "transparent" && value.glass !== "frosted") ||
        (value.fit !== "fill" && value.fit !== "fit" && value.fit !== "stretch") ||
        typeof value.fade !== "boolean") {
      return offAppearance();
    }

    var expectedUrl = "/appearance/wallpaper?revision=" + value.revision;
    return {
      revision: value.revision,
      glass: value.glass,
      strength: value.strength,
      fit: value.fit,
      opacity: value.opacity,
      fade: value.fade,
      wallpaperUrl: value.wallpaperUrl === expectedUrl ? expectedUrl : null,
    };
  }

  var latestPayload = null;
  var latestAppearance = offAppearance();
  var pendingResize = null;
  var wallpaperEntry = null;
  var wallpaperGeneration = 0;

  function releaseWallpaper() {
    wallpaperGeneration++;
    if (wallpaperEntry) {
      wallpaperEntry.image.onload = null;
      wallpaperEntry.image.onerror = null;
    }
    wallpaperEntry = null;
  }

  /*
   * Own at most one active Image. The decoded current revision survives empty clears and resizes;
   * a failed revision stays as a fallback marker rather than being requested again for each frame.
   */
  function syncWallpaper() {
    var appearance = latestAppearance;
    var url = appearance.wallpaperUrl;
    if (!url) {
      releaseWallpaper();
      return;
    }
    if (wallpaperEntry &&
        (wallpaperEntry.revision !== appearance.revision || wallpaperEntry.url !== url)) {
      releaseWallpaper();
    }
    if (latestPayload.boxes.length === 0 || wallpaperEntry) return;

    var generation = ++wallpaperGeneration;
    var entry = {
      revision: appearance.revision,
      url: url,
      image: new window.Image(),
      width: 0,
      height: 0,
      ready: false,
      failed: false,
    };
    wallpaperEntry = entry;
    entry.image.onload = function () {
      if (generation !== wallpaperGeneration || wallpaperEntry !== entry) return;
      if (!Number.isSafeInteger(entry.image.naturalWidth) ||
          !Number.isSafeInteger(entry.image.naturalHeight) ||
          entry.image.naturalWidth <= 0 || entry.image.naturalHeight <= 0) {
        entry.failed = true;
        render();
        return;
      }
      entry.width = entry.image.naturalWidth;
      entry.height = entry.image.naturalHeight;
      entry.ready = true;
      render();
    };
    entry.image.onerror = function () {
      if (generation !== wallpaperGeneration || wallpaperEntry !== entry) return;
      entry.failed = true;
      render();
    };
    entry.image.src = url;
  }

  function readyWallpaper() {
    return wallpaperEntry && wallpaperEntry.ready &&
      wallpaperEntry.revision === latestAppearance.revision &&
      wallpaperEntry.url === latestAppearance.wallpaperUrl
      ? wallpaperEntry
      : null;
  }

  function materialBaseFill(appearance, colors) {
    var rgb = colors
      ? [
          Number.parseInt(colors.background.slice(1, 3), 16),
          Number.parseInt(colors.background.slice(3, 5), 16),
          Number.parseInt(colors.background.slice(5, 7), 16),
        ]
      : [5, 12, 14];
    var baseAlpha = colors ? 255 : 222;
    if (appearance.glass !== "transparent" && appearance.glass !== "frosted") {
      return "rgba(" + rgb.join(", ") + ", " + baseAlpha / 255 + ")";
    }
    // Native ResultPillFill truncates the base alpha after applying strength.
    var alpha = Math.floor(baseAlpha * (1 - appearance.strength * 0.005)) / 255;
    return "rgba(" + rgb.join(", ") + ", " + alpha + ")";
  }

  /* One content-sized layer is translated behind each final pill, producing a continuous crop. */
  function wallpaperLayer(content, pillRect, appearance, wallpaper) {
    var layer = document.createElement("div");
    layer.className = "wallpaper";
    layer.style.left = (content.x - pillRect.x) + "px";
    layer.style.top = (content.y - pillRect.y) + "px";
    layer.style.width = content.w + "px";
    layer.style.height = content.h + "px";
    layer.style.backgroundImage = 'url("' + wallpaper.url + '")';
    layer.style.opacity = String(appearance.opacity / 100);

    var scaleX = content.w / wallpaper.width;
    var scaleY = content.h / wallpaper.height;
    var scale = appearance.fit === "fit" ? Math.min(scaleX, scaleY) : Math.max(scaleX, scaleY);
    var width = appearance.fit === "stretch" ? content.w : wallpaper.width * scale;
    var height = appearance.fit === "stretch" ? content.h : wallpaper.height * scale;
    var x = appearance.fit === "stretch" ? 0 : (content.w - width) / 2;
    var y = appearance.fit === "stretch" ? 0 : (content.h - height) / 2;
    layer.style.backgroundSize = width + "px " + height + "px";
    layer.style.backgroundPosition = x + "px " + y + "px";
    if (appearance.fade) {
      // Fade belongs to the shared content coordinates, never to each pill's local x-axis.
      layer.style.maskImage = FADE_MASK;
      layer.style.webkitMaskImage = FADE_MASK;
      layer.style.maskSize = "100% 100%";
      layer.style.webkitMaskSize = "100% 100%";
    }
    return layer;
  }

  /* Map and clamp exactly like native OverlayLayout; null means the box has no drawable area. */
  function renderBox(box, content, viewWidth, viewHeight, cornerTicks,
                     appearance, material, wallpaper) {
    var right = content.x + content.w;
    var bottom = content.y + content.h;
    var x = clamp(content.x + box.x * content.w, content.x, right);
    var y = clamp(content.y + box.y * content.h, content.y, bottom);
    var width = Math.min(box.w * content.w, right - x);
    var height = Math.min(box.h * content.h, bottom - y);
    if (width <= 0 || height <= 0) return null;

    var el = document.createElement("div");
    el.className = material ? "box material" : "box";
    el.style.left = (x / viewWidth * 100) + "%";
    el.style.top = (y / viewHeight * 100) + "%";
    el.style.width = (width / viewWidth * 100) + "%";
    el.style.height = (height / viewHeight * 100) + "%";

    // Match native: a blank translated ("" — empty translation cached) renders as empty, never
    // falling back to the source text, so both surfaces skip the box the same way.
    // Khớp native: translated rỗng ("" — bản dịch rỗng được cache) hiển thị rỗng, không fallback
    // về text gốc, để hai bề mặt cùng bỏ box như nhau.
    var text = box.translated == null ? "" : box.translated;
    text = text === null || typeof text === "undefined" ? "" : String(text);
    var innerWidth = Math.max(1, width);
    var innerHeight = Math.max(1, height);
    var hasText = !/^\s*$/.test(text);
    var colors = sampledColors(box);
    // Native no-box behavior is material-only; legacy always creates and fits its box.
    var canDrawPill = !material || (hasText && innerWidth >= 2 && innerHeight >= 2);
    if (canDrawPill) {
      var fontPx = fitFont(text, innerWidth, innerHeight, height);
      if (!fits(text, fontPx, innerWidth, innerHeight)) {
        text = truncateToFit(text, fontPx, innerWidth, innerHeight);
      }
      var pill = document.createElement("div");
      pill.className = material ? "pill material glass-" + appearance.glass : "pill";
      pill.style.fontSize = fontPx + "px";
      pill.style.padding = padY(fontPx) + "px " + padX(fontPx) + "px";

      if (!material) {
        // Off without wallpaper deliberately retains the legacy DOM and CSS path.
        if (colors) {
          pill.style.background = colors.background;
          pill.style.color = colors.text;
        }
        pill.textContent = text;
      } else {
        var pillRect = { x: x, y: y, w: width, h: height };
        var ui = Math.max(0.5, viewWidth / 1280);
        pill.style.left = "0px";
        pill.style.top = "0px";
        pill.style.right = "auto";
        pill.style.bottom = "auto";
        pill.style.width = pillRect.w + "px";
        pill.style.height = pillRect.h + "px";
        pill.style.minHeight = "0px";
        pill.style.background = materialBaseFill(appearance, colors);
        pill.style["--pill-radius"] = (3 * ui) + "px";
        pill.style["--pill-border-width"] = Math.max(1, ui) + "px";

        if (wallpaper) pill.appendChild(wallpaperLayer(content, pillRect, appearance, wallpaper));
        var textEl = document.createElement("span");
        textEl.className = "pill-text";
        if (colors) textEl.style.color = colors.text;
        textEl.textContent = text;
        pill.appendChild(textEl);
      }
      el.appendChild(pill);
    }

    if (cornerTicks !== false) {
      el.appendChild(tick("t1"));
      el.appendChild(tick("t2"));
      el.appendChild(tick("t3"));
      el.appendChild(tick("t4"));
    }
    return el;
  }

  /* Both SSE and resize render the latest valid payload through this one path. */
  function render() {
    clearStage();
    if (!latestPayload) return;

    var boxes = latestPayload.boxes || [];
    var viewWidth = window.innerWidth;
    var viewHeight = window.innerHeight;
    var content = contentRect(latestPayload, viewWidth, viewHeight);
    var wallpaper = readyWallpaper();
    // A pending URL uses material geometry before decode; failed Off restores the legacy base path.
    // Both paths use the same final pill rectangle, so image completion never moves text/pills.
    var wallpaperMaterial = latestAppearance.wallpaperUrl !== null &&
      (!wallpaperEntry || !wallpaperEntry.failed);
    var material = wallpaperMaterial ||
      latestAppearance.glass === "transparent" || latestAppearance.glass === "frosted";
    var fragment = document.createDocumentFragment();
    for (var i = 0; i < boxes.length; i++) {
      var el = renderBox(boxes[i], content, viewWidth, viewHeight, latestPayload.cornerTicks,
        latestAppearance, material, wallpaper);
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
    latestAppearance = normalizeAppearance(payload.appearance);
    syncWallpaper();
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
