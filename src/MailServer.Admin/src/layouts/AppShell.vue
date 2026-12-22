<script setup lang="ts">
import { showNotification } from '../lib/notifications'
import { computed, ref, watch } from 'vue'
import { useDisplay } from 'vuetify'
import { useRoute, useRouter } from 'vue-router'
import { useAuthStore } from '../stores/auth'
import { isPreviewMode } from '../lib/previewMode'
import { api, jsonBody } from '../lib/api'
import { domainPageTitles } from '../lib/domainNavigation'
import DomainNavigation from '../components/DomainNavigation.vue'
import ConsoleAlerts from '../components/ConsoleAlerts.vue'
import { canAccessPage, getPageDefinition, primaryPages, searchablePages } from '../lib/pageAccess'

const route = useRoute()
const router = useRouter()
const auth = useAuthStore()
const logoutBusy = ref(false)
const selectedPage = ref<string | null>(null)
const pageQuery = ref('')
const passwordOpen = ref(false)
const passwordBusy = ref(false)
const passwordDraft = ref({ currentPassword: '', newPassword: '', confirm: '' })
const passwordValid = computed(() => passwordDraft.value.newPassword.length >= 12 && passwordDraft.value.newPassword === passwordDraft.value.confirm)
function openPassword() {
  passwordDraft.value = { currentPassword: '', newPassword: '', confirm: '' }
  passwordOpen.value = true
}
async function changePassword() {
  if (!passwordValid.value || passwordBusy.value) return
  passwordBusy.value = true
  try {
    await api('/admins/me/password', { method: 'POST', body: jsonBody({ currentPassword: passwordDraft.value.currentPassword, newPassword: passwordDraft.value.newPassword }) })
    showNotification('success', '密码已更新，请在下次登录时使用新密码。')
    passwordDraft.value = { currentPassword: '', newPassword: '', confirm: '' }
  } catch (e) { showNotification('error', e instanceof Error ? e.message : '密码修改失败') }
  finally { passwordBusy.value = false }
}
const pageOptions = computed(() => searchablePages
  .filter(page => canAccessPage(page, auth) && (page.routeName !== 'account-domains' || !auth.canAnyDomain('domain.read')))
  .map(page => ({ title: page.title, value: page.path })))
async function openPage(path: string | null) {
  if (!path) return
  try {
    await router.push(path)
  } finally {
    selectedPage.value = null
    pageQuery.value = ''
  }
}

const items = computed(() => primaryPages
  .filter(page => canAccessPage(page, auth) && (page.routeName !== 'account-domains' || !auth.canAnyDomain('domain.read')))
  .map(page => ({ title: page.title, icon: page.icon, to: page.path })))

const inDomain = computed(() => ['domain-detail', 'domain-rule-create', 'account-directory', 'account-settings', 'account-create'].includes(String(route.name)))
const domainId = computed(() => String(route.params.id))
const managedByDetail = computed(() => route.name === 'domain-detail' || route.name === 'domain-rule-create' || (route.name === 'account-directory' && auth.can('domain.read', domainId.value)))
function openDomainSection(key: string) {
  return router.push(key === 'accounts'
    ? { name: 'account-directory', params: { id: domainId.value } }
    : { name: 'domain-detail', params: { id: domainId.value, tab: key } })
}

const active = computed(() => (route.path === '/' ? '/' : `/${route.path.split('/')[1]}`))
const domainTitle = computed(() => {
  if (route.name === 'account-settings') return '邮箱账号设置'
  if (route.name === 'account-create') return '新建邮箱账号'
  if (route.name === 'domain-rule-create') return route.params.section === 'outgoing' ? '新建发信规则' : '新建收信规则'
  if (route.name !== 'domain-detail') return undefined
  const tab = String(route.params.tab || 'overview')
  const key = tab === 'rules' ? (route.params.section === 'outgoing' ? 'outgoing' : 'incoming') : tab
  return domainPageTitles[key] ?? domainPageTitles.overview
})
const currentTitle = computed(() => domainTitle.value ?? getPageDefinition(route.name)?.title
  ?? items.value.find(item => item.to === active.value)?.title
  ?? (route.name === 'forbidden' ? '访问受限' : '管理中心'))
