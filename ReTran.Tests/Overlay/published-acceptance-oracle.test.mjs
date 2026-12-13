import assert from "node:assert/strict";
import test from "node:test";

import {
  isLanguageState,
  isNativeMenuState,
  isThemeState,
} from "../../Tools/Perf/appearance/published-acceptance-oracle.mjs";

test("published theme oracle requires persisted preference, resolved theme and selected control", () => {
  assert.equal(isThemeState({ preference: "light", resolved: "light", pressed: "true" }, "light", "light"), true);
  assert.equal(isThemeState({ preference: "dark", resolved: "dark", pressed: "true" }, "dark", "dark"), true);
  assert.equal(isThemeState({ preference: "system", resolved: "dark", pressed: "true" }, "system", "dark"), true);
  assert.equal(isThemeState({ preference: "dark", resolved: "light", pressed: "true" }, "dark", "dark"), false);
  assert.equal(isThemeState({ preference: "light", resolved: "light", pressed: "true" }, "system", "light"), false);
  assert.equal(isThemeState({ preference: "light", resolved: "light", pressed: "false" }, "light", "light"), false);
});

test("published language oracle requires persisted language and localized shell text", () => {
  assert.equal(isLanguageState({ preference: "vi", settingsLabel: "Cài đặt", pressed: "true" }, "vi", "Cài đặt"), true);
  assert.equal(isLanguageState({ preference: "en", settingsLabel: "Settings", pressed: "true" }, "en", "Settings"), true);
  assert.equal(isLanguageState({ preference: "vi", settingsLabel: "Settings", pressed: "true" }, "vi", "Cài đặt"), false);
  assert.equal(isLanguageState({ preference: "en", settingsLabel: "Settings", pressed: "false" }, "en", "Settings"), false);
  assert.equal(isLanguageState({ preference: null, settingsLabel: "Settings", pressed: "true" }, "en", "Settings"), false);
});

test("native menu oracle requires visible Win32 hit evidence and matching collapsed geometry/state", () => {
  const collapsed = { visible: true, collapsed: true, width: 60, height: 60, hit: 1 };
  const expanded = { visible: true, collapsed: false, width: 336, height: 510, hit: 1 };
  assert.equal(isNativeMenuState(collapsed, true), true);
  assert.equal(isNativeMenuState(expanded, false), true);
  assert.equal(isNativeMenuState({ ...collapsed, width: 336 }, true), false);
  assert.equal(isNativeMenuState({ ...expanded, width: 60 }, false), false);
  assert.equal(isNativeMenuState({ ...collapsed, collapsed: false }, true), false);
  assert.equal(isNativeMenuState({ ...collapsed, hit: -1 }, true), false);
  assert.equal(isNativeMenuState({ ...collapsed, visible: false }, true), false);
  assert.equal(isNativeMenuState({ ...expanded, height: 511 }, false), false);
  assert.equal(isNativeMenuState({ ...collapsed, processId: 123, expectedProcessId: 123 }, true), true);
  assert.equal(isNativeMenuState({ ...collapsed, processId: 123, expectedProcessId: 456 }, true), false);
});
