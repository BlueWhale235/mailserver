<script setup lang="ts">
import { watch } from 'vue'
import NotificationStack from './components/NotificationStack.vue'
import { clearNotifications } from './lib/notifications'
import { useAuthStore } from './stores/auth'

const auth = useAuthStore()
watch(() => auth.session?.id, () => clearNotifications(), { flush: 'sync' })
</script>

<template>
  <v-app>
    <router-view />
    <NotificationStack />
  </v-app>
</template>