const breadcrumbParents = computed(() => {
  const parents: { title: string; to?: string }[] = []
  function addPage(name: string, path?: string) {
    const page = getPageDefinition(name)
    if (page && canAccessPage(page, auth, domainId.value))
      parents.push({ title: page.title, to: path ?? page.path })
  }
  if (route.path.startsWith('/system/')) addPage('system')
  else if (route.path.startsWith('/security/')) addPage('security')
  else if (route.path.startsWith('/operations/')) addPage('operations')
  else if (route.path.startsWith('/domains/')) {
    addPage(auth.canAnyDomain('domain.read') ? 'domains' : 'account-domains')
    if (route.name === 'account-settings' || route.name === 'account-create')
      addPage('account-directory', router.resolve({ name: 'account-directory', params: { id: domainId.value } }).path)
    if (route.name === 'domain-rule-create' && auth.can('domain.read', domainId.value))
      parents.push({ title: route.params.section === 'outgoing' ? '发信规则' : '收信规则',
        to: router.resolve({ name: 'domain-detail', params: { id: domainId.value, tab: 'rules', section: route.params.section } }).path })
  }
  if (!parents.length) parents.push({ title: '工作台' })
  return parents
})
const { width } = useDisplay()
const compact = computed(() => width.value < 960)
const drawer = ref(!compact.value)
watch(compact, value => { drawer.value = !value })
watch(() => route.fullPath, () => { if (compact.value) drawer.value = false })
async function logout() {
  if (logoutBusy.value) return
  logoutBusy.value = true
  try { await auth.logout(); await router.push('/login') }
  catch (e) { showNotification('error', e instanceof Error ? e.message : '退出失败，请重试') }
  finally { logoutBusy.value = false }
}
</script>

