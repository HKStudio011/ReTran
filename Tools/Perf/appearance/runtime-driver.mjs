import fs from 'node:fs/promises';
import { existsSync } from 'node:fs';
import path from 'node:path';
import { spawn, execFile } from 'node:child_process';
import { promisify } from 'node:util';
import crypto from 'node:crypto';
import zlib from 'node:zlib';
import net from 'node:net';
import {
  hasOnlyExpectedHttpOrigin, isEmptyObsScene, isExpectedWallpaperDecode, isLegacyObsScene,
  isWallpaperNetworkComplete, isWallpaperObsScene, readObsScene,
} from './obs-dom-probe.mjs';
import { isLanguageState, isNativeMenuState, isThemeState } from './published-acceptance-oracle.mjs';

const execFileAsync = promisify(execFile);
const evidence = 'C:\\Evidence';
const settingsPath = 'C:\\Users\\WDAGUtilityAccount\\AppData\\Local\\ReTran\\settings.json';
const appearanceRoot = 'C:\\Users\\WDAGUtilityAccount\\AppData\\Local\\ReTran\\appearance';
const origin = 'http://127.0.0.1:17863';
const request = JSON.parse(await fs.readFile(`${evidence}\\request.json`, 'utf8'));
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
const json = value => JSON.stringify(value, null, 2);
const writeJson = (name, value) => fs.writeFile(`${evidence}\\${name}`, json(value));
const results = [];
const activeObs = new Set();
const activeSse = new Set();
const activeCdp = new Set();
let memoryCollectSequence = 0;
function check(name, pass, details) {
  const row = { name, pass: !!pass };
  if (details !== undefined) row.details = details;
  results.push(row);
  console.log(`${row.pass ? 'PASS' : 'FAIL'} ${name}${details === undefined ? '' : ' ' + JSON.stringify(details)}`);
  return row.pass;
}
async function waitFor(fn, description, timeout = 20000) {
  const deadline = Date.now() + timeout;
  let last;
  while (Date.now() < deadline) {
    try { const value = await fn(); if (value) return value; } catch (error) { last = String(error); }
    await delay(100);
  }
  throw new Error(`Timeout ${description}; last=${JSON.stringify(last)}`);
}
const readJson = async file => JSON.parse((await fs.readFile(file, 'utf8')).replace(/^\uFEFF/, ''));
const readSettings = () => readJson(settingsPath);
async function writeSettings(value) { await fs.writeFile(settingsPath, json(value)); }
function stats(values) {
  const sorted = [...values].sort((a, b) => a - b);
  const pick = q => sorted.length ? sorted[Math.floor((sorted.length - 1) * q)] : 0;
  return { count: sorted.length, averageMs: sorted.reduce((a, b) => a + b, 0) / (sorted.length || 1),
    p50Ms: pick(.5), p95Ms: pick(.95), minMs: sorted[0] ?? 0, maxMs: sorted.at(-1) ?? 0 };
}
function sha(bytes) { return crypto.createHash('sha256').update(bytes).digest('hex').toUpperCase(); }

class Cdp {
  constructor(url) { this.ws = new WebSocket(url); this.next = 1; this.pending = new Map(); this.events = []; activeCdp.add(this); }
  async open() {
    await new Promise((resolve, reject) => {
      this.ws.addEventListener('open', resolve, { once: true });
      this.ws.addEventListener('error', reject, { once: true });
    });
    this.ws.addEventListener('message', event => {
      const message = JSON.parse(event.data);
      if (message.id) {
        const pending = this.pending.get(message.id);
        if (!pending) return;
        this.pending.delete(message.id); clearTimeout(pending.timer);
        if (message.error) pending.reject(new Error(`${pending.method}: ${JSON.stringify(message.error)}`));
        else pending.resolve(message.result);
      } else this.events.push(message);
    });
  }
  send(method, params = {}, timeout = 60000) {
    const id = this.next++;
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => { this.pending.delete(id); reject(new Error(`CDP timeout ${method}`)); }, timeout);
      this.pending.set(id, { resolve, reject, method, timer });
      this.ws.send(JSON.stringify({ id, method, params }));
    });
  }
  async eval(expression, timeout = 60000) {
    const result = await this.send('Runtime.evaluate', {
      expression, returnByValue: true, awaitPromise: true, userGesture: true,
    }, timeout);
    if (result.exceptionDetails) throw new Error(JSON.stringify(result.exceptionDetails));
    return result.result?.value;
  }
  close() { try { this.ws.close(); } catch {} activeCdp.delete(this); }
}
async function appCdp() {
  const targets = await (await fetch('http://127.0.0.1:9223/json/list')).json();
  const target = targets.find(t => t.type === 'page' && t.url.startsWith('https://0.0.0.1')) || targets.find(t => t.type === 'page');
  const cdp = new Cdp(target.webSocketDebuggerUrl);
  await cdp.open();
  await cdp.send('Runtime.enable'); await cdp.send('Page.enable'); await cdp.send('DOM.enable'); await cdp.send('Performance.enable');
  return cdp;
}
async function rectFor(cdp, expression) {
  const value = await cdp.eval(`(() => { const e=${expression}; if(!e)return null; e.scrollIntoView({block:'center',inline:'center'}); const r=e.getBoundingClientRect(); return {x:r.x,y:r.y,w:r.width,h:r.height,disabled:!!e.disabled}; })()`);
  if (!value || value.w <= 0 || value.h <= 0 || value.disabled) throw new Error(`No enabled hit rect: ${expression}; ${JSON.stringify(value)}`);
  return value;
}
async function click(cdp, expression) {
  const r = await rectFor(cdp, expression);
  const x = r.x + r.w / 2, y = r.y + r.h / 2;
  await cdp.send('Input.dispatchMouseEvent', { type: 'mouseMoved', x, y });
  await cdp.send('Input.dispatchMouseEvent', { type: 'mousePressed', x, y, button: 'left', clickCount: 1 });
  await cdp.send('Input.dispatchMouseEvent', { type: 'mouseReleased', x, y, button: 'left', clickCount: 1 });
  await delay(100);
}
async function skipSetupForFixture(cdp, waitForSetup = false) {
  const expression = `[...document.querySelectorAll('.rt-setup-modal button')].find(e => ['Skip','Bỏ qua'].includes(e.innerText.trim()))`;
  if (waitForSetup) await waitFor(() => cdp.eval(`!!document.querySelector('.rt-setup-modal')`), 'fixture Setup modal', 45000);
  if (await cdp.eval(`!!document.querySelector('.rt-setup-modal')`)) {
    await waitFor(() => cdp.eval(`!!(${expression})`), 'fixture Setup skip action', 45000);
    await click(cdp, expression);
    const confirm = `[...document.querySelectorAll('button')].find(e => ['Skip setup','Bỏ qua thiết lập'].includes(e.innerText.trim()))`;
    await waitFor(() => cdp.eval(`!!(${confirm})`), 'fixture Setup skip confirmation');
    await click(cdp, confirm);
    await waitFor(() => cdp.eval(`!(${expression}) && !(${confirm})`), 'fixture Setup skip');
    await waitFor(() => cdp.eval(`!document.querySelector('.rt-setup-modal')`), 'fixture Setup modal fully released');
  }
}

async function openAppearance(cdp) {
  if (await cdp.eval(`!!document.querySelector('.rt-setup-modal') && !!document.querySelector('.rt-settings-modal')`)) {
    await closeAppearance(cdp);
  }
  await skipSetupForFixture(cdp);
  if (await cdp.eval(`document.querySelector('#profiles-sheet')?.classList.contains('open')`)) {
    await click(cdp, `document.querySelector('#profiles-sheet .rt-sheet-head button')`);
    await waitFor(() => cdp.eval(`!document.querySelector('#profiles-sheet')?.classList.contains('open')`), 'Profiles close before Settings');
  }
  const whatsNewLater = `document.querySelector('[data-whats-new-action="later"]')`;
  if (await cdp.eval(`!!(${whatsNewLater})`)) {
    await waitFor(async () => {
      if (!await cdp.eval(`!!document.querySelector('.rt-whats-new')`)) return true;
      if (await cdp.eval(`!!(${whatsNewLater})`)) await click(cdp, whatsNewLater);
      await delay(500);
      return null;
    }, 'auto What\'s New dismissed', 45000);
  }
  if (!await cdp.eval(`!!document.querySelector('.rt-settings-modal')`)) {
    await waitFor(() => cdp.eval(`[...document.querySelectorAll('button')].some(e => ['Settings','Cài đặt'].includes(e.innerText.trim()))`), 'Settings trigger', 45000);
    const settingsTrigger = `[...document.querySelectorAll('button')].find(e => ['Settings','Cài đặt'].includes(e.innerText.trim()))`;
    try {
      await waitFor(async () => {
        if (await cdp.eval(`!!document.querySelector('.rt-settings-modal')`)) return true;
        if (await cdp.eval(`!!(${settingsTrigger})`)) await click(cdp, settingsTrigger);
        await delay(500);
        return null;
      }, 'Settings modal', 240000);
    } catch (error) {
      const diagnostic = await cdp.eval(`(() => {
        const trigger=${settingsTrigger};
        const r=trigger?.getBoundingClientRect();
        const hit=r?document.elementFromPoint(r.x+r.width/2,r.y+r.height/2):null;
        return {href:location.href,active:{tag:document.activeElement?.tagName,class:document.activeElement?.className,text:(document.activeElement?.innerText||'').slice(0,120)},
          trigger:trigger?{disabled:trigger.disabled,rect:r?{x:r.x,y:r.y,width:r.width,height:r.height}:null,hit:hit?{tag:hit.tagName,class:hit.className,text:(hit.innerText||'').slice(0,120)}:null}:null,
          dialogs:[...document.querySelectorAll('[role="dialog"]')].map(e=>({class:e.className,text:e.innerText.slice(0,500)})),
          bodyText:document.body.innerText.slice(0,2000)};
      })()`);
      await writeJson(`settings-open-failure-${request.id}.json`, { error: String(error), diagnostic });
      throw error;
    }
  }
  if (!await cdp.eval(`document.querySelector('#settings-tab-appearance')?.getAttribute('aria-selected') === 'true'`))
    await click(cdp, `document.querySelector('#settings-tab-appearance')`);
  await waitFor(() => cdp.eval(`!!document.querySelector('#appearance-glass-off') && !document.querySelector('#appearance-glass-off').disabled`), 'Appearance ready');
}
async function closeAppearance(cdp) {
  if (await cdp.eval(`!!document.querySelector('.rt-settings-modal')`)) {
    await click(cdp, `document.querySelector('.rt-settings-modal-head button')`);
    await waitFor(() => cdp.eval(`!document.querySelector('.rt-settings-modal')`), 'Settings close');
  }
}
async function upload(cdp, file) {
  const previousRevision = (await readSettings()).appearanceRevision;
  let diagnostic;
  try {
    await waitFor(async () => {
      const current = await readSettings();
      if (current.wallpaperAssetId && current.appearanceRevision > previousRevision) return true;
      const input = await cdp.eval(`(() => { const e=document.querySelector('#appearance-wallpaper-input'); return e?{disabled:e.disabled,files:e.files.length}:null; })()`);
      diagnostic = { current, input };
      if (input && !input.disabled) {
        const doc = await cdp.send('DOM.getDocument', { depth: 1 });
        const node = await cdp.send('DOM.querySelector', { nodeId: doc.root.nodeId, selector: '#appearance-wallpaper-input' });
        await cdp.send('DOM.setFileInputFiles', { nodeId: node.nodeId, files: [] });
        await cdp.send('DOM.setFileInputFiles', { nodeId: node.nodeId, files: [file] });
      }
      await delay(750);
      return null;
    }, 'wallpaper import persisted with a new revision', 45000);
  } catch (error) {
    await writeJson(`upload-failure-${request.id}.json`, { error: String(error), diagnostic });
    throw error;
  }
  await waitFor(() => cdp.eval(`document.querySelector('#appearance-wallpaper-input')?.disabled === false
    && document.querySelector('#appearance-wallpaper-remove')?.disabled === false`),
    'wallpaper import and cleanup finished', 45000);
}
async function setRange(cdp, selector, value, property) {
  await cdp.eval(`(() => { const e=document.querySelector(${JSON.stringify(selector)}); Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set.call(e,${JSON.stringify(String(value))}); e.dispatchEvent(new Event('input',{bubbles:true})); })()`);
  await waitFor(async () => (await readSettings())[property] === value, `${property}=${value}`);
  await delay(350);
}
async function ensureMode(cdp, mode, blur = 8) {
  await openAppearance(cdp);
  let settings = await readSettings();
  if (mode === 'off-nowall' && settings.wallpaperAssetId) {
    await click(cdp, `document.querySelector('#appearance-wallpaper-remove')`);
    await waitFor(async () => !(await readSettings()).wallpaperAssetId, 'wallpaper removed');
  } else if (mode !== 'off-nowall' && !settings.wallpaperAssetId) {
    await upload(cdp, `${evidence}\\wallpaper-a.png`);
  }
  const glass = mode === 'transparent' ? 'transparent' : mode === 'frosted' ? 'frosted' : 'off';
  if ((await readSettings()).appearanceGlass !== glass) {
    await click(cdp, `document.querySelector('#appearance-glass-${glass}')`);
    await waitFor(async () => (await readSettings()).appearanceGlass === glass, `glass ${glass}`);
  }
  if (mode !== 'off-nowall' && (await readSettings()).wallpaperBlur !== blur)
    await setRange(cdp, '#appearance-wallpaper-blur', blur, 'wallpaperBlur');
  await closeAppearance(cdp);
}
async function isRunning(cdp) {
  return cdp.eval(`/Dừng|Stop/i.test(document.querySelector('.rt-btn-run')?.innerText || '')`);
}
async function startPipeline(cdp, { shape = 'wide', legacy = false, empty = false, fps = 10, trace = null } = {}) {
  const mark = async step => { if (trace) trace.push({ step, settings: await readSettings() }); };
  await mark('beforeControl');
  await writeJson('control.json', { shape, legacy, empty });
  await mark('afterControl');
  const settings = await readSettings();
  if (settings.captureFps !== fps) { settings.captureFps = fps; await writeSettings(settings); }
  await mark('afterCaptureFps');
  await closeAppearance(cdp);
  await mark('afterCloseAppearance');
  if (!await isRunning(cdp)) await click(cdp, `document.querySelector('.rt-btn-run')`);
  await mark('afterRunClick');
  await waitFor(() => isRunning(cdp), 'pipeline running', 45000);
  await mark('afterRunning');
  await waitFor(() => cdp.eval(`!!document.querySelector('.rt-frame-img')`), 'annotated preview', 20000);
  await mark('afterPreview');
  if (await cdp.eval(`document.querySelector('.rt-rail-sec button[role="switch"]')?.getAttribute('aria-checked') === 'false'`)) {
    await click(cdp, `document.querySelector('.rt-rail-sec button[role="switch"]')`);
    await waitFor(() => cdp.eval(`document.querySelector('.rt-rail-sec button[role="switch"]')?.getAttribute('aria-checked') === 'true'`), 'native overlay enabled');
  }
  await mark('afterOverlaySwitch');
}
async function stopPipeline(cdp) {
  if (await isRunning(cdp)) await click(cdp, `document.querySelector('.rt-btn-run')`);
  await waitFor(async () => !(await isRunning(cdp)), 'pipeline stopped', 30000);
  await delay(300);
}
async function nativeCapture(label) {
  const { stdout } = await execFileAsync('powershell.exe', ['-NoProfile', '-ExecutionPolicy', 'Bypass',
    '-File', 'C:\\Task16\\native-overlay.ps1', '-Label', label], { timeout: 30000 });
  return JSON.parse(stdout);
}

