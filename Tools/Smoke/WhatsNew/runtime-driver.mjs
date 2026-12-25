import { execFile, spawn } from 'node:child_process';
import { existsSync } from 'node:fs';
import fs from 'node:fs/promises';
import path from 'node:path';
import { promisify } from 'node:util';

const execFileAsync = promisify(execFile);
const evidence = process.env.RETRAN_SMOKE_EVIDENCE ?? 'C:\\Evidence';
const appDirectory = process.env.RETRAN_SMOKE_APP ?? 'C:\\ReTranApp';
const profileRoot = process.env.RETRAN_SMOKE_PROFILE ?? 'C:\\Users\\WDAGUtilityAccount\\AppData\\Local\\ReTran';
const webViewRoot = process.env.RETRAN_SMOKE_WEBVIEW_ROOT ?? 'C:\\Users\\WDAGUtilityAccount\\AppData\\Local\\ReTranTask20';
const settingsPath = path.join(profileRoot, 'settings.json');
const appPath = path.join(appDirectory, 'ReTran.App.exe');
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
const json = value => JSON.stringify(value, null, 2);
const writeJson = async (file, value) => {
  await fs.mkdir(path.dirname(file), { recursive: true });
  const temporary = `${file}.tmp`;
  await fs.writeFile(temporary, json(value));
  let lastError;
  for (let attempt = 0; attempt < 40; attempt++) {
    try {
      await fs.rename(temporary, file);
      return;
    } catch (error) {
      if (!['EPERM', 'EBUSY', 'EACCES'].includes(error?.code)) throw error;
      lastError = error;
      await delay(25);
    }
  }
  throw lastError;
};
const readJson = async file => JSON.parse((await fs.readFile(file, 'utf8')).replace(/^\uFEFF/, ''));
const results = [];
let commandSequence = 0;

async function waitFor(fn, description, timeoutMs = 20000) {
  const deadline = Date.now() + timeoutMs;
  let last;
  while (Date.now() < deadline) {
    try {
      const value = await fn();
      if (value) return value;
    } catch (error) {
      last = String(error);
    }
    await delay(100);
  }
  throw new Error(`Timeout ${description}; last=${JSON.stringify(last)}`);
}

class Cdp {
  constructor(url) {
    this.ws = new WebSocket(url);
    this.next = 1;
    this.pending = new Map();
    this.events = [];
  }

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
        this.pending.delete(message.id);
        clearTimeout(pending.timer);
        if (message.error) pending.reject(new Error(`${pending.method}: ${JSON.stringify(message.error)}`));
        else pending.resolve(message.result);
      } else {
        this.events.push(message);
      }
    });
  }

  send(method, params = {}, timeout = 30000) {
    const id = this.next++;
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.pending.delete(id);
        reject(new Error(`CDP timeout ${method}`));
      }, timeout);
      this.pending.set(id, { resolve, reject, method, timer });
      this.ws.send(JSON.stringify({ id, method, params }));
    });
  }

  async eval(expression, timeout = 30000) {
    const result = await this.send('Runtime.evaluate', {
      expression,
      returnByValue: true,
      awaitPromise: true,
      userGesture: true,
    }, timeout);
    if (result.exceptionDetails) throw new Error(JSON.stringify(result.exceptionDetails));
    return result.result?.value;
  }

  close() {
    for (const pending of this.pending.values()) {
      clearTimeout(pending.timer);
      pending.reject(new Error('CDP closed'));
    }
    this.pending.clear();
    try { this.ws.close(); } catch { }
  }
}

const selector = value => `document.querySelector(${JSON.stringify(value)})`;
const byText = (query, labels) => `[...document.querySelectorAll(${JSON.stringify(query)})].find(e => ${JSON.stringify(labels)}.includes(e.innerText.trim()))`;
const settingsTrigger = `[...document.querySelectorAll('.rt-top-right button')].find(e => ['Settings','Cài đặt'].includes(e.innerText.trim()))`;
const whatsNewLater = `${selector('.rt-whats-new')} && ${selector('[data-whats-new-action="later"]')}`;

async function rectFor(cdp, expression) {
  const value = await cdp.eval(`(() => { const e=${expression}; if(!e)return null; e.scrollIntoView({block:'center',inline:'center'}); const r=e.getBoundingClientRect(); return {x:r.x,y:r.y,w:r.width,h:r.height,disabled:!!e.disabled}; })()`);
  if (!value || value.w <= 0 || value.h <= 0 || value.disabled)
    throw new Error(`No enabled hit rect: ${expression}; ${JSON.stringify(value)}`);
  return value;
}

async function click(cdp, expression) {
  const rect = await rectFor(cdp, expression);
  const x = rect.x + rect.w / 2;
  const y = rect.y + rect.h / 2;
  await cdp.send('Input.dispatchMouseEvent', { type: 'mouseMoved', x, y });
  await cdp.send('Input.dispatchMouseEvent', { type: 'mousePressed', x, y, button: 'left', clickCount: 1 });
  await cdp.send('Input.dispatchMouseEvent', { type: 'mouseReleased', x, y, button: 'left', clickCount: 1 });
  await delay(100);
}

