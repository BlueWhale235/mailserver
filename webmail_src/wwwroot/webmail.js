import { createApp, h, nextTick, onMounted, onUnmounted, ref, shallowRef } from './vendor/vue.runtime-3.5.42.js';
import { brand, mailLink, MailboxView } from './mailbox-view.js';

const csrfHeader = 'X-Webmail-CSRF';
const sidebarKey = 'webmail-sidebar-collapsed';
const sessionApi = '/api/webmail/session';

function sidebarPreference() {
    try {
        return sessionStorage.getItem(sidebarKey) === 'true';
    } catch {
        return false;
    }
}

class ApiError extends Error {
    constructor(status, data) {
        super(data?.message ?? data?.title ?? (status === 429 ? '请求过于频繁，请稍后重试。' : '暂时无法处理请求，请稍后重试。'));
        this.status = status;
        this.expired = data?.expired === true;
    }
}

async function api(path, options) {
    const response = await fetch(path, options);
    if (response.status === 204) return null;
    const contentType = response.headers.get('Content-Type') ?? '';
    const data = /\bjson\b/i.test(contentType) ? await response.json() : null;
    if (!response.ok || !data) throw new ApiError(response.status, data);
    return data;
}

function localUrl(path) {
    return new URL(path, window.location.origin);
}

function isMailboxUrl(url) {
    return url.origin === window.location.origin && /^\/mail(?:\/-?\d+)?\/?$/i.test(url.pathname);
}

function returnTarget(url) {
    const value = url.searchParams.get('returnTo');
    const target = value && URL.canParse(value, url) ? new URL(value, url) : null;
    return target && isMailboxUrl(target) ? target : localUrl('/mail');
}

function loginUrl(target, expired) {
    const url = localUrl('/login');
    if (routeKey(target) !== '/mail') url.searchParams.set('returnTo', target.pathname + target.search + target.hash);
    if (expired) url.searchParams.set('expired', 'true');
    return url;
}

function routeKey(url) {
    return url.pathname + url.search;
}

function loginView(onSubmit, busy, message) {
    return h('main', { class: 'login-shell' }, [
        h('header', { class: 'login-header' }, brand('MailServer 邮箱')),
        h('section', { class: 'login-card', 'aria-labelledby': 'login-title' }, [
            h('h1', { id: 'login-title' }, '登录邮箱'),
            h('p', { class: 'login-hint' }, '使用邮箱管理员为你开通的账号。'),
            message ? h('p', { class: 'notice', role: 'alert' }, message) : null,
            h('form', { class: 'login-form', onSubmit }, [
                h('label', ['邮箱地址', h('input', {
                    name: 'address', type: 'text', inputmode: 'email', autocomplete: 'username',
                    autocapitalize: 'none', spellcheck: 'false', maxlength: 320, placeholder: 'name@example.com', required: true
                })]),
                h('label', ['密码', h('input', {
                    type: 'password', name: 'password', autocomplete: 'current-password', maxlength: 1024, required: true
                })]),
                h('button', { class: 'button primary', type: 'submit', disabled: busy }, busy ? '正在登录…' : '登录')
            ])
        ])
    ]);
}

function errorView(message, hasSession) {
    return h('main', { class: 'login-shell' }, h('section', { class: 'login-card' }, [
        brand('MailServer 邮箱'),
        h('h1', '请求失败'),
        h('p', { class: 'notice', role: 'alert' }, message),
        mailLink(hasSession ? '/mail' : '/login', 'button secondary', hasSession ? '返回邮件列表' : '返回登录')
    ]));
}