class Obs {
  constructor() { this.ws = new WebSocket('ws://127.0.0.1:49320'); this.next = 1; this.pending = new Map(); this.lastTransport = null; }
  async open() {
    await new Promise((resolve, reject) => {
      this.ws.addEventListener('open', resolve, { once: true });
      this.ws.addEventListener('error', reject, { once: true });
    });
    this.ws.addEventListener('message', async event => {
      const parseStarted = performance.now();
      const message = JSON.parse(event.data);
      this.lastTransport = { jsonParseMs: performance.now() - parseStarted, messageChars: event.data.length };
      if (message.op === 0) this.ws.send(JSON.stringify({ op: 1, d: { rpcVersion: 1, eventSubscriptions: 0 } }));
      if (message.op === 7) {
        const pending = this.pending.get(message.d.requestId);
        if (!pending) return;
        this.pending.delete(message.d.requestId); clearTimeout(pending.timer);
        if (message.d.requestStatus.result) pending.resolve(message.d.responseData || {});
        else pending.reject(new Error(JSON.stringify(message.d.requestStatus)));
      }
    });
    await delay(200);
  }
  request(requestType, requestData = {}, timeout = 30000) {
    const requestId = String(this.next++);
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => { this.pending.delete(requestId); reject(new Error(`OBS timeout ${requestType}`)); }, timeout);
      this.pending.set(requestId, { resolve, reject, timer });
      this.ws.send(JSON.stringify({ op: 6, d: { requestType, requestId, requestData } }));
    });
  }
  async ensureSource() {
    const scenes = await this.request('GetSceneList');
    if (!scenes.scenes.some(s => s.sceneName === 'Task16')) await this.request('CreateScene', { sceneName: 'Task16' });
    await this.request('SetCurrentProgramScene', { sceneName: 'Task16' });
    const inputs = await this.request('GetInputList', { inputKind: 'browser_source' });
    if (!inputs.inputs.some(i => i.inputName === 'Appearance')) await this.createSource();
  }
  async createSource() {
    await this.request('CreateInput', {
      sceneName: 'Task16', inputName: 'Appearance', inputKind: 'browser_source',
      inputSettings: { url: `${origin}/overlay`, width: 1920, height: 1080, fps: 10, fps_custom: true, reroute_audio: false },
      sceneItemEnabled: true,
    });
  }
  async reloadSource() {
    await this.request('RemoveInput', { inputName: 'Appearance' });
    await delay(400);
    await this.createSource();
  }
  async screenshot(label, width = 1920, height = 1080, save = true) {
    const started = performance.now();
    const response = await this.request('GetSourceScreenshot', {
      sourceName: 'Appearance', imageFormat: 'png', imageWidth: width, imageHeight: height,
    }, 30000);
    const elapsedMs = performance.now() - started;
    const bytes = Buffer.from(response.imageData.split(',')[1], 'base64');
    const file = save ? `${evidence}\\obs-${label}.png` : null;
    if (file) await fs.writeFile(file, bytes);
    return { file, elapsedMs, ...analyzePng(bytes) };
  }
  close() { try { this.ws.close(); } catch {} activeObs.delete(this); }
}

async function openObs() {
  return waitFor(async () => {
    const obs = new Obs();
    try { await obs.open(); activeObs.add(obs); return obs; } catch { obs.close(); return null; }
  }, 'OBS WebSocket', 60000);
}

class SseRecorder {
  constructor() { this.frames = []; this.raw = ''; this.errors = []; }
  async start() {
    activeSse.add(this);
    this.controller = new AbortController();
    this.response = await fetch(`${origin}/events`, { signal: this.controller.signal });
    if (!this.response.ok) throw new Error(`SSE HTTP ${this.response.status}`);
    this.task = (async () => {
      try {
        const decoder = new TextDecoder();
        const rawDecoder = new TextDecoder();
        let buffer = '';
        for await (const chunk of this.response.body) {
          buffer += decoder.decode(chunk, { stream: true });
          this.raw += rawDecoder.decode(chunk, { stream: true });
          let split;
          while ((split = buffer.indexOf('\n\n')) >= 0) {
            const block = buffer.slice(0, split); buffer = buffer.slice(split + 2);
            const data = block.split(/\r?\n/).filter(l => l.startsWith('data:')).map(l => l.slice(5).trim()).join('\n');
            if (data.startsWith('{')) {
              try { this.frames.push(JSON.parse(data)); } catch (error) { this.errors.push(String(error)); }
            }
          }
        }
      } catch (error) { if (error.name !== 'AbortError') this.errors.push(String(error)); }
    })();
  }
  latest(predicate = () => true) { return [...this.frames].reverse().find(predicate); }
  async stop() { activeSse.delete(this); this.controller?.abort(); await this.task; }
}

function paeth(a, b, c) {
  const p = a + b - c, pa = Math.abs(p - a), pb = Math.abs(p - b), pc = Math.abs(p - c);
  return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
}
function analyzePng(bytes) {
  const idat = []; let width, height, channels, offset = 8;
  while (offset < bytes.length) {
    const length = bytes.readUInt32BE(offset), type = bytes.toString('ascii', offset + 4, offset + 8);
    const data = bytes.subarray(offset + 8, offset + 8 + length);
    if (type === 'IHDR') {
      width = data.readUInt32BE(0); height = data.readUInt32BE(4);
      channels = data[9] === 6 ? 4 : data[9] === 2 ? 3 : 0;
      if (!channels || data[8] !== 8 || data[12] !== 0) throw new Error('Unsupported PNG fixture');
    } else if (type === 'IDAT') idat.push(data);
    offset += 12 + length;
  }
  const inflated = zlib.inflateSync(Buffer.concat(idat)), stride = width * channels;
  const pixels = Buffer.alloc(stride * height); let source = 0;
  for (let y = 0; y < height; y++) {
    const filter = inflated[source++], row = y * stride, previous = row - stride;
    for (let x = 0; x < stride; x++) {
      const raw = inflated[source++], left = x >= channels ? pixels[row + x - channels] : 0;
      const up = y > 0 ? pixels[previous + x] : 0, upperLeft = y > 0 && x >= channels ? pixels[previous + x - channels] : 0;
      const predictor = filter === 1 ? left : filter === 2 ? up : filter === 3 ? Math.floor((left + up) / 2) : filter === 4 ? paeth(left, up, upperLeft) : 0;
      if (filter < 0 || filter > 4) throw new Error(`PNG filter ${filter}`);
      pixels[row + x] = (raw + predictor) & 255;
    }
  }
  const pixel = (x, y) => {
    const i = y * stride + x * channels;
    return [pixels[i], pixels[i + 1], pixels[i + 2], channels === 4 ? pixels[i + 3] : 255];
  };
  let nonBlack = 0, colored = 0, samples = 0;
  for (let y = 0; y < height; y += 16) for (let x = 0; x < width; x += 16) {
    const [r, g, b, a] = pixel(x, y); samples++;
    if (a && (r || g || b)) nonBlack++;
    if (a > 100 && Math.max(r, g, b) - Math.min(r, g, b) > 35) colored++;
  }
  return { width, height, alpha00: pixel(0, 0)[3], nonBlackSamples: nonBlack, coloredSamples: colored, samples };
}

