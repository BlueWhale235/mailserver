<script setup>
import { computed } from 'vue';

const props = defineProps({ sender: { type: String, required: true }, unread: Boolean });
const segmenter = typeof Intl.Segmenter === 'function' ? new Intl.Segmenter('zh-CN') : null;
const initial = computed(() =>
    (segmenter?.segment(props.sender)[Symbol.iterator]().next().value?.segment ?? [...props.sender][0] ?? '?').toUpperCase());
</script>

<template>
    <span class="avatar" :data-tone="initial.charCodeAt(0) % 5" aria-hidden="true">
        {{ initial }}<span v-if="unread" class="message-indicator"></span>
    </span>
</template>