<template>
    <v-navigation-drawer id="console-navigation" v-model="drawer" :permanent="!compact" :temporary="compact" width="224" class="app-nav">
      <div class="brand">
        <div class="brand-mark"><v-icon>mdi-email-fast-outline</v-icon></div>
        <div><b>MailServer</b><small>Direct MX 控制台</small></div>
      </div>

      <template v-if="inDomain">
        <div id="domain-navigation-name" />
        <div class="domain-back"><v-btn prepend-icon="mdi-arrow-left" variant="text" :to="auth.canAnyDomain('domain.read') ? '/domains' : '/account-domains'">返回域列表</v-btn></div>
        <div id="domain-navigation">
          <DomainNavigation v-if="!managedByDetail" :domain-id="domainId" active="accounts" @select="openDomainSection" />
        </div>
      </template>
      <template v-else>
      <div class="nav-label">工作台</div>
      <v-list nav density="comfortable">
        <v-list-item
          v-for="item in items"
          :key="item.to"
          :active="active === item.to"
          :prepend-icon="item.icon"
          :title="item.title"
          :to="item.to"
          rounded="lg"
        />
      </v-list>

      </template>

      <template #append>
        <div v-if="isPreviewMode()" class="nav-info"><v-icon size="18">mdi-flask-outline</v-icon><b>演示环境</b></div>
        <v-list v-if="!inDomain" nav density="comfortable">
          <v-list-item
            href="../swagger/"
            target="_blank"
            rel="noopener noreferrer"
            prepend-icon="mdi-api"
            append-icon="mdi-open-in-new"
            title="Swagger API"
            aria-label="Swagger API（在新标签页打开）"
            rounded="lg"
          />
        </v-list>
      </template>
    </v-navigation-drawer>

    <v-app-bar flat height="64" class="topbar">
      <v-btn v-if="compact" icon="mdi-menu" aria-label="导航菜单" aria-controls="console-navigation" :aria-expanded="drawer" @click="drawer = !drawer" />
      <div class="topbar-title">
        <v-icon size="18" class="mr-2 text-medium-emphasis">mdi-view-grid-outline</v-icon>
        <span>{{ currentTitle }}</span>
      </div>
      <v-spacer />
      <v-autocomplete
        v-model="selectedPage"
        v-model:search="pageQuery"
        :items="pageOptions"
        @update:model-value="openPage"
        class="topbar-search"
        density="compact"
        variant="solo"
        flat
        hide-details
        auto-select-first="exact"
        prepend-inner-icon="mdi-magnify"
        :placeholder="compact ? '查找功能' : '查找功能页面…'"
        :menu-icon="compact ? '' : '$dropdown'"
        no-data-text="没有匹配的功能页面"
        single-line
        aria-label="查找功能页面"
      />
      <ConsoleAlerts />
      <v-divider v-if="!compact" vertical inset class="mx-3" />
      <v-menu location="bottom end">
        <template #activator="{ props }">
          <v-btn v-bind="props" class="account-trigger" variant="text" :icon="compact" :aria-label="`账号菜单，${auth.session?.userName || '管理员'}`">
            <v-icon>mdi-account-circle-outline</v-icon>
            <span v-if="!compact" class="account-caption">
              <strong>{{ auth.session?.userName || '管理员' }}</strong>
              <small>系统管理员</small>
            </span>
            <v-icon v-if="!compact" size="16">mdi-chevron-down</v-icon>
          </v-btn>
        </template>
        <v-list density="compact" min-width="176">
          <v-list-item v-if="compact" :title="auth.session?.userName || '管理员'" subtitle="系统管理员" />
          <v-list-item prepend-icon="mdi-lock-reset" title="修改密码" @click="openPassword" />
          <v-list-item prepend-icon="mdi-logout" title="退出登录" :disabled="logoutBusy" @click="logout" />
        </v-list>
      </v-menu>
    </v-app-bar>

    <v-main>
      <main class="page-container" :class="{ 'domain-page-container': inDomain }">
        <nav class="breadcrumb" aria-label="面包屑导航">
          <template v-for="parent in breadcrumbParents" :key="parent.to || parent.title">
            <router-link v-if="parent.to" :to="parent.to">{{ parent.title }}</router-link>
            <span v-else>{{ parent.title }}</span>
            <v-icon size="18" aria-hidden="true">mdi-chevron-right</v-icon>
          </template>
          <span aria-current="page">{{ currentTitle }}</span>
        </nav>
        <router-view />
      </main>
    </v-main>

    <v-dialog v-model="passwordOpen" max-width="560" :persistent="passwordBusy">
      <v-card title="修改登录密码">
        <v-card-text class="password-fields">
          <v-text-field v-model="passwordDraft.currentPassword" type="password" label="当前密码" autocomplete="current-password" />
          <v-text-field v-model="passwordDraft.newPassword" type="password" label="新密码" autocomplete="new-password" hint="至少 12 个字符" persistent-hint />
          <v-text-field v-model="passwordDraft.confirm" type="password" label="确认新密码" autocomplete="new-password" :error-messages="passwordDraft.confirm && passwordDraft.newPassword !== passwordDraft.confirm ? '两次输入的密码不一致' : ''" />
        </v-card-text>
        <v-card-actions><v-spacer /><v-btn :disabled="passwordBusy" @click="passwordOpen = false">关闭</v-btn><v-btn color="primary" :disabled="!passwordValid || !passwordDraft.currentPassword" :loading="passwordBusy" @click="changePassword">保存新密码</v-btn></v-card-actions>
      </v-card>
    </v-dialog>
</template>

<style scoped>
.domain-page-container { padding-top: 16px; }
#domain-navigation-name { padding-inline: 24px; font-weight: 700; overflow-wrap: anywhere; }
.domain-back { padding: 0 12px 6px; border-bottom: 1px solid var(--border); margin-bottom: 8px; }
.password-fields {
  display: grid;
  gap: 16px;
}

.topbar-title {
  display: flex;
  align-items: center;
  min-width: 0;
  margin-left: 8px;
  font-size: 15px;
  font-weight: 600;
  color: var(--text);
}

.topbar-title span {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}

.account-trigger { margin-inline-end: 12px; text-transform: none; letter-spacing: normal; }
.account-caption { display: grid; margin-inline: 8px; text-align: start; line-height: 1.25; }
.account-caption strong { max-width: 16ch; overflow: hidden; text-overflow: ellipsis; }
.account-caption small { font-size: 11px; color: var(--text-muted, #64748b); }

.topbar-search {
  flex: 0 1 260px;
  min-width: 0;
  max-width: 260px;
  margin-inline: 8px;
}

.topbar-search :deep(.v-field) {
  border-radius: 10px;
  background: var(--bg-app) !important;
}

.topbar-search :deep(input::placeholder) {
  color: var(--text-secondary);
  opacity: 1;
}

@media (max-width: 680px) {
  .topbar-search { flex-basis: 160px; max-width: 160px; margin-inline: 4px; }
  .account-trigger { margin-inline-end: 4px; }
}
</style>