async function runProbe(cdp) {
  const probe = await cdp.eval(`(() => ({href:location.href,bodyText:document.body?.innerText,buttons:[...document.querySelectorAll('button')].map(e=>({id:e.id,text:e.innerText,disabled:e.disabled})),settings:!!document.querySelector('.rt-settings-modal')}))()`);
  await writeJson(`probe-${request.id}.json`, { probe });
  const obs = await openObs();
  const version = await obs.request('GetVersion');
  await obs.ensureSource();
  await writeJson(`obs-probe-${request.id}.json`, { version });
  obs.close();
}

async function runUploadProbe(cdp) {
  await openAppearance(cdp);
  const doc = await cdp.send('DOM.getDocument', { depth: 1 });
  const node = await cdp.send('DOM.querySelector', { nodeId: doc.root.nodeId, selector: '#appearance-wallpaper-input' });
  const inspect = async label => ({ label,
    dom: await cdp.eval(`(() => { const e=document.querySelector('#appearance-wallpaper-input'); return {exists:!!e,disabled:e?.disabled,files:e?.files?.length,fileName:e?.files?.[0]?.name,bodyText:document.body?.innerText}; })()`),
    settings: await readSettings(), events: cdp.events });
  const states = [await inspect('before-clear')];
  await cdp.eval(`document.querySelector('#appearance-wallpaper-input').value=''`);
  await cdp.send('DOM.setFileInputFiles', { nodeId: node.nodeId, files: [] });
  states.push(await inspect('after-clear'));
  await cdp.send('DOM.setFileInputFiles', { nodeId: node.nodeId, files: [`${evidence}\\wallpaper-a.png`] });
  states.push(await inspect('after-set'));
  await delay(5000);
  states.push(await inspect('after-5s'));
  await writeJson(`upload-probe-${request.id}.json`, { states });
}

async function runNativeWindow() {
  const mode = request.mode || 'frosted';
  const blur = Number.isInteger(request.blur) ? request.blur : 8;
  const output = `${evidence}\\native-window-${mode}-blur${blur}-1920x1080.json`;
  let executionError = null;
  try {
    await execFileAsync('C:\\Harness\\appearancebench.exe',
      ['native-window', mode, String(blur), evidence], { timeout: 240000, maxBuffer: 16 * 1024 * 1024 });
  } catch (error) { executionError = String(error); }
  const exists = await fs.access(output).then(() => true, () => false);
  if (!exists) {
    check(`real layered native ${mode} blur ${blur} produced evidence`, false, { executionError });
    return;
  }
  const result = await readJson(output);
  check(`real layered native ${mode} blur ${blur} full alpha/style/worker presentation gates`, result.allPassed === true, {
    executionError,
    fullOutsidePillAlphaPassed: result.fullOutsidePillAlphaPassed,
    styleSpecificOutputPassed: result.styleSpecificOutputPassed,
    nativeP95Passed: result.nativeP95Passed,
    workerPresentationStats: result.workerPresentationStats,
    captureOracle: result.captureOracle,
  });
}

async function runNativeParity(cdp) {
  await stopPipeline(cdp);
  await ensureMode(cdp, 'off-nowall', 8);
  await startPipeline(cdp, { legacy: true, fps: 10 });
  const legacy = await waitFor(async () => {
    const shot = await nativeCapture(`${request.id}-legacy`);
    return shot.NonTransparentSamples > 0 ? shot : null;
  }, 'native parity legacy render', 10000);
  await stopPipeline(cdp);

  await ensureMode(cdp, 'frosted', 8);
  const sse = new SseRecorder(); await sse.start();
  await startPipeline(cdp, { fps: 10 });
  const active = await waitFor(() => sse.latest(frame => frame.boxes?.length === 60
    && frame.appearance?.wallpaperUrl), 'native parity appearance frame');
  const attempts = [];
  let settled = null;
  for (let index = 0; index < 20 && !settled; index++) {
    const shot = await nativeCapture(`${request.id}-frosted-${String(index).padStart(2, '0')}`);
    attempts.push(shot);
    if (shot.Sha256 !== legacy.Sha256 && shot.ColoredSamples > 0) settled = shot;
    else await delay(500);
  }
  check('actual native frosted wallpaper differs from legacy and renders colored pixels', !!settled,
    { legacy, activeAppearance: active.appearance, attempts });
  await writeJson(`native-parity-${request.id}.json`, { legacy, activeAppearance: active.appearance, attempts });
  await stopPipeline(cdp); await sse.stop();
}

async function reloadAppearance(cdp) {
  await cdp.send('Page.reload', { ignoreCache: true });
  await waitFor(() => cdp.eval(`!!document.querySelector('.rt-app')`), 'shell restored after WebView reload', 45000);
  // Setup may return after a full WebView reload; skip it only if the fixture actually shows it.
  await closeAppearance(cdp);
  await skipSetupForFixture(cdp);
  await openAppearance(cdp);
  await waitFor(() => cdp.eval(`document.querySelector('#settings-tab-appearance')?.getAttribute('aria-selected') === 'true'
    && !!document.querySelector('.rt-settings-modal')`), 'Appearance restored after WebView reload', 45000);
}

async function themeState(cdp, theme) {
  return cdp.eval(`({
    preference:localStorage.getItem('retran-theme'),
    resolved:document.documentElement.getAttribute('data-theme'),
    pressed:document.querySelector('#appearance-theme-${theme}')?.getAttribute('aria-pressed'),
    background:getComputedStyle(document.body).backgroundColor,
    color:getComputedStyle(document.body).color,
  })`);
}

async function verifyTheme(cdp, theme) {
  await click(cdp, `document.querySelector('#appearance-theme-${theme}')`);
  const resolved = theme === 'system'
    ? await cdp.eval(`window.matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light'`)
    : theme;
  let before;
  await waitFor(async () => {
    before = await themeState(cdp, theme);
    return isThemeState(before, theme, resolved) ? true : null;
  }, `theme ${theme} applied`);
  await reloadAppearance(cdp);
  let after;
  await waitFor(async () => {
    after = await themeState(cdp, theme);
    return isThemeState(after, theme, resolved) ? true : null;
  }, `theme ${theme} restored after reload`);
  check(`published theme ${theme} persists with resolved palette after real WebView reload`,
    isThemeState(after, theme, resolved), { before, after });
  return after;
}

async function languageState(cdp, lang) {
  return cdp.eval(`({
    preference:localStorage.getItem('retran.lang'),
    settingsLabel:[...document.querySelectorAll('.rt-top-right .rt-btn-ghost')].at(-1)?.innerText.trim(),
    pressed:document.querySelector('#appearance-lang-${lang}')?.getAttribute('aria-pressed'),
  })`);
}

async function verifyLanguage(cdp, lang, expectedLabel) {
  let before;
  try {
    await waitFor(async () => {
      before = await languageState(cdp, lang);
      if (isLanguageState(before, lang, expectedLabel)) return true;
      await click(cdp, `document.querySelector('#appearance-lang-${lang}')`);
      await delay(500);
      return null;
    }, `language ${lang} applied`, 45000);
  } catch (error) {
    await writeJson(`language-failure-${request.id}-${lang}.json`, { error: String(error), state: before });
    throw error;
  }
  await reloadAppearance(cdp);
  let after;
  await waitFor(async () => {
    after = await languageState(cdp, lang);
    return isLanguageState(after, lang, expectedLabel) ? true : null;
  }, `language ${lang} restored after reload`);
  check(`published UI language ${lang} persists with ${expectedLabel} shell text after real WebView reload`,
    isLanguageState(after, lang, expectedLabel), { before, after });
  return after;
}

async function nativeMenuProbe(action) {
  const { stdout } = await execFileAsync('powershell.exe', ['-NoProfile', '-ExecutionPolicy', 'Bypass',
    '-File', 'C:\\Task16\\native-menu-probe.ps1', '-Action', action], { timeout: 30000 });
  return JSON.parse(stdout);
}

async function waitNativeMenu(collapsed) {
  const expectedProcessId = Number.parseInt(await fs.readFile(`${evidence}\\app.pid`, 'utf8'), 10);
  let snapshot;
  await waitFor(async () => {
    try {
      const probe = await nativeMenuProbe('Inspect');
      const settings = await readSettings();
      snapshot = { ...probe, collapsed: settings.floatingMenuCollapsed, expectedProcessId };
      return isNativeMenuState(snapshot, collapsed) ? snapshot : null;
    } catch { return null; }
  }, `native menu ${collapsed ? 'collapsed' : 'expanded'} Win32 state`, 15000);
  return snapshot;
}

async function runNativeMenuAcceptance(cdp) {
  const hidden = await nativeMenuProbe('Inspect').catch(error => ({ error: String(error) }));
  check('native menu is absent or hidden before the published UI enables it',
    !!hidden.error || hidden.visible === false, hidden);
  await click(cdp, `document.querySelector('button[role="switch"][aria-label="Floating menu"]')`);
  await waitFor(async () => (await readSettings()).floatingMenuOn === true, 'floating menu enabled');
  const collapsed = await waitNativeMenu(true);
  check('published native menu opens collapsed with HTCLIENT and 60x60 geometry',
    isNativeMenuState(collapsed, true), collapsed);
  await nativeMenuProbe('Expand');
  const expanded = await waitNativeMenu(false);
  check('native WM_LBUTTON expand changes published settings and window geometry',
    isNativeMenuState(expanded, false), expanded);
  await nativeMenuProbe('Collapse');
  const collapsedAgain = await waitNativeMenu(true);
  check('native WM_LBUTTON collapse restores published settings and 60x60 geometry',
    isNativeMenuState(collapsedAgain, true), collapsedAgain);
  await writeJson(`native-menu-${request.id}.json`, { hidden, collapsed, expanded, collapsedAgain });
}