async function dom(cdp) {
  return cdp.eval(`(() => {
    const describe = e => e ? ({tag:e.tagName,id:e.id||null,action:e.getAttribute('data-whats-new-action'),runtimeFocus:e.getAttribute('data-runtime-focus'),class:e.className||null,text:(e.innerText||'').trim().slice(0,120)}) : null;
    const activeTab = document.querySelector('.rt-settings-tab[aria-selected="true"]');
    return {
      whatsNew: !!document.querySelector('.rt-whats-new'),
      whatsNewText: document.querySelector('.rt-whats-new')?.innerText || null,
      featureCount: document.querySelectorAll('.rt-whats-new-feature').length,
      heroUrl: document.querySelector('.rt-whats-new-hero')?.src || null,
      settings: !!document.querySelector('.rt-settings-modal'),
      settingsSection: activeTab?.id || null,
      setup: !!document.querySelector('.rt-setup-modal'),
      update: [...document.querySelectorAll('[role="dialog"]')].some(e => e.querySelector('.bg-info')),
      llm: !!document.querySelector('.rt-llm-startup'),
      profiles: document.querySelector('#profiles-sheet')?.classList.contains('open') === true,
      dialogs: [...document.querySelectorAll('[role="dialog"]')].map(e => ({class:e.className,label:e.getAttribute('aria-label'),labelledby:e.getAttribute('aria-labelledby'),text:(e.innerText||'').trim().slice(0,240)})),
      toasts: [...document.querySelectorAll('.rt-toast')].map(e => ({class:e.className,text:e.innerText.trim()})),
      active: describe(document.activeElement),
      blazorError: (() => { const e=document.querySelector('#blazor-error-ui'); if(!e)return false; const s=getComputedStyle(e); return s.display!=='none' && s.visibility!=='hidden'; })(),
      blazorErrorText: document.querySelector('#blazor-error-ui')?.innerText || null,
      bodyText: document.body.innerText.slice(0,1200),
    };
  })()`);
}

