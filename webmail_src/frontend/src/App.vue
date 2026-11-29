<script setup>
import { nextTick, onMounted, onUnmounted, ref, shallowRef } from 'vue';
import BrandMark from './BrandMark.vue';
import ComposeDialog from './ComposeDialog.vue';
import MailboxView from './MailboxView.vue';
import ProtocolNotice from './ProtocolNotice.vue';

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
        this.diagnostic = data?.diagnostic;
        this.traceId = data?.traceId;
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
    return url.origin === window.location.origin && /^\/mail(?:\/[\da-f]{8}(?:-[\da-f]{4}){3}-[\da-f]{12})?\/?$/i.test(url.pathname);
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

const desktop = window.matchMedia('(width > 50rem)');
const shortcut = /Mac|iPhone|iPad/.test(navigator.platform) ? '⌘ K' : 'Ctrl K';
const screen = ref('loading');
const loading = ref(false);
const formBusy = ref(false);
const collapsed = ref(sidebarPreference());
const mailbox = shallowRef(null);
const notice = ref(null);
const composing = ref(false);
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
    } else if (showingMailbox) {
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
    notice.value = null;
    screen.value = 'mailbox';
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
        return;
    }

    const controller = new AbortController();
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
            composing.value = false;
            notice.value = session.expired || url.searchParams.get('expired') === 'true' ? new Error('会话已结束，请重新登录。') : null;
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
        notice.value = error instanceof ApiError ? error : new Error('无法连接邮件服务，请稍后重试。');
        screen.value = 'error';
        historyUrl(url, options.mode);
        document.title = '请求失败 · MailServer 邮箱';
        announcement.value = '请求失败';
    } finally {
        if (pending === controller) {
            pending = undefined;
            loading.value = false;
        }
    }
}

async function signIn(event) {
    if (formBusy.value) return;
    const form = event.currentTarget;
    const fields = new FormData(form);
    formBusy.value = true;
    notice.value = null;
    try {
        await api(sessionApi, {
            method: 'POST', headers: { 'Content-Type': 'application/json', [csrfHeader]: csrfToken },
            body: JSON.stringify({ address: fields.get('address'), password: fields.get('password') })
        });
        await navigate(returnTarget(renderedUrl), { mode: 'replace' });
    } catch (error) {
        form.elements.password.value = '';
        notice.value = error instanceof ApiError ? error : new Error('无法连接邮件服务，请稍后重试。');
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
    notice.value = null;
    try {
        await api(sessionApi, { method: 'DELETE', headers: { [csrfHeader]: csrfToken } });
        await navigate(localUrl('/login'), { mode: 'replace' });
    } catch (error) {
        notice.value = error instanceof ApiError ? error : new Error('无法连接邮件服务，请稍后重试。');
    } finally {
        formBusy.value = false;
    }
}

function searchContacts(query, offset, signal) {
    const params = new URLSearchParams({ query, offset });
    return api('/api/webmail/contacts?' + params, { signal });
}

async function submitMessage(message, files) {
    const body = new FormData();
    body.append('message', JSON.stringify(message));
    for (const file of files) body.append('attachments', file);
    try {
        return await api('/api/webmail/submissions', { method: 'POST', headers: { [csrfHeader]: csrfToken }, body });
    } catch (error) {
        if (error instanceof ApiError) {
            if (error.status === 401) error.message = '会话已结束，请保留当前邮件内容后重新登录。';
            if (error.status >= 500 && !error.diagnostic)
                error.message = '无法确认邮件是否已被接收。请先检查已发送文件夹，再决定是否重试。';
            throw error;
        }
        throw new Error('连接中断，无法确认邮件是否已被接收。请先检查已发送文件夹，再决定是否重试。');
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
    if (composing.value) return;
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
</script>

<template>
    <MailboxView
        v-if="screen === 'mailbox'"
        :key="mailbox.address"
        :mailbox="mailbox"
        :busy="loading"
        :collapsed="collapsed"
        :shortcut="shortcut"
        :signing-out="formBusy"
        @toggle-sidebar="toggleSidebar"
        @search="navigate($event, { focus: 'list' })"
        @sign-out="signOut"
        @compose="composing = true"
    />
    <main v-else-if="screen === 'login'" class="login-shell">
        <header class="login-header"><BrandMark name="MailServer 邮箱" /></header>
        <section class="login-card" aria-labelledby="login-title">
            <h1 id="login-title">登录邮箱</h1>
            <p class="login-hint">使用邮箱管理员为你开通的账号。</p>
            <ProtocolNotice :error="notice" />
            <form class="login-form" @submit.prevent="signIn">
                <label>
                    邮箱地址
                    <input name="address" type="text" inputmode="email" autocomplete="username" autocapitalize="none"
                           spellcheck="false" maxlength="320" placeholder="name@example.com" required>
                </label>
                <label>
                    密码
                    <input name="password" type="password" autocomplete="current-password" maxlength="1024" required>
                </label>
                <button class="button primary" type="submit" :disabled="formBusy">{{ formBusy ? '正在登录…' : '登录' }}</button>
            </form>
        </section>
    </main>
    <main v-else-if="screen === 'error'" class="login-shell">
        <section class="login-card">
            <BrandMark name="MailServer 邮箱" />
            <h1>请求失败</h1>
            <ProtocolNotice :error="notice" />
            <a :href="mailbox ? '/mail' : '/login'" class="button secondary" data-mail-link>
                {{ mailbox ? '返回邮件列表' : '返回登录' }}
            </a>
        </section>
    </main>
    <main v-else class="app-startup"><BrandMark name="MailServer 邮箱" /></main>

    <ComposeDialog
        v-if="screen === 'mailbox' && composing"
        :key="mailbox.address"
        :address="mailbox.address"
        :search-contacts="searchContacts"
        :submit-message="submitMessage"
        @close="composing = false"
    />
    <div v-if="loading" class="mail-loading" aria-hidden="true"></div>
    <div v-if="screen === 'mailbox' && notice" class="app-notice"><ProtocolNotice :error="notice" /></div>
    <span class="sr-only" role="status">{{ loading ? '正在加载邮箱' : announcement }}</span>
</template>
