import { defineConfig, type Connect } from 'vite'
import vue from '@vitejs/plugin-vue'

// Also allow a prefixed URL in the dev server to exercise PathBase and deep
// links without starting the mail server. The prefix is not an auth boundary.
const prefix = process.env.AdminServer__PathBase || '/demo'
if (!/^(?:\/[a-zA-Z0-9_-]+)+$/.test(prefix)) throw new Error('Invalid AdminServer__PathBase')

// Only rewrite document navigations. Vite serves source modules, assets and HMR.
function historyFallback(development: boolean): Connect.NextHandleFunction {
  return (req, _res, next) => {
    if (!req.url || !['GET', 'HEAD'].includes(req.method ?? '')) return next()
    if (development && req.url.startsWith(prefix + '/') && /^\/(v2|admin)(?:[/?]|$)/.test(req.url.slice(prefix.length))) {
      req.url = req.url.slice(prefix.length)
    }
    const path = req.url.split('?')[0]
    const accept = req.headers.accept ?? '*/*'
    const isModule = /\.(?:ts|js|vue|css|map|svg|woff2?|png|ico|json)$/i.test(path)
    const document = accept.includes('text/html') || (!isModule && accept.includes('*/*'))
    if (development && path === '/favicon.ico') req.url = '/v2/assets/mark.svg'
    else if (path.startsWith('/admin/assets/')) req.url = req.url.slice('/admin'.length)
    else if (document && !path.startsWith('/v2/assets/')) {
      if (/^\/v2(\/|$)/.test(path)) req.url = '/v2/index.html'
      else if (/^\/admin(\/|$)/.test(path)) req.url = '/index.html'
    }
    next()
  }
}

const target = 'http://127.0.0.1:8080'
export default defineConfig(({ command, mode }) => ({
  root: mode === 'v2' ? 'v2' : '.',
  base: command === 'build' ? './' : '/',
  plugins: [vue(), {
    name: 'admin-history',
    configureServer(server) { server.middlewares.use(historyFallback(true)) },
    configurePreviewServer(server) { server.middlewares.use(historyFallback(false)) },
    transformIndexHtml(html, context) {
      if (context.server && context.originalUrl?.startsWith(prefix + '/')) {
        return html.replace('<base href="/', '<base href="' + prefix + '/')
      }
      return html
    },
  }],
  build: {
    outDir: mode === 'v2' ? '../dist/v2' : 'dist',
    emptyOutDir: true,
    sourcemap: false,
    assetsDir: 'assets',
  },
  server: {
    port: 5173,
    proxy: { '/api': target, '/swagger': target, [prefix + '/api']: target, [prefix + '/swagger']: target },
  },
}))
