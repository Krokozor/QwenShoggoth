// Дымовой прогон страницы /background — весь UI подсистемы фоновых джоб
// (BACKGROUND_JOBS.md): рендер очереди, control-plane пауза/возобновление.
// Запуск: dotnet publish src/Shoggoth.Host -c Release -o <dir> &&
//   node tests/background-smoke.cjs <dir>/Shoggoth.Host.dll
// CHROME_BIN — chrome-headless-shell.exe (по умолчанию ищется в ms-playwright).
const assert = require('node:assert/strict')
const fs = require('node:fs')
const os = require('node:os')
const path = require('node:path')
const {spawn} = require('node:child_process')

if (!process.argv[2]) {
  console.error('usage: node tests/background-smoke.cjs <dir>/Shoggoth.Host.dll')
  process.exit(2)
}

const dll = path.resolve(process.argv[2])
const playwrightDir = path.join(process.env.LOCALAPPDATA ?? '', 'ms-playwright')
const chromePath = process.env.CHROME_BIN ||
  (fs.existsSync(playwrightDir)
    ? fs.readdirSync(playwrightDir)
        .filter(d => d.startsWith('chromium_headless_shell-'))
        .map(d => path.join(playwrightDir, d,
          'chrome-headless-shell-win64', 'chrome-headless-shell.exe'))
        .find(p => fs.existsSync(p))
    : undefined)
assert(fs.existsSync(dll), 'dll not found: ' + dll)
assert(chromePath && fs.existsSync(chromePath), 'chrome-headless-shell not found')

const root = fs.mkdtempSync(path.join(os.tmpdir(), 'qs-background-smoke-'))
const dataDir = path.join(root, 'data')
const configDir = path.join(root, 'config')
fs.mkdirSync(dataDir, {recursive: true})
fs.mkdirSync(configDir, {recursive: true})
fs.writeFileSync(path.join(configDir, 'server-preference.json'), JSON.stringify({allowAutoSelection: true}))

const host = spawn('dotnet', [dll, '--urls', 'http://127.0.0.1:0',
  '--Shoggoth:RepoRoot', root, '--Shoggoth:DataDirectory', dataDir,
  '--Shoggoth:ConfigDirectory', configDir,
  '--Shoggoth:ServerUrl', 'http://127.0.0.1:1/v1'],
  {cwd: path.dirname(dll), windowsHide: true, env: {...process.env, ASPNETCORE_ENVIRONMENT: 'Production'}})
const chrome = spawn(chromePath, ['--no-first-run', '--disable-gpu', '--remote-debugging-port=0',
  '--user-data-dir=' + path.join(root, 'profile'), 'about:blank'], {windowsHide: true})

let origin, port, socket, requestId = 0
const waiting = new Map()
const delay = ms => new Promise(resolve => setTimeout(resolve, ms))
host.stdout.on('data', chunk => {
  origin ??= String(chunk).match(/Now listening on: (http:\/\/127\.0\.0\.1:\d+)/)?.[1]
})
chrome.stderr.on('data', chunk => {
  port ??= String(chunk).match(/DevTools listening on ws:\/\/127\.0\.0\.1:(\d+)/)?.[1]
})

async function until(predicate, label) {
  for (let i = 0; i < 150; i++) {
    if (await predicate()) return
    await delay(100)
  }
  throw Error('Timeout waiting for ' + label)
}

function send(method, params = {}) {
  return new Promise((resolve, reject) => {
    const id = ++requestId
    waiting.set(id, {resolve, reject})
    socket.send(JSON.stringify({id, method, params}))
  })
}

async function run(expression) {
  const response = await send('Runtime.evaluate', {expression, returnByValue: true})
  if (response.exceptionDetails) throw Error(response.exceptionDetails.exception.description)
  return response.result.value
}

