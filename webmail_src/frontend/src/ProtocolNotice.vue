<script setup>
import { computed } from 'vue';

const props = defineProps({ error: Object });
const detail = computed(() => {
    const error = props.error;
    const diagnostic = error?.diagnostic;
    return [diagnostic?.protocol, diagnostic?.stage, diagnostic?.response,
        error?.traceId && '请求 ID ' + error.traceId].filter(Boolean).join('\n');
});
</script>

<template>
    <div v-if="error" role="alert" class="notice protocol-notice">
        <p>{{ error.message }}</p>
        <details v-if="detail" :open="Boolean(error.diagnostic)">
            <summary>错误详情</summary>
            <pre>{{ detail }}</pre>
        </details>
    </div>
</template>