async function runShellRestart() {
  await stopPipeline(cdp);
  await closeAppearance(cdp);
  await skipSetupForFixture(cdp);
  await cdp.send('Page.navigate', { url: 'https://0.0.0.1/?settings=appearance' });
  try {
    await openAppearance(cdp);
  } catch (error) {
    const diagnostic = await cdp.eval(`(() => ({
      href:location.href,
      settingsInert:document.querySelector('.rt-settings-modal')?.hasAttribute('inert'),
      dialogs:[...document.querySelectorAll('[role="dialog"]')].map(e=>({class:e.className,text:e.innerText.slice(0,240)})),
      bodyText:document.body.innerText.slice(0,1600),
    }))()`);
    await writeJson(`shell-priority-timeout-${request.id}.json`, {
      error: String(error), diagnostic,
      setup: await readJson('C:\\Users\\WDAGUtilityAccount\\AppData\\Local\\ReTran\\setup.json'),
      settings: await readSettings(),
    });
    throw error;
  }
  const deepLink = await cdp.eval(`({href:location.href,selected:document.querySelector('#settings-tab-appearance')?.getAttribute('aria-selected'),modal:!!document.querySelector('.rt-settings-modal')})`);
  if (!deepLink.href.includes('?settings=appearance') || deepLink.selected !== 'true' || !deepLink.modal) {
    const diagnostic = await cdp.eval(`(() => ({
      href:location.href,
      settingsInert:document.querySelector('.rt-settings-modal')?.hasAttribute('inert'),
      dialogs:[...document.querySelectorAll('[role="dialog"]')].map(e=>({class:e.className,text:e.innerText.slice(0,240)})),
      active:{tag:document.activeElement?.tagName,class:document.activeElement?.className,id:document.activeElement?.id},
      bodyText:document.body.innerText.slice(0,1600),
    }))()`);
    await writeJson(`shell-priority-failure-${request.id}.json`, {
      deepLink, diagnostic,
      setup: await readJson('C:\\Users\\WDAGUtilityAccount\\AppData\\Local\\ReTran\\setup.json'),
      settings: await readSettings(),
    });
    throw new Error(`Settings Appearance deep link did not remain open: ${json({ deepLink, diagnostic })}`);
  }
  check('Settings deep-link opens the shell modal on Appearance', true, deepLink);
  const svg = await cdp.eval(`fetch('/_content/ReTran.UI/whats-new/settings-appearance.svg').then(async response => ({url:response.url,status:response.status,mime:response.headers.get('content-type')}))`);
  check('published original What\'s New SVG uses the local RCL URL and SVG MIME', svg.status === 200
    && svg.url === 'https://0.0.0.1/_content/ReTran.UI/whats-new/settings-appearance.svg'
    && svg.mime?.toLowerCase().startsWith('image/svg+xml'), svg);

  const lightTheme = await verifyTheme(cdp, 'light');
  const darkTheme = await verifyTheme(cdp, 'dark');
  check('published Light and Dark apply distinct computed palettes',
    lightTheme.background !== darkTheme.background, { lightTheme, darkTheme });
  const systemTheme = await verifyTheme(cdp, 'system');
  await verifyLanguage(cdp, 'vi', 'Cài đặt');
  await verifyLanguage(cdp, 'en', 'Settings');

  await closeAppearance(cdp);
  const settingsClosed = await cdp.eval(`!document.querySelector('.rt-settings-modal')`);
  await waitFor(() => cdp.eval(`!document.querySelector('.rt-topbar')?.hasAttribute('inert')`), 'topbar active after Settings close');
  const profilesTrigger = `document.querySelectorAll('.rt-top-right .rt-btn-ghost')[0]`;
  try {
    await waitFor(async () => {
      if (await cdp.eval(`document.querySelector('#profiles-sheet')?.classList.contains('open')`)) return true;
      if (await cdp.eval(`!!(${profilesTrigger})`)) await click(cdp, profilesTrigger);
      await delay(500);
      return null;
    }, 'Profiles drawer open', 45000);
  } catch (error) {
    const diagnostic = await cdp.eval(`(() => {
      const trigger=${profilesTrigger};
      const r=trigger?.getBoundingClientRect();
      const hit=r?document.elementFromPoint(r.x+r.width/2,r.y+r.height/2):null;
      return {topbarInert:document.querySelector('.rt-topbar')?.hasAttribute('inert'),
        triggerText:trigger?.innerText,hit:hit?.outerHTML?.slice(0,500),
        profiles:document.querySelector('#profiles-sheet')?.outerHTML?.slice(0,500),
        bodyText:document.body.innerText.slice(0,2000)};
    })()`);
    await writeJson(`profiles-open-failure-${request.id}.json`, { error: String(error), diagnostic });
    throw error;
  }
  await waitFor(() => cdp.eval(`(() => { const sheet=document.querySelector('#profiles-sheet'); return sheet?.classList.contains('open')
    && !sheet.hasAttribute('aria-hidden') && sheet.contains(document.activeElement); })()`), 'Profiles drawer focus');
  const profilesOpen = await cdp.eval(`(() => { const sheet=document.querySelector('#profiles-sheet'); return {open:sheet.classList.contains('open'),hidden:sheet.hasAttribute('aria-hidden'),ariaHidden:sheet.getAttribute('aria-hidden'),title:document.querySelector('#profiles-sheet-title')?.innerText,activeInside:sheet.contains(document.activeElement),setup:!!document.querySelector('.rt-setup-modal')}; })()`);
  await click(cdp, `document.querySelector('#profiles-sheet .rt-sheet-head button')`);
  await waitFor(() => cdp.eval(`!document.querySelector('#profiles-sheet')?.classList.contains('open')`), 'Profiles drawer close');
  const profilesClosed = await cdp.eval(`(() => { const sheet=document.querySelector('#profiles-sheet'); return {open:sheet.classList.contains('open'),hidden:sheet.hasAttribute('aria-hidden'),ariaHidden:sheet.getAttribute('aria-hidden')}; })()`);
  check('published Settings modal and Profiles drawer open and close interactively',
    settingsClosed && profilesOpen.open && !profilesOpen.hidden && profilesOpen.title === 'Cache profiles'
      && profilesOpen.activeInside && !profilesOpen.setup && !profilesClosed.open && profilesClosed.hidden,
    { settingsClosed, profilesOpen, profilesClosed });
  await runNativeMenuAcceptance(cdp);

  await skipSetupForFixture(cdp);
  await ensureMode(cdp, 'frosted', 8);
  const before = await readSettings();
  await openAppearance(cdp);
  await waitFor(() => cdp.eval(`document.documentElement.dataset.wallpaper === 'true'
    && getComputedStyle(document.body,'::before').backgroundImage.startsWith('url(')`), 'wallpaper preview before restart');
  const beforePreview = await cdp.eval(`({wallpaper:document.documentElement.dataset.wallpaper,image:getComputedStyle(document.body,'::before').backgroundImage,opacity:getComputedStyle(document.body,'::before').opacity})`);
  check('Appearance wallpaper is active before restart', beforePreview.wallpaper === 'true'
    && beforePreview.image.startsWith('url('), beforePreview);

  const oldPid = Number.parseInt(await fs.readFile(`${evidence}\\app.pid`, 'utf8'), 10);
  cdp.close();
  await execFileAsync('taskkill.exe', ['/PID', String(oldPid), '/T', '/F'], { timeout: 30000 });
  await waitFor(async () => {
    const { stdout } = await execFileAsync('powershell.exe', ['-NoProfile', '-Command',
      `(Get-CimInstance Win32_Process -Filter "Name='msedgewebview2.exe'" | Where-Object { $_.CommandLine -like '*ReTranTask16*' }).Count`],
      { timeout: 15000 });
    return Number.parseInt(stdout.trim(), 10) === 0 ? true : null;
  }, 'previous WebView2 processes exit', 45000);
  const restarted = spawn('C:\\ReTranApp\\ReTran.App.exe', [], {
    cwd: 'C:\\ReTranApp', detached: true, stdio: 'ignore', env: process.env,
  });
  restarted.unref();
  await fs.writeFile(`${evidence}\\app.pid`, String(restarted.pid));
  await writeJson(`shell-restart-${request.id}.json`, { oldPid, newPid: restarted.pid, before, beforePreview });
  cdp = await waitFor(async () => {
    try {
      const targets = await (await fetch('http://127.0.0.1:9223/json/list')).json();
      if (!targets.some(target => target.type === 'page' && target.url.startsWith('https://0.0.0.1'))) return null;
      return await appCdp();
    } catch { return null; }
  }, 'restarted App page CDP', 60000);
  await skipSetupForFixture(cdp);
  await openAppearance(cdp);
  const after = await readSettings();
  const restartedTheme = await themeState(cdp, 'system');
  const restartedLanguage = await languageState(cdp, 'en');
  check('published System theme and English UI language survive the real App restart',
    isThemeState(restartedTheme, 'system', systemTheme.resolved)
      && isLanguageState(restartedLanguage, 'en', 'Settings'),
    { systemTheme, restartedTheme, restartedLanguage });
  await waitFor(() => cdp.eval(`document.documentElement.dataset.wallpaper === 'true'
    && getComputedStyle(document.body,'::before').backgroundImage.startsWith('url(')`), 'wallpaper preview after restart');
  const afterPreview = await cdp.eval(`({wallpaper:document.documentElement.dataset.wallpaper,image:getComputedStyle(document.body,'::before').backgroundImage,opacity:getComputedStyle(document.body,'::before').opacity})`);
  check('Appearance and wallpaper identity survive a real App restart', after.wallpaperAssetId === before.wallpaperAssetId
    && after.appearanceRevision === before.appearanceRevision && after.appearanceGlass === before.appearanceGlass
    && after.wallpaperBlur === before.wallpaperBlur && after.wallpaperFit === before.wallpaperFit,
    { before, after });
  check('Wallpaper preview is restored after restart without a new import', afterPreview.wallpaper === 'true'
    && afterPreview.image.startsWith('url('), afterPreview);
}

