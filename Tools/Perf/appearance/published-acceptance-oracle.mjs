/**
 * Returns whether a published theme snapshot has the expected persisted and resolved state.
 *
 * @param {object} snapshot - localStorage, data-theme and aria-pressed text evidence.
 * @param {string} preference - Expected light/dark/system preference.
 * @param {string} resolved - Expected resolved data-theme value.
 * @returns {boolean} True only when all three values match.
 */
export function isThemeState(snapshot, preference, resolved) {
  return snapshot?.preference === preference && snapshot?.resolved === resolved
    && snapshot?.pressed === "true";
}

/**
 * Returns whether a published language snapshot has the expected persisted and shell-text state.
 *
 * @param {object} snapshot - localStorage, localized shell label and aria-pressed text evidence.
 * @param {string} preference - Expected vi/en preference.
 * @param {string} settingsLabel - Expected localized Settings label.
 * @returns {boolean} True only when all values match.
 */
export function isLanguageState(snapshot, preference, settingsLabel) {
  return snapshot?.preference === preference && snapshot?.settingsLabel === settingsLabel
    && snapshot?.pressed === "true";
}

/**
 * Returns whether native Win32 hit-test, ownership, visibility, state and geometry prove the menu mode.
 *
 * @param {object} snapshot - Numeric ReTranMenu Win32, published-PID and persisted-state evidence.
 * @param {boolean} collapsed - Expected collapsed/expanded mode.
 * @returns {boolean} True only for a visible HTCLIENT result, matching PID and exact state/geometry.
 */
export function isNativeMenuState(snapshot, collapsed) {
  if (snapshot?.visible !== true || snapshot?.collapsed !== collapsed || snapshot?.hit !== 1
      || (snapshot.expectedProcessId !== undefined && snapshot.processId !== snapshot.expectedProcessId)) {
    return false;
  }
  return collapsed
    ? snapshot.width === 60 && snapshot.height === 60
    : snapshot.width === 336 && snapshot.height === 510;
}
