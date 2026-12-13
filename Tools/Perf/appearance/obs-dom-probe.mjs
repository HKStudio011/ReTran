const wallpaperPath = "/appearance/wallpaper";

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
      wallpaperLayers: layers.map(element => ({
        url: element.style.backgroundImage,
        opacity: element.style.opacity,
        backgroundSize: element.style.backgroundSize,
        backgroundPosition: element.style.backgroundPosition,
        maskImage: element.style.maskImage || element.style.webkitMaskImage,
        ...rect(element),
      })),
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
 * @param {number} [materialBoxCount=boxCount - 1] - Expected non-empty material pill count.
 * @returns {boolean} True only when all material DOM, text and wallpaper layers match the revision.
 */
export function isWallpaperObsScene(scene, revision, boxCount = 60, materialBoxCount = boxCount - 1) {
  if (!scene || scene.stageChildren !== boxCount || scene.boxes !== boxCount
      || scene.materialPills !== materialBoxCount || scene.pillTexts !== materialBoxCount
      || scene.ticks !== boxCount * 4 || scene.wallpaperLayers?.length !== materialBoxCount
      || scene.stageBackground !== "rgba(0, 0, 0, 0)"
      || !scene.textFilters?.length || scene.textFilters.some(filter => filter !== "none")) {
    return false;
  }

  return scene.wallpaperLayers.every(layer => {
    if (!(layer.width > 0) || !(layer.height > 0)) return false;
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