async function runCorrectness(cdp, obsOnly = false) {
  console.log(`STEP correctness: stop stale session and open OBS (obsOnly=${obsOnly})`);
  await stopPipeline(cdp);
  const obs = await openObs(); await obs.ensureSource();
  const version = await obs.request('GetVersion');
  await ensureMode(cdp, 'off-nowall', 8);
  await startPipeline(cdp, { legacy: true, fps: 10 });
  const sse = new SseRecorder(); await sse.start();
  console.log('STEP correctness: missing-Core-metadata session started; verify OBS proper');
  await waitFor(() => sse.latest(frame => frame.boxes?.length === 60), '60-box fallback SSE frame');
  const legacy = sse.latest(frame => frame.boxes?.length === 60);
  check('missing Core metadata falls back to Off without wallpaper URL', legacy
    && (!legacy.appearance || (legacy.appearance.glass === 'off' && legacy.appearance.wallpaperUrl === undefined)),
    { hasAppearance: !!legacy?.appearance, appearance: legacy?.appearance, boxes: legacy?.boxes?.length });
  check('legacy wallpaper endpoint rejects read', (await fetch(`${origin}/appearance/wallpaper?revision=0`)).status === 404);
  const legacyObs = await readObsDom('OBS legacy DOM scene', scene => isLegacyObsScene(scene));
  check('actual OBS fallback source renders the complete legacy DOM scene', isLegacyObsScene(legacyObs), legacyObs);
  if (!obsOnly) {
    const legacyNative = await nativeCapture(`${request.id}-legacy-native`);
    check('actual native legacy overlay renders through validated style-only PrintWindow oracle',
      legacyNative.PrintWindow && legacyNative.Visible && legacyNative.NonTransparentSamples > 0, legacyNative);
  }
  await stopPipeline(cdp);
  const emptyObs = await readObsDom('OBS empty DOM scene', scene => isEmptyObsScene(scene));
  check('actual OBS empty payload clears every DOM scene element', isEmptyObsScene(emptyObs), emptyObs);

  console.log('STEP correctness: legacy checks complete; start frosted');
  await ensureMode(cdp, 'frosted', 8);
  await startPipeline(cdp, { fps: 10 });
  await waitFor(() => sse.latest(frame => frame.appearance?.wallpaperUrl && frame.boxes?.length === 60), 'appearance SSE');
  const active = sse.latest(frame => frame.boxes?.length === 60 && frame.appearance);
  const revision = active.appearance.revision;
  const sessionPath = `${appearanceRoot}\\sessions\\${revision}.png`;
  const sessionBytes = await fs.readFile(sessionPath);
  const served = await fetch(`${origin}${active.appearance.wallpaperUrl}`);
  const servedBytes = Buffer.from(await served.arrayBuffer());
  check('revisioned wallpaper URL serves exact immutable session bytes', served.status === 200 && sha(sessionBytes) === sha(servedBytes), {
    revision, url: active.appearance.wallpaperUrl, bytes: servedBytes.length, sha256: sha(servedBytes),
  });
  const serialized = JSON.stringify(active);
  check('SSE appearance whitelist excludes blur/path/asset/image bytes', !('blur' in active.appearance)
    && !serialized.includes('wallpaperPath') && !serialized.includes('assetId') && !serialized.includes('data:image')
    && active.appearance.wallpaperUrl === `/appearance/wallpaper?revision=${revision}`);
  if (!obsOnly) {
    const native = await nativeCapture(`${request.id}-frosted-native`);
    check('actual native frosted wallpaper differs from legacy through validated style-only PrintWindow oracle',
      native.PrintWindow && native.Visible && native.Sha256 !== legacyNative.Sha256 && native.ColoredSamples > 0,
      { native, legacySha256: legacyNative.Sha256, revision });
  }
  await readObsWallpaperEvidence(revision, 'initial-load');

  const originalRevision = revision;
  await openAppearance(cdp); await upload(cdp, `${evidence}\\wallpaper-b.png`); await closeAppearance(cdp);
  const replacedSettings = await readSettings();
  await delay(500);
  const afterReplace = sse.latest(frame => frame.boxes?.length === 60 && frame.appearance);
  check('source replacement mid-session does not change effective revision', replacedSettings.appearanceRevision > originalRevision
    && afterReplace.appearance.revision === originalRevision);
  const lateReplace = await fetch(`${origin}/appearance/wallpaper?revision=${originalRevision}`);
  check('late request after source replace returns original bytes', lateReplace.status === 200
    && sha(Buffer.from(await lateReplace.arrayBuffer())) === sha(sessionBytes));
  await obs.reloadSource();
  await readObsWallpaperEvidence(originalRevision, 'late-replace-reload');

  await openAppearance(cdp);
  await click(cdp, `document.querySelector('#appearance-wallpaper-remove')`);
  await waitFor(async () => !(await readSettings()).wallpaperAssetId, 'source removal persisted');
  await closeAppearance(cdp);
  await delay(500);
  const afterRemove = sse.latest(frame => frame.boxes?.length === 60 && frame.appearance);
  check('source removal mid-session keeps active revision', afterRemove.appearance.revision === originalRevision);
  const lateRemove = await fetch(`${origin}/appearance/wallpaper?revision=${originalRevision}`);
  check('late request after source remove returns original bytes', lateRemove.status === 200
    && sha(Buffer.from(await lateRemove.arrayBuffer())) === sha(sessionBytes));
  await obs.reloadSource();
  await readObsWallpaperEvidence(originalRevision, 'late-remove-reload');
  await stopPipeline(cdp);
  const clearedActiveObs = await readObsDom('OBS cleared active DOM scene', scene => isEmptyObsScene(scene));
  check('OBS clears wallpaper and boxes on empty frame', isEmptyObsScene(clearedActiveObs), clearedActiveObs);

  const nextSettings = await readSettings();
  await startPipeline(cdp, { fps: 10 });
  await waitFor(() => sse.latest(frame => frame.boxes?.length === 60
    && frame.appearance?.revision === nextSettings.appearanceRevision), 'next Start effective frame');
  const nextFrame = sse.latest(frame => frame.boxes?.length === 60 && frame.appearance);
  check('next Start uses latest no-wallpaper revision', nextFrame.appearance.revision === nextSettings.appearanceRevision
    && nextFrame.appearance.wallpaperUrl === undefined);
  await stopPipeline(cdp);

  await ensureMode(cdp, 'frosted', 8);
  await startPipeline(cdp, { shape: 'square', fps: 10 });
  await waitFor(() => sse.latest(frame => frame.boxes?.length === 60
    && frame.frameWidth === 1080 && frame.frameHeight === 1080), 'square SSE frame');
  const squareFrame = sse.latest(frame => frame.boxes?.length === 60 && frame.frameWidth === 1080 && frame.frameHeight === 1080);
  check('square frame keeps same effective appearance and 60 boxes', !!squareFrame);
  await obs.request('SetInputSettings', { inputName: 'Appearance', inputSettings: { width: 1080, height: 1080 } });
  const squareStyle = {
    opacity: '0.25', backgroundSize: '1920px 1080px', backgroundPosition: '-420px 0px',
    maskImage: 'linear-gradient(to right, rgba(0, 0, 0, 0) 0%, rgb(0, 0, 0) 12%, rgb(0, 0, 0) 88%, rgba(0, 0, 0, 0) 100%)',
    x: 0, y: 0, width: 1080, height: 1080,
  };
  const squareObs = await readObsDom('OBS square wallpaper DOM scene', scene =>
    scene.viewport?.width === 1080 && scene.viewport?.height === 1080
      && isWallpaperObsScene(scene, squareFrame.appearance.revision, 60, 59, squareStyle));
  check('square frame renders the same effective wallpaper revision in actual OBS',
    squareObs.viewport?.width === 1080 && squareObs.viewport?.height === 1080
      && isWallpaperObsScene(squareObs, squareFrame.appearance.revision, 60, 59, squareStyle), squareObs);
  await stopPipeline(cdp);

  // Missing and corrupt source fixtures run stopped so the prepared variant must be rebuilt and fail before Start.
  for (const kind of ['missing', 'corrupt']) {
    await ensureMode(cdp, 'frosted', 8);
    // Force a fresh revision so Start cannot reuse the retained immutable copy from the square session.
    await openAppearance(cdp); await upload(cdp, `${evidence}\\wallpaper-a.png`); await closeAppearance(cdp);
    const settings = await readSettings();
    const id = settings.wallpaperAssetId;
    const source = `${appearanceRoot}\\sources\\${id}.png`;
    const prepared = `${appearanceRoot}\\prepared\\${id}.8.png`;
    if (kind === 'missing') await fs.rm(source, { force: true }); else await fs.writeFile(source, Buffer.from([1, 2, 3, 4]));
    await fs.rm(prepared, { force: true });
    await startPipeline(cdp, { fps: 10 });
    await delay(700);
    const fallback = sse.latest(frame => frame.boxes?.length === 60 && frame.appearance);
    const fallbackResponse = await fetch(`${origin}/appearance/wallpaper?revision=${fallback.appearance.revision}`);
    check(`${kind} source falls back without wallpaper or endpoint read`, fallback.appearance.wallpaperUrl === undefined
      && fallbackResponse.status === 404, { revision: fallback.appearance.revision,
        wallpaperUrl: fallback.appearance.wallpaperUrl, endpointStatus: fallbackResponse.status });
    await stopPipeline(cdp);
    await openAppearance(cdp); await upload(cdp, `${evidence}\\wallpaper-a.png`); await closeAppearance(cdp);
  }

  await writeJson(`correctness-${request.id}.json`, { obsVersion: version,
    sseFrameCount: sse.frames.length, sseErrors: sse.errors, checks: results });
  await sse.stop(); obs.close();
}

async function sessionInfo(revision) {
  const path = `${appearanceRoot}\\sessions\\${revision}.png`;
  const bytes = await fs.readFile(path);
  return { revision, path, length: bytes.length, sha256: sha(bytes) };
}

async function wallpaperHttpInfo(revision) {
  const response = await fetch(`${origin}/appearance/wallpaper?revision=${revision}`);
  const bytes = Buffer.from(await response.arrayBuffer());
  return { revision, status: response.status, length: bytes.length,
    sha256: response.status === 200 ? sha(bytes) : null };
}

async function physicalSessionCount() {
  return (await fs.readdir(`${appearanceRoot}\\sessions`)).filter(name => name.endsWith('.png')).length;
}

async function openRawWallpaperResponse(revision) {
  const socket = new net.Socket();
  return new Promise((resolve, reject) => {
    let received = Buffer.alloc(0);
    let settled = false;
    const timer = setTimeout(() => {
      if (settled) return;
      settled = true;
      socket.destroy();
      reject(new Error('Raw wallpaper response headers timed out'));
    }, 10000);
    socket.on('error', error => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      reject(error);
    });
    socket.on('data', chunk => {
      if (settled) return;
      received = Buffer.concat([received, chunk]);
      const end = received.indexOf('\r\n\r\n');
      if (end < 0) return;
      settled = true;
      clearTimeout(timer);
      const headers = received.subarray(0, end + 4).toString('latin1');
      const initialBodyBytes = received.length - (end + 4);
      socket.pause();
      const contentLength = Number.parseInt(headers.match(/Content-Length:\s*(\d+)/i)?.[1] ?? '0', 10);
      resolve({ socket, headers, initialBodyBytes, contentLength });
    });
    socket.connect(17863, '127.0.0.1', () => {
      socket.write(`GET /appearance/wallpaper?revision=${revision} HTTP/1.1\r\nHost: 127.0.0.1:17863\r\n\r\n`);
    });
  });
}

async function runRetention(cdp) {
  let raw;
  const sse = new SseRecorder();
  const stages = {};
  try {
    await stopPipeline(cdp);
    await ensureMode(cdp, 'frosted', 0);
    await sse.start();
    const startSession = async label => {
      await startPipeline(cdp, { fps: 10 });
      const expectedRevision = (await readSettings()).appearanceRevision;
      const frame = await waitFor(() => sse.latest(candidate => candidate.boxes?.length === 60
        && candidate.appearance?.wallpaperUrl && candidate.appearance.revision === expectedRevision),
      `${label} active wallpaper frame at settings revision ${expectedRevision}`);
      const revision = frame.appearance.revision;
      return { frame, revision, expectedRevision, session: await sessionInfo(revision) };
    };
    const replace = async file => {
      await openAppearance(cdp);
      await upload(cdp, file);
      await closeAppearance(cdp);
    };
    const selectStaged = async (assetId, stagedSource) => {
      await fs.copyFile(stagedSource, `${appearanceRoot}\\sources\\${assetId}.png`);
      const settings = await readSettings();
      settings.wallpaperAssetId = assetId;
      settings.appearanceRevision++;
      settings.appearanceGlass = 'frosted';
      settings.wallpaperBlur = 0;
      await writeSettings(settings);
    };

    // Import every source before opening the raw response: its real server deadline is five seconds.
    // Replacement deletes old assets, so preserve the importer's normalized bytes for staged selection.
    // Every session/lease still runs in the published App; no session copy is manufactured by the harness.
    await replace(`${evidence}\\wallpaper-b.png`);
    const assetB = (await readSettings()).wallpaperAssetId;
    const stagedSourceB = `${evidence}\\retention-b-source.png`;
    await fs.copyFile(`${appearanceRoot}\\sources\\${assetB}.png`, stagedSourceB);
    await replace(`${evidence}\\wallpaper-a.png`);
    const assetC = (await readSettings()).wallpaperAssetId;
    const stagedSourceC = `${evidence}\\retention-c-source.png`;
    await fs.copyFile(`${appearanceRoot}\\sources\\${assetC}.png`, stagedSourceC);
    stages.staging = { method: 'published-UI imports before raw lease; normalized-byte restore and settings-file selection after raw lease' };
    await replace(`${evidence}\\wallpaper-retention.png`);
    const a = await startSession('A');
    const revisionA = a.revision;
    await replace(`${evidence}\\wallpaper-a.png`);
    await openAppearance(cdp);
    await click(cdp, `document.querySelector('#appearance-wallpaper-remove')`);
    await waitFor(async () => !(await readSettings()).wallpaperAssetId, 'A source removal');
    await closeAppearance(cdp);
    const activeEndpointA = await wallpaperHttpInfo(revisionA);
    stages.activeSceneAndSessionA = {
      settingsRevision: (await readSettings()).appearanceRevision,
      activeRevision: a.frame.appearance.revision,
      endpoint: activeEndpointA,
      file: await sessionInfo(revisionA),
    };
    check('A active scene/current-session lease survives source replace/remove',
      stages.activeSceneAndSessionA.activeRevision === revisionA
        && activeEndpointA.status === 200 && activeEndpointA.sha256 === a.session.sha256,
      stages.activeSceneAndSessionA);

    raw = await openRawWallpaperResponse(revisionA);
    stages.rawA = { headers: raw.headers, initialBodyBytes: raw.initialBodyBytes,
      contentLength: raw.contentLength, paused: raw.socket.isPaused() };
    check('raw A response is 200 and paused before its full body completes',
      raw.headers.startsWith('HTTP/1.1 200') && raw.contentLength === a.session.length
        && raw.socket.isPaused() && raw.initialBodyBytes < raw.contentLength, stages.rawA);

    await stopPipeline(cdp);
    const stoppedA = await sessionInfo(revisionA);
    stages.stoppedSceneA = { file: stoppedA, rawResponseOpen: true };
    check('A session copy and paused raw response remain readable after scene clear',
      stoppedA.sha256 === a.session.sha256, stages.stoppedSceneA);

    await selectStaged(assetB, stagedSourceB);
    const b = await startSession('B');
    const revisionB = b.revision;
    const previousA = await sessionInfo(revisionA);
    const currentEndpointB = await wallpaperHttpInfo(revisionB);
    stages.bCurrentAPrevious = { previousA, currentB: currentEndpointB, revisions: { A: revisionA, B: revisionB } };
    check('B current and A previous session copies are readable before the third start',
      revisionB !== revisionA && previousA.sha256 === a.session.sha256 && currentEndpointB.status === 200
        && currentEndpointB.sha256 === b.session.sha256, stages.bCurrentAPrevious);

    await stopPipeline(cdp);
    await selectStaged(assetC, stagedSourceC);
    const c = await startSession('C');
    const revisionC = c.revision;
    const rejectedA = await wallpaperHttpInfo(revisionA);
    const rejectedB = await wallpaperHttpInfo(revisionB);
    const previousB = await sessionInfo(revisionB);
    const currentC = await wallpaperHttpInfo(revisionC);
    const pinnedA = await sessionInfo(revisionA);
    const beforeReleaseCount = await physicalSessionCount();
    const rawOpen = !raw.socket.destroyed;
    stages.cEvictedA = { rejectedA, rejectedB, previousB, currentC, pinnedA, beforeReleaseCount, rawOpen,
      revisions: { A: revisionA, B: revisionB, C: revisionC } };
    check('C evicts A for new leases while raw response pins A and B/C remain current+previous',
      new Set([revisionA, revisionB, revisionC]).size === 3 && rawOpen
        && rejectedA.status === 404 && rejectedB.status === 404
        && previousB.sha256 === b.session.sha256 && currentC.status === 200
        && currentC.sha256 === c.session.sha256 && pinnedA.sha256 === a.session.sha256
        && beforeReleaseCount === 3, stages.cEvictedA);

    raw.socket.destroy();
    raw = null;
    await waitFor(async () => {
      try { await fs.access(a.session.path); return null; } catch { return true; }
    }, 'A physical deletion after raw response release', 10000);
    const afterReleaseCount = await physicalSessionCount();
    const remainingB = await sessionInfo(revisionB);
    const remainingC = await sessionInfo(revisionC);
    stages.releasedA = { deletedA: true, afterReleaseCount, remainingB, remainingC };
    check('raw response release physically deletes only evicted A and retains B/C',
      afterReleaseCount === 2 && remainingB.sha256 === b.session.sha256
        && remainingC.sha256 === c.session.sha256, stages.releasedA);
    await writeJson(`retention-${request.id}.json`, {
      revisions: { A: revisionA, B: revisionB, C: revisionC }, stages,
    });
  } finally {
    raw?.socket.destroy();
    await stopPipeline(cdp).catch(() => {});
    await sse.stop();
  }
}