async function cleanupWebViewProcesses(webViewProfile) {
  const literal = webViewProfile.replace(/'/g, "''");
  const script = `$target='${literal}'; $items=Get-CimInstance Win32_Process -Filter "Name='msedgewebview2.exe'"; $killed=@(); foreach($item in $items){ if($item.CommandLine -and $item.CommandLine.IndexOf($target,[System.StringComparison]::OrdinalIgnoreCase) -ge 0){ $killed += $item.ProcessId; Stop-Process -Id $item.ProcessId -Force -ErrorAction SilentlyContinue } }; Start-Sleep -Milliseconds 200; $remaining=@(Get-CimInstance Win32_Process -Filter "Name='msedgewebview2.exe'" | Where-Object { $_.CommandLine -and $_.CommandLine.IndexOf($target,[System.StringComparison]::OrdinalIgnoreCase) -ge 0 } | Select-Object -ExpandProperty ProcessId); @{killed=$killed;remaining=$remaining} | ConvertTo-Json -Compress`;
  const encoded = Buffer.from(script, 'utf16le').toString('base64');
  try {
    const { stdout } = await execFileAsync('powershell.exe', ['-NoLogo', '-NoProfile', '-EncodedCommand', encoded]);
    return JSON.parse(stdout.trim() || '{"killed":[],"remaining":[]}');
  } catch (error) {
    return { killed: [], remaining: null, error: String(error) };
  }
}

async function startSession(name, initialControl, initialSettings = {}) {
  const directory = path.join(evidence, 'scenarios', name);
  await fs.rm(directory, { recursive: true, force: true });
  await fs.mkdir(directory, { recursive: true });
  await fs.rm(profileRoot, { recursive: true, force: true });
  await fs.mkdir(profileRoot, { recursive: true });
  const settings = {
    provider: 'google', src: 'auto', dst: 'vi', apiKey: null,
    overlayOnGame: false, floatingMenuOn: false, floatingMenuCollapsed: true,
    llmMode: 'api', llmBaseUrl: '', llmApiModel: 'fixture', llmActiveModel: '',
    appearanceGlass: 'off', appearanceGlassStrength: 60, wallpaperAssetId: null,
    wallpaperFit: 'fill', wallpaperOpacity: 25, wallpaperBlur: 8, wallpaperFade: true,
    appearanceRevision: 0,
    ...initialSettings,
  };
  if (settings.lastSeenWhatsNewVersion == null) delete settings.lastSeenWhatsNewVersion;
  await writeJson(settingsPath, settings);

  const controlPath = path.join(directory, 'control.json');
  await writeJson(controlPath, { currentVersion: '0.4.0.0', setup: 'complete', ...initialControl });
  const webViewProfile = path.join(webViewRoot, `WebView2-${name}`);
  await fs.rm(webViewProfile, { recursive: true, force: true });
  const stdout = await fs.open(path.join(directory, 'app-stdout.log'), 'w');
  const stderr = await fs.open(path.join(directory, 'app-stderr.log'), 'w');
  const child = spawn(appPath, [], {
    cwd: appDirectory,
    env: {
      ...process.env,
      RETRAN_WHATSNEW_SMOKE_CONTROL: controlPath,
      RETRAN_CORE_EXE: path.join(directory, 'missing-core.exe'),
      WEBVIEW2_USER_DATA_FOLDER: webViewProfile,
      WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS: '--remote-debugging-port=9223 --disable-background-networking --no-first-run',
    },
    stdio: ['ignore', stdout.fd, stderr.fd],
  });
  const session = {
    name, directory, controlPath, child, cdp: null, checks: [], cleaned: false,
    async control(action, fields = {}) {
      const id = `${name}-${++commandSequence}`;
      await writeJson(controlPath, { id, action, ...fields });
      const responsePath = path.join(directory, `response-${id}.json`);
      const response = await waitFor(async () => existsSync(responsePath) ? readJson(responsePath) : null, `control ${id}`, 15000);
      if (!response.ok) throw new Error(`Control ${id} failed: ${response.error}`);
      return response.state;
    },
    async settings() { return readJson(settingsPath); },
    async cleanup() {
      if (session.cleaned) return;
      session.cleaned = true;
      session.cdp?.close();
      await stdout.close();
      await stderr.close();
      let taskkill = null;
      if (child.pid && child.exitCode == null) {
        try {
          taskkill = await execFileAsync('taskkill.exe', ['/PID', String(child.pid), '/T', '/F']);
        } catch (error) {
          taskkill = String(error);
        }
      }
      if (child.exitCode == null) {
        await Promise.race([
          new Promise(resolve => child.once('close', resolve)),
          delay(10000),
        ]);
      }
      const webViewProcesses = await cleanupWebViewProcesses(webViewProfile);
      let cdpPortClosed = false;
      for (let attempt = 0; attempt < 100; attempt++) {
        try {
          await fetch('http://127.0.0.1:9223/json/list', { signal: AbortSignal.timeout(100) });
          await delay(100);
        } catch {
          cdpPortClosed = true;
          break;
        }
      }
      if (existsSync(settingsPath)) await fs.copyFile(settingsPath, path.join(directory, 'settings-final.json'));
      const logs = path.join(profileRoot, 'logs');
      if (existsSync(logs)) await fs.cp(logs, path.join(directory, 'logs'), { recursive: true });
      await fs.rm(webViewProfile, { recursive: true, force: true });
      session.cleanupEvidence = {
        appPid: child.pid,
        appExitCode: child.exitCode,
        taskkill,
        webViewProcesses,
        cdpPortClosed,
        webViewProfileRemoved: !existsSync(webViewProfile),
      };
    },
  };

  try {
    const target = await waitFor(async () => {
      if (child.exitCode != null) throw new Error(`App exited early with ${child.exitCode}`);
      const targets = await (await fetch('http://127.0.0.1:9223/json/list')).json();
      return targets.find(item => item.type === 'page' && item.url.startsWith('https://0.0.0.0'))
        || targets.find(item => item.type === 'page' && item.url !== 'about:blank');
    }, `${name} WebView CDP target`, 45000);
    const cdp = new Cdp(target.webSocketDebuggerUrl);
    session.cdp = cdp;
    await cdp.open();
    await cdp.send('Runtime.enable');
    await cdp.send('Page.enable');
    await cdp.send('DOM.enable');
    await cdp.send('Network.enable');
    await cdp.send('Network.setCacheDisabled', { cacheDisabled: true });
    await waitFor(() => cdp.eval(`!!document.querySelector('.rt-app')`), `${name} initial production shell`, 60000);
    await cdp.send('Page.reload', { ignoreCache: true });
    await waitFor(() => cdp.eval(`!!document.querySelector('.rt-app')`), `${name} production shell after network instrumentation`, 60000);
    await cdp.eval(`(() => { const e=${settingsTrigger}; if(e)e.setAttribute('data-runtime-focus','settings-trigger'); return !!e; })()`);
    return session;
  } catch (error) {
    if (session.cdp) {
      try { await writeJson(path.join(directory, 'startup-dom.json'), await dom(session.cdp)); } catch { }
      try { await writeJson(path.join(directory, 'startup-cdp-events.json'), session.cdp.events); } catch { }
    }
    await session.cleanup();
    throw error;
  }
}

function check(session, name, condition, details = null) {
  if (!condition) throw new Error(`${name}: ${JSON.stringify(details)}`);
  session.checks.push({ name, passed: true, details });
  console.log(`[${session.name}] PASS ${name}`);
}

async function expectWhatsNew(session, version = '0.4.0.0') {
  await waitFor(async () => (await dom(session.cdp)).whatsNew, `${session.name} What's New visible`);
  await waitFor(async () => (await dom(session.cdp)).active?.action === 'later', `${session.name} What's New focus`);
  const state = await dom(session.cdp);
  check(session, 'non-empty exact-version dialog', state.featureCount === 3
    && state.whatsNewText.includes(version)
    && state.heroUrl?.endsWith('_content/ReTran.UI/whats-new/settings-appearance.svg'), state);
  const hero = await waitFor(() => session.cdp.events.find(event => event.method === 'Network.responseReceived'
    && event.params.response.url.includes('settings-appearance.svg')), `${session.name} local SVG response`);
  check(session, 'local SVG URL/status/MIME', hero.params.response.status === 200
    && hero.params.response.mimeType.startsWith('image/svg+xml'), {
    url: hero.params.response.url,
    status: hero.params.response.status,
    mime: hero.params.response.mimeType,
  });
}

async function expectNoWhatsNew(session, description = 'no auto dialog') {
  await waitFor(async () => !(await dom(session.cdp)).whatsNew, `${session.name} ${description}`);
  const state = await dom(session.cdp);
  check(session, description, !state.whatsNew && !state.dialogs.some(dialog => dialog.class.includes('rt-whats-new')), state.dialogs);
}

async function openSettings(session, section = 'system') {
  if (!(await dom(session.cdp)).settings) {
    try {
      if ((await dom(session.cdp)).whatsNew) {
        const origin = await session.cdp.eval('location.origin');
        await session.cdp.send('Page.navigate', { url: `${origin}/?settings=${section}` });
      }
      await waitFor(async () => {
        if ((await dom(session.cdp)).settings) return true;
        await click(session.cdp, settingsTrigger);
        await delay(250);
        return null;
      }, `${session.name} Settings open`);
    } catch (error) {
      const diagnostic = await session.cdp.eval(`(() => {
        const trigger=${settingsTrigger};
        const r=trigger?.getBoundingClientRect();
        const hit=r?document.elementFromPoint(r.x+r.width/2,r.y+r.height/2):null;
        return {topbarInert:document.querySelector('.rt-topbar')?.hasAttribute('inert'),
          trigger:trigger?{disabled:trigger.disabled,rect:r?{x:r.x,y:r.y,width:r.width,height:r.height}:null}:null,
          hit:hit?{tag:hit.tagName,class:hit.className,text:hit.innerText}:null};
      })()`);
      await writeJson(path.join(session.directory, 'settings-open-failure.json'), {
        error: String(error), diagnostic, dom: await dom(session.cdp),
        control: await session.control('snapshot'),
      });
      throw error;
    }
  }
  await click(session.cdp, selector(`#settings-tab-${section}`));
  await waitFor(async () => (await dom(session.cdp)).settingsSection === `settings-tab-${section}`, `${session.name} Settings ${section}`);
  const state = await dom(session.cdp);
  check(session, `Settings ${section} focus/ownership`, state.active?.id === `settings-tab-${section}`, state.active);
}

async function closeSettings(session, expectAuto = false) {
  await click(session.cdp, selector('.rt-settings-modal-head button'));
  await waitFor(async () => !(await dom(session.cdp)).settings, `${session.name} Settings close`);
  if (expectAuto) await expectWhatsNew(session);
  else await expectNoWhatsNew(session, 'Settings closed without seen reopen');
}

async function freshComplete(session) {
  await waitFor(async () => (await dom(session.cdp)).setup, 'fresh Setup active');
  await expectNoWhatsNew(session, 'fresh active Setup suppresses auto');
  await session.control('set', { setup: 'complete' });
  await expectWhatsNew(session);
  check(session, 'render does not mark seen', (await session.settings()).lastSeenWhatsNewVersion == null);
  await click(session.cdp, selector('[data-whats-new-action="later"]'));
  await expectNoWhatsNew(session, 'Later closes auto');
  check(session, 'Later persists current full version', (await session.settings()).lastSeenWhatsNewVersion === '0.4.0.0');
  await session.control('pulse');
  await delay(400);
  await expectNoWhatsNew(session, 'already-seen version does not auto-show twice');
}

async function freshSkip(session) {
  await waitFor(async () => (await dom(session.cdp)).setup, 'fresh failed Setup');
  await expectNoWhatsNew(session, 'fresh Setup awaiting skip suppresses auto');
  await click(session.cdp, byText('.rt-setup-modal button', ['Skip', 'Bỏ qua']));
  await click(session.cdp, byText('.rt-setup-modal button', ['Skip setup', 'Bỏ qua thiết lập']));
  await expectWhatsNew(session);
  check(session, 'skip-for-session render remains unseen', (await session.settings()).lastSeenWhatsNewVersion == null);
  await click(session.cdp, selector('[data-whats-new-action="later"]'));
  await expectNoWhatsNew(session, 'Later after Setup skip');
  check(session, 'skip then Later persists seen', (await session.settings()).lastSeenWhatsNewVersion === '0.4.0.0');
}

async function upgradeCta(session) {
  await expectWhatsNew(session);
  const state = await dom(session.cdp);
  check(session, 'skipped releases never queue old content', !state.whatsNewText.includes('0.1.0.0'), state.whatsNewText);
  check(session, 'rendering upgrade does not mark seen', (await session.settings()).lastSeenWhatsNewVersion === '0.1.0.0');
  await click(session.cdp, selector('[data-whats-new-action="explore"]'));
  await waitFor(async () => (await dom(session.cdp)).settingsSection === 'settings-tab-appearance', 'CTA Appearance');
  const after = await dom(session.cdp);
  check(session, 'CTA closes dialog and owns Appearance', !after.whatsNew && after.settings, after);
  check(session, 'CTA marks current seen', (await session.settings()).lastSeenWhatsNewVersion === '0.4.0.0');
  await closeSettings(session);
  check(session, 'Settings close restores connected trigger', (await dom(session.cdp)).active?.runtimeFocus === 'settings-trigger', (await dom(session.cdp)).active);
}

async function versionGates(session) {
  await expectNoWhatsNew(session, 'already-seen current version');
  await session.control('pulse');
  await expectNoWhatsNew(session, 'already-seen remains closed after gate event');
  const settings = await session.settings();
  settings.lastSeenWhatsNewVersion = '0.4.0.0';
  await writeJson(settingsPath, settings);
  await session.control('pulse');
  await expectNoWhatsNew(session, 'downgrade current below last-seen with valid local content');
  settings.lastSeenWhatsNewVersion = null;
  await writeJson(settingsPath, settings);
  await session.control('set', { currentVersion: '9.9.9.9' });
  await expectNoWhatsNew(session, 'no exact-version content produces no empty dialog');
  check(session, 'no-content does not write seen', (await session.settings()).lastSeenWhatsNewVersion == null);
  settings.lastSeenWhatsNewVersion = '0.1.0.0';
  await writeJson(settingsPath, settings);
  await session.control('set', { currentVersion: '0.4.0.0' });
  await expectWhatsNew(session);
}

async function suppression(session) {
  await expectNoWhatsNew(session, 'capture suppresses initial auto');
  if ((await dom(session.cdp)).setup) {
    const skipSetup = byText('.rt-setup-modal button', ['Skip', 'Bỏ qua']);
    await waitFor(() => session.cdp.eval(`(() => { const e=${skipSetup}; return !!e && !e.disabled && e.getClientRects().length > 0; })()`), 'suppression Setup skip action');
    await click(session.cdp, skipSetup);
    const confirmSetupSkip = byText('.rt-setup-modal button', ['Skip setup', 'Bỏ qua thiết lập']);
    await waitFor(() => session.cdp.eval(`(() => { const e=${confirmSetupSkip}; return !!e && !e.disabled && e.getClientRects().length > 0; })()`), 'suppression Setup skip confirmation');
    await click(session.cdp, confirmSetupSkip);
    await waitFor(async () => !(await dom(session.cdp)).setup, 'suppression Setup skip releases modal');
  }
  await openSettings(session, 'system');
  await session.control('set', { captureRunning: false });
  await expectNoWhatsNew(session, 'Settings modal suppresses auto after capture clears');
  await closeSettings(session, true);
  check(session, 'Settings close and auto return remain unseen', (await session.settings()).lastSeenWhatsNewVersion == null);

  await session.control('set', { captureRunning: true });
  await expectNoWhatsNew(session, 'capture start closes auto without seen');
  check(session, 'capture close does not mark seen', (await session.settings()).lastSeenWhatsNewVersion == null);
  await session.control('set', { captureRunning: false });
  await expectWhatsNew(session);

  await openSettings(session, 'system');
  check(session, 'Settings open before LLM remains unseen', (await session.settings()).lastSeenWhatsNewVersion == null);
  await session.control('set', { llmStartupVisible: true });
  await expectNoWhatsNew(session, 'LLM startup closes auto');
  const llmState = await dom(session.cdp);
  check(session, 'LLM startup owns its dialog while Settings releases focus', llmState.llm
    && !llmState.settings && !llmState.whatsNew && llmState.active?.class !== 'rt-settings-modal', llmState);
  check(session, 'LLM close remains unseen', (await session.settings()).lastSeenWhatsNewVersion == null);
  await session.control('set', { llmStartupVisible: false });
  await expectWhatsNew(session);

  await openSettings(session, 'system');
  await session.control('updateStart');
  await expectNoWhatsNew(session, 'update start closes auto without seen');
  const updating = await dom(session.cdp);
  check(session, 'real UpdateModal renders progress without Settings/What\'s New focus', updating.update
    && !updating.settings && !updating.whatsNew && updating.active?.action !== 'later', updating);
  check(session, 'update close does not mark seen', (await session.settings()).lastSeenWhatsNewVersion == null);
  await click(session.cdp, byText('[role="dialog"] button', ['Cancel', 'Hủy']));
  await expectWhatsNew(session);
  const updateState = await session.control('snapshot');
  check(session, 'UpdateModal cancel resets real coordinator', updateState.updateInProgress === false, updateState);

  await session.control('set', { captureRunning: true });
  await expectNoWhatsNew(session, 'capture suppresses before Profiles');
  await click(session.cdp, `document.querySelectorAll('.rt-top-right .rt-btn-ghost')[0]`);
  await waitFor(async () => (await dom(session.cdp)).profiles, 'Profiles open');
  await session.control('set', { captureRunning: false });
  await expectNoWhatsNew(session, 'Profiles modal suppresses auto after capture clears');
  await click(session.cdp, selector('.rt-sheet-head button'));
  await expectWhatsNew(session);

  await openSettings(session, 'system');
  await session.control('set', { setup: 'active' });
  await expectNoWhatsNew(session, 'Setup rerun closes auto without seen');
  const setupState = await dom(session.cdp);
  check(session, 'Setup owns modal during rerun while Settings releases focus', setupState.setup
    && !setupState.settings && !setupState.whatsNew && setupState.active?.class !== 'rt-settings-modal', setupState);
  await session.control('set', { setup: 'complete' });
  await expectWhatsNew(session);
  check(session, 'all auto closes remained unseen', (await session.settings()).lastSeenWhatsNewVersion == null);
}

async function manualDuringCapture(session) {
  await expectNoWhatsNew(session, 'seen version does not auto-open during capture');
  await openSettings(session, 'system');
  await click(session.cdp, selector('[data-whats-new-action="manual"]'));
  await expectWhatsNew(session);
  let state = await dom(session.cdp);
  check(session, 'manual opens from System despite capture', !state.settings && state.whatsNew, state);
  check(session, 'manual render does not rewrite seen', (await session.settings()).lastSeenWhatsNewVersion === '0.4.0.0');
  await session.control('set', { captureRunning: false });
  await expectWhatsNew(session);
  await session.control('set', { captureRunning: true });
  await expectWhatsNew(session);
  await click(session.cdp, selector('[data-whats-new-action="later"]'));
  await waitFor(async () => (await dom(session.cdp)).settingsSection === 'settings-tab-system', 'manual Later returns System');
  state = await dom(session.cdp);
  check(session, 'manual close returns System with focus', !state.whatsNew && state.settings
    && state.active?.id === 'settings-tab-system', state);

  await click(session.cdp, selector('[data-whats-new-action="manual"]'));
  await expectWhatsNew(session);
  await click(session.cdp, selector('[data-whats-new-action="explore"]'));
  await waitFor(async () => (await dom(session.cdp)).settingsSection === 'settings-tab-appearance', 'manual CTA Appearance');
  await closeSettings(session);
  check(session, 'manual CTA final close restores topbar focus', (await dom(session.cdp)).active?.runtimeFocus === 'settings-trigger', (await dom(session.cdp)).active);
}

async function markSeenFailure(session) {
  await expectWhatsNew(session);
  const original = await fs.readFile(settingsPath, 'utf8');
  await fs.writeFile(settingsPath, '{"provider":');
  await click(session.cdp, selector('[data-whats-new-action="later"]'));
  await expectNoWhatsNew(session, 'mark-seen persistence failure still closes');
  let state = await dom(session.cdp);
  check(session, 'mark-seen failure shows error toast', state.toasts.some(toast => toast.class.includes('err') && toast.text.length > 0), state.toasts);
  check(session, 'failed persistence remains retryable/unseen', (await fs.readFile(settingsPath, 'utf8')) === '{"provider":');
  await fs.writeFile(settingsPath, original);
  await session.control('pulse');
  await expectWhatsNew(session);
  await click(session.cdp, selector('[data-whats-new-action="later"]'));
  await expectNoWhatsNew(session, 'retry dismisses after settings repair');
  check(session, 'retry persists current full version', (await session.settings()).lastSeenWhatsNewVersion === '0.4.0.0');
  await session.control('pulse');
  await expectNoWhatsNew(session, 'successful retry prevents another auto-show');
}

async function pressEscape(cdp) {
  await cdp.send('Input.dispatchKeyEvent', {
    type: 'keyDown',
    key: 'Escape',
    code: 'Escape',
    windowsVirtualKeyCode: 27,
    nativeVirtualKeyCode: 27,
  });
  await cdp.send('Input.dispatchKeyEvent', {
    type: 'keyUp',
    key: 'Escape',
    code: 'Escape',
    windowsVirtualKeyCode: 27,
    nativeVirtualKeyCode: 27,
  });
  await delay(100);
}

async function toastAbove(session, name, layerExpression, expectedLayerZ) {
  const message = `T012 ${name} ${Date.now()}`;
  await session.control('toast', { message });
  await waitFor(async () => (await dom(session.cdp)).toasts
    .some(toast => toast.class.includes('err') && toast.text === message),
  `${session.name} ${name} error toast`);
  const state = await session.cdp.eval(`(() => {
    const stack = document.querySelector('.rt-toasts');
    const toast = [...document.querySelectorAll('.rt-toast.err')]
      .find(element => element.innerText.trim() === ${JSON.stringify(message)});
    const layer = ${layerExpression};
    if (!stack || !toast || !layer) return null;
    const rect = toast.getBoundingClientRect();
    const hit = document.elementFromPoint(rect.left + rect.width / 2, rect.top + rect.height / 2);
    const stackStyle = getComputedStyle(stack);
    const toastStyle = getComputedStyle(toast);
    const layerStyle = getComputedStyle(layer);
    const active = document.activeElement;
    return {
      layerZ: Number(layerStyle.zIndex),
      stackZ: Number(stackStyle.zIndex),
      hit: hit ? { tag: hit.tagName, class: hit.className, text: (hit.innerText || '').trim().slice(0, 80) } : null,
      hitIsToast: hit === toast || toast.contains(hit),
      stackFont: stackStyle.fontFamily,
      toastFont: toastStyle.fontFamily,
      stackSmoothing: stackStyle.getPropertyValue('-webkit-font-smoothing'),
      toastSmoothing: toastStyle.getPropertyValue('-webkit-font-smoothing'),
      stackPointer: stackStyle.pointerEvents,
      toastPointer: toastStyle.pointerEvents,
      active: active ? {
        tag: active.tagName,
        id: active.id,
        class: active.className,
        runtimeFocus: active.getAttribute?.('data-runtime-focus'),
      } : null,
      activeInToast: !!(active && stack.contains(active)),
    };
  })()`);
  check(session, `${name}: toast remains above layer with app typography and passive stack`,
    state
      && state.stackZ === 100
      && state.layerZ === expectedLayerZ
      && state.stackZ > state.layerZ
      && state.hitIsToast
      && state.stackFont.includes('Be Vietnam Pro')
      && state.toastFont.includes('Be Vietnam Pro')
      && state.stackSmoothing === 'antialiased'
      && state.toastSmoothing === 'antialiased'
      && state.stackPointer === 'none'
      && state.toastPointer === 'auto'
      && !state.activeInToast,
    state);
}

async function toastStack(session) {
  await expectNoWhatsNew(session, 'toast stack starts without auto dialog');

  await openSettings(session, 'system');
  await toastAbove(session, 'Settings', selector('.rt-settings-modal'), 45);
  await pressEscape(session.cdp);
  await waitFor(async () => !(await dom(session.cdp)).settings, `${session.name} Settings Escape`);
  let state = await dom(session.cdp);
  check(session, 'Settings Escape restores trigger focus',
    state.active?.runtimeFocus === 'settings-trigger', state.active);

  await click(session.cdp, `document.querySelectorAll('.rt-top-right .rt-btn-ghost')[0]`);
  await waitFor(async () => (await dom(session.cdp)).profiles, `${session.name} Profiles open`);
  const profilesFocusBeforeToast = await session.cdp.eval(`(() => {
    const active = document.activeElement;
    if (!active) return false;
    active.setAttribute('data-runtime-focus', 'profiles-before-toast');
    return true;
  })()`);
  check(session, 'Profiles has an active element before the toast', profilesFocusBeforeToast);
  await toastAbove(session, 'Profiles', selector('#profiles-sheet'), 50);
  state = await dom(session.cdp);
  check(session, 'Profiles toast does not steal focus',
    state.active?.runtimeFocus === 'profiles-before-toast' && !state.activeInToast, state.active);
  await session.cdp.eval(`document.querySelector('#profiles-sheet')?.focus()`);
  await waitFor(async () => (await dom(session.cdp)).active?.id === 'profiles-sheet',
    `${session.name} Profiles sheet focus for Escape`);
  await pressEscape(session.cdp);
  await waitFor(async () => !(await dom(session.cdp)).profiles, `${session.name} Profiles Escape`);
  state = await dom(session.cdp);
  check(session, 'Profiles Escape closes the sheet without toast focus',
    !state.profiles && !(state.active?.class ?? '').split(' ').includes('rt-toast'), state.active);

  await openSettings(session, 'system');
  await click(session.cdp, selector('[data-whats-new-action="manual"]'));
  await expectWhatsNew(session);
  await toastAbove(session, "What's New", selector('.rt-whats-new-backdrop'), 45);
  await pressEscape(session.cdp);
  await waitFor(async () => !(await dom(session.cdp)).whatsNew, `${session.name} What's New Escape`);
  state = await dom(session.cdp);
  check(session, "What's New Escape leaves focus outside dialog",
    state.active?.class !== 'rt-whats-new', state.active);

  await session.control('set', { llmStartupVisible: true });
  await waitFor(async () => (await dom(session.cdp)).llm, `${session.name} LLM startup`);
  await toastAbove(session, 'LLM', selector('.rt-llm-startup-backdrop'), 65);
  await session.control('set', { llmStartupVisible: false });

  await session.control('set', { setup: 'active' });
  await waitFor(async () => (await dom(session.cdp)).setup, `${session.name} Setup`);
  await toastAbove(session, 'Setup', `document.querySelector('.rt-setup-modal')?.parentElement`, 60);
  await session.control('set', { setup: 'complete' });

  await session.control('updateStart');
  await waitFor(async () => (await dom(session.cdp)).update, `${session.name} Update`);
  await toastAbove(session, 'Update', selector('.z-50'), 50);
  await click(session.cdp, byText('[role="dialog"] button', ['Cancel', 'Hủy']));
  await waitFor(async () => !(await dom(session.cdp)).update, `${session.name} Update cancel`);
}

const scenarios = [
  ['fresh-complete', freshComplete, { setup: 'active' }, {}],
  ['fresh-skip', freshSkip, { setup: 'failed' }, {}],
  ['upgrade-cta', upgradeCta, {}, { lastSeenWhatsNewVersion: '0.1.0.0' }],
  ['version-gates', versionGates, {}, { lastSeenWhatsNewVersion: '0.4.0.0' }],
  ['suppression', suppression, { captureRunning: true }, {}],
  ['manual-capture', manualDuringCapture, { captureRunning: true }, { lastSeenWhatsNewVersion: '0.4.0.0' }],
  ['mark-seen-retry', markSeenFailure, {}, {}],
  ['toast-stack', toastStack, {}, { lastSeenWhatsNewVersion: '0.4.0.0' }],
];

const scenarioFilter = existsSync(path.join(evidence, 'scenario-filter.txt'))
  ? (await fs.readFile(path.join(evidence, 'scenario-filter.txt'), 'utf8')).split(',').map(value => value.trim()).filter(Boolean)
  : [];

for (const [name, body, initialControl, initialSettings] of scenarios) {
  if (scenarioFilter.length > 0 && !scenarioFilter.includes(name)) continue;
  let session;
  try {
    session = await startSession(name, initialControl, initialSettings);
    await body(session);
    const runtimeErrors = session.cdp.events.filter(event => event.method === 'Runtime.exceptionThrown');
    check(session, 'no WebView runtime exceptions or Blazor error banner', runtimeErrors.length === 0
      && !(await dom(session.cdp)).blazorError, runtimeErrors);
    const snapshot = await session.control('snapshot');
    check(session, 'fixture performed zero external requests', snapshot.externalRequestCalls === 0, snapshot);
    results.push({
      name,
      passed: true,
      checks: session.checks,
      control: snapshot,
      network: session.cdp.events.filter(event => event.method?.startsWith('Network.')),
    });
  } catch (error) {
    const failure = { name, passed: false, error: String(error), stack: error?.stack, checks: session?.checks ?? [] };
    if (session?.cdp) {
      try { failure.dom = await dom(session.cdp); } catch { }
      failure.network = session.cdp.events.filter(event => event.method?.startsWith('Network.'));
    }
    results.push(failure);
    console.error(`[${name}] FAIL ${error?.stack || error}`);
  } finally {
    await session?.cleanup();
    if (session) results.at(-1).cleanup = session.cleanupEvidence;
    await writeJson(path.join(evidence, 'progress.json'), {
      completed: results.map(result => ({ name: result.name, passed: result.passed, error: result.error ?? null, dom: result.dom ?? null })),
    });
  }
}

const allNetwork = results.flatMap(result => result.network ?? []);
const requests = allNetwork.filter(event => event.method === 'Network.requestWillBeSent').map(event => event.params.request.url);
const external = requests.filter(url => {
  if (!/^https?:/i.test(url)) return false;
  const parsed = new URL(url);
  return !['0.0.0.0', '0.0.0.1', '127.0.0.1', 'localhost'].includes(parsed.hostname);
});
const releaseNotes = requests.filter(url => /api\.github\.com|release[-_/]?notes|\/releases(?:\/|$)/i.test(url));
const cleanupFailures = results.filter(result => !result.cleanup?.cdpPortClosed
  || !result.cleanup?.webViewProfileRemoved
  || !Array.isArray(result.cleanup?.webViewProcesses?.remaining)
  || result.cleanup.webViewProcesses.remaining.length > 0).map(result => result.name);
const summary = {
  scenarioCount: results.length,
  passedScenarios: results.filter(result => result.passed).length,
  failedScenarios: results.filter(result => !result.passed).length,
  assertionCount: results.reduce((sum, result) => sum + result.checks.length, 0),
  requestCount: requests.length,
  externalRequestUrls: external,
  releaseNoteRequestUrls: releaseNotes,
  cleanupFailures,
};
const report = {
  ok: results.every(result => result.passed) && external.length === 0 && releaseNotes.length === 0
    && cleanupFailures.length === 0,
  runtime: 'Real ReTran.App MAUI Blazor Hybrid + WebView2; production MainLayout/modals/facades/settings JSON; opt-in local state providers only',
  constraints: 'No screenshots or image files opened; DOM/CDP/focus/network/settings/process text only',
  summary,
  scenarios: results,
};
await writeJson(path.join(evidence, 'runtime-result.json'), report);
console.log(json(summary));
if (!report.ok) process.exitCode = 1;
