const wallpaperPath = "/appearance/wallpaper";
const fadeMask = "linear-gradient(to right, rgba(0, 0, 0, 0) 0%, rgb(0, 0, 0) 12%, rgb(0, 0, 0) 88%, rgba(0, 0, 0, 0) 100%)";
const wideWallpaperStyle = Object.freeze({
  opacity: "0.25",
  backgroundSize: "1920px 1080px",
  backgroundPosition: "0px 0px",
  maskImage: fadeMask,
  x: 0,
  y: 0,
  width: 1920,
  height: 1080,
});

/**
 * Reads numeric DOM and layout state from the OBS Browser Source without capturing pixels.
 *
 * @param {{eval(expression: string): Promise<object>}} cef - Connected OBS CDP target.
 * @returns {Promise<object>} Counts, computed text filters and wallpaper layout descriptors.
 */
export async function readObsScene(cef) {
  return cef.eval(`(() => {
    const stage = document.getElementById('stage');
    const boxes = [...document.querySelectorAll('#stage > .box')];
    const layers = [...document.querySelectorAll('#stage .pill .wallpaper')];
    const rect = element => {
      const value = element.getBoundingClientRect();
      return { x: value.x, y: value.y, width: value.width, height: value.height };
    };
    return {
      href: location.href,
      viewport: { width: window.innerWidth, height: window.innerHeight },
      stageChildren: stage ? stage.children.length : -1,
      stageBackground: stage ? getComputedStyle(stage).backgroundColor : null,
      boxes: boxes.length,
      legacyPills: document.querySelectorAll('#stage .pill:not(.material)').length,
      materialPills: document.querySelectorAll('#stage .pill.material').length,
      pillTexts: document.querySelectorAll('#stage .pill .pill-text').length,
      ticks: document.querySelectorAll('#stage .box .tick').length,
      textFilters: [...new Set([...document.querySelectorAll('#stage .pill .pill-text')]
        .map(element => getComputedStyle(element).filter))],
      wallpaperLayers: layers.map(element => {
        const style = getComputedStyle(element);
        return {
          url: style.backgroundImage,
          opacity: style.opacity,
          backgroundSize: style.backgroundSize,
          backgroundPosition: style.backgroundPosition,
          maskImage: style.maskImage || style.webkitMaskImage,
          ...rect(element),
        };
      }),
      firstBox: boxes.length ? rect(boxes[0]) : null,
      firstPill: document.querySelector('#stage .pill') ?
        rect(document.querySelector('#stage .pill')) : null,
    };
  })()`);
}

/**
 * Returns whether the descriptor is the complete legacy Browser Source scene.
 *
 * @param {object} scene - Descriptor returned by readObsScene.
 * @param {number} [boxCount=60] - Expected box count.
 * @returns {boolean} True only for the full legacy scene without wallpaper.
 */
export function isLegacyObsScene(scene, boxCount = 60) {
  return !!scene && scene.stageChildren === boxCount && scene.boxes === boxCount
    && scene.legacyPills === boxCount && scene.materialPills === 0
    && scene.ticks === boxCount * 4 && scene.wallpaperLayers?.length === 0
    && scene.stageBackground === "rgba(0, 0, 0, 0)";
}

/**
 * Returns whether the descriptor has the decoded revisioned wallpaper in every material pill.
 *
 * @param {object} scene - Descriptor returned by readObsScene.
 * @param {number} revision - Effective AppearanceRevision expected by the active session.
 * @param {number} [boxCount=60] - Expected total box count.
 * @param {number} [materialBoxCount=boxCount - 1] - Expected renderable material pill count; the tiny inner-rectangle fixture retains ticks only.
 * @param {object} [style=wideWallpaperStyle] - Expected opacity, crop, mask and content geometry.
 * @returns {boolean} True only when all material DOM, text and wallpaper layers match the revision.
 */