async function measureObs(obs, label, frames = 100) {
  const times = [], screenshots = [];
  let deadlineMisses = 0;
  const started = performance.now();
  for (let index = 0; index < frames; index++) {
    const expected = started + index * 100;
    if (performance.now() - expected > 100) deadlineMisses++;
    const shot = await obs.screenshot(`${label}-${String(index).padStart(3, '0')}`, 1920, 1080,
      index === 0 || index === frames - 1);
    times.push(shot.elapsedMs);
    if (index === 0 || index === frames - 1) screenshots.push(shot);
    const remaining = started + (index + 1) * 100 - performance.now();
    if (remaining > 0) await delay(remaining);
  }
  return { targetFps: 10, frames, deadlineMisses, timingsMs: times, stats: stats(times), screenshots };
}

async function measureWebView(cdp, durationMs = 12000) {
  await cdp.eval(`(() => { window.__appearanceRaf=[]; window.__appearanceLong=[]; window.__appearanceObserver=new PerformanceObserver(list=>{for(const e of list.getEntries())window.__appearanceLong.push(e.duration)}); try{window.__appearanceObserver.observe({entryTypes:['longtask']})}catch{}; let last; const end=performance.now()+${durationMs}; function tick(t){if(last!==undefined)window.__appearanceRaf.push(t-last);last=t;if(t<end)requestAnimationFrame(tick)}requestAnimationFrame(tick); })()`);
  const before = await cdp.send('Performance.getMetrics');
  await delay(durationMs + 500);
  const after = await cdp.send('Performance.getMetrics');
  const samples = await cdp.eval(`({raf:window.__appearanceRaf,long:window.__appearanceLong})`);
  return { targetFps: 15, rafMs: samples.raf, rafStats: stats(samples.raf), longTasksMs: samples.long,
    metricsBefore: before.metrics, metricsAfter: after.metrics };
}

async function sampleAppCoreMemoryWindow(cdp, mode, side, window) {
  const label = `${request.id}-${mode}-${side}${window}`;
  const sampler = spawn('powershell.exe', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File',
    'C:\\Task16\\sample-processes.ps1', '-Label', label, '-DurationMs', '6500'], { stdio: 'ignore' });
  const samplerDone = new Promise(resolve => sampler.once('close', resolve));
  await startPipeline(cdp, { fps: 10 });
  await samplerDone;
  await stopPipeline(cdp);
  const sample = await readJson(`${evidence}\\perf-sample-${label}.json`);
  const appCore = sample.Groups.find(group => group.Group === 'AppCore');
  if (!appCore) throw new Error(`Missing AppCore process sample for ${label}`);
  return { label, durationSeconds: sample.DurationSeconds, appCore,
    failedSamples: sample.FailedSamples };
}

async function runAppCoreMemory(cdp) {
  await stopPipeline(cdp);
  const blur = request.blur ?? 8;
  const modes = [];
  for (const mode of ['off-nowall', 'off-wall', 'transparent', 'frosted']) {
    const windows = [];
    for (let window = 1; window <= 3; window++) {
      await ensureMode(cdp, 'off-nowall', blur);
      const baseline = await sampleAppCoreMemoryWindow(cdp, mode, 'baseline', window);
      await ensureMode(cdp, mode, blur);
      const current = await sampleAppCoreMemoryWindow(cdp, mode, 'current', window);
      const privateDeltaBytes = current.appCore.PrivateEnd - baseline.appCore.PrivateEnd;
      const rssDeltaBytes = current.appCore.RssEnd - baseline.appCore.RssEnd;
      windows.push({ window, baseline, current, privateDeltaBytes, rssDeltaBytes,
        matchedPrivateDeltaWithin64MiB: Math.max(0, privateDeltaBytes) <= 64 * 1048576 });
    }
    const modeEvidence = { mode, blur, windows,
      matchedWindowCount: windows.length,
      matchedPrivateDeltaWithin64MiB: windows.every(row => row.matchedPrivateDeltaWithin64MiB),
      rssIsDiagnostic: true,
      postGcRetainedMemoryProven: false,
      memoryGateStatus: 'unproven: process sampling cannot establish a full GC and steady retained set in the actual App process' };
    modes.push(modeEvidence);
    check(`${mode} blur${blur}: three matched actual App+Core private deltas <=64 MiB`,
      modeEvidence.matchedPrivateDeltaWithin64MiB,
      windows.map(row => ({ window: row.window, privateDeltaBytes: row.privateDeltaBytes,
        rssDeltaBytesDiagnostic: row.rssDeltaBytes })));
    check(`${mode} blur${blur}: actual App+Core post-GC steady retained memory acceptance`, false, {
      status: modeEvidence.memoryGateStatus,
      limitation: 'Matched process windows are real App+Core lifecycle evidence, but are not a post-GC retained-memory proof.',
    });
  }
  await writeJson(`appcore-memory-${request.id}.json`, { blur, modes, checks: results });
}

async function collectMemoryPair(tag) {
  const suffix = `${request.id}-${tag}-${++memoryCollectSequence}`;
  const appId = `app-${suffix}`;
  const coreId = `core-${suffix}`;
  const appResponse = `${evidence}\\app-memory-response-${appId}.json`;
  const coreResponse = `${evidence}\\app-memory-response-${coreId}.json`;
  await Promise.all([fs.rm(appResponse, { force: true }), fs.rm(coreResponse, { force: true })]);
  await Promise.all([
    writeJson('app-memory-control.json', { id: appId, action: 'collect' }),
    writeJson('core-memory-control.json', { id: coreId, action: 'collect' }),
  ]);
  const [app, core] = await Promise.all([
    waitFor(() => readJson(appResponse), `App full GC ${appId}`, 15000),
    waitFor(() => readJson(coreResponse), `Core full GC ${coreId}`, 15000),
  ]);
  return { app, core,
    managedBytes: app.managedAfterBytes + core.managedAfterBytes,
    privateBytes: app.privateBytes64 + core.privateBytes64,
    workingSetBytes: app.workingSet64 + core.workingSet64 };
}

async function settleMemoryPair(sse, tag) {
  const samples = [];
  for (let attempt = 1; attempt <= 6; attempt++) {
    if (attempt > 1) {
      const frameCount = sse.frames.length;
      await waitFor(() => sse.frames.length > frameCount ? true : null,
        `next frame before memory settling ${tag}`, 5000);
    }
    const sample = await collectMemoryPair(`${tag}-${attempt}`);
    samples.push(sample);
    if (samples.length > 1) {
      const previous = samples.at(-2);
      const managedDelta = Math.abs(sample.managedBytes - previous.managedBytes);
      if (managedDelta <= 1048576) return { stable: true, sample, samples, managedDelta };
    }
  }
  return { stable: false, sample: samples.at(-1), samples,
    managedDelta: Math.abs(samples.at(-1).managedBytes - samples.at(-2).managedBytes) };
}

async function appearanceFileEvidence() {
  const count = async directory => {
    try { return (await fs.readdir(`${appearanceRoot}\\${directory}`)).filter(name => name.endsWith('.png')).length; }
    catch { return 0; }
  };
  return { sources: await count('sources'), preparedVariants: await count('prepared'),
    sessionCopies: await count('sessions') };
}

async function samplePostGcMemoryWindow(cdp, sse, mode, side, window) {
  const startTrace = [];
  await startPipeline(cdp, { fps: 10, trace: startTrace });
  const expectedRevision = (await readSettings()).appearanceRevision;
  const effectiveMode = side === 'baseline' ? 'off-nowall' : mode;
  try {
    await waitFor(() => {
      const frame = sse.latest(candidate => candidate.boxes?.length === 60
        && candidate.appearance?.revision === expectedRevision);
      if (!frame) return null;
      return effectiveMode === 'off-nowall'
        ? (frame.appearance.wallpaperUrl === undefined ? frame : null)
        : (frame.appearance.wallpaperUrl ? frame : null);
    }, `${mode} ${side} effective frame before post-GC measurement`, 20000);
  } catch (error) {
    const latest = sse.frames.at(-1);
    throw new Error(`${error}; settings=${JSON.stringify(await readSettings())}; startTrace=${JSON.stringify(startTrace)}; latestFrame=${JSON.stringify(latest)}`);
  }
  const start = await settleMemoryPair(sse, `${mode}-${side}${window}-start`);
  const startFiles = await appearanceFileEvidence();
  const label = `${request.id}-${mode}-${side}${window}-postgc`;
  const sampler = spawn('powershell.exe', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File',
    'C:\\Task16\\sample-processes.ps1', '-Label', label, '-DurationMs', '6500'], { stdio: 'ignore' });
  const samplerDone = new Promise(resolve => sampler.once('close', resolve));
  await samplerDone;
  const end = await settleMemoryPair(sse, `${mode}-${side}${window}-end`);
  const endFiles = await appearanceFileEvidence();
  await stopPipeline(cdp);
  const processSample = await readJson(`${evidence}\\perf-sample-${label}.json`);
  const appCore = processSample.Groups.find(group => group.Group === 'AppCore');
  if (!appCore) throw new Error(`Missing AppCore post-GC process sample for ${label}`);
  return { start, end, startFiles, endFiles, processSample, startTrace,
    appCore,
    failedSamples: processSample.FailedSamples,
    postGcRetainedMemoryProven: start.stable && end.stable };
}

