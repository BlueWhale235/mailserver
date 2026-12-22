<script setup lang="ts">
import { computed, onUnmounted, provide, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { useDisplay } from 'vuetify'
import { useAuthStore } from '../../src/stores/auth'
import { isPreviewMode } from '../../src/lib/previewMode'
import { firstAccessiblePath, getPageDefinition } from '../../src/lib/pageAccess'
import { domainPageTitles } from '../../src/lib/domainNavigation'
import DomainNavigation from '../../src/components/DomainNavigation.vue'
import { destinations, linksFor } from '../lib/navigation'
import { useOverview } from '../lib/overview'
import { useInspector } from '../lib/inspector'
import UtilityPage from '../components/UtilityPage.vue'
import { time } from '../lib/format'
import { provideConfirmations } from '../lib/confirmations'
import MessageInspector from '../components/MessageInspector.vue'
import ProductName from '../components/ProductName.vue'
import EditorHeader from '../components/EditorHeader.vue'
import ModuleHeader from '../components/ModuleHeader.vue'
import GlobalSearch from './GlobalSearch.vue'
import DomainPicker from './DomainPicker.vue'
import AccountMenu from './AccountMenu.vue'

const route = useRoute()
const router = useRouter()
const auth = useAuthStore()
provide('admin.pageHeader', EditorHeader)
provide('admin.filterGrants', true)
const { question, decide } = provideConfirmations()
const overview = useOverview()
const inspector = useInspector()
const { width } = useDisplay()
const mobile = computed(() => width.value < 940)
const drawer = ref(false)
const collapsed = ref(false)
const items = computed(() => destinations(auth))
const groups = computed(() => [
  { title: '工作台', items: linksFor(items.value, ['overview', 'monitor']) },
  { title: '邮件服务', items: linksFor(items.value, ['domains', 'account-domains', 'delivery']) },
  { title: '安全与运维', items: linksFor(items.value, ['security', 'quarantine', 'operations', 'system-tasks', 'system-audit']) },
  { title: '系统管理', items: linksFor(items.value, ['system-admins', 'system-api-keys', 'system-settings', 'system']) },
].filter(group => group.items.length))
const inDomain = computed(() => Boolean(route.params.id))
const domainId = computed(() => String(route.params.id ?? ''))
const canRead = computed(() => auth.can('domain.read', domainId.value))
const showDirectory = computed(() => ['account-create', 'account-settings'].includes(String(route.name)) ||
  (route.name === 'account-directory' && !canRead.value))
const active = computed(() => {
  if (route.name === 'domain-create') return 'domains'
  const entry = String(route.name)
  if (groups.value.some(group => group.items.some(item => item.name === entry))) return entry
  return route.path.split('/')[1]
})
const group = computed(() => groups.value.find(row => row.items.some(item => item.name === active.value)))
const title = computed(() => {
  const tab = String(route.params.tab || 'overview')
  if (route.name === 'domain-detail') return domainPageTitles[tab === 'rules' ? String(route.params.section || 'incoming') : tab] ?? '域详情'
  return items.value.find(item => item.name === route.name)?.title ?? getPageDefinition(route.name)?.title ?? '访问受限'
})
function toDomainTab(key: string) {
  void router.push(key === 'accounts' ? { name: 'account-directory', params: { id: domainId.value } }
    : { name: 'domain-detail', params: { id: domainId.value, tab: key } })
}
const alertsOpen = ref(false)
const helpOpen = ref(false)
watch(alertsOpen, value => { if (value) void overview.load() })
watch(() => route.fullPath, () => { drawer.value = false; alertsOpen.value = false; helpOpen.value = false; inspector.close() })
watch(mobile, () => { drawer.value = false })
onUnmounted(() => { overview.reset(); inspector.close() })
</script>

<template>
  <div v-if="auth.session" class="console" :class="{ folded: collapsed && !mobile && !inDomain, 'drawer-open': drawer }" @keydown.esc="drawer = false">
    <header class="console-head">
      <button class="icon-btn mobile-nav" aria-label="导航菜单" :aria-expanded="drawer" @click="drawer = !drawer"><v-icon>mdi-menu</v-icon></button>
      <router-link class="console-brand" :to="firstAccessiblePath(auth)"><ProductName /></router-link>
      <div class="context">
        <div>邮件管理控制台 <span>V2</span><small v-if="isPreviewMode()">演示环境</small></div>
        <nav aria-label="当前位置">
          <template v-if="inDomain"><router-link :to="canRead ? '/domains' : '/account-domains'">邮件域</router-link><i>/</i><span id="domain-navigation-name" /><i>/</i></template>
          <template v-else>{{ group?.title || '工作台' }}<i>/</i></template>
          {{ title }}
        </nav>
      </div>
      <GlobalSearch :items="items" />
      <div class="utilities">
        <DomainPicker />
        <button v-if="auth.can('dashboard.read')" class="icon-btn bell" title="待处理告警" aria-label="待处理告警"
          aria-haspopup="dialog" :aria-expanded="alertsOpen" @click="alertsOpen = true">
          <v-icon>mdi-bell-outline</v-icon><i v-if="overview.pending.length" />
        </button>
        <button class="icon-btn help" title="帮助" aria-label="帮助" aria-haspopup="dialog" :aria-expanded="helpOpen" @click="helpOpen = true">
          <v-icon>mdi-help-circle-outline</v-icon>
        </button>
        <AccountMenu />
      </div>
    </header>
    <Transition name="shade">
      <button v-if="mobile && drawer" aria-label="关闭导航" class="shade" @click="drawer = false" />
    </Transition>
    <aside class="sidebar" :inert="mobile && !drawer">
      <div class="nav-scroll">
        <template v-if="inDomain">
          <router-link class="back-list" :to="canRead ? '/domains' : '/account-domains'"><v-icon size="18">mdi-arrow-left</v-icon>返回域列表</router-link>
          <div id="domain-navigation">
            <DomainNavigation v-if="showDirectory" :domain-id="domainId" active="accounts" @select="toDomainTab" />
          </div>
        </template>
        <nav v-else aria-label="主导航">
          <section v-for="section in groups" :key="section.title">
            <div class="nav-label">{{ section.title }}</div>
            <router-link v-for="item in section.items" :key="item.name" :to="item.path"
              class="nav-row" :aria-current="active === item.name ? 'page' : undefined" :title="item.title">
              <v-icon size="18">{{ item.icon }}</v-icon><span>{{ item.title }}</span>
            </router-link>
          </section>
        </nav>
      </div>
      <footer>
        <a href="../swagger/" target="_blank" rel="noopener noreferrer" title="Swagger API"
          aria-label="Swagger API（在新窗口打开）" @click="drawer = false">
          <v-icon size="18">mdi-code-tags</v-icon><span>Swagger API</span>
        </a>
        <button v-if="!inDomain && !mobile" class="icon-btn" :aria-label="collapsed ? '展开侧栏' : '收起侧栏'" @click="collapsed = !collapsed">
          <v-icon size="18">{{ collapsed ? 'mdi-arrow-expand-right' : 'mdi-arrow-collapse-left' }}</v-icon>
        </button>
      </footer>
    </aside>
    <main class="workspace" :class="{ 'domain-page-container': inDomain }">
      <ModuleHeader v-if="route.name === 'account-settings'" class="editor-heading" title="邮箱账号设置" scene="accounts"
        description="管理邮箱容量、关联别名和登录凭据。">
        <template #actions>
          <v-btn variant="outlined" prepend-icon="mdi-arrow-left" :to="{ name: 'account-directory', params: { id: domainId }, query: route.query }">返回账号列表</v-btn>
        </template>
      </ModuleHeader>
      <router-view />
    </main>
    <UtilityPage v-if="auth.can('dashboard.read')" v-model="alertsOpen" title="待处理告警" scene="monitor"
      :subtitle="overview.pending.length ? overview.pending.length + ' 类告警' : ''">
      <v-progress-linear v-if="overview.busy" indeterminate color="primary" />
      <p v-else-if="overview.error" role="alert">{{ overview.error }}</p>
      <div v-else-if="overview.pending.length" class="menu-surface">
        <component :is="item.to ? 'router-link' : 'div'" v-for="item in overview.pending" :key="item.title" :to="item.to"
          class="alert-line" @click="item.to && (alertsOpen = false)">
          <v-icon size="19">{{ item.icon }}</v-icon>{{ item.title }}
          <b :class="'tint-' + item.tone">{{ item.count }}</b>
          <v-icon v-if="item.to" size="17">mdi-chevron-right</v-icon>
        </component>
      </div>
      <p v-else>暂无待处理告警</p>
      <template #actions>
        <small v-if="overview.data" class="muted mr-auto">更新于 {{ time(overview.data.generatedAt, 'clock') }}</small>
        <v-btn variant="outlined" prepend-icon="mdi-refresh" :loading="overview.busy" @click="overview.load">刷新告警</v-btn>
      </template>
    </UtilityPage>
    <UtilityPage v-model="helpOpen" title="使用帮助" scene="system" subtitle="MailServer 控制台">
      <div class="help-content">
        <section v-if="isPreviewMode()">
          <h3>演示环境</h3><p>当前使用本地模拟数据。刷新页面会重置修改，演示操作不会影响邮件服务器。</p>
        </section>
        <section>
          <h3>全局搜索 <kbd>Ctrl K</kbd></h3>
          <p>按 Ctrl K 或 ⌘ K 搜索功能{{ canRead ? '和邮件域' : '' }}。用方向键选择结果，按 Enter 打开。</p>
        </section>
        <section v-if="inspector.available">
          <h3>定位一封邮件</h3>
          <p>在搜索框粘贴数字邮件 ID，查看收件人、投递状态和每次尝试的响应。</p>
          <button v-if="isPreviewMode()" class="link" @click="helpOpen = false; inspector.open('915280138240000000')">
            追踪示例邮件 <v-icon size="16">mdi-arrow-right</v-icon>
          </button>
        </section>
        <section>
          <h3>返回上一层 <kbd>Esc</kbd></h3><p>按 Esc 或点击遮罩收起详情页。需要确认的操作，请使用页面下方的按钮。</p>
        </section>
      </div>
      <div class="menu-surface">
        <a v-if="!isPreviewMode()" href="../swagger/" target="_blank" rel="noopener noreferrer"><v-icon size="18">mdi-api</v-icon>API 文档<v-icon size="15">mdi-open-in-new</v-icon></a>
        <a href="../admin/"><v-icon size="18">mdi-swap-horizontal</v-icon>旧版控制台<v-icon size="15">mdi-arrow-right</v-icon></a>
      </div>
    </UtilityPage>
    <MessageInspector v-if="inspector.available" />
    <UtilityPage :model-value="!!question" :title="question?.title ?? ''" scene="security" :width="450"
      @update:model-value="value => { if (!value) decide(false) }">
      <p>{{ question?.message }}</p>
      <template #actions>
        <v-btn variant="outlined" @click="decide(false)">{{ question?.cancel }}</v-btn>
        <v-btn color="error" variant="flat" @click="decide(true)">{{ question?.accept }}</v-btn>
      </template>
    </UtilityPage>
  </div>
</template>

<style scoped>
.console { --rail: var(--nav-width); }
.folded { --rail: 62px; }
.console-head {
  height: var(--header); position: fixed; inset: 0 0 auto; z-index: 100;
  display: flex; align-items: center; background: white;
  border-bottom: 1px solid var(--border); padding: 0 17px 0 0; gap: 14px;
}
.console-brand { padding: 0 20px; width: var(--nav-width); height: 34px; display: flex; align-items: center; border-right: 1px solid var(--border); }
.context { flex: 1; min-width: 0; line-height: 1.35; padding-left: 4px; }
.context > div { display: flex; align-items: center; gap: 7px; font-weight: 630; font-size: 15px; }
.context > div span { background: var(--color-primary); color: white; font: 600 11px/18px var(--font-family); padding: 0 6px; border-radius: 4px; }
.context small { font-size: 11px; font-weight: 500; color: #076d56; background: #e3f8f0; padding: 2px 6px; border-radius: 4px; }
.context nav { display: flex; gap: 7px; color: var(--text-muted); font-size: 12px; margin-top: 4px; white-space: nowrap; }
.context nav i { font-style: normal; color: #97a3b2; }
.context nav span { text-overflow: ellipsis; overflow: hidden; }
.context nav a:hover { color: var(--color-primary); }
.utilities { display: flex; align-items: center; gap: 5px; padding-left: 10px; border-left: 1px solid var(--border); height: 30px; }
.bell { position: relative; }
.bell i:not(.v-icon) { position: absolute; top: 4px; right: 5px; width: 8px; height: 8px; border-radius: 50%; background: #ec5153; border: 1px solid white; }
.help-content section { padding: 0 0 18px; }
.help-content h3 { display: flex; align-items: center; gap: 7px; font-size: 14px; }
.help-content p { color: var(--text-secondary); font-size: 13px; margin-top: 5px; }
.help-content .link { font-size: 13px; margin-top: 7px; }
.help-content kbd { font-size: 11px; color: var(--text-secondary); background: #eff3f8; padding: 1px 5px; border-radius: 4px; }
.alert-line { display: flex; align-items: center; gap: 10px; padding: 9px 12px; }
.alert-line b { margin-left: auto; padding: 2px 9px; border-radius: 6px; }
.menu-surface .alert-line .v-icon:last-child { margin-left: 0; }
.sidebar { display: flex; flex-direction: column; position: fixed; inset: var(--header) auto 0 0; background: white; border-right: 1px solid var(--border); width: var(--rail); z-index: 55; }
.nav-scroll { flex: 1; overflow: auto; padding: 10px 0; }
.nav-scroll section + section { margin-top: 11px; }
.nav-label, #domain-navigation :deep(.nav-label) { padding: 5px 20px; color: #707f95; font-size: 12px; font-weight: 510; }
.nav-row, .back-list, #domain-navigation :deep(button), footer a {
  position: relative; display: flex; align-items: center; gap: 10px; color: #303e53; height: 36px;
  font-size: 13.5px; font-weight: 480; border-radius: 6px; margin: 2px 9px; padding: 0 11px; white-space: nowrap;
}
#domain-navigation :deep(nav) { padding: 0; }
#domain-navigation :deep(button) { width: calc(100% - 18px); }
.nav-row .v-icon, footer .v-icon { color: #46556b; }
.nav-row:hover, footer a:hover, .back-list:hover { background: #f3f6fa; }
.nav-row[aria-current], #domain-navigation :deep(button[aria-current]) { background: var(--color-primary-soft); color: var(--color-primary-strong); font-weight: 620; }
.nav-row[aria-current] .v-icon { color: inherit; }
.nav-row[aria-current]::before, #domain-navigation :deep(button[aria-current])::before {
  content: ''; position: absolute; left: -9px; top: 0; bottom: 0; width: 3px; border-radius: 0 2px 2px 0; background: var(--blue);
}
footer { display: flex; align-items: center; justify-content: space-between; gap: 4px; border-top: 1px solid var(--border); padding: 4px 8px 4px 0; }
footer a { font-size: 12.5px; color: var(--text-secondary); }
.folded .nav-label, .folded .nav-row span, .folded footer a, .folded footer .back-list, .console .mobile-nav { display: none; }
.folded .nav-row, .folded footer { justify-content: center; padding: 0; }
.folded footer { min-height: 48px; }
.folded .nav-scroll section + section { padding-top: 10px; border-top: 1px solid var(--border); }
.workspace { margin-left: var(--rail); padding: calc(var(--header) + var(--gutter)) var(--gutter) 24px; min-width: 0; }
@media (max-height: 790px) { .nav-row, #domain-navigation :deep(button) { height: 32px; } .nav-scroll section + section { margin-top: 6px; } }
@media (max-width: 939px) {
  .console-head { gap: 8px; padding-inline: 10px; }
  .console .mobile-nav { display: inline-grid; }
  .console-brand { width: auto; padding: 0 12px 0 0; }
  .sidebar {
    inset: var(--header) 0 0 auto; width: min(284px, 86vw);
    visibility: hidden; transform: translateX(100%); transition: transform .215s ease-in, visibility 0s .215s;
  }
  .drawer-open .sidebar { visibility: visible; transform: none; transition: transform .26s ease-out; }
  .shade-enter-active, .shade-leave-active { transition: opacity .2s; }
  .shade-enter-from, .shade-leave-to { opacity: 0; }
  .shade { position: fixed; inset: var(--header) 0 0; background: #14213755; z-index: 54; }
  .workspace { margin-left: 0; }
}
@media (max-width: 760px) {
  .context { display: none; }
  .console-brand { border: 0; padding-right: 0; }
  .utilities { padding-left: 0; border: 0; gap: 0; }
  .console-brand :deep(.product-name) { font-size: 18px; gap: 6px; }
  .console-brand :deep(img) { width: 27px; }
}
@media (max-width: 410px) { .console-head { gap: 3px; padding-inline: 5px; } }
</style>
