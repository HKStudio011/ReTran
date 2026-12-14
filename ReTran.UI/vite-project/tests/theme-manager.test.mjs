import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';

const modulePath = new URL('../../wwwroot/build/assets/main.js', import.meta.url);

test('startup restores theme without applying a persisted accent override', async () => {
    const source = await readFile(modulePath, 'utf8');

    for (const [theme, accent] of [['dark', 'jade'], ['light', 'coral']]) {
        const attributes = new Map();
        const stored = new Map([
            ['retran-theme', theme],
            ['retran-accent', accent],
            ['retran-color', 'default'],
        ]);

        globalThis.document = {
            documentElement: {
                setAttribute: (name, value) => attributes.set(name, value),
                removeAttribute: name => attributes.delete(name),
                getAttribute: name => attributes.get(name) ?? null,
            },
        };
        globalThis.window = {
            matchMedia: () => ({ addEventListener: () => {} }),
        };
        globalThis.localStorage = {
            getItem: key => stored.get(key) ?? null,
            setItem: (key, value) => stored.set(key, value),
        };

        const moduleSource = `${source}\n// theme test: ${theme}-${accent}`;
        const moduleUrl = `data:text/javascript;base64,${Buffer.from(moduleSource).toString('base64')}`;
        await import(moduleUrl);

        assert.equal(attributes.get('data-theme'), theme);
        assert.equal(attributes.has('data-accent'), false,
            `${accent} from old localStorage must not override the single brand accent`);
    }
});

test('appearance init, apply, reload and disposal preserve every seeded theme preference', async () => {
    const source = await readFile(modulePath, 'utf8');

    for (const theme of ['light', 'dark', 'system', null]) {
        const attributes = new Map();
        const style = new Map();
        const stored = new Map([['retran-color', 'default']]);
        if (theme !== null) stored.set('retran-theme', theme);
        const themeWrites = [];
        globalThis.document = {
            documentElement: {
                setAttribute: (name, value) => attributes.set(name, value),
                removeAttribute: name => attributes.delete(name),
                getAttribute: name => attributes.get(name) ?? null,
                style: {
                    setProperty: (name, value) => style.set(name, value),
                    removeProperty: name => style.delete(name),
                },
            },
        };
        globalThis.window = {
            matchMedia: () => ({ matches: true, addEventListener: () => {} }),
        };
        globalThis.localStorage = {
            getItem: key => stored.get(key) ?? null,
            setItem: (key, value) => {
                if (key === 'retran-theme') themeWrites.push(value);
                stored.set(key, value);
            },
        };

        const moduleSource = `${source}\n// appearance theme test: ${theme ?? 'absent'}`;
        const moduleUrl = `data:text/javascript;base64,${Buffer.from(moduleSource).toString('base64')}`;
        const module = await import(moduleUrl);
        const expectedResolved = theme === 'system' || theme === null ? 'dark' : theme;
        assert.equal(attributes.get('data-theme'), expectedResolved);
        assert.equal(module.getThemeSetting(), theme ?? 'system');

        module.applyAppearance({
            glass: 'frosted', strength: 60, fit: 'fill', opacity: 25, fade: true,
        });
        assert.equal(attributes.get('data-theme'), expectedResolved);
        assert.equal(stored.get('retran-theme') ?? null, theme);

        module.initTheme();
        assert.equal(attributes.get('data-theme'), expectedResolved);
        assert.equal(stored.get('retran-theme') ?? null, theme);
        module.disposeAppearance();
        assert.equal(attributes.get('data-theme'), expectedResolved);
        assert.deepEqual(themeWrites, [], 'Appearance lifecycle must never rewrite retran-theme');
    }
});