createApp({
    setup() {
        const desktop = window.matchMedia('(width > 50rem)');
        const shortcut = /Mac|iPhone|iPad/.test(navigator.platform) ? '⌘ K' : 'Ctrl K';
        const screen = ref('loading');
        const loading = ref(false);
        const readerLoading = ref(false);
        const formBusy = ref(false);
        const collapsed = ref(sidebarPreference());
        const mailbox = shallowRef(null);
        const notice = ref('');
        const announcement = ref('');
        const positions = new Map();

        let csrfToken;
        let pending;
        let renderedUrl = new URL(window.location.href);
        let scroll = { list: 0, reader: 0, folderTop: 0, folderLeft: 0 };

        const select = selector => document.querySelector(selector);

        function historyUrl(url, mode) {
            if (mode !== 'pop' && url.href !== window.location.href) {
                if (mode === 'replace') history.replaceState(null, '', url);
                else history.pushState(null, '', url);
            }
            renderedUrl = url;
        }

        function savePosition() {
            const list = select('.list-scroll');
            const folders = select('.folders');
            if (list?.getClientRects().length) scroll.list = list.scrollTop;
            if (folders?.getClientRects().length) {
                scroll.folderTop = folders.scrollTop;
                scroll.folderLeft = folders.scrollLeft;
            }
            scroll.reader = select('.reader')?.scrollTop ?? 0;
            positions.set(routeKey(renderedUrl), { ...scroll });
            if (positions.size > 60) positions.delete(positions.keys().next().value);
        }

        async function showMailbox(data, url, options, controller) {
            const previous = mailbox.value;
            const showingMailbox = screen.value === 'mailbox';
            const sameAccount = !previous || previous.address === data.address;
            if (!sameAccount) {
                positions.clear();
                scroll = { list: 0, reader: 0, folderTop: 0, folderLeft: 0 };
            } else if (showingMailbox && !readerLoading.value) {
                savePosition();
            }
            const sameList = showingMailbox && previous?.listUrl === data.listUrl && sameAccount;
            const restored = options.mode === 'pop' ? positions.get(routeKey(url)) : null;
            scroll = {
                list: restored?.list ?? (sameList ? scroll.list : 0),
                reader: restored?.reader ?? 0,
                folderTop: restored?.folderTop ?? scroll.folderTop,
                folderLeft: restored?.folderLeft ?? scroll.folderLeft
            };
            mailbox.value = data;
            csrfToken = data.csrfToken;
            notice.value = '';
            screen.value = 'mailbox';
            readerLoading.value = false;
            historyUrl(url, options.mode);
            document.title = `${data.title} · MailServer 邮箱`;
            announcement.value = data.title;
            await nextTick();
            if (pending !== controller) return;

            const list = select('.list-scroll');
            const folders = select('.folders');
            const reader = select('.reader');
            list.scrollTop = scroll.list;
            folders.scrollTo({ top: scroll.folderTop, left: scroll.folderLeft });
            if (reader) reader.scrollTop = scroll.reader;
            if (options.focus === 'list') select('.advanced-search').open = false;
            if (reader && (!desktop.matches || options.focus === 'reader' || options.mode === 'pop')) {
                reader.focus({ preventScroll: true });
            } else if (options.focus === 'list' || options.mode === 'pop') {
                select('#mail-list-title')?.focus({ preventScroll: true });
            }
            if (reader && desktop.matches && !sameList && !restored) {
                select('.message-row[aria-current="page"]')?.scrollIntoView({ block: 'nearest' });
            }
            if (url.hash === '#attachments') select('#attachments')?.scrollIntoView({ block: 'start' });
        }

        async function navigate(url, options = {}) {
            if (url.pathname === '/') {
                url = localUrl('/mail');
                options = { ...options, mode: 'replace' };
            }
            pending?.abort();
            if (options.mode === 'pop' && routeKey(url) === routeKey(renderedUrl)) {
                pending = undefined;
                loading.value = false;
                readerLoading.value = false;
                return;
            }

            const controller = new AbortController();
            const opensAnotherMessage = isMailboxUrl(url) && url.pathname !== '/mail' && url.pathname !== renderedUrl.pathname;
            if (opensAnotherMessage && screen.value === 'mailbox' && !readerLoading.value) savePosition();
            readerLoading.value = opensAnotherMessage;
            pending = controller;
            loading.value = true;
            announcement.value = '';
            const login = /^\/login\/?$/i.test(url.pathname);
            try {
                if (login) {
                    const session = await api(sessionApi, { signal: controller.signal });
                    if (pending !== controller) return;
                    if (session.authenticated) return await navigate(returnTarget(url), { mode: 'replace' });
                    csrfToken = session.csrfToken;
                    mailbox.value = null;
                    positions.clear();
                    scroll = { list: 0, reader: 0, folderTop: 0, folderLeft: 0 };
                    notice.value = session.expired || url.searchParams.get('expired') === 'true' ? '会话已结束，请重新登录。' : '';
                    screen.value = 'login';
                    historyUrl(url, options.mode);
                    document.title = '登录 · MailServer 邮箱';
                } else if (isMailboxUrl(url)) {
                    const data = await api('/api/webmail' + url.pathname + url.search, { signal: controller.signal });
                    if (pending === controller) await showMailbox(data, url, options, controller);
                }
            } catch (error) {
                if (pending !== controller) return;
                if (!login && error.status === 401) return await navigate(loginUrl(url, error.expired), { mode: 'replace' });
                notice.value = error instanceof ApiError ? error.message : '无法连接邮件服务，请稍后重试。';
                screen.value = 'error';
                historyUrl(url, options.mode);
                document.title = '请求失败 · MailServer 邮箱';
                announcement.value = '请求失败';
            } finally {
                if (pending === controller) {
                    pending = undefined;
                    loading.value = false;
                    readerLoading.value = false;
                }
            }
        }

        async function signIn(event) {
            event.preventDefault();
            if (formBusy.value) return;
            const form = event.currentTarget;
            const fields = new FormData(form);
            formBusy.value = true;
            notice.value = '';
            try {
                await api(sessionApi, {
                    method: 'POST', headers: { 'Content-Type': 'application/json', [csrfHeader]: csrfToken },
                    body: JSON.stringify({ address: fields.get('address'), password: fields.get('password') })
                });
                await navigate(returnTarget(renderedUrl), { mode: 'replace' });
            } catch (error) {
                form.elements.password.value = '';
                notice.value = error instanceof ApiError ? error.message : '无法连接邮件服务，请稍后重试。';
                if (error.status === 400) {
                    try { csrfToken = (await api(sessionApi)).csrfToken; } catch { /* Leave the form available for retry. */ }
                }
            } finally {
                formBusy.value = false;
            }
        }

        async function signOut() {
            if (formBusy.value) return;
            pending?.abort();
            pending = undefined;
            loading.value = false;
            formBusy.value = true;
            notice.value = '';
            try {
                await api(sessionApi, { method: 'DELETE', headers: { [csrfHeader]: csrfToken } });
                await navigate(localUrl('/login'), { mode: 'replace' });
            } catch (error) {
                notice.value = error instanceof ApiError ? error.message : '无法连接邮件服务，请稍后重试。';
            } finally {
                formBusy.value = false;
            }
        }

        function toggleSidebar() {
            collapsed.value = !collapsed.value;
            try {
                sessionStorage.setItem(sidebarKey, String(collapsed.value));
            } catch {
                // The current page retains the preference.
            }
        }

        function onClick(event) {
            if (!(event.target instanceof Element)) return;
            if (select('dialog[open]')) return;
            const advanced = select('.advanced-search');
            if (advanced?.open && !advanced.contains(event.target)) advanced.open = false;
            if (event.defaultPrevented || event.button !== 0 ||
                event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
            const link = event.target.closest('a[data-mail-link]');
            if (!link || link.hasAttribute('download') || (link.target && link.target !== '_self')) return;
            const url = new URL(link.href);
            if ((!isMailboxUrl(url) && url.href !== localUrl('/login').href) || url.hash) return;
            event.preventDefault();
            if (formBusy.value) return;
            const focus = link.hasAttribute('data-message-id')
                ? (event.detail === 0 ? 'reader' : undefined)
                : 'list';
            void navigate(url, { focus });
        }

        function onKeyDown(event) {
            if (select('dialog[open]')) return;
            const advanced = select('.advanced-search');
            if (event.key === 'Escape' && advanced?.open) {
                advanced.open = false;
                advanced.querySelector('summary').focus();
            }
            const input = select('input[type="search"]');
            if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k' && input?.getClientRects().length) {
                event.preventDefault();
                input.focus();
            }
        }

        function onPopState() {
            void navigate(new URL(window.location.href), { mode: 'pop' });
        }

        onMounted(() => {
            document.addEventListener('click', onClick);
            document.addEventListener('keydown', onKeyDown);
            window.addEventListener('popstate', onPopState);
            void navigate(renderedUrl, { mode: 'replace' });
        });

        onUnmounted(() => {
            pending?.abort();
            document.removeEventListener('click', onClick);
            document.removeEventListener('keydown', onKeyDown);
            window.removeEventListener('popstate', onPopState);
        });

        function view() {
            if (screen.value === 'mailbox') {
                return h(MailboxView, {
                    key: mailbox.value.address, mailbox: mailbox.value, busy: loading.value, readerLoading: readerLoading.value, collapsed: collapsed.value,
                    reload: path => navigate(localUrl(path || window.location.href), { mode: 'replace' }),
                    toggleSidebar, shortcut, submitSearch: url => void navigate(url, { focus: 'list' }),
                    signOut, signingOut: formBusy.value
                });
            }
            if (screen.value === 'login') return loginView(signIn, formBusy.value, notice.value);
            if (screen.value === 'error') return errorView(notice.value, mailbox.value !== null);
            return h('main', { class: 'app-startup' }, brand('MailServer 邮箱'));
        }

        return () => [
            view(),
            loading.value ? h('div', { class: 'mail-loading', 'aria-hidden': 'true' }) : null,
            screen.value === 'mailbox' && notice.value ? h('p', { class: 'notice app-notice', role: 'alert' }, notice.value) : null,
            h('span', { class: 'sr-only', role: 'status' }, loading.value ? '正在加载邮箱' : announcement.value)
        ];
    }
}).mount('#app');
