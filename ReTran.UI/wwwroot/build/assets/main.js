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
], _ = null, v = 0;
function y(e, t, n, r) {
	return Number.isFinite(e) ? Math.min(r, Math.max(n, e)) : t;
}
function b(e) {
	let t = document.documentElement, n = e.glass === "transparent" || e.glass === "frosted" ? e.glass : "off", r = e.fit === "fit" || e.fit === "stretch" ? e.fit : "fill", i = y(e.strength, 60, 0, 100) / 100, a = y(e.opacity, 25, 0, 100) / 100;
	t.setAttribute("data-glass", n), t.setAttribute("data-wallpaper-fit", r), t.setAttribute("data-wallpaper-fade", e.fade ? "true" : "false"), t.style.setProperty("--rt-glass-base-alpha", String(1 - i * .5)), t.style.setProperty("--rt-glass-backdrop-blur", `${i * 12}px`), t.style.setProperty("--rt-wallpaper-opacity", String(a)), t.style.setProperty("--rt-wallpaper-size", r === "fit" ? "contain" : r === "stretch" ? "100% 100%" : "cover"), t.style.setProperty("--rt-wallpaper-mask", e.fade ? "linear-gradient(to right, transparent 0%, #000 12%, #000 88%, transparent 100%)" : "none");
}
function x(e, t) {
	let n = _;
	_ = e;
	let r = document.documentElement;
	r.style.setProperty("--rt-wallpaper-image", `url("${e}")`), r.setAttribute("data-wallpaper", "true"), r.setAttribute("data-wallpaper-revision", String(t)), n !== null && URL.revokeObjectURL(n);
}
async function S(e, t) {
	let n = ++v, r = await e.arrayBuffer(), i = URL.createObjectURL(new Blob([r], { type: "image/png" }));
	if (n !== v) {
		URL.revokeObjectURL(i);
		return;
	}
	x(i, t);
}
function C() {
	v++, _ !== null && (URL.revokeObjectURL(_), _ = null);
	let e = document.documentElement;
	e.style.removeProperty("--rt-wallpaper-image"), e.removeAttribute("data-wallpaper"), e.removeAttribute("data-wallpaper-revision");
}
function w() {
	C();
	let e = document.documentElement;
	e.removeAttribute("data-glass"), e.removeAttribute("data-wallpaper-fit"), e.removeAttribute("data-wallpaper-fade");
	for (let t of g) e.style.removeProperty(t);
}
//#endregion
//#region src/ts/main.ts
async function T(e) {
	await navigator.clipboard.writeText(e);
}
function E() {
	return localStorage.getItem("retran.lang");
}
function D(e) {
	localStorage.setItem("retran.lang", e);
}
//#endregion
export { b as applyAppearance, i as applyColor, r as applyTheme, C as clearWallpaper, T as copyText, w as disposeAppearance, E as getLang, s as getThemeSetting, l as initTheme, h as releaseFocus, o as setColor, D as setLang, a as setTheme, S as setWallpaper, c as toggleTheme, m as trapFocus };
