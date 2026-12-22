<script setup lang="ts">
import { inject } from 'vue'
import { activeNotifications, dismissNotification, pauseNotification, resumeNotification } from '../lib/notifications'

const animate = inject('admin.animateNotices', false)
const presentation = {
  success: { title: '成功', icon: 'mdi-check-circle-outline' },
  error: { title: '错误', icon: 'mdi-close-circle-outline' },
  warning: { title: '警告', icon: 'mdi-alert-outline' },
  info: { title: '提示', icon: 'mdi-information-outline' },
}
</script>

<template>
  <Teleport to="body">
    <TransitionGroup tag="section" name="notice-slide" :css="animate" class="notification-stack" aria-label="操作通知">
      <article
        v-for="item in activeNotifications"
        :key="item.id"
        class="notification-card"
        :class="`notification-card--${item.type}`"
        @mouseenter="pauseNotification(item.id)"
        @mouseleave="event => { if (!(event.currentTarget as HTMLElement).matches(':focus-within')) resumeNotification(item) }"
        @focusin="pauseNotification(item.id)"
        @focusout="event => { if (!(event.currentTarget as HTMLElement).matches(':hover')) resumeNotification(item) }"
      >
        <v-icon class="notification-icon" :icon="presentation[item.type].icon" size="21" aria-hidden="true" />
        <div :role="item.type === 'error' ? 'alert' : 'status'" class="notification-content">
          <strong>{{ presentation[item.type].title }}</strong>
          <p>{{ item.message }}</p>
        </div>
        <button type="button" class="notification-close" aria-label="关闭通知" @click="dismissNotification(item.id)">
          <v-icon icon="mdi-close" size="18" aria-hidden="true" />
        </button>
      </article>
    </TransitionGroup>
  </Teleport>
</template>

<style scoped>
.notification-stack:empty { display: none; }
.notification-stack {
  position: fixed;
  z-index: 4000;
  inset-block-start: max(76px, env(safe-area-inset-top));
  inset-inline-end: max(12px, env(safe-area-inset-right));
  inline-size: min(390px, calc(100% - max(12px, env(safe-area-inset-left)) - max(12px, env(safe-area-inset-right))));
  max-block-size: calc(100dvh - max(76px, env(safe-area-inset-top)) - 12px);
  display: grid;
  gap: 8px;
  padding: 4px;
  overflow: auto;
  pointer-events: none;
}

.notification-card {
  --notification-color: #1465bd;
  display: grid;
  grid-template-columns: auto minmax(0, 1fr) auto;
  align-items: start;
  gap: 10px;
  padding: 11px 8px 12px 12px;
  background: #fff;
  color: #172033;
  border: 1px solid #dce3ec;
  border-inline-start: 4px solid var(--notification-color);
  border-radius: 6px;
  box-shadow: 0 2px 10px rgb(22 39 66 / 18%);
  pointer-events: auto;
}

.notification-card--success { --notification-color: #087848; }
.notification-card--error { --notification-color: #bf292d; }
.notification-card--warning { --notification-color: #936000; }
.notification-icon { color: var(--notification-color); margin-top: 2px; }
.notification-content strong { font-size: 14px; }
.notification-content p { margin: 3px 0 0; font-size: 14px; line-height: 1.45; overflow-wrap: anywhere; white-space: pre-line; }
.notification-close {
  appearance: none;
  display: grid;
  place-items: center;
  inline-size: 32px;
  block-size: 32px;
  margin-top: -3px;
  padding: 0;
  border: 0;
  border-radius: 4px;
  background: transparent;
  color: #475569;
  cursor: pointer;
}
.notification-close:hover, .notification-close:focus-visible { background: #edf2f8; }
.notification-close:focus-visible { outline: 2px solid #1465bd; }
</style>
