<script setup lang="ts">
defineProps<{ message: string }>()
defineEmits<{ retry: [] }>()
</script>

<template>
  <div class="load-error" role="alert">
    <v-icon size="21">mdi-alert-circle-outline</v-icon>
    <span>{{ message }}</span>
    <v-btn variant="text" size="small" color="error" @click="$emit('retry')">重试</v-btn>
  </div>
</template>

<style scoped>
.load-error { display: flex; align-items: center; gap: 12px; padding: 12px 16px; border-radius: 12px; background: #fce8e6; color: #9c261c; }
.load-error span { margin-right: auto; overflow-wrap: anywhere; }
</style>
