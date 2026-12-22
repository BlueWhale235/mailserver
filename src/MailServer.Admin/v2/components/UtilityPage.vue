<script setup lang="ts">
import FlowArt, { type Scene } from '../art/FlowArt.vue'

defineProps<{ title: string; scene: Scene; width?: number; subtitle?: string }>()
const open = defineModel<boolean>({ required: true })
</script>

<template>
  <v-dialog v-model="open" :max-width="width ?? 432" :aria-label="title">
    <v-card>
      <header>
        <div><h2>{{ title }}</h2><p v-if="subtitle">{{ subtitle }}</p></div>
        <FlowArt :scene="scene" />
        <button type="button" class="icon-btn" :aria-label="'关闭' + title" @click="open = false"><v-icon>mdi-close</v-icon></button>
      </header>
      <slot name="tools" />
      <v-card-text><slot /></v-card-text>
      <v-card-actions v-if="$slots.actions"><slot name="actions" /></v-card-actions>
    </v-card>
  </v-dialog>
</template>

<style scoped>
header { display: flex; align-items: center; gap: 10px; min-height: 80px; flex: none; padding: 12px 14px 12px var(--page-pad); border-bottom: 1px solid var(--border); }
header div { flex: 1; }
header p { margin: 3px 0 0; color: var(--text-secondary); font-size: 12px; }
h2 { font-size: 18px; }
.flow-art { width: 41%; max-width: 212px; }
@media (max-width: 380px) { .flow-art { width: 32%; } header { gap: 4px; } }
</style>
