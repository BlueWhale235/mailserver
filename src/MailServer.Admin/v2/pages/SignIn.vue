<script setup lang="ts">
import { computed, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { ApiError } from '../../src/lib/api'
import { useAuthStore } from '../../src/stores/auth'
import { isPreviewMode } from '../../src/lib/previewMode'
import ProductName from '../components/ProductName.vue'
import { safeReturnPath } from '../lib/navigation'
import teamwork from '../art/team.svg'

const auth = useAuthStore()
const router = useRouter()
const route = useRoute()
const preview = isPreviewMode()
const username = ref('')
const password = ref('')
const remember = ref(false)
const visible = ref(false)
const help = ref(false)
const busy = ref(false)
const error = ref('')
const expired = computed(() => route.query.expired === '1')
const features = [
  { icon: 'mdi-earth', title: '域与邮箱', description: '配置 DNS、证书、账号与别名' },
  { icon: 'mdi-email-fast-outline', title: '投递追踪', description: '查询投递记录，诊断退信原因' },
  { icon: 'mdi-shield-check-outline', title: '安全与审计', description: '审核隔离邮件，检查登录事件' },
]
function fillDemo() {
  username.value = 'preview-admin'
  password.value = 'preview-password'
  error.value = ''
}
async function submit() {
  if (busy.value) return
  if (!username.value.trim() || !password.value) {
    error.value = '请填写管理员账号和密码。'
    return
  }
  busy.value = true
  error.value = ''
  try {
    await auth.login(username.value.trim(), password.value, remember.value)
    password.value = ''
    await router.replace(safeReturnPath(route.query.redirect, auth))
  } catch (e) {
    error.value = e instanceof ApiError && e.status === 429 ? '尝试次数过多，请稍后再试。'
      : e instanceof Error ? e.message : '登录失败，请检查账号和密码。'
  } finally { busy.value = false }
}
</script>

<template>
  <main class="sign-in">
    <section class="welcome">
      <header><ProductName /><span>管理控制台 · V2</span></header>
      <div class="picture"><img :src="teamwork" alt="" /></div>
      <div class="features">
        <article v-for="item in features" :key="item.title">
          <v-icon size="23">{{ item.icon }}</v-icon>
          <h2>{{ item.title }}</h2><p>{{ item.description }}</p>
        </article>
      </div>
    </section>
    <section class="entry">
      <nav>
        <a href="../admin/login"><v-icon size="16">mdi-swap-horizontal</v-icon>旧版控制台</a>
        <button @click="help = true"><v-icon size="16">mdi-help-circle-outline</v-icon>登录帮助</button>
      </nav>
      <form :aria-busy="busy" @submit.prevent="submit">
        <h1>登录管理控制台</h1>
        <p class="subtitle">使用 MailServer 管理员账号登录</p>
        <div v-if="preview" class="demo">
          <v-icon size="18">mdi-flask-outline</v-icon>演示环境
          <button type="button" class="link" @click="fillDemo">填入演示账号</button>
        </div>
        <div v-if="error" class="notice is-danger" role="alert">{{ error }}</div>
        <div v-else-if="expired" class="notice is-warning" role="status">会话已过期，请重新登录后继续。</div>
        <label for="sign-in-name">管理员账号</label>
        <div class="control">
          <v-icon size="19">mdi-account-outline</v-icon>
          <input id="sign-in-name" v-model="username" type="text" name="username" placeholder="请输入管理员账号"
            autocomplete="username" :readonly="busy" required autofocus />
        </div>
        <label for="sign-in-password">登录密码</label>
        <div class="control">
          <v-icon size="19">mdi-lock-outline</v-icon>
          <input id="sign-in-password" v-model="password" :type="visible ? 'text' : 'password'" name="password"
            placeholder="请输入登录密码" autocomplete="current-password" :readonly="busy" required />
          <button class="icon-btn" type="button" :aria-label="visible ? '隐藏密码' : '显示密码'" :aria-pressed="visible" @click="visible = !visible">
            <v-icon size="18">{{ visible ? 'mdi-eye-outline' : 'mdi-eye-off-outline' }}</v-icon>
          </button>
        </div>
        <div class="options">
          <label><input v-model="remember" type="checkbox" :disabled="busy" />保持登录</label>
          <small>最长 8 小时后重新验证</small>
        </div>
        <button class="enter-button" type="submit" :disabled="busy">
          <template v-if="busy"><v-progress-circular size="17" width="2" indeterminate />正在登录</template>
          <template v-else>登录控制台<v-icon size="19">mdi-arrow-right</v-icon></template>
        </button>
      </form>
      <footer><v-icon size="15">mdi-shield-lock-outline</v-icon>仅限授权管理员访问，使用公用设备后请退出登录。</footer>
    </section>
    <v-dialog v-model="help" max-width="430">
      <v-card title="登录帮助">
        <v-card-text>
          <p>请使用服务管理员为你创建的管理账号。普通邮箱账号无法登录控制台。</p>
          <p class="mt-3">忘记密码时，请联系有管理员管理权限的同事重置。账号被停用时，需要先恢复使用权限。</p>
          <p v-if="preview" class="mt-3">当前为演示环境。点击“填入演示账号”，即可使用示例数据预览控制台。</p>
        </v-card-text>
        <v-card-actions><v-btn color="primary" variant="flat" @click="help = false">知道了</v-btn></v-card-actions>
      </v-card>
    </v-dialog>
  </main>
</template>

<style scoped>
.sign-in { min-height: 100dvh; display: grid; grid-template-columns: 1fr 1fr; background: white; }
.welcome, .entry { display: flex; flex-direction: column; min-width: 0; }
.welcome { background: linear-gradient(129deg, #fbfcfd 0%, #f4f9ff 49%, #edf6ff 100%); padding: clamp(25px, 4.4vh, 58px) clamp(24px, 3vw, 68px); border-right: 1px solid #dce4ee; }
header, nav, nav a, nav button, .options, .options label, footer, .demo, .enter-button { display: flex; align-items: center; }
header { gap: 12px; }
header :deep(.product-name) { font-size: 22px; }
header > span:last-child { border-radius: 20px; background: linear-gradient(105deg, #3267e7, #1ba687); color: white; font-weight: 550; font-size: 12px; padding: 3px 11px; }
.picture { display: grid; place-items: center; flex: 1; padding-block: 34px; }
.picture img { display: block; width: 100%; max-width: 910px; max-height: 56vh; }
.features { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); gap: 13px; margin: 0 auto; width: 100%; max-width: 910px; }
article { padding: 17px 15px; background: #ffffffd9; border: 1px solid #d5dfeb; border-radius: 9px; box-shadow: var(--shadow-card); }
article .v-icon { color: var(--color-primary); }
article h2 { margin: 8px 0 4px; font-size: 14px; }
article p { font-size: 12.5px; color: var(--text-secondary); line-height: 1.65; }
nav { justify-content: flex-end; gap: 25px; color: var(--text-secondary); font-size: 13px; padding: clamp(24px, 4.6vh, 58px) clamp(25px, 3vw, 68px); }
nav a, nav button { gap: 5px; }
nav a:hover, nav button:hover { color: var(--blue); }
form { margin: auto; width: min(calc(100% - 64px), 425px); padding: 32px 0 60px; }
h1 { text-align: center; font-size: 27px; font-weight: 675; }
.subtitle { text-align: center; margin: 9px 0 27px; color: var(--text-secondary); font-size: 14.5px; }
.demo, .notice { gap: 8px; padding: 10px 12px; font-size: 13px; border-radius: 7px; margin: 12px 0; }
.demo { border: 1px solid #abe6d4; background: #effbf6; color: #0a725a; }
.demo button { margin-left: auto; }
form > label { display: block; font-size: 14px; font-weight: 580; margin: 20px 0 7px; }
.control { display: flex; align-items: center; gap: 9px; padding: 0 8px 0 12px; height: 42px; border: 1px solid #c6cfdc; border-radius: 7px; color: #748299; box-shadow: 0 1px 2px #31435e08; }
.control:focus-within { box-shadow: 0 0 0 3px #3267e713; border-color: #4275e4; }
.control input { height: 100%; flex: 1; min-width: 0; outline: 0; font: inherit; color: var(--text); }
.control input::placeholder { color: #798699; }
.options { justify-content: space-between; gap: 8px; margin: 20px 0; font-size: 13px; }
.options label { gap: 8px; cursor: pointer; }
.options input { width: 15px; height: 15px; accent-color: var(--color-primary); }
small { font-size: 12px; color: var(--text-muted); }
.enter-button { justify-content: center; background: #2860dc; color: white; gap: 9px; border-radius: 7px; height: 43px; font-size: 15px; font-weight: 610; width: 100%; }
.enter-button:hover { background: var(--color-primary-strong); }
footer { justify-content: center; gap: 6px; padding: 19px 12px; font-size: 12px; text-align: center; color: var(--text-muted); background: #fafbfd; border-top: 1px solid #e6eaf0; }
@media (max-width: 1050px) {
  .welcome { padding-inline: 18px; }
  .features { gap: 8px; }
  article { padding: 12px; }
}
@media (max-width: 840px) {
  .sign-in { display: flex; flex-direction: column; }
  .welcome { border-right: none; padding: 17px 22px 8px; }
  .entry { flex: 1; }
  .picture { padding: 12px 0 0; }
  .picture img { max-height: 23vh; }
  .features { display: none; }
  header :deep(.product-name) { font-size: 19px; }
  nav { order: 1; padding: 12px; justify-content: center; }
  form { padding: 25px 0; width: min(calc(100% - 40px), 425px); }
  .subtitle { margin-bottom: 16px; font-size: 14px; }
  h1 { font-size: 23px; }
  footer { order: 2; font-size: 11px; padding-block: 12px; }
}
</style>
