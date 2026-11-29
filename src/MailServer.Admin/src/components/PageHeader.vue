<script setup lang="ts">defineProps<{ title: string }>()</script>
<template><header class="page-header"><h1>{{ title }}</h1><div v-if="$slots.default" class="page-actions"><slot /></div></header></template>
