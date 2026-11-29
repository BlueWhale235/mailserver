<script setup>
import { onMounted, reactive, ref, watch } from 'vue';
import ProtocolNotice from './ProtocolNotice.vue';
import RecipientField from './RecipientField.vue';
import { recipientFields, sizeLabel, splitAddresses } from './compose-format.js';

const props = defineProps({
    address: { type: String, required: true },
    searchContacts: { type: Function, required: true },
    submitMessage: { type: Function, required: true },
});
const emit = defineEmits(['close']);
const attachmentLimit = 25 * 1024 * 1024;

const dialog = ref(null);
const sending = ref(false);
const result = ref(null);
const error = ref(null);
const form = reactive({ to: [], cc: [], bcc: [], subject: '', textBody: '' });
const draft = reactive({ to: '', cc: '', bcc: '' });
const files = ref([]);
const directory = ref(false);
const directoryQuery = ref('');
const directoryOffset = ref(0);
const contacts = ref([]);
const hasMore = ref(false);
const picked = ref([]);
const directoryError = ref(null);

onMounted(() => dialog.value.showModal());
function close() { if (!sending.value) emit('close'); }
watch([directory, directoryQuery, directoryOffset], ([visible, query, offset], _, invalidate) => {
    if (!visible) return;
    contacts.value = [];
    picked.value = [];
    hasMore.value = false;
    directoryError.value = null;
    const controller = new AbortController();
    const timer = setTimeout(async () => {
        try {
            const result = await props.searchContacts(query, offset, controller.signal);
            if (!controller.signal.aborted) {
                contacts.value = result.addresses;
                hasMore.value = result.hasMore;
            }
        } catch (failure) {
            if (!controller.signal.aborted) directoryError.value = failure;
        }
    }, 160);
    invalidate(() => { clearTimeout(timer); controller.abort(); });
});

function addRecipients(field, addresses) {
    const known = new Set(form[field].map(address => address.toLowerCase()));
    for (const address of addresses) {
        if (!known.has(address.toLowerCase())) {
            form[field].push(address);
            known.add(address.toLowerCase());
        }
    }
}

function addFiles(event) {
    const items = [...files.value, ...event.target.files];
    event.target.value = '';
    if (items.length > 10 || items.reduce((size, file) => size + file.size, 0) > attachmentLimit) {
        error.value = new Error('最多上传 10 个附件，总大小不得超过 25 MiB。');
        return;
    }
    error.value = null;
    files.value = items;
}

async function submit() {
    if (sending.value) return;
    for (const [field] of recipientFields) {
        addRecipients(field, splitAddresses(draft[field]));
        draft[field] = '';
    }
    if (!form.to.length && !form.cc.length && !form.bcc.length) {
        error.value = new Error('请至少添加一个收件地址。');
        return;
    }
    error.value = null;
    sending.value = true;
    try {
        result.value = await props.submitMessage(form, files.value);
        files.value = [];
    } catch (failure) {
        error.value = failure;
    } finally {
        sending.value = false;
    }
}

function addPicked(field) {
    addRecipients(field, picked.value);
    picked.value = [];
}
</script>

<template>
    <dialog ref="dialog" class="compose-dialog" aria-labelledby="compose-title" @cancel.prevent="close">
        <header>
            <h2 id="compose-title">{{ result ? '提交结果' : '写邮件' }}</h2>
            <button class="button quiet" type="button" :disabled="sending" @click="close">关闭</button>
        </header>
        <ProtocolNotice :error="error" />
        <div v-if="result" class="compose-result">
            <p role="status">
                {{ result.quarantined ? '邮件已接收，等待审核。'
                    : '邮件已接收。本地投递 ' + result.localDeliveries + '，外发入队 ' + result.queuedDeliveries + '。' }}
            </p>
            <pre>{{ result.response }}</pre>
        </div>
        <form v-else @submit.prevent="submit">
            <fieldset :disabled="sending">
                <p class="compose-from">发件人 {{ address }}</p>
                <button class="button secondary" type="button" :aria-expanded="String(directory)" @click="directory = !directory">
                    通讯录
                </button>
                <section v-if="directory" class="compose-directory" aria-label="同域通讯录">
                    <h3>同域通讯录</h3>
                    <input v-model="directoryQuery" type="search" maxlength="200" aria-label="搜索联系人"
                           placeholder="搜索邮箱地址" @input="directoryOffset = 0">
                    <ProtocolNotice :error="directoryError" />
                    <ul>
                        <li v-for="contact in contacts" :key="contact">
                            <label><input v-model="picked" type="checkbox" :value="contact"> {{ contact }}</label>
                        </li>
                    </ul>
                    <div class="compose-actions">
                        <button v-for="[field, label] in recipientFields" :key="field" type="button" class="button secondary"
                                :disabled="!picked.length" @click="addPicked(field)">加入{{ label }}</button>
                        <button v-if="directoryOffset > 0" class="button quiet" type="button" @click="directoryOffset -= 20">上一页</button>
                        <button v-if="hasMore" class="button quiet" type="button" @click="directoryOffset += 20">下一页</button>
                    </div>
                </section>
                <RecipientField
                    v-for="[field, label] in recipientFields"
                    :key="field" v-model:draft="draft[field]" :field="field" :label="label"
                    :selected="form[field]" :search="searchContacts"
                    @add="addRecipients(field, $event)" @remove="form[field] = form[field].filter(value => value !== $event)"
                />
                <label>主题<input v-model="form.subject" type="text" maxlength="998"></label>
                <label>正文<textarea v-model="form.textBody" rows="8"></textarea></label>
                <label>添加附件<input type="file" multiple @change="addFiles"></label>
                <ul v-if="files.length" class="compose-files">
                    <li v-for="(file, index) in files" :key="index">
                        <span>{{ file.name }} · {{ sizeLabel(file.size) }}</span>
                        <button class="button quiet" type="button" :aria-label="'移除附件 ' + file.name"
                                @click="files.splice(index, 1)">移除</button>
                    </li>
                </ul>
                <div class="compose-actions">
                    <button class="button primary" type="submit">{{ sending ? '正在上传并发送…' : '发送' }}</button>
                </div>
            </fieldset>
        </form>
    </dialog>
</template>
