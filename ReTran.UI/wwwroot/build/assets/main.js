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
//#region src/ts/appearance-manager.ts
var g = [
	"--rt-glass-base-alpha",
	"--rt-glass-backdrop-blur",
	"--rt-wallpaper-opacity",
	"--rt-wallpaper-size",
	"--rt-wallpaper-mask"
], _ = null, v = 0, y = -1;
function b(e) {
	return e === void 0 ? !0 : !Number.isSafeInteger(e) || e < y ? !1 : (e > y && (y = e, v++), !0);
}
function x(e) {
	return e === void 0 || e === y;
}
function S(e, t, n, r) {
	return Number.isFinite(e) ? Math.min(r, Math.max(n, e)) : t;
}
function C(e, t) {
	if (!b(t)) return;
	let n = document.documentElement, r = e.glass === "transparent" || e.glass === "frosted" ? e.glass : "off", i = e.fit === "fit" || e.fit === "stretch" ? e.fit : "fill", a = S(e.strength, 60, 0, 100) / 100, o = S(e.opacity, 25, 0, 100) / 100;
	n.setAttribute("data-glass", r), n.setAttribute("data-wallpaper-fit", i), n.setAttribute("data-wallpaper-fade", e.fade ? "true" : "false"), n.style.setProperty("--rt-glass-base-alpha", String(1 - a * .5)), n.style.setProperty("--rt-glass-backdrop-blur", `${a * 12}px`), n.style.setProperty("--rt-wallpaper-opacity", String(o)), n.style.setProperty("--rt-wallpaper-size", i === "fit" ? "contain" : i === "stretch" ? "100% 100%" : "cover"), n.style.setProperty("--rt-wallpaper-mask", e.fade ? "linear-gradient(to right, transparent 0%, #000 12%, #000 88%, transparent 100%)" : "none");
}
function w(e, t) {
	let n = _;
	_ = e;
	let r = document.documentElement;
	r.style.setProperty("--rt-wallpaper-image", `url("${e}")`), r.setAttribute("data-wallpaper", "true"), r.setAttribute("data-wallpaper-revision", String(t)), n !== null && URL.revokeObjectURL(n);
}
async function T(e, t, n) {
	if (!b(n)) return;
	let r = ++v, i = await e.arrayBuffer(), a = URL.createObjectURL(new Blob([i], { type: "image/png" }));
	if (r !== v || !x(n)) {
		URL.revokeObjectURL(a);
		return;
	}
	w(a, t);
}
function E(e) {
	if (!b(e)) return;
	v++, _ !== null && (URL.revokeObjectURL(_), _ = null);
	let t = document.documentElement;
	t.style.removeProperty("--rt-wallpaper-image"), t.removeAttribute("data-wallpaper"), t.removeAttribute("data-wallpaper-revision");
}
function D() {
	E();
	let e = document.documentElement;
	e.removeAttribute("data-glass"), e.removeAttribute("data-wallpaper-fit"), e.removeAttribute("data-wallpaper-fade");
	for (let t of g) e.style.removeProperty(t);
	y = -1;
}
//#endregion
//#region src/ts/main.ts
async function O(e) {
	await navigator.clipboard.writeText(e);
}
function k() {
	return localStorage.getItem("retran.lang");
}
function A(e) {
	localStorage.setItem("retran.lang", e);
}
//#endregion
export { C as applyAppearance, i as applyColor, r as applyTheme, E as clearWallpaper, O as copyText, D as disposeAppearance, k as getLang, s as getThemeSetting, l as initTheme, h as releaseFocus, o as setColor, A as setLang, a as setTheme, T as setWallpaper, c as toggleTheme, m as trapFocus };