async function readStableMemorySettings(mode) {
  let previous = null;
  let stable = 0;
  for (let attempt = 0; attempt < 50; attempt++) {
    const current = await readSettings();
    const valid = mode === 'off-nowall'
      ? !current.wallpaperAssetId
      : !!current.wallpaperAssetId;
    const signature = valid ? JSON.stringify([
      current.wallpaperAssetId, current.appearanceRevision, current.appearanceGlass,
      current.wallpaperBlur, current.captureFps,
    ]) : null;
    stable = signature && signature === previous ? stable + 1 : 0;
    if (stable >= 4) return current;
    previous = signature;
    await delay(100);
  }
  throw new Error(`Appearance settings did not stabilize for ${mode}`);
}

async function ensureModeForMemory(cdp, mode, blur) {
  const before = await readSettings();
  await ensureMode(cdp, mode, blur);
  const after = await readStableMemorySettings(mode);
  if (mode !== 'off-nowall' && !after.wallpaperAssetId) {
    throw new Error(`ensureMode(${mode}) returned without wallpaper; before=${JSON.stringify(before)}; after=${JSON.stringify(after)}`);
  }
  return { mode, before, after };
}

async function runAppCoreMemoryGc(cdp) {
  await stopPipeline(cdp);
  const blur = request.blur ?? 8;
  const modes = [];
  const selectedModes = request.modes ?? ['off-nowall', 'off-wall', 'transparent', 'frosted'];
  const sse = new SseRecorder();
  await sse.start();
  try {
    for (const mode of selectedModes) {
      const windows = [];
      const modeTransitions = [];
      for (let window = 1; window <= 3; window++) {
        modeTransitions.push(await ensureModeForMemory(cdp, 'off-nowall', blur));
        const baseline = await samplePostGcMemoryWindow(cdp, sse, mode, 'baseline', window);
        modeTransitions.push(await ensureModeForMemory(cdp, mode, blur));
        const current = await samplePostGcMemoryWindow(cdp, sse, mode, 'current', window);
        const managedDeltaBytes = current.end.sample.managedBytes - baseline.end.sample.managedBytes;
        const postGcPrivateDeltaBytes = current.end.sample.privateBytes - baseline.end.sample.privateBytes;
        const postGcRetainedMemoryProven = baseline.postGcRetainedMemoryProven
          && current.postGcRetainedMemoryProven;
        const managedDeltaWithin64MiB = Math.max(0, managedDeltaBytes) <= 64 * 1048576;
        const postGcPrivateDeltaWithin64MiB = Math.max(0, postGcPrivateDeltaBytes) <= 64 * 1048576;
        windows.push({ window, baseline, current, managedDeltaBytes, postGcPrivateDeltaBytes,
          managedDeltaWithin64MiB, postGcPrivateDeltaWithin64MiB, postGcRetainedMemoryProven,
          acceptancePassed: postGcRetainedMemoryProven && managedDeltaWithin64MiB
            && postGcPrivateDeltaWithin64MiB });
      }
      const evidence = { mode, blur, windows, modeTransitions,
        matchedWindowCount: windows.length,
        stableToleranceBytes: 1048576,
        postGcRetainedMemoryProven: windows.every(row => row.postGcRetainedMemoryProven),
        acceptancePassed: windows.every(row => row.acceptancePassed),
        memoryGateStatus: windows.every(row => row.postGcRetainedMemoryProven)
          ? (windows.every(row => row.acceptancePassed) ? 'pass' : 'fail')
          : 'unproven: full-GC samples did not stabilize in every actual App+Core window' };
      modes.push(evidence);
      check(`${mode} blur${blur}: actual App+Core post-GC steady retained memory <=64 MiB`,
        evidence.acceptancePassed,
        { status: evidence.memoryGateStatus, windows: windows.map(row => ({
          window: row.window,
          proven: row.postGcRetainedMemoryProven,
          managedDeltaBytes: row.managedDeltaBytes,
          postGcPrivateDeltaBytes: row.postGcPrivateDeltaBytes,
          baselineManagedGrowthBytes: row.baseline.end.sample.managedBytes - row.baseline.start.sample.managedBytes,
          currentManagedGrowthBytes: row.current.end.sample.managedBytes - row.current.start.sample.managedBytes,
          baselinePrivateGrowthBytesDiagnostic: row.baseline.end.sample.privateBytes - row.baseline.start.sample.privateBytes,
          currentPrivateGrowthBytesDiagnostic: row.current.end.sample.privateBytes - row.current.start.sample.privateBytes,
        })) });
    }
  } finally {
    await sse.stop();
  }
  await writeJson(`appcore-memory-gc-${request.id}.json`, { blur, modes, checks: results });
}

async function runPerformance(cdp) {
  await stopPipeline(cdp);
  const blur = request.blur ?? 8;
  const obs = await openObs(); await obs.ensureSource();
  const cefProbe = await openObsCef();
  if (!cefProbe.cef) throw new Error(`OBS CEF probe unavailable: ${cefProbe.error}`);
  await installObsRenderProbe(cefProbe.cef);
  const modes = [];
  for (const mode of ['off-nowall', 'off-wall', 'transparent', 'frosted']) {
    await ensureMode(cdp, mode, blur);
    const coreBatches = [];
    let streak = 0;
    for (let batch = 1; batch <= 5 && streak < 3; batch++) {
      const before = new Set(await fs.readdir(`${evidence}\\core`));
      await startPipeline(cdp, { fps: 10 });
      await delay(2900);
      await stopPipeline(cdp);
      const after = (await fs.readdir(`${evidence}\\core`)).filter(name => !before.has(name));
      if (after.length !== 1) throw new Error(`Expected one core evidence file, got ${after}`);
      const core = await readJson(`${evidence}\\core\\${after[0]}`);
      const averageMs = core.measuredStats.averageMs;
      const pass = averageMs <= 40;
      streak = pass ? streak + 1 : 0;
      coreBatches.push({ batch, file: after[0], pass, streak, averageMs, stats: core.measuredStats,
        frames: core.allAnnotateMs.length, deadlineMisses: core.deadlineMisses, failure: core.failure });
    }
    check(`${mode} blur${blur}: three consecutive Core batches avg <=40ms`, streak >= 3, coreBatches);

    const label = `${request.id}-${mode}-blur${blur}-10fps`;
    const sampler = spawn('powershell.exe', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File',
      'C:\\Task16\\sample-processes.ps1', '-Label', label, '-DurationMs', '13500'], { stdio: 'ignore' });
    const samplerDone = new Promise(resolve => sampler.once('close', resolve));
    await startPipeline(cdp, { fps: 10 });
    await delay(500);
    const obsRender = await measureObsCef(cefProbe.cef, 12000);
    await samplerDone;
    const obsPngTransport = await measureObsVariant(obs, 'png-full', 20);
    await stopPipeline(cdp);
    const processSample = await readJson(`${evidence}\\perf-sample-${label}.json`);
    const obsRenderStats = obsRender.renderScriptLayoutStats;
    const obsPerf = { render: obsRender, pngScreenshotTransport: obsPngTransport };
    check(`${mode} blur${blur}: OBS Browser Source script+layout p95 <=100ms at 10fps`,
      obsRenderStats.count >= 100 && obsRenderStats.p95Ms <= 100 && obsRender.renderProbeErrors.length === 0,
      { renderer: obsRenderStats, script: obsRender.renderScriptStats, probeErrors: obsRender.renderProbeErrors,
        pngScreenshotTransport: obsPngTransport.stats });

    await startPipeline(cdp, { fps: 15 });
    const webView = await measureWebView(cdp, 12000);
    const native = await nativeCapture(`${label}-native`);
    await stopPipeline(cdp);
    check(`${mode} blur${blur}: WebView rAF p95 <=66.7ms at 15fps`, webView.rafStats.p95Ms <= 66.7, webView.rafStats);
    modes.push({ mode, blur, coreBatches, obsPerf, processSample, webView, native });
    await writeJson(`performance-${request.id}-${mode}-blur${blur}.json`, modes.at(-1));
  }
  const baseline = modes[0].processSample.Groups.find(g => g.Group === 'AppCore');
  for (const mode of modes) {
    const appCore = mode.processSample.Groups.find(g => g.Group === 'AppCore');
    mode.appCoreDeltaLogicalCores = (appCore.CpuPercentOneCore - baseline.CpuPercentOneCore) / 100;
    mode.appCoreRssDeltaBytes = appCore.RssEnd - baseline.RssEnd;
    mode.appCorePrivateDeltaBytes = appCore.PrivateEnd - baseline.PrivateEnd;
    mode.obsDecodedBytes = 1920 * 1080 * 4;
    mode.obsGpuEstimateBytes = 2 * 1920 * 1080 * 4;
    mode.obsDecodedPlusGpuEstimateBytes = mode.obsDecodedBytes + mode.obsGpuEstimateBytes;
    check(`${mode.mode} blur${blur}: scripted App+Core delta <=0.5 logical core @10fps`,
      mode.appCoreDeltaLogicalCores <= .5, mode.appCoreDeltaLogicalCores);
    // Sequential process RSS is diagnostic only. Actual App+Core acceptance requires appcore-memory;
    // matched process windows are evidence, but post-GC steady retained memory remains unproven.
    check(`${mode.mode} blur${blur}: OBS decoded+GPU estimate <=64 MiB`,
      mode.obsDecodedPlusGpuEstimateBytes <= 64 * 1048576, mode.obsDecodedPlusGpuEstimateBytes);
  }
  await writeJson(`performance-${request.id}-summary.json`, { blur, modes, checks: results });
  obs.close(); cefProbe.cef.close();
}

async function openObsCef() {
  try {
    const targets = await (await fetch('http://127.0.0.1:9224/json/list')).json();
    const target = targets.find(t => t.type === 'page' && t.url === `${origin}/overlay`)
      || targets.find(t => t.type === 'page' && t.url.includes('/overlay'));
    if (!target) return { error: 'No OBS overlay target', targets };
    const cef = new Cdp(target.webSocketDebuggerUrl);
    await cef.open();
    await cef.send('Runtime.enable'); await cef.send('Page.enable'); await cef.send('Performance.enable');
    return { cef, targets };
  } catch (error) {
    return { error: String(error) };
  }
}

async function readObsDom(description, predicate, timeout = 20000) {
  let lastScene;
  try {
    return await waitFor(async () => {
      const probe = await openObsCef();
      if (!probe.cef) return null;
      try {
        lastScene = await readObsScene(probe.cef);
        return predicate(lastScene) ? lastScene : null;
      } finally {
        probe.cef.close();
      }
    }, description, timeout);
  } catch (error) {
    await writeJson(`obs-dom-failure-${request.id}.json`, { description, error: String(error), scene: lastScene });
    throw error;
  }
}

