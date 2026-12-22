<script setup lang="ts">
import { computed } from 'vue'
import { useRoute } from 'vue-router'
import { firstAccessiblePath } from '../../src/lib/pageAccess'
import { useAuthStore } from '../../src/stores/auth'
import ModuleHeader from '../components/ModuleHeader.vue'

const route = useRoute()
const auth = useAuthStore()
const home = computed(() => firstAccessiblePath(auth))
const target = computed(() => typeof route.query.target === 'string' && route.query.target ? route.query.target.slice(0, 60) : '此页面')
</script>

<template>
  <ModuleHeader scene="credentials" :title="'无法访问' + target" description="请核对当前账号的管理权限和授权邮件域，或通过右上角的账号菜单切换登录账号。">
    <template v-if="home !== '/forbidden'" #actions>
      <v-btn color="primary" prepend-icon="mdi-arrow-left" :to="home">返回可访问页面</v-btn>
    </template>
  </ModuleHeader>
</template>
