<script setup lang="ts">
import { computed } from 'vue'
import { useRoute } from 'vue-router'
import { editorHeading } from '../lib/pageHeading'
import ModuleHeader from './ModuleHeader.vue'

defineProps<{ title: string; description?: string }>()
const route = useRoute()
const header = computed(() => editorHeading(route))
</script>

<template>
  <ModuleHeader class="editor-heading" :title="title" :scene="header[0]" :description="description ?? header[1]">
    <template v-if="$slots.default" #actions><slot /></template>
  </ModuleHeader>
</template>
