const { chromium } = require('playwright-core');
const fs = require('node:fs');
const { spawn, execFileSync } = require('node:child_process');
const assert = require('node:assert/strict');
const net = require('node:net');
const { randomUUID } = require('node:crypto');
const path = require('node:path');
const dir = fs.mkdtempSync(path.resolve(process.argv[2], 'webmail-'));
const children = [];
const password = randomUUID() + 'Wm!';
let url;

async function freePort() {
  const server = net.createServer();
  await new Promise((resolve, reject) => server.on('error', reject).listen(0, '127.0.0.1', resolve));
  const port = server.address().port;
  await new Promise((resolve) => server.close(resolve));
  return port;
}

function start(name, cwd, env) {
  const fd = fs.openSync(path.join(dir, name + '.log'), 'w');
  const proc = spawn('dotnet', [path.resolve('builds/bin', name, 'release', name + '.dll')], {
    cwd,
    windowsHide: true,
    env: { ...process.env, ...env },
    stdio: ['ignore', fd, fd],
  });
  fs.closeSync(fd);
  children.push(proc);
}

async function setup() {
  const cli = path.resolve('builds/bin/MailServer.Cli/release/mailserver.dll');
  const cfg = path.join(dir, 'mailserver.json');
  const ports = new Set();
  while (ports.size < 3) ports.add(String(await freePort()));
  const [admin, grpc, gateway] = ports;
  url = 'https://127.0.0.1:' + gateway;
  const run = (cmd, args, extra = {}) =>
    execFileSync(cmd, args, { cwd: dir, windowsHide: true, env: { ...process.env, ...extra }, stdio: 'pipe' });
  run('dotnet', [cli, 'init', '--config', cfg, '--seed-demo', '--non-interactive', '--http-port', admin]);
  for (const [slot, name] of [
    [6, 'alice'],
    [7, 'support'],
  ]) {
    run(
      'dotnet',
      [cli, 'account', 'password', name + '@demo.example.test', '--config', cfg, '--password', password],
      { Snowflake__ProcessSlot: String(slot) },
    );
  }
  fs.writeFileSync(path.join(dir, 'openssl.cnf'), '[req]\n');
  run('openssl', [
    'req',
    '-config',
    'openssl.cnf',
    '-x509',
    '-newkey',
    'rsa:2048',
    '-nodes',
    '-days',
    '1',
    '-subj',
    '/CN=localhost',
    '-out',
    'cert.pem',
    '-keyout',
    'key.pem',
  ]);
  run(
    'openssl',
    ['pkcs12', '-export', '-in', 'cert.pem', '-inkey', 'key.pem', '-out', 'cert.pfx', '-passout', 'env:PFX_PASS'],
    { PFX_PASS: password },
  );
  fs.unlinkSync(path.join(dir, 'key.pem'));
  start('MailServer.Api', dir, {
    MAILSERVER_CONFIG: cfg,
    WebmailGrpc__Enabled: 'true',
    WebmailGrpc__AllowInsecureLoopback: 'true',
    WebmailGrpc__Port: grpc,
    WebmailGrpc__CredentialMinutes: process.env.WEBMAIL_SESSION_TEST === '1' ? '1' : '15',
  });
  start('Webmail.Gateway', 'webmail_src', {
    Webmail__MailServerAddress: 'http://127.0.0.1:' + grpc,
    Webmail__AllowInsecureLoopback: 'true',
    Kestrel__Endpoints__Https__Url: url,
    Kestrel__Certificates__Default__Path: path.join(dir, 'cert.pfx'),
    Kestrel__Certificates__Default__Password: password,
  });
  for (const port of [grpc, gateway]) {
    for (let n = 0; n < 150; n++) {
      if (children.some((c) => c.exitCode != null)) throw Error('Webmail startup failed. See ' + dir);
      const ready = await new Promise((resolve) => {
        const socket = net.connect(+port, '127.0.0.1');
        socket
          .once('connect', () => {
            socket.destroy();
            resolve(true);
          })
          .once('error', () => resolve(false));
      });
      if (ready) break;
      await wait(200);
    }
  }
}
let browser, page;
const wait = (ms) => new Promise((r) => setTimeout(r, ms));
const click = async (name) => page.getByRole('button', { name, exact: true }).click();
const label = (key, value) => page.locator('dialog, .compose-pane, .account-form, .meeting-form').getByLabel(key, { exact: true }).fill(value);
const body = () => page.locator('body').innerText();
const shot = (name) => page.screenshot({ path: dir + '/' + name + '.png' });
async function login(name) {
  page = await browser.newPage({ ignoreHTTPSErrors: true, viewport: { width: 1250, height: 800 } });
  page.setDefaultTimeout(12000);
  page.on('console', (message) => {
    if (message.type() === 'error' && !message.text().includes('400 (Bad Request)')) {
      console.error(message.text());
      process.exitCode = 1;
    }
  });
  page.on('pageerror', (e) => {
    console.error(e);
    process.exitCode = 1;
  });

  page.on('response', (r) => {
    if (r.url().includes('actions/') || r.status() >= 400) console.log(r.status(), r.url());
  });
  page.on('dialog', (d) => d.accept());
  await page.goto(url);
  await page.fill('[autocomplete=username]', name + '@demo.example.test');
  await page.fill('[autocomplete=current-password]', password);
  await page.locator('.gateway-login button').click();
  await page.waitForSelector('.compose-entry');
  assert.equal(
    (await page.request.post(url + '/api/webmail/actions/folder', { data: { name: 'forbidden' } })).status(),
    400,
  );
  return page;
}
async function checkFlagMenu(title) {
  const row = page.locator('.message-row').filter({ hasText: title });
  const menu = page.getByRole('menu', { name: '邮件操作' });
  const palette = page.getByRole('menu', { name: '标色' });
  const color = menu.getByRole('menuitem', { name: '标色' });
  const choose = async (name) => {
    await palette.getByRole('menuitemradio', { name }).click();
    await row.locator('.row-menu[title="' + name + '"]').waitFor();
  };
  const capture = async (file) => {
    if (process.env.WEBMAIL_SCREENSHOTS)
      await page.screenshot({ path: path.join(process.env.WEBMAIL_SCREENSHOTS, file + '.png') });
  };
  await row.locator('.message-preview').click({ button: 'right' });
  assert.equal(await palette.count(), 0);
  await menu.getByRole('menuitem', { name: '回复全部' }).waitFor();
  await menu.getByRole('menuitem', { name: '移动到' }).hover();
  await page.getByRole('menu', { name: '移动到' }).getByText('收件箱').waitFor();
  await color.hover();
  assert.equal(await palette.getByRole('menuitemradio').count(), 7);
  await choose('蓝色旗标');
  await page.reload();
  await row.locator('.row-menu[title="蓝色旗标"]').waitFor();
  assert(await row.evaluate(e => e.classList.contains('unread')));
  await row.locator('.message-preview').press('Shift+F10');
  await color.press('ArrowRight');
  await palette.locator('[aria-checked=true]').waitFor();
  assert(await palette.locator('[aria-checked=true]').evaluate(e => e === document.activeElement));
  await page.keyboard.press('ArrowDown');
  assert.equal(await palette.locator(':focus').getAttribute('aria-label'), '紫色旗标');
  await page.keyboard.press('ArrowUp');
  await capture('flags-desktop');
  await page.keyboard.press('Escape');
  await palette.waitFor({ state: 'hidden' });
  await page.keyboard.press('Escape');
  await menu.waitFor({ state: 'hidden' });
  await page.setViewportSize({ width: 390, height: 844 });
  await row.locator('.row-menu').click();
  await menu.waitFor();
  const bounds = await menu.boundingBox();
  assert(bounds.x >= 0 && bounds.x + bounds.width <= 390 && bounds.y + bounds.height <= 844);
  await page.locator('#folder-nav').waitFor({ state: 'hidden' });
  await color.click();
  await palette.waitFor();
  await capture('flags-mobile');
  await choose('紫色旗标');
  await page.setViewportSize({ width: 1250, height: 800 });
  await page.locator('.message-row .mail-check').first().check();
  await page.locator('.message-row .mail-check').nth(1).check();
  await row.click({ button: 'right' });
  await menu.getByText('已选 2 封').waitFor();
  await color.click();
  await choose('绿色旗标');
  assert.equal(await page.locator('.row-menu[title="绿色旗标"]').count(), 2);
  await row.locator('.row-menu').click();
  await color.click();
  await palette.getByRole('menuitem', { name: '清除旗标' }).click();
  await row.locator('.row-menu:not(.marked)').waitFor();
  assert.equal(await page.locator('.row-menu[title="绿色旗标"]').count(), 1);
  await row.click({ button: 'right' });
  await menu.getByText('查看往来邮件').click();
  await page.waitForURL(/keyword=alice%40demo.example.test/);
  await row.waitFor();
  await row.click({ button: 'right' });
  const opened = page.context().waitForEvent('page');
  await menu.getByText('新标签页打开').click();
  const tab = await opened;
  await tab.locator('.letter-subject').filter({ hasText: title }).waitFor();
  await tab.close();
  await page.goto(url + '/mail');
  await row.waitFor();
  console.log('COLORED FLAGS PASS');
}

