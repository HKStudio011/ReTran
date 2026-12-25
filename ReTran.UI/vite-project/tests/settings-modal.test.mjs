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
const harnessPath = '/ReTran.UI/vite-project/tests/settings-modal.browser.html';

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
    assert.ok(browser, 'Set RETRAN_BROWSER_PATH to a Chromium-based browser for the modal harness.');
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

async function dumpBrowserDom(url, options) {
    const profile = await mkdtemp(path.join(tmpdir(), 'retran-settings-modal-'));
    const args = [
        '--headless=new',
        '--disable-gpu',
        '--disable-extensions',
        '--disable-background-networking',
        '--no-first-run',
        `--user-data-dir=${profile}`,
        '--dump-dom',
        '--virtual-time-budget=4000',
        `--window-size=${options.width},900`,
    ];
    if (options.reducedMotion) args.push('--force-prefers-reduced-motion');
    args.push(url);

    const child = spawn(browserPath(), args, { stdio: ['ignore', 'pipe', 'pipe'] });
    let stdout = '';
    let stderr = '';
    child.stdout.setEncoding('utf8');
    child.stderr.setEncoding('utf8');
    child.stdout.on('data', chunk => { stdout += chunk; });
    child.stderr.on('data', chunk => { stderr += chunk; });
    const timeout = setTimeout(() => child.kill(), 20000);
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

async function runBrowserContract(testCase, options = {}) {
    const { server, origin } = await startServer();
    try {
        const url = `${origin}${harnessPath}?case=${testCase}`;
        const { stdout, stderr } = await dumpBrowserDom(url, {
            width: options.width ?? 1200,
            reducedMotion: options.reducedMotion ?? false,
        });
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

test('settings modal traps Tab and Shift+Tab and restores only a connected trigger', async () => {
    await runBrowserContract('focus');
});

test('settings modal duplicate trap initialization preserves the original trigger', async () => {
    await runBrowserContract('repeat-focus');
});

test('settings modal is centered with a vertical rail on a wide viewport', async () => {
    await runBrowserContract('wide');
});

test('settings modal turns the rail into reachable horizontal tabs on a narrow viewport', async () => {
    await runBrowserContract('narrow', { width: 480 });
});

test('settings modal uses the generated 45 priority layer', async () => {
    await runBrowserContract('settings-priority');
});

test('root toast stack keeps the app font and passive pointer policy', async () => {
    await runBrowserContract('toast-typography');
});

test('settings modal suppresses transition and animation under reduced motion', async () => {
    await runBrowserContract('reduced-motion', { reducedMotion: true });
});
