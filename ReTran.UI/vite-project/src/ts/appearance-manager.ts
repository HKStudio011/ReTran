/** Appearance values owned by AppSettings and mapped to CSS without touching theme storage. */
export interface AppearanceCssState {
  glass: 'off' | 'transparent' | 'frosted';
  strength: number;
  fit: 'fill' | 'fit' | 'stretch';
  opacity: number;
  fade: boolean;
}

/** Minimal DotNetStreamReference surface used by Blazor JS interop. */
export interface DotNetStreamReference {
  arrayBuffer(): Promise<ArrayBuffer>;
}

const appearanceTokens = [
  '--rt-glass-base-alpha',
  '--rt-glass-backdrop-blur',
  '--rt-wallpaper-opacity',
  '--rt-wallpaper-size',
  '--rt-wallpaper-mask',
] as const;

let wallpaperUrl: string | null = null;
let wallpaperGeneration = 0;
let currentAppearanceOwner = -1;
let appearanceDisposed = false;

function claimAppearanceOwner(owner?: number): boolean {
  if (appearanceDisposed) return false;
  if (owner === undefined) return true;
  if (!Number.isSafeInteger(owner) || owner < currentAppearanceOwner) return false;
  if (owner > currentAppearanceOwner) {
    currentAppearanceOwner = owner;
    wallpaperGeneration++;
  }
  return true;
}

function isAppearanceOwnerCurrent(owner?: number): boolean {
  return !appearanceDisposed && (owner === undefined || owner === currentAppearanceOwner);
}

function clamp(value: number, fallback: number, minimum: number, maximum: number): number {
  return Number.isFinite(value) ? Math.min(maximum, Math.max(minimum, value)) : fallback;
}

/**
 * Applies Glass and wallpaper tokens only; theme-manager remains the sole owner of data-theme
 * and the retran-theme localStorage preference.
 *
 * @param state Appearance values to sanitize and expose as CSS attributes/tokens.
 * @param owner Monotonically increasing Settings owner ID; an older owner is rejected and omitted ownership means the shell.
 */
export function applyAppearance(state: AppearanceCssState, owner?: number): void {
  if (!claimAppearanceOwner(owner)) return;
  const root = document.documentElement;
  const glass = state.glass === 'transparent' || state.glass === 'frosted' ? state.glass : 'off';
  const fit = state.fit === 'fit' || state.fit === 'stretch' ? state.fit : 'fill';
  const strength = clamp(state.strength, 60, 0, 100) / 100;
  const opacity = clamp(state.opacity, 25, 0, 100) / 100;
  root.setAttribute('data-glass', glass);
  root.setAttribute('data-wallpaper-fit', fit);
  root.setAttribute('data-wallpaper-fade', state.fade ? 'true' : 'false');
  root.style.setProperty('--rt-glass-base-alpha', String(1 - strength * 0.5));
  root.style.setProperty('--rt-glass-backdrop-blur', `${strength * 12}px`);
  root.style.setProperty('--rt-wallpaper-opacity', String(opacity));
  root.style.setProperty('--rt-wallpaper-size',
    fit === 'fit' ? 'contain' : fit === 'stretch' ? '100% 100%' : 'cover');
  root.style.setProperty('--rt-wallpaper-mask', state.fade
    ? 'linear-gradient(to right, transparent 0%, #000 12%, #000 88%, transparent 100%)'
    : 'none');
}

function installWallpaper(url: string, revision: number): void {
  const previous = wallpaperUrl;
  wallpaperUrl = url;
  const root = document.documentElement;
  root.style.setProperty('--rt-wallpaper-image', `url("${url}")`);
  root.setAttribute('data-wallpaper', 'true');
  root.setAttribute('data-wallpaper-revision', String(revision));
  if (previous !== null) URL.revokeObjectURL(previous);
}

/**
 * Reads one prepared PNG stream into a Blob URL. A superseded asynchronous read disposes its own
 * new URL and leaves the latest visible wallpaper untouched.
 *
 * @param stream Prepared PNG stream supplied by the App-owned wallpaper store.
 * @param revision Appearance revision exposed with the installed wallpaper.
 * @param owner Monotonically increasing Settings owner ID; stale owners and post-disposal reads never install a URL.
 */
export async function setWallpaper(
  stream: DotNetStreamReference,
  revision: number,
  owner?: number,
): Promise<void> {
  if (!claimAppearanceOwner(owner)) return;
  const generation = ++wallpaperGeneration;
  const bytes = await stream.arrayBuffer();
  const nextUrl = URL.createObjectURL(new Blob([bytes], { type: 'image/png' }));
  if (generation !== wallpaperGeneration || !isAppearanceOwnerCurrent(owner)) {
    URL.revokeObjectURL(nextUrl);
    return;
  }
  installWallpaper(nextUrl, revision);
}

/**
 * Clears the active wallpaper and revokes its object URL without changing Glass or theme.
 * Also invalidates an in-flight stream so its late completion cannot reinstall stale wallpaper.
 *
 * @param owner Monotonically increasing Settings owner ID; an older owner cannot clear newer wallpaper.
 */
export function clearWallpaper(owner?: number): void {
  if (!claimAppearanceOwner(owner)) return;
  wallpaperGeneration++;
  if (wallpaperUrl !== null) {
    URL.revokeObjectURL(wallpaperUrl);
    wallpaperUrl = null;
  }
  const root = document.documentElement;
  root.style.removeProperty('--rt-wallpaper-image');
  root.removeAttribute('data-wallpaper');
  root.removeAttribute('data-wallpaper-revision');
}

/** Releases all appearance-owned attributes, tokens and object URLs; safe to call repeatedly. */
export function disposeAppearance(): void {
  clearWallpaper();
  const root = document.documentElement;
  root.removeAttribute('data-glass');
  root.removeAttribute('data-wallpaper-fit');
  root.removeAttribute('data-wallpaper-fade');
  for (const token of appearanceTokens) root.style.removeProperty(token);
  appearanceDisposed = true;
}
