<script setup>
import { computed } from 'vue';
import BrandMark from './BrandMark.vue';
import MailIcon from './MailIcon.vue';
import MessageAvatar from './MessageAvatar.vue';
import MessageReader from './MessageReader.vue';
import SearchBar from './SearchBar.vue';
import { utcTimestamp } from './mail-format.js';

const props = defineProps({
    mailbox: { type: Object, required: true },
    busy: Boolean,
    collapsed: Boolean,
    shortcut: String,
    signingOut: Boolean,
});
const emit = defineEmits(['toggle-sidebar', 'search', 'sign-out', 'compose']);
const management = new Set(['archive', 'junk', 'trash']);
const folders = computed(() => [
    ['文件夹', props.mailbox.folders.filter(folder => !management.has(folder.icon))],
    ['管理', props.mailbox.folders.filter(folder => management.has(folder.icon))]
].filter(([, items]) => items.length));

const listContext = computed(() => {
    const { folders, selectedFolder, query } = props.mailbox;
    const folder = folders.find(item => item.id === selectedFolder);
    if (query.search) return query.scope === 'mailbox' ? '整个邮箱' : folder?.name ?? '当前文件夹';
    return folder ? `${folder.totalCount} 封 · ${folder.unreadCount} 未读` : '';
});

function dateLabel(day, today, yesterday) {
    if (day === today) return '今天';
    if (day === yesterday) return '昨天';
    const [year, month, date] = day.split('-');
    return `${year === today.slice(0, 4) ? '' : year + '年'}${Number(month)}月${Number(date)}日`;
}

const messageGroups = computed(() => {
    const groups = new Map();
    for (const message of props.mailbox.messages) {
        const day = message.date.slice(0, 10);
        if (!groups.has(day)) groups.set(day, []);
        groups.get(day).push(message);
    }
    const now = Date.now();
    const today = new Date(now).toISOString().slice(0, 10);
    const yesterday = new Date(now - 86_400_000).toISOString().slice(0, 10);
    return [...groups].map(([day, messages]) => ({ day, messages, label: dateLabel(day, today, yesterday) }));
});

const emptyListText = computed(() => {
    if (!props.mailbox.query.search) return '此文件夹暂无邮件。';
    return props.mailbox.nextUrl ? '本批邮件没有匹配结果，可继续搜索较早的邮件。' : '没有符合条件的邮件。';
});
</script>

<template>
    <div class="mail-shell" :class="{ 'has-reader': mailbox.reader, 'sidebar-collapsed': collapsed }">
        <aside id="mail-sidebar" class="sidebar">
            <header class="sidebar-header">
                <BrandMark link />
                <div class="account">
                    <span class="account-address" :title="mailbox.address">{{ mailbox.address }}</span>
                </div>
            </header>
            <nav class="folders" aria-label="邮件文件夹">
                <div v-for="[name, items] in folders" :key="name" class="folder-group">
                    <h2>{{ name }}</h2>
                    <a v-for="folder in items" :key="folder.id" :href="folder.url" :title="folder.name"
                       class="folder" :class="{ selected: folder.id === mailbox.selectedFolder }"
                       :aria-current="folder.id === mailbox.selectedFolder ? 'page' : undefined" data-mail-link>
                        <MailIcon :name="folder.icon" class="folder-icon" />
                        <span class="folder-name">{{ folder.name }}</span>
                        <span v-if="folder.unreadCount > 0" class="unread-count" :aria-label="folder.unreadCount + ' 封未读'">
                            {{ folder.unreadCount }}
                        </span>
                    </a>
                </div>
            </nav>
            <form class="signout" @submit.prevent="emit('sign-out')">
                <button class="button quiet" type="submit" :disabled="signingOut" aria-label="退出登录" title="退出登录">
                    <MailIcon name="signout" /><span class="signout-label">退出登录</span>
                </button>
            </form>
        </aside>
        <main class="mail-desk" :aria-busy="String(busy)">
            <section class="message-panel" aria-labelledby="mail-list-title">
                <header class="list-heading">
                    <button class="button quiet sidebar-toggle" type="button" aria-controls="mail-sidebar"
                            :aria-expanded="String(!collapsed)" aria-label="切换文件夹侧栏" title="切换文件夹侧栏"
                            @click="emit('toggle-sidebar')"><MailIcon name="sidebar" /></button>
                    <h1 id="mail-list-title" tabindex="-1">{{ mailbox.listTitle }}</h1>
                    <p v-if="listContext" class="list-context">{{ listContext }}</p>
                    <button class="button primary" type="button" @click="emit('compose')">写邮件</button>
                    <a v-if="mailbox.query.search" :href="mailbox.clearUrl" class="text-link" data-mail-link>清除搜索</a>
                </header>
                <SearchBar :key="mailbox.listUrl" :mailbox="mailbox" :shortcut="shortcut" @search="emit('search', $event)" />
                <div class="list-scroll">
                    <p v-if="!mailbox.messages.length" class="empty-list">{{ emptyListText }}</p>
                    <div v-for="group in messageGroups" :key="group.day" class="message-group">
                        <h2>{{ group.label }}</h2>
                        <ul class="messages" :aria-label="group.label">
                            <li v-for="message in group.messages" :key="message.id">
                                <a :href="message.url" class="message-row"
                                   :class="{ unread: message.unread, active: message.id === mailbox.reader?.id }"
                                   :aria-current="message.id === mailbox.reader?.id ? 'page' : undefined"
                                   :data-message-id="message.id" data-mail-link>
                                    <MessageAvatar :sender="message.sender" :unread="message.unread" class="message-avatar" />
                                    <span class="message-copy">
                                        <span class="message-from" :title="message.from">
                                            <span v-if="message.unread" class="sr-only">未读：</span>{{ message.sender }}
                                        </span>
                                        <span class="message-subject">{{ message.subject || '（无主题）' }}</span>
                                    </span>
                                    <span class="message-meta">
                                        <time :datetime="message.date" :title="utcTimestamp(message.date)">{{ message.date.slice(11, 16) }}</time>
                                        <span v-if="mailbox.query.search && mailbox.query.scope === 'mailbox'"
                                              class="message-folder" :title="message.folder">{{ message.folder }}</span>
                                    </span>
                                </a>
                            </li>
                        </ul>
                    </div>
                </div>
                <nav v-if="mailbox.nextUrl || mailbox.firstUrl" class="pagination" aria-label="邮件分页">
                    <a v-if="mailbox.firstUrl" :href="mailbox.firstUrl" class="button secondary" data-mail-link>回到第一页</a>
                    <a v-if="mailbox.nextUrl" :href="mailbox.nextUrl" class="button secondary" data-mail-link>
                        {{ mailbox.query.search ? '继续搜索' : '下一页' }}
                    </a>
                </nav>
            </section>
            <MessageReader :key="mailbox.reader ? mailbox.reader.id + '|' + mailbox.listUrl : null"
                           :reader="mailbox.reader" />
        </main>
    </div>
</template>
