// Run after building the gateway and installing tests/Webmail dependencies.
const { chromium } = require('../../tests/Webmail/node_modules/playwright-core')
const assert = require('node:assert/strict')
const path = require('node:path')

const { test } = require('node:test')

test('gateway draft recovery, session lock and revision changes', async () => {
  const browser = await chromium.launch({ channel: process.env.BROWSER_CHANNEL || 'chrome' })
  try {
    const page = await browser.newPage()
    const errors = []
    page.on('pageerror', e => errors.push(e.message))
    page.setDefaultTimeout(4000)
    const base = 'https://webmail.test'
    const root = path.resolve(__dirname, '../wwwroot')
    let accountId = '1', authenticated = true, expire = false, hold, count = 0
    const requests = []
    let heartbeats = 0, revoked = false
    const address = () => accountId + '@example.org'
    await page.route(base + '/**', async route => {
      const request = route.request()
      const url = new URL(request.url())
      const pathname = url.pathname
      if (pathname.startsWith('/app/') || pathname === '/mail-reader.js') {
        return route.fulfill({ path: path.join(root, pathname) })
      }
      if (!pathname.startsWith('/api/')) return route.fulfill({ path: path.join(root, 'app/index.html') })
      if (pathname.endsWith('/session')) {
        if (request.method() === 'POST') {
          assert.equal(request.postDataJSON().remember, true)
          authenticated = true
          return route.fulfill({ status: 204 })
        }
        return route.fulfill({ json: { authenticated, accountId, address: address(), csrfToken: 'test' } })
      }
      if (pathname.endsWith('/activity')) {
        assert.equal(request.headers()['x-webmail-csrf'], 'test')
        heartbeats++
        return route.fulfill({ status: 204 })
      }
      if (pathname.endsWith('/devices/other')) {
        assert.equal(request.method(), 'DELETE')
        assert.equal(request.headers()['x-webmail-csrf'], 'test')
        revoked = true
        return route.fulfill({ status: 204 })
      }
      if (pathname.endsWith('/devices')) return route.fulfill({ json: [
        { id: 'current', deviceName: 'Chrome', current: true },
        ...revoked ? [] : [{ id: 'other', deviceName: 'Firefox', current: false }],
      ] })
      if (pathname.endsWith('/compose')) {
        requests.push(request.postDataBuffer().toString())
        if (expire) {
          expire = false
          authenticated = false
          return route.fulfill({ status: 401, json: {} })
        }
        if (hold) await hold
        return route.fulfill({ json: { draftId: String(++count), attachments: [{ name: 'test.txt', id: count + '.0' }] } })
      }
      return route.fulfill({ json: { address: address(), csrfToken: 'test', messages: [], selectedFolder: '1',
        folders: [{ id: '1', name: '收件箱', icon: 'inbox' }], listUrl: '/mail' } })
    })
    const subject = page.locator('[aria-label=主题]')
    const open = () => page.locator('.compose-entry').click()
    const save = async () => {
      await page.locator('[aria-label=更多], .compose-actions .menu-anchor > button').filter({ hasText:'更多' }).first().click()
      await page.getByText('存草稿', { exact: true }).click()
    }
    await page.goto(base + '/mail')
    await open()
    await page.context().setOffline(true)
    await subject.fill('offline draft')
    await page.locator('#compose-to').fill('user@example.org')
    await page.locator('.compose-local-attachment input').setInputFiles({ name: 'test.txt', mimeType: 'text/plain', buffer: Buffer.from('stored file') })
    await page.getByText('离线 · 已保存到本机', { exact:true }).waitFor()
    assert.equal(requests.length, 0)
    await page.goto('about:blank')
    await page.context().setOffline(false)
    accountId = '2'
    await page.goto(base + '/mail#mode=compose')
    await page.locator('.compose-entry').waitFor()
    assert.equal(await page.locator('.recover-button').count(), 0)
    accountId = '1'
    await page.reload()
    await page.locator('.recover-button').click()
    await page.locator('.local-drafts article .text-button').click()
    await page.locator('.local-drafts[open]').waitFor({ state:'detached' })
    assert.equal(await subject.inputValue(), 'offline draft')
    expire = true
    await save()
    await page.locator('.gateway-login[open]').waitFor()
    await page.locator('[type=password]').fill('test')
    await page.locator('.remember input').check()
    await page.locator('.gateway-login [type=submit]').click()
    await page.locator('.gateway-login[open]').waitFor({ state:'detached' })
    await page.locator('.local-drafts[open]').waitFor({ state:'detached' })
    assert.equal(await subject.inputValue(), 'offline draft')
    await page.getByText('草稿已同步', { exact:true }).waitFor()
    assert.ok(requests.at(-1).includes('stored file'))
    assert.ok(requests.at(-1).includes('user@example.org'))
    await subject.fill('second')
    let resume
    hold = new Promise(resolve => { resume = resolve })
    const request = page.waitForRequest('**/mail/compose')
    await save()
    await request
    await subject.fill('third')
    resume()
    await page.locator('.compose-send:enabled').waitFor()
    assert.equal(await subject.inputValue(), 'third')
    await page.locator('.compose-send').click()
    await subject.waitFor({ state:'detached' })
    assert.match(requests.at(-1), /name="draftId"\s+2/)
    assert.ok(requests.at(-1).includes('third'))
    assert.ok(requests.at(-1).includes('2.0'))
    assert.ok(!requests.at(-1).includes('stored file'))
    const remaining = await page.evaluate(async () => new Promise(resolve => {
      const open = indexedDB.open('webmail-compose')
      open.onsuccess = () => {
        const count = open.result.transaction('drafts').objectStore('drafts').count()
        count.onsuccess = () => resolve(count.result)
      }
    }))
    assert.equal(remaining, 0)
    assert.ok(heartbeats > 0)
    await page.locator('.profile').click()
    await page.getByText('登录设备', { exact: true }).click()
    await page.getByText('当前设备').waitFor()
    page.once('dialog', dialog => dialog.accept())
    await page.locator('article button').click()
    await page.getByText('Firefox').waitFor({ state: 'detached' })
    assert.equal(revoked, true)
    await page.evaluate(() => sessionStorage.setItem('webmail-no-local-drafts', 'yes'))
    await page.goto(base + '/mail')
    await open()
    await subject.fill('public computer')
    await page.getByText('仅保留在当前页面，请及时同步草稿', { exact:true }).waitFor()
    await page.reload()
    await page.locator('.compose-entry').waitFor()
    assert.equal(await page.locator('.recover-button').count(), 0)
    assert.deepEqual(errors, [])
  } finally { await browser.close() }
})
