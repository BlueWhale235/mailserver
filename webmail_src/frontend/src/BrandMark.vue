<script setup>
defineProps({
    name: { type: String, default: 'MailServer' },
    link: Boolean
});
</script>

<template>
    <component :is="link ? 'a' : 'div'" class="brand" data-mail-link
               :href="link ? '/mail' : undefined" :aria-label="link ? 'MailServer 邮箱' : undefined">
        <span class="brand-icon" aria-hidden="true"></span>
        <span class="brand-label">{{ name }}</span>
    </component>
</template>
