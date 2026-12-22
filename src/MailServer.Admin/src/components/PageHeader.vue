<script setup lang="ts">
import { inject, type Component } from 'vue'
defineProps<{ title: string }>()
const layout = inject<Component | null>('admin.pageHeader', null)
</script>

<template>
  <component :is="layout" v-if="layout" :title="title">
    <template v-if="$slots.default" #default><slot /></template>
  </component>
  <header v-else class="page-header">
    <h1>{{ title }}</h1>
    <div v-if="$slots.default" class="page-actions"><slot /></div>
  </header>
</template>
