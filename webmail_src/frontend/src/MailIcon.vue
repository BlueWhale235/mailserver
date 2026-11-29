<script setup>
defineProps({ name: { type: String, required: true } });
</script>

<template>
    <svg class="icon" aria-hidden="true"><use :href="'/webmail-icons.svg#' + name"></use></svg>
</template>