export function isWallpaperObsScene(scene, revision, boxCount = 60, materialBoxCount = boxCount - 1,
  style = wideWallpaperStyle) {
  if (!scene || scene.stageChildren !== boxCount || scene.boxes !== boxCount
      || scene.legacyPills !== 0 || scene.materialPills !== materialBoxCount
      || scene.pillTexts !== materialBoxCount || scene.ticks !== boxCount * 4
      || scene.wallpaperLayers?.length !== materialBoxCount || scene.stageBackground !== "rgba(0, 0, 0, 0)"
      || !scene.textFilters?.length || scene.textFilters.some(filter => filter !== "none")) {
    return false;
  }

  return scene.wallpaperLayers.every(layer => {
    if (layer.opacity !== style.opacity || layer.backgroundSize !== style.backgroundSize
        || layer.backgroundPosition !== style.backgroundPosition || layer.maskImage !== style.maskImage
        || layer.x !== style.x || layer.y !== style.y
        || layer.width !== style.width || layer.height !== style.height) return false;
    try {
      const rawUrl = layer.url.match(/^url\(["']?(.*?)["']?\)$/)?.[1] ?? layer.url;
      const source = new URL(scene.href);
      const url = new URL(rawUrl, source);
      return url.origin === source.origin && url.pathname === wallpaperPath
        && url.search === `?revision=${revision}`;
    } catch {
      return false;
    }
  });
}

/**
 * Returns whether CDP recorded a successful exact wallpaper response and completed loading.
 *
 * @param {Array<{method: string, params: object}>} events - Raw OBS CDP Network events.
 * @param {string} expectedUrl - Exact loopback revisioned wallpaper URL.
 * @returns {boolean} True only for loopback HTTP 200 PNG on the expected port with matching non-empty loadingFinished.
 */
export function isWallpaperNetworkComplete(events, expectedUrl) {
  if (!Array.isArray(events)) return false;
  let expected;
  try { expected = new URL(expectedUrl); } catch { return false; }
  if (expected.hostname !== "127.0.0.1" && expected.hostname !== "::1") return false;
  const expectedPort = Number(expected.port || 80);
  return events.some(event => {
    if (event.method !== "Network.responseReceived") return false;
    const { requestId, response } = event.params ?? {};
    if (response?.url !== expectedUrl || response.status !== 200 || response.mimeType !== "image/png"
        || response.remoteIPAddress !== expected.hostname || response.remotePort !== expectedPort) {
      return false;
    }
    return events.some(candidate => candidate.method === "Network.loadingFinished"
      && candidate.params?.requestId === requestId && candidate.params?.encodedDataLength > 0);
  });
}

/**
 * Returns whether every HTTP response observed by the Browser Source stayed on the expected origin.
 *
 * @param {Array<{method: string, params: object}>} events - Raw OBS CDP Network events.
 * @param {string} expectedOrigin - Required loopback origin, including its non-default port.
 * @returns {boolean} True only when at least one HTTP response exists and none has another origin.
 */
export function hasOnlyExpectedHttpOrigin(events, expectedOrigin) {
  if (!Array.isArray(events)) return false;
  const responses = events.filter(event => event.method === "Network.responseReceived")
    .map(event => event.params?.response?.url)
    .filter(url => typeof url === "string" && /^https?:\/\//i.test(url));
  if (!responses.length) return false;
  return responses.every(url => {
    try { return new URL(url).origin === expectedOrigin; } catch { return false; }
  });
}

/**
 * Returns whether an independently decoded bitmap has the expected natural dimensions and was closed.
 *
 * @param {object} decode - Text-only createImageBitmap result.
 * @param {number} width - Expected natural width.
 * @param {number} height - Expected natural height.
 * @returns {boolean} True only for HTTP 200 PNG, exact dimensions and a closed bitmap.
 */
export function isExpectedWallpaperDecode(decode, width, height) {
  return decode?.status === 200 && decode?.type === "image/png"
    && decode?.width === width && decode?.height === height && decode?.closed === true;
}

/**
 * Returns whether the Browser Source removed every previously rendered scene element.
 *
 * @param {object} scene - Descriptor returned by readObsScene.
 * @returns {boolean} True only when no boxes, pills, ticks or wallpaper layers remain.
 */
export function isEmptyObsScene(scene) {
  return !!scene && scene.stageChildren === 0 && scene.boxes === 0
    && scene.legacyPills === 0 && scene.materialPills === 0 && scene.pillTexts === 0
    && scene.ticks === 0 && scene.wallpaperLayers?.length === 0;
}