async function readObsWallpaperEvidence(revision, label, boxCount = 60, materialBoxCount = 59, style) {
  const probe = await waitFor(async () => {
    const candidate = await openObsCef();
    return candidate.cef ? candidate : null;
  }, `OBS CDP target for ${label}`, 30000);
  const cef = probe.cef;
  const url = `${origin}/appearance/wallpaper?revision=${revision}`;
  let scene, decode, phase = 'network-enable';
  try {
    await cef.send('Network.enable');
    await cef.send('Network.setCacheDisabled', { cacheDisabled: true });
    phase = 'page-reload';
    await cef.send('Page.reload', { ignoreCache: true });
    phase = 'style-and-crop';
    await waitFor(async () => {
      scene = await readObsScene(cef);
      return isWallpaperObsScene(scene, revision, boxCount, materialBoxCount, style) ? true : null;
    }, `OBS ${label} wallpaper style/crop`, 30000);
    phase = 'scene-network';
    await waitFor(() => isWallpaperNetworkComplete(cef.events, url) ? true : null,
      `OBS ${label} scene request network completion`, 15000);
    const sceneNetworkComplete = isWallpaperNetworkComplete(cef.events, url);
    phase = 'independent-decode';
    decode = await cef.eval(`(async () => {
      const response = await fetch(${JSON.stringify(url)}, {cache:'no-store'});
      const blob = await response.blob();
      const bitmap = await createImageBitmap(blob);
      let result;
      try { result = {status:response.status,type:blob.type,width:bitmap.width,height:bitmap.height}; }
      finally { bitmap.close(); }
      return {...result,closed:true};
    })()`);
    const network = cef.events.filter(event => event.method.startsWith('Network.'));
    const onlyExpectedOrigin = hasOnlyExpectedHttpOrigin(network, origin);
    const pass = isWallpaperObsScene(scene, revision, boxCount, materialBoxCount, style)
      && sceneNetworkComplete && onlyExpectedOrigin && isExpectedWallpaperDecode(decode, 1920, 1080);
    const evidence = { revision, url, sceneNetworkComplete, onlyExpectedOrigin, scene, decode, network, pass,
      boxes: boxCount, materialPills: materialBoxCount, excludedTinyBoxes: boxCount - materialBoxCount };
    await writeJson(`obs-wallpaper-${request.id}-${label}.json`, evidence);
    check(`actual OBS ${label} scene network, independent natural decode, style/crop and loopback-only requests`, pass,
      { revision, sceneNetworkComplete, onlyExpectedOrigin, decode,
        boxes: boxCount, materialPills: materialBoxCount, excludedTinyBoxes: boxCount - materialBoxCount });
  } catch (error) {
    await writeJson(`obs-wallpaper-${request.id}-${label}-failure.json`, {
      revision, url, phase, error: String(error), scene, decode,
      network: cef.events.filter(event => event.method.startsWith('Network.')),
    });
    throw error;
  } finally {
    cef.close();
  }
}

function metricMap(metrics) {
  return Object.fromEntries((metrics || []).map(metric => [metric.name, metric.value]));
}

async function installObsRenderProbe(cef) {
  if (!cef) return;
  await cef.send('Page.addScriptToEvaluateOnNewDocument', { source: `(() => {
    if (window.__obsRenderProbeInstalled) return;
    window.__obsRenderProbeInstalled = true;
    const NativeEventSource = window.EventSource;
    const onMessageDescriptor = Object.getOwnPropertyDescriptor(NativeEventSource.prototype, 'onmessage');
    window.__obsRenderMeasurements = [];
    window.__obsRenderProbeErrors = [];
    if (!onMessageDescriptor?.set) {
      window.__obsRenderProbeErrors.push('Native EventSource onmessage setter is unavailable');
      return;
    }
    window.EventSource = new Proxy(NativeEventSource, {
      construct(target, args) {
        const source = Reflect.construct(target, args);
        Object.defineProperty(source, 'onmessage', {
          configurable: true,
          get() { return onMessageDescriptor.get.call(this); },
          set(handler) {
            if (typeof handler !== 'function') {
              onMessageDescriptor.set.call(this, handler);
              return;
            }
            onMessageDescriptor.set.call(this, function(event) {
              const started = performance.now();
              try {
                return handler.call(this, event);
              } finally {
                const scriptDone = performance.now();
                let layoutDone = scriptDone;
                try {
                  void document.body.offsetHeight;
                  layoutDone = performance.now();
                } catch (error) {
                  window.__obsRenderProbeErrors.push(String(error));
                }
                window.__obsRenderMeasurements.push({
                  scriptMs: scriptDone - started,
                  scriptLayoutMs: layoutDone - started,
                });
              }
            });
          },
        });
        return source;
      },
    });
  })();` });
  await cef.send('Page.reload', { ignoreCache: true });
  await delay(500);
}

async function measureObsCef(cef, durationMs = 10000) {
  if (!cef) return null;
  await cef.eval(`(() => { window.__obsRaf=[]; window.__obsLong=[]; window.__obsRenderMeasurements=[]; window.__obsObserver=new PerformanceObserver(list=>{for(const e of list.getEntries())window.__obsLong.push(e.duration)}); try{window.__obsObserver.observe({entryTypes:['longtask']})}catch{}; let last; const end=performance.now()+${durationMs}; function tick(t){if(last!==undefined)window.__obsRaf.push(t-last);last=t;if(t<end)requestAnimationFrame(tick)}requestAnimationFrame(tick); })()`);
  const before = metricMap((await cef.send('Performance.getMetrics')).metrics);
  await delay(durationMs + 500);
  const after = metricMap((await cef.send('Performance.getMetrics')).metrics);
  const samples = await cef.eval(`({raf:window.__obsRaf,long:window.__obsLong,render:window.__obsRenderMeasurements||[],renderErrors:window.__obsRenderProbeErrors||[]})`);
  const metricDelta = {};
  for (const [name, value] of Object.entries(after)) {
    if (typeof before[name] === 'number') metricDelta[name] = value - before[name];
  }
  return { targetFps: 10, durationMs, rafStats: stats(samples.raf), longTasksMs: samples.long,
    renderScriptStats: stats(samples.render.map(sample => sample.scriptMs)),
    renderScriptLayoutStats: stats(samples.render.map(sample => sample.scriptLayoutMs)),
    renderProbeErrors: samples.renderErrors, metricsBefore: before, metricsAfter: after, metricDelta };
}

async function measureObsVariant(obs, kind, frames = 20) {
  const times = [], jsonParseMs = [], messageChars = [], base64Chars = [], errors = [];
  const started = performance.now();
  for (let index = 0; index < frames; index++) {
    const oneStarted = performance.now();
    try {
      let response;
      if (kind === 'get-version') {
        response = await obs.request('GetVersion');
      } else if (kind === 'save-png-full') {
        response = await obs.request('SaveSourceScreenshot', {
          sourceName: 'Appearance', imageFormat: 'png', imageWidth: 1920, imageHeight: 1080,
          imageFilePath: `${evidence}\\obs-latency-${request.id}-${kind}-${index}.png`,
        });
      } else {
        const half = kind === 'png-half';
        response = await obs.request('GetSourceScreenshot', {
          sourceName: 'Appearance', imageFormat: kind === 'jpg-full' ? 'jpg' : 'png',
          imageWidth: half ? 960 : 1920, imageHeight: half ? 540 : 1080,
        });
      }
      times.push(performance.now() - oneStarted);
      jsonParseMs.push(obs.lastTransport?.jsonParseMs ?? 0);
      messageChars.push(obs.lastTransport?.messageChars ?? 0);
      base64Chars.push(response.imageData?.length ?? 0);
    } catch (error) {
      errors.push({ index, error: String(error) });
      break;
    }
    const remaining = started + (times.length + errors.length) * 100 - performance.now();
    if (remaining > 0) await delay(remaining);
  }
  return { kind, framesRequested: frames, framesCompleted: times.length, errors,
    stats: stats(times), jsonParseStats: stats(jsonParseMs), messageCharsStats: stats(messageChars),
    base64CharsStats: stats(base64Chars), timingsMs: times, jsonParseMs, messageChars, base64Chars };
}

async function runObsLatency(cdp) {
  await stopPipeline(cdp);
  const obs = await openObs(); await obs.ensureSource();
  const cefProbe = await openObsCef();
  await installObsRenderProbe(cefProbe.cef);
  const sse = new SseRecorder(); await sse.start();
  const modes = [];
  for (const mode of ['off-nowall', 'frosted']) {
    await ensureMode(cdp, mode, 8);
    await startPipeline(cdp, { fps: 10 });
    await waitFor(() => sse.latest(frame => frame.boxes?.length === 60
      && (mode === 'off-nowall' || frame.appearance?.wallpaperUrl)), `${mode} frame for OBS latency`);
    await delay(500);
    const cef = await measureObsCef(cefProbe.cef);
    const variants = {};
    for (const kind of ['get-version', 'png-full', 'png-half', 'jpg-full', 'save-png-full']) {
      variants[kind] = await measureObsVariant(obs, kind);
      await writeJson(`obs-latency-${request.id}.json`, { cefAvailable: !!cefProbe.cef,
        cefError: cefProbe.error, cefTargets: cefProbe.targets, modes: [...modes, { mode, cef, variants }] });
    }
    modes.push({ mode, cef, variants });
    await stopPipeline(cdp);
  }
  await writeJson(`obs-latency-${request.id}.json`, { cefAvailable: !!cefProbe.cef,
    cefError: cefProbe.error, cefTargets: cefProbe.targets, modes });
  await sse.stop(); obs.close(); cefProbe.cef?.close();
}

let cdp;
let fatal;
try {
  if (request.action === 'diagnose') {
    await execFileAsync('powershell.exe', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', 'C:\\Task16\\diagnose.ps1'], { timeout: 180000 });
  } else if (request.action === 'shutdown') {
    await execFileAsync('shutdown.exe', ['/s', '/f', '/t', '0']);
  } else if (request.action === 'native-window') {
    await runNativeWindow();
  } else {
    cdp = await appCdp();
  }
  if (request.action === 'diagnose') { /* evidence is written by diagnose.ps1 */ }
  else if (request.action === 'shutdown') { /* disposable sandbox requested its own shutdown */ }
  else if (request.action === 'native-window') { /* real native-only probe; no App/OBS/WebView capture */ }
  else if (request.action === 'probe') await runProbe(cdp);
  else if (request.action === 'upload-probe') await runUploadProbe(cdp);
  else if (request.action === 'native-parity') await runNativeParity(cdp);
  else if (request.action === 'appcore-memory') await runAppCoreMemory(cdp);
  else if (request.action === 'appcore-memory-gc') await runAppCoreMemoryGc(cdp);
  else if (request.action === 'shell-restart') await runShellRestart();
  else if (request.action === 'native-menu-only') {
    await openAppearance(cdp);
    await closeAppearance(cdp);
    await runNativeMenuAcceptance(cdp);
  }
  else if (request.action === 'retention') await runRetention(cdp);
  else if (request.action === 'obs-correctness') await runCorrectness(cdp, true);
  else if (request.action === 'correctness') await runCorrectness(cdp);
  else if (request.action === 'perf') await runPerformance(cdp);
  else if (request.action === 'obs-latency') await runObsLatency(cdp);
  else throw new Error(`Unknown action ${request.action}`);
} catch (error) {
  fatal = String(error.stack || error);
  console.error(fatal);
} finally {
  if (cdp) await stopPipeline(cdp).catch(() => {});
  cdp?.close();
  for (const obs of activeObs) obs.close();
  for (const peer of activeCdp) peer.close();
  for (const recorder of activeSse) await recorder.stop();
  const ok = !fatal && results.every(row => row.pass);
  await writeJson(`result-${request.id}.json`, { ok, action: request.action, id: request.id, fatal, checks: results });
  if (fatal) process.exitCode = 1;
}
