//#region src/ts/theme-manager.ts
var e = "system", t = "retran-theme", n = "retran-color";
function r(t) {
	e = t;
	let n = document.documentElement, r = t === "system" ? window.matchMedia("(prefers-color-scheme: dark)").matches ? "dark" : "light" : t;
	n.setAttribute("data-theme", r);
}
function i(e) {
	let t = document.documentElement;
	!e || e === "default" ? t.removeAttribute("data-color") : t.setAttribute("data-color", e);
}
window.matchMedia("(prefers-color-scheme: dark)").addEventListener("change", (t) => {
	e === "system" && document.documentElement.setAttribute("data-theme", t.matches ? "dark" : "light");
});
function a(e) {
	localStorage.setItem(t, e), r(e);
}
function o(e) {
	localStorage.setItem(n, e), i(e);
}
function s() {
	return localStorage.getItem(t) ?? "system";
}
function c() {
	let e = (document.documentElement.getAttribute("data-theme") === "dark" ? "dark" : "light") == "dark" ? "light" : "dark";
	return a(e), e;
}
function l() {
	r(localStorage.getItem(t) ?? "system"), i(localStorage.getItem(n) ?? "default");
}
l();
//#endregion
//#region src/ts/modal-focus.ts
var u = [
	"a[href]",
	"button:not([disabled])",
	"input:not([disabled])",
	"select:not([disabled])",
	"textarea:not([disabled])",
	"[tabindex]:not([tabindex=\"-1\"])"
].join(","), d = /* @__PURE__ */ new Map();
function f(e) {
	return Array.from(e.querySelectorAll(u)).filter((e) => e.getClientRects().length > 0 && e.getAttribute("aria-hidden") !== "true");
}
function p(e, t) {
	let n = d.get(e);
	n && (n.container.removeEventListener("keydown", n.onKeyDown), d.delete(e), t && d.size === 0 && n.trigger?.isConnected && n.trigger.focus({ preventScroll: !0 }));
}
function m(e, t) {
	let n = d.get(t)?.trigger, r = d.has(t);
	p(t, !1);
	let i = r ? n ?? null : document.activeElement instanceof HTMLElement ? document.activeElement : null, a = (t) => {
		if (t.key !== "Tab") return;
		let n = f(e);
		if (n.length === 0) {
			t.preventDefault(), e.focus({ preventScroll: !0 });
			return;
		}
		let r = n[0], i = n[n.length - 1], a = document.activeElement, o = !(a instanceof Node) || !e.contains(a), s = t.shiftKey ? o || a === r ? i : null : o || a === i ? r : null;
		s && (t.preventDefault(), s.focus({ preventScroll: !0 }));
	};
	d.set(t, {
		container: e,
		trigger: i,
		onKeyDown: a
	}), e.addEventListener("keydown", a), (e.querySelector("[role=\"tab\"][aria-selected=\"true\"]") ?? f(e)[0] ?? e).focus({ preventScroll: !0 });
}
function h(e) {
	p(e, !0);
}
//#endregion
//#region src/ts/main.ts
async function g(e) {
	await navigator.clipboard.writeText(e);
}
function _() {
	return localStorage.getItem("retran.lang");
}
function v(e) {
	localStorage.setItem("retran.lang", e);
}
//#endregion
export { i as applyColor, r as applyTheme, g as copyText, _ as getLang, s as getThemeSetting, l as initTheme, h as releaseFocus, o as setColor, v as setLang, a as setTheme, c as toggleTheme, m as trapFocus };
