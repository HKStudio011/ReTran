"use strict";

const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const http = require("node:http");
const os = require("node:os");
const path = require("node:path");
const { spawn } = require("node:child_process");
const zlib = require("node:zlib");

const overlayRoot = path.resolve(__dirname, "../../ReTran.App/wwwroot/overlay-feed");
const chromeCandidates = [
  process.env.CHROME_PATH,
  "C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe",
  "C:\\Program Files (x86)\\Google\\Chrome\\Application\\chrome.exe",
  process.env.LOCALAPPDATA
    ? path.join(process.env.LOCALAPPDATA, "Google\\Chrome\\Application\\chrome.exe")
    : null,
  "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe",
].filter(Boolean);
const chromePath = chromeCandidates.find((candidate) => fs.existsSync(candidate));

function crc32(bytes) {
  let crc = 0xffffffff;
  for (const byte of bytes) {
    crc ^= byte;
    for (let bit = 0; bit < 8; bit++) crc = (crc >>> 1) ^ ((crc & 1) ? 0xedb88320 : 0);
  }
  return (crc ^ 0xffffffff) >>> 0;
}

function pngChunk(type, data) {
  const typeBytes = Buffer.from(type, "ascii");
  const chunk = Buffer.alloc(12 + data.length);
  chunk.writeUInt32BE(data.length, 0);
  typeBytes.copy(chunk, 4);
  data.copy(chunk, 8);
  chunk.writeUInt32BE(crc32(Buffer.concat([typeBytes, data])), 8 + data.length);
  return chunk;
}

function splitPng(width, height) {
  const scanlines = Buffer.alloc((width * 4 + 1) * height);
  for (let y = 0; y < height; y++) {
    const row = y * (width * 4 + 1);
    for (let x = 0; x < width; x++) {
      const offset = row + 1 + x * 4;
      scanlines[offset] = x < width / 2 ? 255 : 0;
      scanlines[offset + 2] = x < width / 2 ? 0 : 255;
      scanlines[offset + 3] = 255;
    }
  }
  const header = Buffer.alloc(13);
  header.writeUInt32BE(width, 0);
  header.writeUInt32BE(height, 4);
  header[8] = 8;
  header[9] = 6;
  return Buffer.concat([
    Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]),
    pngChunk("IHDR", header),
    pngChunk("IDAT", zlib.deflateSync(scanlines, { level: 9 })),
    pngChunk("IEND", Buffer.alloc(0)),
  ]);
}

function paeth(left, up, upperLeft) {
  const estimate = left + up - upperLeft;
  const leftDistance = Math.abs(estimate - left);
  const upDistance = Math.abs(estimate - up);
  const cornerDistance = Math.abs(estimate - upperLeft);
  return leftDistance <= upDistance && leftDistance <= cornerDistance
    ? left
    : upDistance <= cornerDistance ? up : upperLeft;
}

/** Decodes the non-interlaced 8-bit PNG emitted by headless Chromium for pixel assertions. */
function decodePng(bytes) {
  assert.deepEqual([...bytes.subarray(0, 8)], [137, 80, 78, 71, 13, 10, 26, 10]);
  const idat = [];
  let width;
  let height;
  let channels;
  let offset = 8;
  while (offset < bytes.length) {
    const length = bytes.readUInt32BE(offset);
    const type = bytes.toString("ascii", offset + 4, offset + 8);
    const data = bytes.subarray(offset + 8, offset + 8 + length);
    if (type === "IHDR") {
      width = data.readUInt32BE(0);
      height = data.readUInt32BE(4);
      assert.equal(data[8], 8, "fixture expects 8-bit Chromium screenshots");
      assert.equal(data[12], 0, "fixture expects a non-interlaced screenshot");
      channels = data[9] === 6 ? 4 : data[9] === 2 ? 3 : 0;
      assert.ok(channels, `unsupported Chromium PNG color type ${data[9]}`);
    } else if (type === "IDAT") {
      idat.push(data);
    }
    offset += 12 + length;
  }
  const inflated = zlib.inflateSync(Buffer.concat(idat));
  const stride = width * channels;
  const pixels = Buffer.alloc(stride * height);
  let source = 0;
  for (let y = 0; y < height; y++) {
    const filter = inflated[source++];
    const row = y * stride;
    const previous = row - stride;
    for (let x = 0; x < stride; x++) {
      const raw = inflated[source++];
      const left = x >= channels ? pixels[row + x - channels] : 0;
      const up = y > 0 ? pixels[previous + x] : 0;
      const upperLeft = y > 0 && x >= channels ? pixels[previous + x - channels] : 0;
      const predictor = filter === 1 ? left
        : filter === 2 ? up
          : filter === 3 ? Math.floor((left + up) / 2)
            : filter === 4 ? paeth(left, up, upperLeft) : 0;
      assert.ok(filter >= 0 && filter <= 4, `invalid PNG row filter ${filter}`);
      pixels[row + x] = (raw + predictor) & 0xff;
    }
  }
  return {
    width,
    height,
    pixel(x, y) {
      const index = y * stride + x * channels;
      return [pixels[index], pixels[index + 1], pixels[index + 2],
        channels === 4 ? pixels[index + 3] : 255];
    },
  };
}

