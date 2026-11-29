<script setup>
import { computed } from 'vue';
import MailIcon from './MailIcon.vue';
import MessageAvatar from './MessageAvatar.vue';
import { utcTimestamp } from './mail-format.js';

const props = defineProps({ reader: Object });
const headers = computed(() => {
    const reader = props.reader;
    if (!reader) return [];
    return [['发件人', reader.from || '未知发件人'], ['收件人', reader.to], ['抄送', reader.cc], ['邮件大小', reader.size]]
        .filter(([, value]) => value);
});
</script>

<template>
    <section v-if="reader" class="reader" aria-labelledby="reader-title" tabindex="-1">
        <div class="reader-toolbar">
            <a :href="reader.returnUrl" class="button quiet reader-back" title="返回邮件列表" data-mail-link>返回邮件列表</a>
            <span class="reader-folder">{{ reader.folder }}</span>
        </div>
        <article class="reader-content">
            <h1 id="reader-title">{{ reader.subject || '（无主题）' }}</h1>
            <div class="envelope">
                <div class="envelope-row">
                    <MessageAvatar :sender="reader.sender" class="sender-avatar" />
                    <div class="envelope-sender">
                        <strong :title="reader.from">{{ reader.sender }}</strong>
                        <span v-if="reader.to" class="envelope-recipient" :title="reader.to">发送至 {{ reader.to }}</span>
                    </div>
                    <time :datetime="reader.date">{{ utcTimestamp(reader.date) }}</time>
                </div>
                <div class="envelope-controls">
                    <details>
                        <summary class="text-link">邮件详情</summary>
                        <dl class="envelope-fields">
                            <template v-for="[label, value] in headers" :key="label">
                                <dt>{{ label }}</dt><dd>{{ value }}</dd>
                            </template>
                        </dl>
                    </details>
                    <a v-if="reader.attachments.length" class="text-link attachment-jump" href="#attachments">
                        {{ reader.attachments.length }} 个附件
                    </a>
                </div>
            </div>
            <div class="message-body">
                <p v-if="reader.bodyTruncated" class="notice">正文超出显示上限，已截断。</p>
                <template v-if="reader.htmlDocument">
                    <p class="privacy-note">邮件中的远程图片已阻止。</p>
                    <iframe class="mail-html" title="邮件正文" sandbox="" :srcdoc="reader.htmlDocument"></iframe>
                </template>
                <pre v-else-if="reader.textBody.trim()" class="mail-text">{{ reader.textBody }}</pre>
                <p v-else class="empty-list">此邮件没有可显示的正文。</p>
            </div>
            <section v-if="reader.attachments.length" id="attachments" class="attachments" aria-labelledby="attachments-heading">
                <h2 id="attachments-heading">附件 <span>{{ reader.attachments.length }}</span></h2>
                <ul>
                    <li v-for="file in reader.attachments" :key="file.id">
                        <a :href="file.url" class="attachment" download :title="file.name" :aria-label="'下载 ' + file.name">
                            <span class="attachment-icon" aria-hidden="true"></span><span class="attachment-name">{{ file.name }}</span>
                        </a>
                    </li>
                </ul>
            </section>
        </article>
    </section>
    <section v-else class="reading-placeholder" aria-label="阅读区">
        <div class="empty-mail" aria-hidden="true"><MailIcon name="inbox" /></div>
        <h2>选择一封邮件</h2>
    </section>
</template>