async function main() {
  await setup();
  const executablePath = [
    process.env.WEBMAIL_CHROME,
    'C:/Program Files/Google/Chrome/Application/chrome.exe',
    'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',
    '/usr/bin/chromium',
    '/usr/bin/google-chrome',
    '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  ].find((p) => p && fs.existsSync(p));
  browser = await chromium.launch({ executablePath, headless: true });
  const title = '联调' + Date.now();
  const alice = await login('alice');
  if (process.env.WEBMAIL_SESSION_TEST === '1') {
    const other = await login('alice');
    const base = url + '/api/webmail/'
    const session = async p => (await p.request.get(base + 'session')).json()
    const headers = { 'X-Webmail-CSRF': (await session(alice)).csrfToken }
    const devices = await (await alice.request.get(base + 'session/devices')).json()
    assert.equal(devices.length, 2)
    assert.equal(devices.filter(d => d.current).length, 1)
    assert.equal((await alice.request.post(base + 'session/activity', { headers })).status(), 204)
    const save = async (draftId = '', sourceAttachments = '') => alice.request.post(base + 'mail/compose', {
      headers, multipart: { draft: 'true', subject: title, textBody: 'draft text', draftId,
        ...(sourceAttachments ? { sourceAttachments } : {
          attachments: { name: 'test.txt', mimeType: 'text/plain', buffer: Buffer.from('text') }
        }) }
    })
    const response = await save()
    assert.equal(response.status(), 200)
    const first = await response.json()
    assert.match(first.draftId, /^[1-9][0-9]+$/)
    assert.equal(first.attachments[0].name, 'test.txt')
    const second = await (await save(first.draftId, first.attachments[0].id)).json()
    assert.equal(second.attachments[0].name, 'test.txt')
    assert.match(second.draftId, /^[1-9][0-9]+$/)
    assert.notEqual(first.draftId, second.draftId)
    assert.equal((await save(first.draftId)).status(), 409)
    if (process.env.WEBMAIL_WAIT_RENEWAL === '1') {
      await wait(63000)
      assert.equal((await alice.request.get(base + 'mail')).status(), 200)
      assert.equal((await other.request.get(base + 'mail')).status(), 200)
    }
    assert.equal((await alice.request.delete(base + 'session/devices/' + devices.find(d => !d.current).id, { headers })).status(), 200)
    assert.equal((await other.request.get(base + 'mail')).status(), 401)
    assert.equal((await alice.request.get(base + 'mail')).status(), 200)
    assert.equal((await alice.request.delete(base + 'session', { headers })).status(), 204)
    assert.equal((await session(alice)).authenticated, false)
    console.log('MULTI-SESSION AND DRAFT VERSION PASS')
    return
  }
  await page.locator('.compose-entry').click();
  await label('收件人', 'support@demo.example.test');
  await label('主题', title);
  await label('正文', '测试原文\n第二行 & <img src=test>');
  await page.locator('.rich-canvas').press('Control+a');
  await click('加粗');
  await page.getByLabel('文字颜色').selectOption({ label: '红色' });
  await page.locator('.rich-canvas').press('End');
  await page.setInputFiles('input[accept^="image/png"]', {
    name: 'pixel.png',
    mimeType: 'image/png',
    buffer: Buffer.from(
      await page.evaluate(() => {
        let c = document.createElement('canvas');
        c.width = c.height = 1;
        return c.toDataURL().split(',')[1];
      }),
      'base64',
    ),
  });
  await page.waitForSelector('.rich-canvas img');
  await page.setInputFiles('.compose-local-attachment input[type=file]', {
    name: '测试.txt',
    mimeType: 'text/plain',
    buffer: Buffer.from('sample'),
  });
  await click('预览');
  await page.waitForSelector('.preview-mode img');
  await click('返回编辑');
  await shot('compose');
  await click('发送');
  await page.waitForSelector('.compose-pane', { state: 'detached' });
  const support = await login('support');
  await checkFlagMenu(title);
  await page.getByText(title, { exact: true }).first().click();
  await page.locator('webmail-message-body iframe').waitFor();
  const star = page.locator('.letter-subject button');
  const palette = page.getByRole('menu', { name: '标色' });
  const assertStandalone = async () => {
    await palette.waitFor();
    assert.equal(await page.getByRole('menu', {name:'邮件操作'}).count(), 0);
    assert.equal(await palette.getByRole('menuitemradio').count(), 7);
    assert.equal(await palette.getByText('返回').count(), 0);
  };
  await star.click();
  await page.locator('.letter-subject .starred-action').waitFor();
  await page.reload();
  await page.locator('.letter-subject .starred-action').waitFor();
  assert.equal(await star.locator('svg').evaluate(el => getComputedStyle(el).fill), 'rgb(245, 215, 112)');
  await star.click({button:'right'});
  await assertStandalone();
  assert.equal(await palette.locator('[aria-checked=true]').count(), 0);
  await shot('star-palette');
  await page.keyboard.press('Escape');
  await palette.waitFor({state:'hidden'});
  await click('更多邮件操作');
  await page.locator('.reader-tools').getByText('标色',{exact:true}).click();
  await assertStandalone();
  await palette.getByRole('menuitemradio',{name:'红色旗标'}).click();
  await star.locator('.mail-flag').waitFor();
  await page.reload();
  await star.getByRole('img',{name:'红色旗标'}).waitFor();
  await star.click();
  await page.locator('.letter-subject button[aria-pressed=false]').waitFor();
  await star.click();
  await page.locator('.letter-subject .starred-action').waitFor();
  await star.click();
  await page.locator('.letter-subject button[aria-pressed=false]').waitFor();
  console.log('YELLOW STAR AND STANDALONE PALETTE PASS');
  const frame = page.frameLocator('webmail-message-body iframe');
  assert.match(await frame.locator('b,strong').first().innerText(), /测试原文/);
  assert.equal(
    await frame
      .locator('span')
      .first()
      .evaluate((e) => getComputedStyle(e).color),
    'rgb(184, 33, 33)',
  );
  assert.equal(
    await frame
      .locator('img')
      .first()
      .evaluate((e) => e.naturalWidth),
    1,
  );
  await click('回复');
  await page.locator('.rich-canvas blockquote').waitFor();
  assert.match(await page.locator('.rich-canvas blockquote').innerText(), /测试原文/);
  await page.locator('.rich-canvas').press('Control+Home');
  await page.keyboard.insertText('收到，谢谢！');
  await click('紧急邮件');
  await click('需要回执');
  await shot('inline-reply');
  await click('发送');
  await page.waitForSelector('.compose-pane', { state: 'detached' });
  page = alice;
  await page.goto(url + '/mail');
  await page
    .getByText('Re: ' + title, { exact: true })
    .first()
    .click();
  await page.waitForSelector('webmail-message-body iframe');
  const block = page.frameLocator('webmail-message-body iframe').locator('blockquote');
  assert.equal(await block.count(), 1);
  assert.match(await block.innerText(), /测试原文/);
  assert.equal(await block.evaluate((x) => getComputedStyle(x).borderLeftWidth), '3px');
  assert.equal(await block.locator('img').evaluate((e) => e.naturalWidth), 1);
  assert.doesNotMatch(await block.innerText(), />>>/);
  await shot('reply');
  console.log('HTML PASS');
  const modalDone = () => page.waitForSelector('dialog[open]', { state: 'detached' });
  await click('添加星标');
  await page.waitForSelector('[aria-label=取消星标]');
  await page.getByRole('button', {name:'星标邮件'}).click();
  await page.locator('.message-preview').filter({hasText:title}).waitFor();
  page = support;
  await page.goto(url + '/mail');
  await page.getByText(title, { exact: true }).first().click();
  await page.locator('button[aria-label=转发]').click();
  await label('收件人', 'alice@demo.example.test');
  await click('密送');
  await label('密送', 'support@demo.example.test');
  await label('正文', '转发正文');
  await page.locator('.rich-canvas').press('Control+a');
  await click('有序列表');
  await page.locator('.compose-pane').getByRole('button', {name:'更多',exact:true}).click();
  await click('存草稿');
  await page.waitForSelector('.compose-pane', {state:'detached'});
  await page.getByText('草稿箱', { exact: true }).first().click();
  await page
    .getByText('Fwd: ' + title, { exact: true })
    .first()
    .click();
  await page.waitForSelector('.compose-pane');
  assert.match(await page.locator('#compose-bcc-input-field').innerText(),/support@demo.example.test/);
  assert.match(await body(), /测试.txt/);
  assert.match(await page.locator('.rich-canvas ol').innerText(), /转发正文/);
  await click('发送');
  await page.waitForSelector('.compose-pane', {state:'detached'});
  page = alice;
  await page.goto(url + '/mail');
  await page
    .getByText('Fwd: ' + title, { exact: true })
    .first()
    .click();
  await page.waitForSelector('.reader-files');
  console.log('DRAFT PASS');
  const accountPage = async (name) => {
    await click('账户菜单');
    await click(name);
    await page.locator('.account-content').waitFor();
    assert.equal(new URL(page.url()).pathname, { '新建文件夹': '/settings/folders', '收信规则': '/settings/rules', '邮箱设置': '/settings' }[name]);
    assert.equal(new URL(page.url()).hash, '');
    assert.equal(await page.locator('.account-work nav').getByText('会议').count(), 0);
    assert.equal(await page.locator('dialog[open]').count(), 0);
  };
  const returned = () => page.locator('.account-content, .meeting-page').waitFor({state:'detached'});
  const gap = await page.locator('.letter-envelope').evaluate(el =>
    el.querySelector('.letter-sender').getBoundingClientRect().left - el.querySelector('.avatar').getBoundingClientRect().right);
  assert(gap < 20);
  await accountPage('新建文件夹');
  await label('文件夹名称', title);
  await shot('folders');
  await click('新建文件夹');
  await returned();
  await page.getByLabel('移动到', { exact: true }).selectOption({ label: title });
  await page.waitForSelector('.reader-empty');
  await accountPage('邮箱设置');
  await page.locator('.account-form').waitFor();
  assert.equal(await page.getByText(/Sieve|回复间隔/).count(), 0);
  const vacation = page.getByRole('switch',{name:'邮件自动回复'});
  await vacation.click();
  await page.getByLabel('自动回复内容').fill('您好，外出期间无法及时回复邮件，回来后会尽快联系您。');
  await click('预览');
  await shot('preferences');
  await page.getByLabel('回复时间').selectOption('always');
  await click('保存');
  await returned();
  await accountPage('邮箱设置');
  await page.getByRole('switch',{checked:true}).waitFor();
  assert.equal(await page.getByLabel('回复时间').inputValue(),'always');
  await vacation.click();
  await click('保存');
  await returned();
  await accountPage('收信规则');
  await click('新建收信规则');
  const matchInput = page.getByLabel('匹配内容');
  await matchInput.fill('sales@demo.example.test');
  await matchInput.press('Enter');
  await matchInput.fill('support@demo.example.test');
  await matchInput.press('Enter');
  assert.equal(await page.locator('.pills span').count(), 2);
  await page.getByLabel('投递到').selectOption({label:title});
  await page.getByLabel('规则名称').fill('支持团队来信');
  await shot('rule-edit');
  await click('保存规则');
  await page.getByRole('switch', {checked:true}).waitFor();
  await page.reload();
  await page.getByRole('switch', {checked:true}).waitFor();
  assert.equal(page.url(), url + '/settings/rules');
  await shot('rules');
  const toggle = page.getByRole('switch', {name:'支持团队来信'});
  await toggle.click();
  await page.getByRole('switch', {checked:false}).waitFor();
  await toggle.click();
  await page.getByRole('switch', {checked:true}).waitFor();
  await page.setViewportSize({width:390,height:844});
  await click('新建收信规则');
  await page.getByLabel('匹配字段').selectOption('Subject');
  await page.getByLabel('匹配内容').fill('月报');
  await page.getByLabel('投递到').selectOption({label:'归档'});
  await page.getByLabel('规则名称').fill('报表');
  await shot('mobile-rule');
  assert(await page.locator('.rule-dialog').evaluate(el=>el.scrollWidth<=el.clientWidth));
  await click('保存规则');
  const report = page.locator('.rule').filter({hasText:'报表'});
  await report.getByLabel('上移').click();
  await page.locator('.rule').first().filter({hasText:'报表'}).waitFor();
  await report.getByText('编辑').click();
  await page.getByLabel('规则名称').fill('每月汇总');
  await click('保存规则');
  await page.locator('.rule').filter({hasText:'每月汇总'}).getByText('删除').click();
  await click('确认删除');
  await page.locator('.rule').filter({hasText:'每月汇总'}).waitFor({state:'detached'});
  await page.locator('.account-work').getByText('邮箱设置').click();
  await page.getByRole('switch',{checked:false}).waitFor();
  await vacation.click();
  assert((await body()).includes('外出期间'));
  await vacation.click();
  await page.setViewportSize({width:1250,height:800});
  await click('返回邮箱');
  await returned();
  await page.locator('.meeting-link a').click();
  await page.waitForURL(url + '/meetings/new');
  assert(await page.locator('.topbar .search').isVisible());
  assert(await page.locator('.sidebar .compose-entry').isVisible());
  assert(await page.locator('.main.split-mail').isHidden());
  assert.equal(await page.locator('.sidebar .active').innerText(), '会议');
  await page.locator('.sidebar button').filter({hasText:'收件箱'}).click();
  await page.locator('.main.split-mail').waitFor();
  assert.equal(new URL(page.url()).pathname, '/mail');
  await page.locator('.meeting-link a').click();
  await page.waitForURL(url + '/meetings/new');
  await page.reload();
  await page.locator('.meeting-page').waitFor();
  assert.equal(page.url(), url + '/meetings/new');
  assert.equal(await page.locator('.account-work').count(), 0);
  await label('会议主题', '会议' + title);
  await label('参会邮箱', 'support@demo.example.test');
  await page.getByLabel('参会邮箱').press('Enter');
  await page.locator('#meeting-guests-field .recipient-pill').waitFor();
  await label('会议说明', '单独显示的会议说明');
  await page.getByLabel('重复频率').selectOption('WEEKLY');
  await page.getByLabel('重复间隔（周）').fill('2');
  await page.getByLabel('重复总次数').fill('4');
  await shot('meeting');
  await page.setViewportSize({width:390,height:844});
  await page.locator('#folder-nav').waitFor({state:'hidden'});
  await shot('meeting-mobile');
  assert(await page.locator('.meeting-page').evaluate(el => el.scrollWidth <= el.clientWidth));
  await page.setViewportSize({width:1250,height:800});
  await click('发送邀请');
  await returned();
  page = support;
  await page.goto(url + '/mail');
  await page
    .getByText('会议' + title, { exact: false })
    .first()
    .click();
  await page.locator('.feature-card').waitFor();
  assert(!(await page.locator('.feature-card').first().innerText()).includes('单独显示的会议说明'));
  await page.getByText('每2周重复，共 4 次').waitFor();
  await shot('invite');
  const downloadBytes = async name => {
    const link = page.getByRole('link', { name: '下载 ' + name, exact: true });
    const response = await page.request.get(new URL(await link.getAttribute('href'), url).href);
    assert(response.ok());
    return response.body();
  };
  const ics = await downloadBytes('meeting.ics');
  assert.match(ics.toString(), /ORGANIZER.*alice@demo.example.test/i);
  await click('接受');
  await page.waitForSelector('.action-toast');
  assert.match(await body(), /support@demo.example.test（接受）/);
  const invitationUrl = page.url();
  await page.getByRole('button', { name: '转发', exact:true }).first().click();
  await label('收件人', 'support@demo.example.test');
  await label('主题', 'ICS-copy-' + title);
  await click('发送');
  await page.locator('.compose-pane').waitFor({state:'detached'});
  await page.goto(url + '/mail');
  await page.locator('.message-row').filter({hasText:'ICS-copy-' + title}).first().locator('.message-preview').click();
  await page.locator('.feature-card').waitFor();
  assert.deepEqual(await downloadBytes('meeting.ics'), ics);
  await page.goto(invitationUrl);
  await page.locator('.feature-card').waitFor();
  console.log('C07 ICS FORWARD PASS');
  await page.getByRole('button', { name: '回复' ,exact:true }).first().click();
  await page.setViewportSize({ width: 390, height: 844 });
  await page.locator('.rich-canvas blockquote').scrollIntoViewIfNeeded();
  await shot('mobile');
  assert.equal(await page.locator('.quote-preview').count(), 0);
  assert(await page.locator('.compose-send').isVisible());
  assert(await page.evaluate(() => document.documentElement.scrollWidth <= 390));
  console.log('MOBILE PASS');
  page = alice;
  await page.goto(url + '/mail');
  await page.locator('.sidebar button').filter({hasText:title}).click();
  await page.locator('.message-row').filter({ hasText: '会议' + title }).first().click();
  console.log('ACCOUNT PAGES AND RULE DELIVERY PASS');
  await page.locator('.feature-card summary').filter({ hasText: '回复历史' }).waitFor();
  const meetingCard = page.locator('.feature-card').first();
  assert.match(await meetingCard.locator('.attendance-counts').innerText(), /接受 1/);
  assert.match(await meetingCard.innerText(), /内部/);
  assert(await meetingCard.locator('time').first().isVisible());
  await meetingCard.locator('summary').click();
  assert.match(await meetingCard.locator('details').innerText(), /support@demo.example.test（接受）/);
  await shot('meeting-attendance');
  assert.equal(await meetingCard.getByText('提醒未回复人员').count(), 0);
  let cancellations = 0;
  let nativeDialogs = 0;
  page.on('dialog', () => nativeDialogs++);
  page.on('request', req => { if (req.url().endsWith('/meeting-cancel')) cancellations++; });
  await click('取消会议');
  const dialog = page.getByRole('dialog', { name: '确认取消整个系列的会议？' });
  await dialog.waitFor();
  assert((await dialog.innerText()).includes('会议' + title));
  assert.equal(await dialog.locator(':focus').innerText(), '保留会议');
  await shot('cancel-meeting');
  await page.keyboard.press('Escape');
  await modalDone();
  await click('取消会议');
  await click('保留会议');
  await modalDone();
  assert.equal(cancellations, 0);
  await page.setViewportSize({ width: 390, height: 844 });
  await click('取消会议');
  await dialog.waitFor();
  assert(await dialog.evaluate(el => el.scrollWidth <= el.clientWidth));
  await click('确认取消');
  await modalDone();
  await page.locator('.feature-card strong').filter({ hasText: '已取消' }).waitFor();
  assert.equal(cancellations, 1);
  assert.equal(nativeDialogs, 0);
  console.log('MEETING CANCEL DIALOG PASS');
  await page.setViewportSize({width:1250,height:800});
  await accountPage('新建文件夹');
  const folderRow = page.locator('.account-content tbody tr').filter({hasText:title});
  const remove = folderRow.getByText('删除');
  await remove.click();
  await click('取消');
  await remove.click();
  await shot('folder-delete');
  await click('确认删除');
  await folderRow.waitFor({state:'detached'});
  await click('返回邮箱');
  await returned();
  await page.locator('.sidebar button').filter({hasText:'收件箱'}).click();
  await page.locator('.message-row').filter({hasText:'会议' + title}).first().waitFor();
  await page.locator('.message-row').filter({hasText:'Fwd: ' + title}).first().waitFor();
  console.log('FOLDER DELETE TO INBOX PASS');
  await page.locator('.compose-entry').click();
  const timed = '定时' + title;
  await label('收件人', 'support@demo.example.test');
  await label('主题', timed);
  await label('正文', '定时投递验证');
  const cards = [
    {name:'ok.vcf', mimeType:'text/vcard', buffer:Buffer.from('BEGIN:VCARD\r\nVERSION:4.0\r\nFN:李\r\n 明\r\nTEL:123\r\nTEL:456\r\nEMAIL:contact@example.test\r\nEND:VCARD\r\n')},
    {name:'bad.vcf', mimeType:'text/vcard', buffer:Buffer.from('BEGIN:VCARD\r\nFN:broken')}
  ];
  await page.setInputFiles('.compose-local-attachment input[type=file]', cards);
  await click('紧急邮件');
  await click('需要回执');
  await click('定时发送');
  const due = Date.now() + 8000;
  await label('发送时间', new Date(due - new Date().getTimezoneOffset()*60000).toISOString().slice(0,19));
  await click('设置时间');
  await click('确认定时发送');
  await page.locator('.compose-pane').waitFor({state:'detached'});
  page = support;
  await page.setViewportSize({width:1250,height:800});
  await page.goto(url + '/mail');
  const rows = page.locator('.message-row');
  const scheduledRow = rows.filter({hasText:timed});
  await rows.first().waitFor();
  assert.equal(await scheduledRow.count(), 0);
  while (Date.now() < due + 20000 && !await scheduledRow.count()) {
    await wait(1000);
    await page.reload();
    await rows.first().waitFor();
  }
  assert.equal(await scheduledRow.count(), 1);
  assert(Date.now() >= due - 1000);
  const preview = scheduledRow.locator('.message-preview');
  await preview.click();
  await page.locator('.letter-subject').waitFor();
  const raw = await page.request.get(url + '/api/webmail' + new URL(page.url()).pathname + '/raw');
  assert(raw.ok());
  await page.getByText('联系人 · 李明').waitFor();
  assert.match(await body(), /123、456/);
  assert.match(await body(), /contact@example.test/);
  assert.equal(await page.locator('.feature-card').count(), 1);
  assert.match(await page.frameLocator('webmail-message-body iframe').locator('body').innerText(), /定时投递验证/);
  for (const card of cards) assert.deepEqual(await downloadBytes(card.name), card.buffer);
  console.log('V01 VCARD PREVIEW AND DOWNLOAD PASS');
  const headers = (await raw.text()).split(/\r?\n\r?\n/)[0];
  assert.match(headers, /Importance: high/i);
  assert.match(headers, /X-Priority: 1/i);
  assert.match(headers, /Disposition-Notification-To: .*alice@demo.example.test/i);
  console.log('SCHEDULE PRIORITY RECEIPT PASS');
  const action = name => page.getByRole('menuitem', {name,exact:true});
  const folder = name => page.locator('.sidebar button').filter({hasText:name}).click();
  const purge = action('彻底删除');
  await preview.click({button:'right'});
  await action('移到垃圾箱').waitFor();
  assert.equal(await purge.count(),0);
  await action('移到垃圾箱').click();
  await scheduledRow.waitFor({state:'detached'});
  await folder('垃圾邮件');
  await scheduledRow.locator('.row-menu').click();
  await action('删除').waitFor();
  assert.equal(await purge.count(),0);
  await page.keyboard.press('Escape');
  await preview.click({button:'right'});
  await purge.waitFor();
  await action('删除').click();
  await scheduledRow.waitFor({state:'detached'});
  await folder('已删除');
  await preview.click({button:'right'});
  await purge.click();
  await click('确认彻底删除');
  await scheduledRow.waitFor({state:'detached'});
  await folder('草稿箱');
  await rows.first().waitFor();
  const draftTitle = await rows.first().locator('.message-subject').innerText();
  await rows.first().locator('.message-preview').click({button:'right'});
  await action('删除').click();
  await rows.filter({hasText:draftTitle}).waitFor({state:'detached'});
  await folder('已删除');
  await page.waitForLoadState('networkidle');
  assert.equal(await rows.filter({hasText:draftTitle}).count(),0);
  assert.equal(await scheduledRow.count(),0);
  console.log('CONTEXT PURGE AND DRAFT DELETE PASS');
}
main()
  .catch(async (e) => {
    console.log(e.message);
    if (page) {
      console.log((await body()).slice(-500));
      await shot('error');
    }
    process.exitCode = 1;
  })
  .finally(async () => {
    await browser?.close();
    children.forEach((c) => c.kill());
  });