function fixtureHtml({ cornerTicks = true, squareCorners = false } = {}) {
  const payload = {
    seq: 1,
    frameWidth: 400,
    frameHeight: 300,
    cornerTicks,
    appearance: {
      revision: 3,
      glass: "frosted",
      strength: 60,
      fit: "stretch",
      opacity: 75,
      fade: false,
      wallpaperUrl: "/appearance/wallpaper?revision=3",
    },
    boxes: [0.1, 0.5].map((x, index) => ({
      x, y: 0.1, w: 0.3, h: 0.3,
      text: String.fromCharCode(65 + index),
      translated: String.fromCharCode(65 + index),
      paragraph: false,
    })),
  };
  return `<!DOCTYPE html>
<html><head><meta charset="utf-8"><link rel="stylesheet" href="/overlay/overlay.css">${
    squareCorners ? '<style>.box .pill { border-radius: 0 !important; }</style>' : ''
  }</head>
<body><div id="stage"></div>
<script>
window.EventSource = class FixtureEventSource {
  constructor(url) {
    this.url = url;
    this.onmessage = null;
    this.onerror = null;
    window.__overlaySource = this;
  }
};
window.__errors = [];
window.addEventListener('error', (event) => window.__errors.push(String(event.error || event.message)));
</script>
<script src="/overlay/overlay.js"></script>
<script>
const fixturePayload = ${JSON.stringify(payload)};
window.__overlaySource.onmessage({ data: JSON.stringify(fixturePayload) });
function publishEvidence(value) {
  const evidence = document.createElement('script');
  evidence.id = 'evidence';
  evidence.type = 'application/json';
  evidence.textContent = JSON.stringify(value);
  document.body.appendChild(evidence);
}
const started = Date.now();
function inspect() {
  const layers = [...document.querySelectorAll('.wallpaper')];
  if (layers.length === 2) {
    window.__overlaySource.onmessage({ data: JSON.stringify({ ...fixturePayload, seq: 2 }) });
    setTimeout(() => {
      const currentLayers = [...document.querySelectorAll('.wallpaper')];
      const pill = document.querySelector('.pill');
      const text = document.querySelector('.pill-text');
      const tick = document.querySelector('.tick');
      const style = (element) => element ? getComputedStyle(element) : null;
      const rect = (element) => {
        const value = element.getBoundingClientRect();
        return { x: value.x, y: value.y, width: value.width, height: value.height };
      };
      publishEvidence({
        errors: window.__errors,
        viewport: { width: window.innerWidth, height: window.innerHeight },
        body: style(document.body).backgroundColor,
        stage: style(document.getElementById('stage')).backgroundColor,
        overflow: style(pill).overflow,
        opacity: style(currentLayers[0]).opacity,
        filter: style(currentLayers[0]).filter,
        pillBackdrop: style(pill).backdropFilter,
        textFilter: style(text).filter,
        textZ: style(text).zIndex,
        tickZ: style(tick).zIndex,
        borderWidth: getComputedStyle(pill, '::after').borderTopWidth,
        image: style(currentLayers[0]).backgroundImage,
        layerRects: currentLayers.map(rect),
        pillRect: rect(pill),
      });
    }, 0);
    return;
  }
  if (Date.now() - started > 750) {
    publishEvidence({ error: 'wallpaper layer did not appear', errors: window.__errors,
      pills: document.querySelectorAll('.pill').length });
    return;
  }
  setTimeout(inspect, 25);
}
setTimeout(inspect, 0);
</script></body></html>`;
}

async function startFixtureServer() {
  const requests = [];
  const wallpaperRequests = [];
  const png = splitPng(200, 100);
  const server = http.createServer((request, response) => {
    const url = new URL(request.url, "http://127.0.0.1");
    requests.push(request.url);
    if (url.pathname === "/appearance/wallpaper") {
      wallpaperRequests.push(request.url);
      if (url.search === "?revision=3") {
        response.writeHead(200, {
          "Content-Type": "image/png",
          "Content-Length": png.length,
          "Cache-Control": "private, max-age=31536000, immutable",
        });
        response.end(png);
      } else response.writeHead(404).end();
      return;
    }
    if (url.pathname === "/fixture") {
      const bytes = Buffer.from(fixtureHtml({
        cornerTicks: url.searchParams.get("cornerTicks") !== "false",
        squareCorners: url.searchParams.get("squareCorners") === "1",
      }));
      response.writeHead(200, { "Content-Type": "text/html; charset=utf-8" });
      response.end(bytes);
      return;
    }
    const files = {
      "/overlay/overlay.js": ["overlay.js", "text/javascript; charset=utf-8"],
      "/overlay/overlay.css": ["overlay.css", "text/css; charset=utf-8"],
    };
    const file = files[url.pathname];
    if (!file) {
      response.writeHead(404).end();
      return;
    }
    const bytes = fs.readFileSync(path.join(overlayRoot, file[0]));
    response.writeHead(200, { "Content-Type": file[1], "Content-Length": bytes.length });
    response.end(bytes);
  });
  await new Promise((resolve) => server.listen(0, "127.0.0.1", resolve));
  return { server, requests, wallpaperRequests,
    origin: `http://127.0.0.1:${server.address().port}` };
}

