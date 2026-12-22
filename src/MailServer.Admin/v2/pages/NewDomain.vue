<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useRouter } from 'vue-router'
import { api, ApiError, jsonBody } from '../../src/lib/api'
import { domainNameError, normalizeDomainName } from '../../src/lib/domainName'
import { useAuthStore } from '../../src/stores/auth'
import { usePageDraftGuard } from '../../src/composables/usePageDraftGuard'
import ModuleHeader from '../components/ModuleHeader.vue'

const auth = useAuthStore()
const router = useRouter()
const name = ref('')
const selector = ref('')
const domain = computed(() => normalizeDomainName(name.value))
const dkim = computed(() => selector.value.trim().toLowerCase())
const nameBlurred = ref(false)
const error = ref('')
const serverErrors = ref<Record<string, string>>({})
const busy = ref(false)
const created = ref(false)
const nameError = computed(() => serverErrors.value.name || domainNameError(name.value))
const dkimError = computed(() => serverErrors.value.dkimSelector ||
  (dkim.value && !/^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(dkim.value)
    ? '选择器最长 63 个字符，只能包含字母、数字和连字符，首尾必须是字母或数字。' : ''))
const valid = computed(() => !nameError.value && !dkimError.value && auth.can('domain.manage'))
const dirty = computed(() => !created.value && Boolean(name.value.trim() || dkim.value))
const { leaveOpen, decideLeave } = usePageDraftGuard(dirty, busy)
watch([name, selector], () => { error.value = ''; serverErrors.value = {} })
async function create() {
  nameBlurred.value = true
  if (!valid.value || busy.value || created.value) return
  busy.value = true
  error.value = ''
  try {
    const row = await api<{ id: string }>('/domains', { method: 'POST',
      body: jsonBody({ name: domain.value, dkimSelector: dkim.value || null, dkimPrivateKeyPath: null }) })
    created.value = true
    busy.value = false
    await router.replace({ name: 'domain-detail', params: { id: row.id } })
  } catch (cause) {
    if (cause instanceof ApiError && cause.problem.errors) {
      for (const [key, value] of Object.entries(cause.problem.errors)) {
        if (value[0]) serverErrors.value[key.charAt(0).toLowerCase() + key.slice(1)] = value[0]
      }
    }
    error.value = cause instanceof Error ? cause.message : '创建邮件域失败。'
  } finally { busy.value = false }
}
</script>

<template>
  <div class="stack">
    <ModuleHeader title="添加邮件域" scene="domains" description="先创建邮件域，再发布 DNS 记录并验证收发配置。">
      <template #actions><v-btn prepend-icon="mdi-arrow-left" variant="outlined" to="/domains" :disabled="busy">返回列表</v-btn></template>
    </ModuleHeader>
    <div class="onboarding">
      <form class="sheet" @submit.prevent="create">
        <h2>域名与发件认证</h2>
        <v-alert v-if="error" type="error" variant="tonal">{{ error }}</v-alert>
        <div>
          <label for="domain-name">邮件域名</label>
          <v-text-field id="domain-name" v-model="name" required autofocus autocomplete="off" placeholder="example.com"
            :readonly="busy" :error-messages="nameBlurred ? nameError : ''" @blur="nameBlurred = true; name = domain" />
          <p class="hint">填写邮箱地址 @ 后的完整域名，无需填写协议或路径。</p>
        </div>
        <div>
          <label for="dkim-selector">DKIM 选择器 <small>可选</small></label>
          <v-text-field id="dkim-selector" v-model="selector" autocomplete="off" placeholder="mail"
            :readonly="busy" :error-messages="dkimError" @blur="selector = dkim" />
          <p class="hint">用于生成 DKIM 记录。留空后可在域设置里使用推荐值。</p>
        </div>
        <div class="row-actions">
          <v-btn variant="outlined" to="/domains" :disabled="busy">取消</v-btn>
          <v-btn type="submit" color="primary" :loading="busy" :disabled="!valid || created" prepend-icon="mdi-plus">创建邮件域</v-btn>
        </div>
      </form>
      <section class="sheet setup">
        <h2>配置预览</h2>
        <dl>
          <div><dt>邮件域</dt><dd>{{ nameError ? '—' : domain }}</dd></div>
          <div><dt>默认邮件主机</dt><dd>{{ nameError ? '—' : 'mail.' + domain }}</dd></div>
          <div><dt>DKIM 记录</dt><dd>{{ nameError || dkimError || !dkim ? '创建后配置' : dkim + '._domainkey.' + domain }}</dd></div>
          <div><dt>初始状态</dt><dd><span class="status-pill is-success">启用</span> <span class="status-pill is-warning">未检查</span></dd></div>
        </dl>
        <h3>创建后还需完成</h3>
        <ol>
          <li>生成 DKIM 密钥，发布 MX、SPF、DKIM 和 DMARC 记录。</li>
          <li>运行 DNS 检查，配置 TLS 证书与连接方式。</li>
          <li>创建邮箱账号，设置可用容量和别名。</li>
        </ol>
      </section>
    </div>
    <v-dialog :model-value="leaveOpen" max-width="440" @update:model-value="value => { if (!value) decideLeave(false) }">
      <v-card title="放弃创建邮件域？">
        <v-card-text>离开后，已填写的域名和 DKIM 选择器会丢失。</v-card-text>
        <v-card-actions><v-btn @click="decideLeave(false)">继续填写</v-btn><v-btn color="error" @click="decideLeave(true)">放弃并离开</v-btn></v-card-actions>
      </v-card>
    </v-dialog>
  </div>
</template>

<style scoped>
.onboarding { display: grid; grid-template-columns: minmax(0, 1.2fr) minmax(310px, .85fr); gap: var(--gap); }
.sheet { padding: 20px; }
form { display: flex; flex-direction: column; gap: 18px; }
label { display: block; font-size: 13.5px; font-weight: 600; margin-bottom: 7px; }
small, .hint { color: var(--text-muted); font-size: 12px; font-weight: 400; }
.hint { margin-top: 6px; }
.row-actions { margin-top: auto; padding-top: 16px; border-top: 1px solid var(--border); justify-content: end; }
dl { margin: 10px 0 16px; }
dl > div { display: grid; grid-template-columns: 105px 1fr; gap: 10px; align-items: center; padding: 10px 0; border-bottom: 1px solid var(--border); font-size: 13px; }
dt, ol { color: var(--text-secondary); }
dd { margin: 0; overflow-wrap: anywhere; font-weight: 550; }
ol { padding-left: 18px; margin-top: 9px; font-size: 13px; line-height: 1.9; }
@media (max-width: 860px) { .onboarding { grid-template-columns: minmax(0, 1fr); } }
</style>
