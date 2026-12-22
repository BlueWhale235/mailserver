import { Fragment as e, createCommentVNode as t, createElementBlock as n, createElementVNode as r, createStaticVNode as i, createTextVNode as a, createVNode as o, normalizeClass as s, onBeforeUnmount as c, onMounted as l, onUnmounted as u, openBlock as d, ref as f, renderList as p, toDisplayString as m, unref as h, watch as g, withKeys as _, withModifiers as v } from "../vendor/vue.runtime-3.5.42.js";
// src/rich-text.js
var y = /* @__PURE__ */ new Set([
	"div",
	"p",
	"br",
	"span",
	"b",
	"strong",
	"i",
	"em",
	"u",
	"s",
	"ol",
	"ul",
	"li",
	"blockquote"
]), b = /* @__PURE__ */ new Map([["font", "span"], ["strike", "s"]]), x = [
	"Microsoft YaHei",
	"Arial",
	"Georgia",
	"monospace"
], S = {
	1: "10px",
	2: "12px",
	3: "14px",
	4: "16px",
	5: "18px",
	6: "24px",
	7: "32px"
}, C = [
	"left",
	"center",
	"right",
	"justify"
], w = /^(#[0-9a-f]{6}|rgb\(\d{1,3},\s*\d{1,3},\s*\d{1,3}\))$/i;
function T(e) {
	if (typeof e == "string") return x.find((t) => t.toLowerCase() === e.replaceAll("\"", "").replaceAll("'", "").toLowerCase());
}
function E(e) {
	if (!e) return {};
	let t = {}, n = T(e.fontFamily);
	return n && (t.fontFamily = n), Object.values(S).includes(e.fontSize) && (t.fontSize = e.fontSize), typeof e.color == "string" && w.test(e.color) && (t.color = e.color), typeof e.backgroundColor == "string" && w.test(e.backgroundColor) && (t.backgroundColor = e.backgroundColor), C.includes(e.textAlign) && (t.textAlign = e.textAlign), e.fontWeight === "bold" && (t.fontWeight = "bold"), e.fontStyle === "italic" && (t.fontStyle = "italic"), ["underline", "line-through"].includes(e.textDecoration) && (t.textDecoration = e.textDecoration), t;
}
function D(e, t = 0) {
	return !Array.isArray(e) || t > 32 ? [] : e.flatMap((e) => typeof e == "string" ? [e] : e?.tag === "img" ? O(e.src) : !e || !y.has(e.tag) ? [] : [{
		tag: e.tag,
		style: E(e.style),
		children: D(e.children, t + 1)
	}]);
}
function O(e) {
	return typeof e == "string" && /^data:image\/(webp|png|jpeg);base64,[A-Za-z0-9+/]+=*$/.test(e) ? [{
		tag: "img",
		src: e
	}] : [];
}
function k(e, t = 0) {
	return t > 32 ? [] : Array.from(e.childNodes).flatMap((e) => {
		if (e.nodeType === Node.TEXT_NODE) return [e.textContent];
		if (e.nodeType !== Node.ELEMENT_NODE) return [];
		if (e.localName === "img") return O(e.getAttribute("src"));
		let n = b.get(e.localName) || e.localName;
		return y.has(n) ? [{
			tag: n,
			style: E({
				fontFamily: e.style.fontFamily || e.getAttribute("face"),
				fontSize: e.style.fontSize || S[e.getAttribute("size")],
				color: e.style.color || e.getAttribute("color"),
				backgroundColor: e.style.backgroundColor,
				textAlign: e.style.textAlign || e.getAttribute("align"),
				fontWeight: e.style.fontWeight,
				fontStyle: e.style.fontStyle,
				textDecoration: e.style.textDecoration
			}),
			children: k(e, t + 1)
		}] : k(e, t + 1);
	});
}
function A(e) {
	return e.map((e) => {
		if (typeof e == "string") return document.createTextNode(e);
		let t = document.createElement(e.tag);
		return e.tag === "img" ? (t.src = e.src, t.alt = "正文图片", t) : (Object.assign(t.style, e.style), t.append(...A(e.children)), t);
	});
}
// src/Icon.vue
var j = {
	viewBox: "0 0 24 24",
	fill: "none",
	stroke: "currentColor",
	"stroke-width": "1.65",
	"stroke-linecap": "round",
	"stroke-linejoin": "round",
	"aria-hidden": "true"
}, M = ["d"], N = {
	__name: "Icon",
	props: { name: {
		type: String,
		required: !0
	} },
	setup(e) {
		let t = {
			logout: "M14 5V3H4v18h10v-2 M10 12h11 m-4-4 4 4-4 4",
			settings: "m9 3 .6-1h4.8l.6 2 2 .9 2-.4 2.4 4.1-1.5 1.5v2.1l1.5 1.5-2.4 4.1-2-.4-2 .9-.6 2H9.6l-.6-2-2-.9-2 .4-2.4-4.1 1.5-1.5v-2.1L2.6 8.7 5 4.6l2 .4 2-.9z M15.5 11.5a3.5 3.5 0 1 1-7 0 3.5 3.5 0 0 1 7 0",
			bookmark: "M5 3h14v18l-7-4-7 4z",
			contacts: "M4 3h16v18H4z M2 7h4 M2 12h4 M2 17h4 M10 9a2 2 0 1 0 4 0 2 2 0 1 0-4 0 M8 17a4 4 0 0 1 8 0",
			calendar: "M3 5h18v16H3z M3 10h18 M7 3v4 M17 3v4",
			folder: "M2 6h8l2 2h10v12H2z",
			cloud: "M6 18a4 4 0 0 1-1-8 7 7 0 0 1 13-1 4.5 4.5 0 0 1 0 9z",
			book: "M3 4h7l2 2 2-2h7v15h-7l-2 2-2-2H3z",
			mail: "M3 6h18v12H3z M3 7l9 6 9-6",
			inbox: "M3 13l3-7h12l3 7v5H3z M3 13h5l2 2h4l2-2h5",
			star: "m12 3 2.8 5.7 6.2.9-4.5 4.4 1.1 6.2-5.6-3-5.6 3 1.1-6.2L3 9.6l6.2-.9z",
			send: "m3 4 18 8-18 8 3-8z M6 12h15",
			file: "M6 3h8l4 4v14H6z M14 3v5h4 M9 13h6 M9 16h6",
			image: "M3 4h18v16H3z M3 16l5-5 4 4 3-3 6 6 M16 8h.01",
			trash: "M4 7h16 M6 7l1 13h10l1-13 M9 7V4h6v3 M10 10v7 M14 10v7",
			warning: "m12 3 9 5v8l-9 5-9-5V8z M12 8v5 M12 16h.01",
			plus: "M12 5v14 M5 12h14",
			search: "M16 10a6 6 0 1 1-12 0 6 6 0 0 1 12 0z m-2 4 5 5",
			menu: "M4 6h16 M4 12h16 M4 18h16",
			back: "m11 5-7 7 7 7 M4 12h16",
			reply: "m9 5-6 6 6 6 M3 11h10a6 6 0 0 1 6 6v2",
			replyAll: "m8 5-6 6 6 6 M12 5l-6 6 6 6 M6 11h9a6 6 0 0 1 6 6v2",
			copy: "M9 9h11v11H9z M15 6V4H4v11h2",
			print: "M7 8V3h10v5 M7 17H4V8h16v9h-3 M7 14h10v7H7z M17 11h.01",
			read: "m3 9 9-6 9 6v11H3z M3 9l9 6 9-6",
			forward: "m15 5 6 6-6 6 M21 11H11a6 6 0 0 0-6 6v2",
			clip: "M8 14l6-6a2 2 0 0 1 3 3l-8 8a4 4 0 0 1-5-5l9-9a5 5 0 0 1 7 7l-8 8",
			close: "m6 6 12 12 M18 6 6 18",
			restore: "M4 11a8 8 0 1 1 2 6 M4 5v6h6",
			filter: "M4 6h16 M7 11h10 M10 16h4",
			more: "M22 12a10 10 0 1 1-20 0 10 10 0 0 1 20 0z M7 12h.01 M12 12h.01 M17 12h.01",
			check: "m4 12 5 5L20 6",
			window: "M10 5H4v15h15v-6M14 4h6v6m0-6-9 9",
			tab: "M3 5h18v14H3zM3 9h18m-12 0V5",
			chevron: "m6 9 6 6 6-6"
		};
		return (i, a) => (d(), n("svg", j, [r("path", { d: t[e.name] }, null, 8, M)]));
	}
}, P = (e, t) => {
	let n = e.__vccOpts || e;
	for (let [e, r] of t) n[e] = r;
	return n;
}, F = { class: "toolbar-menu-panel" }, I = { class: "toolbar-menu-panel" }, L = ["onClick"], R = { class: "toolbar-menu-panel" }, z = {
	key: 0,
	role: "alert",
	class: "insert-notice"
}, ee = /*#__PURE__*/ P({
	__name: "ComposeInsertTools",
	emits: [
		"insert",
		"image",
		"toggle-format"
	],
	setup(i, { emit: s }) {
		let u = s, h = f(null), g = f(null), y = f(null), b = f(null), x = f(null), S = f("");
		function C() {
			for (let e of [
				g.value,
				y.value,
				h.value
			]) e && (e.open = !1);
		}
		function w(e) {
			C(), u("insert", e);
		}
		async function T(e) {
			let t = e.target.files[0];
			if (e.target.value = "", !t) return;
			S.value = "";
			let n;
			try {
				n = await createImageBitmap(t);
				let e = Math.min(1, 960 / Math.max(n.width, n.height)), r = document.createElement("canvas");
				r.width = Math.max(1, Math.round(n.width * e)), r.height = Math.max(1, Math.round(n.height * e)), r.getContext("2d").drawImage(n, 0, 0, r.width, r.height), u("image", r.toDataURL("image/webp", .75));
			} catch {
				S.value = "图片读取失败，请选择 PNG、JPEG 或 WebP 图片。";
			} finally {
				n?.close();
			}
		}
		async function E(e) {
			let t = e.target.files[0];
			if (e.target.value = "", t) {
				if (S.value = "", t.size > 524288) S.value = "请选择 512 KB 以内的文本文件。";
				else try {
					w(await t.text());
				} catch {
					S.value = "未能读取文件，请重新选择。";
				}
			}
		}
		let D = (e) => e === "date" ? (/* @__PURE__ */ new Date()).toLocaleDateString("zh-CN", { dateStyle: "long" }) : (/* @__PURE__ */ new Date()).toLocaleTimeString("zh-CN", { timeStyle: "short" });
		function O() {
			C(), b.value?.click();
		}
		function k(e) {
			for (let t of [
				g.value,
				y.value,
				h.value
			]) t?.open && !t.contains(e.target) && (t.open = !1);
		}
		return l(() => document.addEventListener("pointerdown", k)), c(() => document.removeEventListener("pointerdown", k)), (i, s) => (d(), n(e, null, [
			r("button", {
				class: "rich-tool",
				type: "button",
				onMousedown: s[0] ||= v(() => {}, ["prevent"]),
				onClick: s[1] ||= (e) => x.value.click()
			}, [...s[22] ||= [r("svg", {
				class: "editor-icon",
				viewBox: "0 0 24 24",
				"aria-hidden": "true"
			}, [r("use", { href: "#editor-image" })], -1), a(" 图片", -1)]], 32),
			r("input", {
				ref_key: "imageInput",
				ref: x,
				type: "file",
				accept: "image/png,image/jpeg,image/webp",
				hidden: "",
				onChange: T
			}, null, 544),
			r("details", {
				ref_key: "menu",
				ref: g,
				class: "tool-menu wide-insert",
				onKeydown: s[7] ||= _((e) => {
					g.value.open = !1, g.value.querySelector("summary").focus();
				}, ["esc"])
			}, [r("summary", {
				class: "rich-tool",
				onMousedown: s[2] ||= v(() => {}, ["prevent"])
			}, [
				o(N, { name: "plus" }),
				s[23] ||= a(" 插入 ", -1),
				s[24] ||= r("svg", {
					class: "editor-icon caret",
					viewBox: "0 0 24 24",
					"aria-hidden": "true"
				}, [r("use", { href: "#editor-caret" })], -1)
			], 32), r("div", F, [r("button", {
				class: "rich-tool",
				type: "button",
				onMousedown: s[3] ||= v(() => {}, ["prevent"]),
				onClick: s[4] ||= (e) => w(D("date"))
			}, "当前日期", 32), r("button", {
				class: "rich-tool",
				type: "button",
				onMousedown: s[5] ||= v(() => {}, ["prevent"]),
				onClick: s[6] ||= (e) => w(D("time"))
			}, "当前时间", 32)])], 544),
			r("button", {
				class: "rich-tool wide-insert",
				type: "button",
				title: "导入纯文本文件 (.txt)",
				onMousedown: s[8] ||= v(() => {}, ["prevent"]),
				onClick: O
			}, [o(N, { name: "file" }), s[25] ||= a(" 导入文档", -1)], 32),
			r("input", {
				ref_key: "fileInput",
				ref: b,
				type: "file",
				accept: ".txt,text/plain",
				hidden: "",
				onChange: E
			}, null, 544),
			r("details", {
				ref_key: "emojiMenu",
				ref: h,
				class: "tool-menu full-insert"
			}, [r("summary", {
				class: "rich-tool",
				onMousedown: s[9] ||= v(() => {}, ["prevent"])
			}, "☻ 表情", 32), r("div", I, [(d(), n(e, null, p([
				"🙂",
				"👍",
				"✨",
				"🎉"
			], (e) => r("button", {
				key: e,
				class: "rich-tool",
				type: "button",
				onMousedown: s[10] ||= v(() => {}, ["prevent"]),
				onClick: (t) => w(e)
			}, m(e), 41, L)), 64))])], 512),
			r("button", {
				type: "button",
				class: "rich-tool full-insert",
				onMousedown: s[11] ||= v(() => {}, ["prevent"]),
				onClick: s[12] ||= (e) => u("toggle-format")
			}, "格式 ▾", 32),
			r("details", {
				ref_key: "moreMenu",
				ref: y,
				class: "tool-menu insert-overflow",
				onKeydown: s[21] ||= _((e) => {
					y.value.open = !1, y.value.querySelector("summary").focus();
				}, ["esc"])
			}, [r("summary", {
				class: "rich-tool",
				"aria-label": "更多插入工具",
				onMousedown: s[13] ||= v(() => {}, ["prevent"])
			}, [...s[26] ||= [r("svg", {
				class: "editor-icon",
				viewBox: "0 0 24 24",
				"aria-hidden": "true"
			}, [r("use", { href: "#editor-more" })], -1), a(" 更多", -1)]], 32), r("div", R, [
				r("button", {
					class: "rich-tool",
					type: "button",
					onMousedown: s[14] ||= v(() => {}, ["prevent"]),
					onClick: s[15] ||= (e) => {
						C(), u("toggle-format");
					}
				}, "显示或隐藏格式栏", 32),
				r("button", {
					class: "rich-tool compact-insert",
					type: "button",
					onMousedown: s[16] ||= v(() => {}, ["prevent"]),
					onClick: O
				}, "导入文档", 32),
				r("button", {
					class: "rich-tool",
					type: "button",
					onMousedown: s[17] ||= v(() => {}, ["prevent"]),
					onClick: s[18] ||= (e) => w(D("date"))
				}, "当前日期", 32),
				r("button", {
					class: "rich-tool",
					type: "button",
					onMousedown: s[19] ||= v(() => {}, ["prevent"]),
					onClick: s[20] ||= (e) => w(D("time"))
				}, "当前时间", 32)
			])], 544),
			S.value ? (d(), n("span", z, m(S.value), 1)) : t("", !0)
		], 64));
	}
}, [["__scopeId", "data-v-4c585810"]]), te = {
	key: 0,
	class: "insert-toolbar",
	role: "group",
	"aria-label": "插入和编辑"
}, ne = {
	key: 1,
	class: "rich-toolbar",
	role: "group",
	"aria-label": "正文格式"
}, re = ["aria-pressed"], ie = { class: "toolbar-select font-picker" }, ae = ["value"], oe = { class: "toolbar-select size-picker" }, se = ["value"], ce = [
	"aria-pressed",
	"aria-label",
	"title",
	"onClick"
], le = {
	class: "toolbar-select rgb-icon",
	title: "文字颜色"
}, B = ["value"], V = {
	class: "toolbar-select marker-icon narrow-highlight",
	title: "突出显示"
}, H = ["value"], U = {
	class: "toolbar-select narrow-alignment",
	title: "对齐方式"
}, ue = ["value"], de = { class: "format-extended" }, fe = [
	"aria-label",
	"title",
	"onClick"
], pe = {
	class: "editor-icon",
	viewBox: "0 0 24 24",
	"aria-hidden": "true"
}, me = ["href"], he = { class: "toolbar-menu-panel" }, ge = ["value"], _e = ["value"], ve = ["onClick"], ye = {
	class: "editor-icon",
	viewBox: "0 0 24 24",
	"aria-hidden": "true"
}, be = ["href"], xe = {
	key: 2,
	class: "toolbar-status",
	role: "status"
}, Se = [
	"contenteditable",
	"role",
	"aria-label",
	"aria-multiline",
	"aria-placeholder"
], W = {
	__name: "RichEditor",
	props: {
		body: {
			type: String,
			default: ""
		},
		format: {
			type: Array,
			default: null
		},
		preview: Boolean
	},
	emits: ["update"],
	setup(c, { expose: y, emit: b }) {
		let S = c, C = b, w = f(null), T = f(!0), E = f({}), O = f(null), j = f(null), M = f(""), N, P, F = [
			{
				name: "加粗",
				command: "bold",
				label: "B",
				style: "bold-icon"
			},
			{
				name: "斜体",
				command: "italic",
				label: "I",
				style: "italic-icon"
			},
			{
				name: "下划线",
				command: "underline",
				label: "U",
				style: "underline-icon"
			},
			{
				name: "删除线",
				command: "strikeThrough",
				label: "S",
				style: "strike-icon"
			}
		], I = [
			{
				name: "有序列表",
				command: "insertOrderedList",
				icon: "numbered"
			},
			{
				name: "无序列表",
				command: "insertUnorderedList",
				icon: "bullets"
			},
			{
				name: "减少缩进",
				command: "outdent",
				icon: "outdent"
			},
			{
				name: "增加缩进",
				command: "indent",
				icon: "indent"
			}
		], L = [
			"bold",
			"italic",
			"underline",
			"strikeThrough"
		], R = [
			["默认黑", "#222222"],
			["红色", "#b82121"],
			["橙色", "#a24b08"],
			["绿色", "#187745"],
			["蓝色", "#0964cd"],
			["紫色", "#6c49a8"]
		], z = [
			["浅黄", "#fff0a3"],
			["浅绿", "#d9f0e1"],
			["浅蓝", "#d8e9fd"],
			["移除高亮", "#ffffff"]
		], W = [
			["左对齐", "justifyLeft"],
			["居中", "justifyCenter"],
			["右对齐", "justifyRight"],
			["两端对齐", "justifyFull"]
		];
		function G() {
			let e = JSON.stringify([S.body, S.format]);
			w.value && e !== P && (P = e, N = void 0, j.value = null, M.value = "", Array.isArray(S.format) ? w.value.replaceChildren(...A(D(S.format))) : w.value.textContent = S.body);
		}
		function K() {
			let e = w.value.innerText.replace(/\u00a0/g, " "), t = k(w.value);
			P = JSON.stringify([e, t]), C("update", {
				body: e,
				bodyFormat: t
			}), q();
		}
		function q() {
			let e = window.getSelection();
			e?.rangeCount && w.value?.contains(e.anchorNode) && w.value.contains(e.focusNode) && (N = e.getRangeAt(0).cloneRange(), E.value = Object.fromEntries([...F, ...I].map((e) => [e.command, document.queryCommandState(e.command)])));
		}
		function J() {
			let e = window.getSelection(), t = e?.rangeCount && w.value.contains(e.anchorNode) && w.value.contains(e.focusNode) ? e.getRangeAt(0).cloneRange() : null;
			w.value.focus();
			let n = t || N;
			n && w.value.contains(n.startContainer) && w.value.contains(n.endContainer) ? (e.removeAllRanges(), e.addRange(n)) : Y();
		}
		function Y() {
			let e = document.createRange();
			e.selectNodeContents(w.value), e.collapse(!0);
			let t = window.getSelection();
			t.removeAllRanges(), t.addRange(e), q();
		}
		function X(e, t) {
			O.value?.open && (O.value.open = !1), J(), document.execCommand(e, !1, t), K();
		}
		function Z() {
			let e = window.getSelection();
			if (!j.value || !e?.rangeCount || e.isCollapsed || !w.value.contains(e.anchorNode) || !w.value.contains(e.focusNode)) return !1;
			for (let e of L) j.value[e] !== document.queryCommandState(e) && document.execCommand(e);
			return j.value = null, M.value = "已应用选中文字样式。", K(), !0;
		}
		function Ce() {
			if (j.value) {
				if (Z()) return;
				j.value = null, M.value = "";
			} else J(), j.value = Object.fromEntries(L.map((e) => [e, document.queryCommandState(e)])), M.value = "选取要应用样式的文字。", window.getSelection()?.collapseToEnd();
		}
		function Q(e) {
			j.value || (M.value = ""), O.value?.open && !O.value.contains(e.target) && (O.value.open = !1);
		}
		function $(e, t) {
			e.target.value && X(t, e.target.value), e.target.value = "";
		}
		function we(e) {
			e.preventDefault(), document.execCommand("insertText", !1, e.clipboardData.getData("text/plain"));
		}
		function Te(e) {
			X("insertText", e);
		}
		return g(() => [S.body, S.format], G), l(() => {
			G(), document.addEventListener("selectionchange", q), document.addEventListener("pointerdown", Q);
		}), u(() => {
			document.removeEventListener("selectionchange", q), document.removeEventListener("pointerdown", Q);
		}), y({
			focus: J,
			setSelectionRange: Y
		}), (l, u) => (d(), n("div", { class: s(["rich-editor", { "preview-mode": c.preview }]) }, [
			u[48] ||= i("<svg class=\"editor-symbols\" aria-hidden=\"true\"><symbol id=\"editor-undo\" viewBox=\"0 0 24 24\"><path d=\"M8 7 3 12l5 5M3 12h11a5 5 0 0 1 5 5\"></path></symbol><symbol id=\"editor-redo\" viewBox=\"0 0 24 24\"><path d=\"m16 7 5 5-5 5m5-5H10a5 5 0 0 0-5 5\"></path></symbol><symbol id=\"editor-brush\" viewBox=\"0 0 24 24\"><path d=\"M4.5 4h12a1.5 1.5 0 0 1 1.5 1.5v3A1.5 1.5 0 0 1 16.5 10h-12A1.5 1.5 0 0 1 3 8.5v-3A1.5 1.5 0 0 1 4.5 4ZM18 7h3v6H11v3m-1 0h3v5h-3z\"></path></symbol><symbol id=\"editor-erase\" viewBox=\"0 0 24 24\"><path d=\"m9 20-5-5a1.7 1.7 0 0 1 0-2.4L13 4a1.7 1.7 0 0 1 2.4 0L20 8.6a1.7 1.7 0 0 1 0 2.4l-9 9H9Zm-2-10 7 7m-3 3h10\"></path></symbol><symbol id=\"editor-caret\" viewBox=\"0 0 24 24\"><path d=\"m6 9 6 6 6-6\"></path></symbol><symbol id=\"editor-color\" viewBox=\"0 0 24 24\"><path d=\"m5 16 6-12 6 12m-9-5h6m-9 9h13\"></path></symbol><symbol id=\"editor-highlight\" viewBox=\"0 0 24 24\"><path d=\"m4 15 6 5 3-3m-9-2L15 4l5 5-7 8m-6-5 6 5M3 21h5\"></path></symbol><symbol id=\"editor-align\" viewBox=\"0 0 24 24\"><path d=\"M4 5h16M4 10h12M4 15h16M4 20h12\"></path></symbol><symbol id=\"editor-numbered\" viewBox=\"0 0 24 24\"><path d=\"M10 6h10M10 12h10M10 18h10M5 4v4m-1 0h2m-2 3h2v1l-2 2h2m-2 2h2v4H4m0-2h2\"></path></symbol><symbol id=\"editor-bullets\" viewBox=\"0 0 24 24\"><path d=\"M10 6h10M10 12h10M10 18h10M5 6h.1M5 12h.1M5 18h.1\"></path></symbol><symbol id=\"editor-indent\" viewBox=\"0 0 24 24\"><path d=\"M4 5h16m-9 5h9m-9 5h9M4 20h16M4 10l3 2.5-3 2.5\"></path></symbol><symbol id=\"editor-outdent\" viewBox=\"0 0 24 24\"><path d=\"M4 5h16m-9 5h9m-9 5h9M4 20h16m3-10-3 2.5 3 2.5\"></path></symbol><symbol id=\"editor-more\" viewBox=\"0 0 24 24\"><path d=\"M5 12h.1m6.9 0h.1m6.9 0h.1\"></path></symbol><symbol id=\"editor-image\" viewBox=\"0 0 24 24\"><path d=\"M4 5h16v14H4z M4 16l5-5 5 5 2-2 4 4m-5-9h.1\"></path></symbol></svg>", 1),
			c.preview ? t("", !0) : (d(), n("div", te, [
				r("button", {
					class: "rich-tool",
					type: "button",
					"aria-label": "撤销",
					title: "撤销",
					onMousedown: u[0] ||= v(() => {}, ["prevent"]),
					onClick: u[1] ||= (e) => X("undo")
				}, [...u[22] ||= [r("svg", {
					class: "editor-icon",
					viewBox: "0 0 24 24",
					"aria-hidden": "true"
				}, [r("use", { href: "#editor-undo" })], -1)]], 32),
				r("button", {
					class: "rich-tool",
					type: "button",
					"aria-label": "重做",
					title: "重做",
					onMousedown: u[2] ||= v(() => {}, ["prevent"]),
					onClick: u[3] ||= (e) => X("redo")
				}, [...u[23] ||= [r("svg", {
					class: "editor-icon",
					viewBox: "0 0 24 24",
					"aria-hidden": "true"
				}, [r("use", { href: "#editor-redo" })], -1)]], 32),
				u[24] ||= r("span", {
					class: "toolbar-divider",
					"aria-hidden": "true"
				}, null, -1),
				o(ee, {
					onInsert: Te,
					onImage: u[4] ||= (e) => X("insertImage", e),
					onToggleFormat: u[5] ||= (e) => T.value = !T.value
				})
			])),
			!c.preview && T.value ? (d(), n("div", ne, [
				r("button", {
					class: "rich-tool",
					type: "button",
					"aria-label": "格式刷",
					title: "格式刷",
					"aria-pressed": !!j.value,
					onMousedown: u[6] ||= v(() => {}, ["prevent"]),
					onClick: Ce
				}, [...u[25] ||= [r("svg", {
					class: "editor-icon",
					viewBox: "0 0 24 24",
					"aria-hidden": "true"
				}, [r("use", { href: "#editor-brush" })], -1)]], 40, re),
				r("button", {
					class: "rich-tool",
					type: "button",
					"aria-label": "清除格式",
					title: "清除格式",
					onMousedown: u[7] ||= v(() => {}, ["prevent"]),
					onClick: u[8] ||= (e) => X("removeFormat")
				}, [...u[26] ||= [r("svg", {
					class: "editor-icon",
					viewBox: "0 0 24 24",
					"aria-hidden": "true"
				}, [r("use", { href: "#editor-erase" })], -1)]], 32),
				u[46] ||= r("span", {
					class: "toolbar-divider",
					"aria-hidden": "true"
				}, null, -1),
				r("label", ie, [
					u[28] ||= r("span", { "aria-hidden": "true" }, "默认字体", -1),
					u[29] ||= r("svg", {
						class: "editor-icon caret",
						viewBox: "0 0 24 24",
						"aria-hidden": "true"
					}, [r("use", { href: "#editor-caret" })], -1),
					r("select", {
						"aria-label": "字体",
						onFocus: q,
						onChange: u[9] ||= (e) => $(e, "fontName")
					}, [u[27] ||= r("option", { value: "" }, "默认字体", -1), (d(!0), n(e, null, p(h(x), (e) => (d(), n("option", {
						key: e,
						value: e
					}, m(e === "Microsoft YaHei" ? "微软雅黑" : e === "monospace" ? "等宽字体" : e), 9, ae))), 128))], 32)
				]),
				r("label", oe, [
					u[31] ||= r("span", { "aria-hidden": "true" }, "字号", -1),
					u[32] ||= r("svg", {
						class: "editor-icon caret",
						viewBox: "0 0 24 24",
						"aria-hidden": "true"
					}, [r("use", { href: "#editor-caret" })], -1),
					r("select", {
						"aria-label": "字号",
						onFocus: q,
						onChange: u[10] ||= (e) => $(e, "fontSize")
					}, [u[30] ||= r("option", { value: "" }, "字号", -1), (d(), n(e, null, p([
						10,
						12,
						14,
						16,
						18,
						24,
						32
					], (e, t) => r("option", {
						key: e,
						value: t + 1
					}, m(e) + " px", 9, se)), 64))], 32)
				]),
				u[47] ||= r("span", {
					class: "toolbar-divider",
					"aria-hidden": "true"
				}, null, -1),
				(d(), n(e, null, p(F, (e) => r("button", {
					key: e.command,
					class: s(["rich-tool", e.style]),
					"aria-pressed": !!E.value[e.command],
					"aria-label": e.name,
					title: e.name,
					type: "button",
					onMousedown: u[11] ||= v(() => {}, ["prevent"]),
					onClick: (t) => X(e.command)
				}, m(e.label), 43, ce)), 64)),
				r("label", le, [
					u[34] ||= r("svg", {
						class: "editor-icon",
						viewBox: "0 0 24 24",
						"aria-hidden": "true"
					}, [r("use", { href: "#editor-color" })], -1),
					u[35] ||= r("svg", {
						class: "editor-icon caret",
						viewBox: "0 0 24 24",
						"aria-hidden": "true"
					}, [r("use", { href: "#editor-caret" })], -1),
					r("select", {
						"aria-label": "文字颜色",
						onFocus: q,
						onChange: u[12] ||= (e) => $(e, "foreColor")
					}, [u[33] ||= r("option", { value: "" }, "颜色", -1), (d(), n(e, null, p(R, ([e, t]) => r("option", {
						key: t,
						value: t
					}, m(e), 9, B)), 64))], 32)
				]),
				r("label", V, [
					u[37] ||= r("svg", {
						class: "editor-icon",
						viewBox: "0 0 24 24",
						"aria-hidden": "true"
					}, [r("use", { href: "#editor-highlight" })], -1),
					u[38] ||= r("svg", {
						class: "editor-icon caret",
						viewBox: "0 0 24 24",
						"aria-hidden": "true"
					}, [r("use", { href: "#editor-caret" })], -1),
					r("select", {
						"aria-label": "突出显示",
						onFocus: q,
						onChange: u[13] ||= (e) => $(e, "hiliteColor")
					}, [u[36] ||= r("option", { value: "" }, "高亮", -1), (d(), n(e, null, p(z, ([e, t]) => r("option", {
						key: t,
						value: t
					}, m(e), 9, H)), 64))], 32)
				]),
				r("label", U, [
					u[40] ||= r("svg", {
						class: "editor-icon",
						viewBox: "0 0 24 24",
						"aria-hidden": "true"
					}, [r("use", { href: "#editor-align" })], -1),
					u[41] ||= r("svg", {
						class: "editor-icon caret",
						viewBox: "0 0 24 24",
						"aria-hidden": "true"
					}, [r("use", { href: "#editor-caret" })], -1),
					r("select", {
						"aria-label": "对齐方式",
						onFocus: q,
						onChange: u[14] ||= (e) => $(e, e.target.value)
					}, [u[39] ||= r("option", { value: "" }, "对齐", -1), (d(), n(e, null, p(W, ([e, t]) => r("option", {
						key: t,
						value: t
					}, m(e), 9, ue)), 64))], 32)
				]),
				r("span", de, [u[42] ||= r("span", {
					class: "toolbar-divider",
					"aria-hidden": "true"
				}, null, -1), (d(), n(e, null, p(I, (e) => r("button", {
					key: e.command,
					class: "rich-tool",
					"aria-label": e.name,
					title: e.name,
					type: "button",
					onMousedown: u[15] ||= v(() => {}, ["prevent"]),
					onClick: (t) => X(e.command)
				}, [(d(), n("svg", pe, [r("use", { href: "#editor-" + e.icon }, null, 8, me)]))], 40, fe)), 64))]),
				r("details", {
					ref_key: "formatMenu",
					ref: O,
					class: "tool-menu format-overflow",
					onKeydown: u[20] ||= _((e) => {
						O.value.open = !1, O.value.querySelector("summary").focus();
					}, ["esc"])
				}, [r("summary", {
					class: "rich-tool",
					"aria-label": "更多正文格式",
					title: "更多正文格式",
					onMousedown: u[16] ||= v(() => {}, ["prevent"])
				}, [...u[43] ||= [r("svg", {
					class: "editor-icon",
					viewBox: "0 0 24 24",
					"aria-hidden": "true"
				}, [r("use", { href: "#editor-more" })], -1)]], 32), r("div", he, [
					r("select", {
						class: "overflow-alignment",
						"aria-label": "对齐方式",
						onChange: u[17] ||= (e) => $(e, e.target.value)
					}, [u[44] ||= r("option", { value: "" }, "对齐方式", -1), (d(), n(e, null, p(W, ([e, t]) => r("option", {
						key: t,
						value: t
					}, m(e), 9, ge)), 64))], 32),
					r("select", {
						class: "overflow-highlight",
						"aria-label": "突出显示",
						onChange: u[18] ||= (e) => $(e, "hiliteColor")
					}, [u[45] ||= r("option", { value: "" }, "突出显示", -1), (d(), n(e, null, p(z, ([e, t]) => r("option", {
						key: t,
						value: t
					}, m(e), 9, _e)), 64))], 32),
					(d(), n(e, null, p(I, (e) => r("button", {
						key: e.command,
						class: "rich-tool",
						type: "button",
						onMousedown: u[19] ||= v(() => {}, ["prevent"]),
						onClick: (t) => X(e.command)
					}, [(d(), n("svg", ye, [r("use", { href: "#editor-" + e.icon }, null, 8, be)])), a(m(e.name), 1)], 40, ve)), 64))
				])], 544)
			])) : t("", !0),
			!c.preview && M.value ? (d(), n("p", xe, m(M.value), 1)) : t("", !0),
			r("div", {
				ref_key: "editable",
				ref: w,
				class: "rich-canvas",
				contenteditable: !c.preview,
				role: c.preview ? "region" : "textbox",
				"aria-label": c.preview ? "正文预览" : "正文",
				"aria-multiline": c.preview ? void 0 : "true",
				"aria-placeholder": c.preview ? void 0 : "输入正文",
				"data-placeholder": "输入正文",
				onInput: K,
				onPaste: we,
				onDrop: u[21] ||= v(() => {}, ["prevent"]),
				onPointerup: Z
			}, null, 40, Se)
		], 2));
	}
};
// src/editor.js
function G(e) {
	if (!e) return "";
	let t = document.createElement("div");
	return t.append(...A(D(e))), t.innerHTML;
}
function K(e) {
	if (!e) return null;
	let t = new DOMParser().parseFromString(e, "text/html");
	return k(t.body.children.length === 1 && t.body.firstElementChild?.localName === "div" ? t.body.firstElementChild : t.body);
}
export { W as RichEditor, K as draftFormat, G as serializeFormat };
