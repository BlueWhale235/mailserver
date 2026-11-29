<script setup>
import { reactive } from 'vue';
import MailIcon from './MailIcon.vue';

const props = defineProps({ mailbox: { type: Object, required: true }, shortcut: String });
const emit = defineEmits(['search']);
const draft = reactive({ ...props.mailbox.query, scope: props.mailbox.query.scope ?? 'folder' });
const searchFields = [['主题', 'subject'], ['发件人', 'from'], ['收件人', 'recipient']];
const dateFields = [['起始日期（UTC）', 'since'], ['结束日期（UTC）', 'until']];

function submitSearch() {
    const url = new URL(props.mailbox.clearUrl, window.location.origin);
    url.searchParams.set('search', 'true');
    for (const key of ['scope', 'keyword', 'subject', 'from', 'recipient', 'unread', 'since', 'until']) {
        if (draft[key]) url.searchParams.set(key, draft[key]);
    }
    emit('search', url);
}
</script>

<template>
    <form class="search" role="search" aria-label="邮件搜索" @submit.prevent="submitSearch">
        <div class="search-row">
            <button class="button quiet search-submit" type="submit" aria-label="搜索" title="搜索">
                <MailIcon name="search" />
            </button>
            <input v-model="draft.keyword" type="search" name="keyword" maxlength="200"
                   placeholder="搜索邮件" aria-label="关键词" aria-keyshortcuts="Control+k Meta+k">
            <kbd class="search-shortcut" aria-hidden="true">{{ shortcut }}</kbd>
            <details class="advanced-search">
                <summary class="button quiet" :class="{ 'has-filters': mailbox.query.hasFilters }"
                         aria-label="高级搜索" title="高级搜索"><MailIcon name="filter" /></summary>
                <div class="advanced-panel">
                    <h2>高级搜索</h2>
                    <label class="scope-field">
                        搜索范围
                        <select v-model="draft.scope" name="scope">
                            <option value="folder">当前文件夹</option>
                            <option value="mailbox">整个邮箱</option>
                        </select>
                    </label>
                    <div class="filters">
                        <label v-for="[label, name] in searchFields" :key="name">
                            {{ label }}<input v-model="draft[name]" :name="name" type="text" maxlength="200">
                        </label>
                        <label>
                            阅读状态
                            <select v-model="draft.unread" name="unread">
                                <option value="">全部</option>
                                <option value="unread">未读</option>
                                <option value="read">已读</option>
                            </select>
                        </label>
                        <label v-for="[label, name] in dateFields" :key="name">
                            {{ label }}<input v-model="draft[name]" :name="name" type="date">
                        </label>
                    </div>
                    <div class="advanced-actions">
                        <a :href="mailbox.clearUrl" class="text-link" data-mail-link>清除条件</a>
                        <button type="submit" class="button primary">应用筛选</button>
                    </div>
                </div>
            </details>
        </div>
    </form>
</template>
