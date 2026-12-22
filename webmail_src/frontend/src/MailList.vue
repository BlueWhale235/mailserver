<script setup>
import MailFlag, { flagName } from './MailFlag.vue'
import Icon from './Icon.vue'

defineProps({
  groups: { type: Array, required: true },
  selected: { type: String, default: '' },
  checked: { type: Array, required: true },
})

defineEmits(['open', 'check', 'menu', 'star'])
</script>

<template>
  <div v-if="groups.length" class="message-groups">
    <section v-for="[group, messages] in groups" :key="group" class="message-group">
      <h2>{{ group }} <span>({{ messages.length }} 封)</span></h2>
      <div v-for="message in messages" :key="message.id" class="message-row" :class="{ selected: message.id === selected, unread: message.unread }"
        @contextmenu.prevent="$emit('menu', message, $event)"
        @keydown.shift.f10.prevent="$emit('menu', message, $event)"
        @keydown.context-menu.prevent="$emit('menu', message, $event)">
        <input class="mail-check" type="checkbox" :checked="checked.includes(message.id)" :aria-label="`选择 ${message.subject || '无主题'}`" @change="$emit('check', message.id)" />
        <button class="message-preview" type="button" :aria-current="message.id === selected ? 'true' : undefined" @click="$emit('open', message)">
          <span class="message-summary">
            <span class="message-sender"><Icon name="mail" class="row-envelope" /><span>{{ ['sent', 'drafts'].includes(message.folder) ? message.to || '未填写收件人' : message.sender }}</span><Icon v-if="message.attachments.length" class="row-addon" name="clip" /></span>
            <span class="message-subject">{{ message.subject || '无主题' }}</span>
            <span class="message-excerpt">{{ message.summary || '无正文' }}</span>
          </span>
          <span class="message-meta">
            <time>{{ message.time }}</time>
            <span v-if="message.unread" class="sr-only">未读邮件</span>
          </span>
        </button>
        <button v-if="message.starred && !message.flagColor" type="button" class="row-menu marked starred-action"
          title="取消星标 · 右键标色" aria-label="取消星标" @click="$emit('star', message)"
          @contextmenu.stop.prevent="$emit('menu', message, $event, true)">
          <Icon name="star" />
        </button>
        <button v-else type="button" class="row-menu" :class="{ marked: message.starred }" aria-haspopup="menu"
          :title="message.starred ? flagName(message.flagColor) : '邮件操作'"
          :aria-label="(message.starred ? flagName(message.flagColor) + '，' : '') + '邮件操作'"
          @click="$emit('menu', message, $event)">
          <MailFlag v-if="message.starred" :color="message.flagColor" />
          <Icon v-else name="more" />
        </button>
      </div>
    </section>
  </div>
  <div v-else class="empty-state"><Icon name="inbox" /><p>没有符合条件的邮件</p></div>
</template>

<style scoped>
.row-menu {
  position: absolute; right: 7px; top: 35px; width: 30px; height: 30px; padding: 0; display: grid; place-items: center;
  border: none; background: transparent; color: #52657b; border-radius: 6px;
}
.row-menu svg { width: 18px; height: 18px; }
.row-menu:hover { background: #fff; }
.message-row .message-subject, .message-row .message-excerpt { padding-right: 30px; }
@media (hover: hover) and (pointer: fine) and (min-width: 761px) {
  .message-row:not(:hover, :focus-within) .row-menu:not(.marked) { opacity: 0; }
}
@media (max-width: 760px) {
  .row-menu { width: 36px; height: 36px; top: 29px; right: 3px; }
  .message-row .message-subject, .message-row .message-excerpt { padding-right: 36px; }
}
</style>