async function runChrome(arguments_, tempRoot) {
  const profile = fs.mkdtempSync(path.join(tempRoot, "retran-chrome-profile-"));
  const child = spawn(chromePath, [
    "--headless=new",
    "--disable-gpu",
    "--disable-extensions",
    "--disable-background-networking",
    "--no-first-run",
    "--no-default-browser-check",
    `--user-data-dir=${profile}`,
    ...arguments_,
  ], { stdio: ["ignore", "pipe", "pipe"] });
  let stdout = "";
  let stderr = "";
  child.stdout.on("data", (chunk) => { stdout += String(chunk); });
  child.stderr.on("data", (chunk) => { stderr += String(chunk); });
  const timeout = setTimeout(() => child.kill(), 15000);
  try {
    const code = await new Promise((resolve, reject) => {
      child.once("error", reject);
      child.once("close", resolve);
    });
    assert.equal(code, 0, `Chromium failed: ${stderr}`);
    return { stdout, stderr };
  } finally {
    clearTimeout(timeout);
    for (let attempt = 0; attempt < 6; attempt++) {
      try {
        fs.rmSync(profile, { recursive: true, force: true });
        break;
      } catch (error) {
        if (attempt === 5) throw error;
        await new Promise((resolve) => setTimeout(resolve, 200));
      }
    }
  }
}