async function api(url, body) {
  const res = await fetch(origin + url, body === undefined ? {} : {
    method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify(body)
  })
  assert(res.ok, url + ' HTTP ' + res.status)
  return body === undefined ? res.json() : res.json().catch(() => null)
}

async function check() {
  await until(() => origin && port, 'host and browser')
  assert.equal((await api('/health')).dataDirectory, dataDir)

  // Активный проект нужен: /background рендерится только для него.
  const project = await api('/api/projects', {name: 'Smoke'})
  await api(`/api/projects/${project.id}/switch`, {})
  await until(async () => (await api('/api/projects')).some(p => p.active), 'active project')

  const [page] = await (await fetch('http://127.0.0.1:' + port + '/json/list')).json()
  socket = new WebSocket(page.webSocketDebuggerUrl)
  const pageErrors = []
  socket.onmessage = ({data}) => {
    const msg = JSON.parse(data)
    if (msg.method === 'Runtime.exceptionThrown') {
      pageErrors.push(msg.params?.exceptionDetails?.exception?.description
        ?? msg.params?.exceptionDetails?.text ?? 'unknown exception')
      return
    }
    if (msg.method === 'Log.entryAdded') {
      pageErrors.push('log: ' + (msg.params?.entry?.text ?? ''))
      return
    }
    if (!waiting.has(msg.id)) return
    const {resolve, reject} = waiting.get(msg.id)
    waiting.delete(msg.id)
    if (msg.error) reject(Error(msg.error.message))
    else resolve(msg.result)
  }
  await new Promise(resolve => { socket.onopen = resolve })
  await send('Runtime.enable')
  await send('Log.enable')

  await send('Page.navigate', {url: origin + '/background'})
  await until(() => run(`!!document.querySelector('h1')?.textContent.includes('Фоновые задачи')`), 'background page header')
  // blazor.web.js: h1 приходит из SSR-пререндера, но @onclick живёт только после
  // принятия компонента InteractiveServer-circuit'ом. Даём circuit подключиться.
  await delay(3000);

  // Пустая очередь + кнопка паузы.
  await until(() => run(`!!document.querySelector('.toolbar .btn')`), 'pause button')
  await until(() => run(`document.body.textContent.includes('Очередь пуста')`), 'empty state')
  assert.ok((await run(`document.querySelector('.toolbar .btn').textContent`)).includes('Пауза'), 'pause label')

  // Пауза → состояние меняется (клик ретраим: ранние клики до принятия circuit — no-op).
  let paused = false;
  for (let i = 0; i < 15 && !paused; i++) {
    await run(`document.querySelector('.toolbar .btn').click()`);
    await delay(400);
    paused = await run(`document.querySelector('.toolbar .btn').textContent.includes('Возобновить')`);
  }
  if (!paused) {
    const diag = await run(`JSON.stringify({
      btn: document.querySelector('.toolbar .btn')?.textContent,
      errorUi: !!document.querySelector('#blazor-error-ui'),
      body: document.body.textContent.slice(0, 200)
    })`);
    throw Error('Pause did not apply. diag=' + diag + '\npageErrors=' + JSON.stringify(pageErrors));
  }
  assert.ok((await run(`document.body.textContent.includes('на паузе')`)), 'paused hint')

  // Возобновление → обратно.
  await run(`document.querySelector('.toolbar .btn').click()`)
  await until(() => run(`document.querySelector('.toolbar .btn').textContent.includes('Пауза')
    && !document.querySelector('.toolbar .btn').textContent.includes('Возобновить')`), 'resumed label')

  console.log('OK: /background renders, empty state, pause/resume work')
}

check()
  .catch(err => { console.error(err); process.exitCode = 1 })
  .finally(() => {
    try { socket?.close() } catch { /* noop */ }
    try { chrome.kill() } catch { /* noop */ }
    try { host.kill() } catch { /* noop */ }
    try { fs.rmSync(root, {recursive: true, force: true}) } catch { /* noop */ }
  })