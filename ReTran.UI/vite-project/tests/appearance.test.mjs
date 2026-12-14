import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { existsSync } from 'node:fs';
import { mkdtemp, readFile, rm } from 'node:fs/promises';
import http from 'node:http';
import { tmpdir } from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';

const repositoryRoot = fileURLToPath(new URL('../../../', import.meta.url));
const harnessPath = '/ReTran.UI/vite-project/tests/appearance.browser.html';

function browserPath() {
    const candidates = [
        process.env.RETRAN_BROWSER_PATH,
        'C:/Program Files/Google/Chrome/Application/chrome.exe',
        'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',
        'C:/Program Files/Microsoft/Edge/Application/msedge.exe',
        '/usr/bin/chromium',
        '/usr/bin/chromium-browser',
        '/usr/bin/google-chrome',
    ].filter(Boolean);
    const browser = candidates.find(candidate => existsSync(candidate));
    assert.ok(browser, 'Set RETRAN_BROWSER_PATH to a Chromium-based browser for the appearance harness.');
    return browser;
}

function contentType(filePath) {
    if (filePath.endsWith('.html')) return 'text/html; charset=utf-8';
    if (filePath.endsWith('.js')) return 'text/javascript; charset=utf-8';
    if (filePath.endsWith('.css')) return 'text/css; charset=utf-8';
    return 'application/octet-stream';
}

async function startServer() {
    const server = http.createServer(async (request, response) => {
        try {
            const pathname = decodeURIComponent(new URL(request.url, 'http://localhost').pathname);
            const filePath = path.resolve(repositoryRoot, `.${pathname}`);
            if (!filePath.startsWith(path.resolve(repositoryRoot) + path.sep)) {
                response.writeHead(403).end();
                return;
            }
            const body = await readFile(filePath);
            response.writeHead(200, { 'content-type': contentType(filePath) });
            response.end(body);
        } catch {
            response.writeHead(404).end();
        }
    });
    await new Promise((resolve, reject) => {
        server.once('error', reject);
        server.listen(0, '127.0.0.1', resolve);
    });
    const address = server.address();
    assert.ok(address && typeof address === 'object');
    return { server, origin: `http://127.0.0.1:${address.port}` };
}

async function dumpBrowserDom(url) {
    const profile = await mkdtemp(path.join(tmpdir(), 'retran-appearance-'));
    const args = [
        '--headless=new',
        '--disable-gpu',
        '--disable-extensions',
        '--disable-background-networking',
        '--no-first-run',
        `--user-data-dir=${profile}`,
        '--dump-dom',
        '--virtual-time-budget=5000',
        '--window-size=1200,900',
        url,
    ];
    const child = spawn(browserPath(), args, { stdio: ['ignore', 'pipe', 'pipe'] });
    let stdout = '';
    let stderr = '';
    child.stdout.setEncoding('utf8');
    child.stderr.setEncoding('utf8');
    child.stdout.on('data', chunk => { stdout += chunk; });
    child.stderr.on('data', chunk => { stderr += chunk; });
    const timeout = setTimeout(() => child.kill(), 25000);
    try {
        const exitCode = await new Promise((resolve, reject) => {
            child.once('error', reject);
            child.once('close', resolve);
        });
        assert.equal(exitCode, 0, `Browser exited with ${exitCode}: ${stderr}`);
        return { stdout, stderr };
    } finally {
        clearTimeout(timeout);
        await rm(profile, { recursive: true, force: true });
    }
}

async function runBrowserContract(testCase) {
    const { server, origin } = await startServer();
    try {
        const { stdout, stderr } = await dumpBrowserDom(`${origin}${harnessPath}?case=${testCase}`);
        const status = /<html[^>]*data-test-status="([^"]+)"/.exec(stdout)?.[1];
        const detail = /<pre id="results">([\s\S]*?)<\/pre>/.exec(stdout)?.[1]
            ?.replaceAll('&lt;', '<')
            .replaceAll('&gt;', '>')
            .replaceAll('&quot;', '"')
            .replaceAll('&amp;', '&');
        assert.equal(status, 'pass',
            `${testCase} browser contract failed: ${detail ?? 'no result'}\n${stderr.slice(-2000)}`);
    } finally {
        await new Promise(resolve => server.close(resolve));
    }
}

for (const theme of ['light', 'dark', 'system', 'absent']) {
    test(`Appearance init/apply/reload preserves seeded ${theme} theme in Chromium`, async () => {
        await runBrowserContract(`theme-${theme}`);
    });
}

test('Appearance wallpaper streams revoke replaced, cleared and disposed object URLs in Chromium', async () => {
    await runBrowserContract('wallpaper');
});

test('Appearance result preview applies spatial Fill/Fit/Stretch, opacity, blur and fade in Chromium', async () => {
    await runBrowserContract('preview');
});

test('Appearance material covers shell, panels, Settings and Profiles with opaque wells in Chromium', async () => {
    await runBrowserContract('material-surfaces');
});

test('Appearance disposal is terminal for stale owned apply, stream and clear in Chromium', async () => {
    await runBrowserContract('disposal-terminal');
});

test('Appearance ownership rejects an older owner stream and CSS after reopen in Chromium', async () => {
    await runBrowserContract('ownership-stream-race');
});

test('Appearance ownership rejects an older owner clear after reopen in Chromium', async () => {
    await runBrowserContract('ownership-clear-race');
});