test("real Chromium composites the revisioned layer, rounds corners and preserves transparent outside alpha", {
  timeout: 45000,
  skip: chromePath ? false : "No local Chrome/Edge executable is available for the Chromium fixture.",
}, async () => {
  const tempRoot = path.join(os.tmpdir(), "opencode");
  fs.mkdirSync(tempRoot, { recursive: true });
  const fixture = await startFixtureServer();
  try {
    const url = `${fixture.origin}/fixture`;
    const dumped = await runChrome([
      "--window-size=500,300",
      "--force-device-scale-factor=1",
      "--default-background-color=00000000",
      "--virtual-time-budget=3000",
      "--dump-dom",
      url,
    ], tempRoot);
    const match = dumped.stdout.match(
      /<script id="evidence" type="application\/json">([\s\S]*?)<\/script>/,
    );
    assert.ok(match, `Chromium did not publish fixture evidence: ${dumped.stdout}\n${dumped.stderr}`);
    const evidence = JSON.parse(match[1]);
    assert.equal(evidence.error, undefined, JSON.stringify(evidence));
    assert.deepEqual(evidence.errors, []);
    assert.equal(evidence.body, "rgba(0, 0, 0, 0)");
    assert.equal(evidence.stage, "rgba(0, 0, 0, 0)");
    assert.equal(evidence.overflow, "hidden");
    assert.equal(evidence.opacity, "0.75");
    assert.equal(evidence.filter, "none");
    assert.ok(evidence.pillBackdrop === "none" || evidence.pillBackdrop === "");
    assert.equal(evidence.textFilter, "none");
    assert.ok(Number(evidence.textZ) > Number(evidence.tickZ));
    assert.equal(evidence.borderWidth, "1px");
    assert.ok(evidence.image.includes("/appearance/wallpaper?revision=3"));
    const scale = Math.min(evidence.viewport.width / 400, evidence.viewport.height / 300);
    const expectedContent = {
      x: (evidence.viewport.width - 400 * scale) / 2,
      y: (evidence.viewport.height - 300 * scale) / 2,
      width: 400 * scale,
      height: 300 * scale,
    };
    assert.equal(evidence.layerRects.length, 2);
    for (const rect of evidence.layerRects) {
      for (const property of ["x", "y", "width", "height"]) {
        assert.ok(Math.abs(rect[property] - expectedContent[property]) <= 0.03125,
          `${property}: expected shared content rect ${JSON.stringify(expectedContent)}, got ${JSON.stringify(rect)}`);
      }
    }
    assert.equal(fixture.wallpaperRequests.length, 1,
      "two pills and repeated frames must share one browser image request");
    assert.ok(fixture.requests.every((request) => request.startsWith("/")));

    const screenshotPath = path.join(tempRoot,
      `retran-overlay-${process.pid}-${Date.now()}.png`);
    try {
      // The pixel run uses a 2560px viewport so the material radius is 6px. Corner ticks are
      // disabled only here because their 2px stroke would cover the rounded cutout; the DOM run
      // above still proves tick rendering and z-order.
      await runChrome([
        "--window-size=2560,300",
        "--force-device-scale-factor=1",
        "--default-background-color=00000000",
        "--virtual-time-budget=3000",
        `--screenshot=${screenshotPath}`,
        `${fixture.origin}/fixture?cornerTicks=false`,
      ], tempRoot);
      const screenshot = decodePng(fs.readFileSync(screenshotPath));
      const screenshotScale = Math.min(screenshot.width / 400, screenshot.height / 300);
      const contentX = (screenshot.width - 400 * screenshotScale) / 2;
      const contentY = (screenshot.height - 300 * screenshotScale) / 2;
      const pillX = contentX + 0.1 * 400 * screenshotScale;
      const pillY = contentY + 0.1 * 300 * screenshotScale;
      const outside = screenshot.pixel(5, 5);
      const outsideBox = screenshot.pixel(
        Math.floor(pillX - 3), Math.floor(pillY + 0.15 * 300 * screenshotScale));
      const roundedCorner = screenshot.pixel(Math.floor(pillX), Math.floor(pillY));
      const wallpaper = screenshot.pixel(Math.floor(pillX + 8), Math.floor(pillY + 8));
      const evidencePillX = expectedContent.x + 0.1 * expectedContent.width;
      const evidencePillY = expectedContent.y + 0.1 * expectedContent.height;
      assert.ok(Math.abs(evidence.pillRect.x - evidencePillX) <= 0.03125,
        `pill x: expected ${evidencePillX}, got ${evidence.pillRect.x}`);
      assert.ok(Math.abs(evidence.pillRect.y - evidencePillY) <= 0.03125,
        `pill y: expected ${evidencePillY}, got ${evidence.pillRect.y}`);
      assert.ok(Math.abs(evidence.pillRect.width - 0.3 * expectedContent.width) <= 0.03125,
        `pill width: expected ${0.3 * expectedContent.width}, got ${evidence.pillRect.width}`);
      assert.ok(Math.abs(evidence.pillRect.height - 0.3 * expectedContent.height) <= 0.03125,
        `pill height: expected ${0.3 * expectedContent.height}, got ${evidence.pillRect.height}`);
      const assertRoundedCornerTransparent = (pixel, source) => {
        assert.equal(pixel[3], 0,
          `${source} rounded result-box corner must be transparent: ${pixel}`);
      };
      assert.equal(outside[3], 0, `outside stage/pill must be transparent: ${outside}`);
      assert.equal(outsideBox[3], 0, `outside the full result box must be transparent: ${outsideBox}`);
      assertRoundedCornerTransparent(roundedCorner, "rounded fixture:");
      assert.ok(wallpaper[0] > 150 && wallpaper[3] > 150,
        `wallpaper must be visibly composited inside the pill: ${wallpaper}; ` +
        `screenshot=${screenshot.width}x${screenshot.height}; pill=${JSON.stringify(evidence.pillRect)}; ` +
        `viewport=${JSON.stringify(evidence.viewport)}`);

      // Negative control: the same rendered pixel must become opaque when only the fixture CSS
      // removes the corner radius. This proves the assertion above distinguishes square corners.
      await runChrome([
        "--window-size=2560,300",
        "--force-device-scale-factor=1",
        "--default-background-color=00000000",
        "--virtual-time-budget=3000",
        `--screenshot=${screenshotPath}`,
        `${fixture.origin}/fixture?cornerTicks=false&squareCorners=1`,
      ], tempRoot);
      const squareScreenshot = decodePng(fs.readFileSync(screenshotPath));
      const squareScale = Math.min(squareScreenshot.width / 400, squareScreenshot.height / 300);
      const squareContentX = (squareScreenshot.width - 400 * squareScale) / 2;
      const squareContentY = (squareScreenshot.height - 300 * squareScale) / 2;
      const squareCorner = squareScreenshot.pixel(
        Math.floor(squareContentX + 0.1 * 400 * squareScale),
        Math.floor(squareContentY + 0.1 * 300 * squareScale));
      assert.throws(
        () => assertRoundedCornerTransparent(squareCorner, "square-corner control:"),
        /square-corner control: rounded result-box corner must be transparent/,
        "the square-corner control must fail the same rounded-corner assertion");
    } finally {
      fs.rmSync(screenshotPath, { force: true });
    }
  } finally {
    fixture.server.closeAllConnections();
    await new Promise((resolve) => fixture.server.close(resolve));
  }
});
