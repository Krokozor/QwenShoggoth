// Запуск с Node.js 22+ на Windows. Первый аргумент — путь к опубликованной Shoggoth.Host.dll.
// CHROME_BIN указывает на chrome-headless-shell.exe. Используются только временные данные.
const assert = require('node:assert/strict')
const fs = require('node:fs')
const os = require('node:os')
const path = require('node:path')
const {spawn} = require('node:child_process')

const dll = path.resolve(process.argv[2])
const chromePath = process.env.CHROME_BIN || path.join(process.env.LOCALAPPDATA,
  'ms-playwright/chromium_headless_shell-1223/chrome-headless-shell-win64/chrome-headless-shell.exe')
assert(fs.existsSync(dll) && fs.existsSync(chromePath))
const root = fs.mkdtempSync(path.join(os.tmpdir(), 'qs-ui-check-'))
const dataDir = path.join(root, 'data')
const configDir = path.join(root, 'config')
fs.mkdirSync(configDir)
const host = spawn('dotnet', [dll, '--urls', 'http://127.0.0.1:0', '--Shoggoth:RepoRoot', root,
  '--Shoggoth:DataDirectory', dataDir, '--Shoggoth:ConfigDirectory', configDir,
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
  return res.json()
}

async function check() {
  await until(() => origin && port, 'host and browser')
  assert.equal((await api('/health')).dataDirectory, dataDir)
  const [page] = await (await fetch('http://127.0.0.1:' + port + '/json/list')).json()
  socket = new WebSocket(page.webSocketDebuggerUrl)
  socket.onmessage = ({data}) => {
    const msg = JSON.parse(data)
    if (!waiting.has(msg.id)) return
    const {resolve, reject} = waiting.get(msg.id)
    waiting.delete(msg.id)
    if (msg.error) reject(Error(msg.error.message))
    else resolve(msg.result)
  }
  await new Promise(resolve => { socket.onopen = resolve })
  const beta = await api('/api/projects', {name:'Project Beta'})
  assert.equal((await api('/api/board', {title:'Beta-title', description:'Beta-description'})).id, 'T-1')
  await api('/api/projects', {name:'Project Alpha'})
  assert.equal((await api('/api/board', {title:'Alpha-title', description:'Alpha-description'})).id, 'T-1')

  const click = async selector => {
    await until(() => run(`!!window.uiPrefs?._handler && !!document.querySelector('${selector}')`), selector)
    await run(`document.querySelector('${selector}').click()`)
  }
  await send('Page.navigate', {url: origin + '/settings'})
  await click('.import-details summary')
  await run(`const input = document.querySelector('.import-details textarea')
    input.value = '[{"id":"B","baseUrl":"http://127.0.0.1:1/v1"}]'
    input.dispatchEvent(new Event('change', {bubbles:true}))`)
  await click('.import-details .btn-primary')
  await until(() => run(`!!document.querySelector('code[title="B"]')`), 'servers imported')
  const marks = `[...document.querySelectorAll('.server-menu .server-picker-mark')].map(e => e.closest('button').title)`
  const pickB = '.server-picker-pick[title="Выбрать сервер B"]'
  for (const view of ['.agent-head', '.toolbar']) {
    await send('Page.navigate', {url: origin + '/agents'})
    await click('[aria-label="Операции над агентом"]')
    await click('.agent-head [title^="Переименовать"]')
    await click('.modal .field input[type="checkbox"]')
    await click('.server-picker-available-row')
    await click('.server-picker-available-row:only-child')
    await click('.modal:has([data-server-id="default"] + [data-server-id="B"]) .modal-actions .btn-primary')
    await until(() => run("!document.querySelector('.modal')"), 'saved server list')
    if (view === '.toolbar') await click('.agent-head .agent-name a')
    await click(view + ' .ws-server-pin-btn')
    await until(() => run("!!document.querySelector('.server-menu')"), 'server picker')
    assert.deepEqual(await run(marks), [], view)
    assert.match(await run("document.querySelector('.server-menu').innerText"), /Выбор сервера заменит список приоритетов ноды/)
    await click(pickB)
    await until(() => run("!document.querySelector('.server-menu')"), 'quick pick closed')
    await click('.ws-server-pin-btn')
    await until(() => run("!!document.querySelector('.server-menu')"), 'reopen server picker')
    assert.deepEqual(await run(marks), ['Выбрать сервер B'], view)
    await click(pickB)
    await click('.server-picker-auto')
    await until(() => run("!document.querySelector('.server-menu')"), 'reset')
  }
  const project = (await api('/api/projects')).find(p => p.active)
  const log = fs.readFileSync(path.join(dataDir, 'projects', project.id, 'board', 'events.jsonl'), 'utf8')
  const pins = log.trim().split('\n').map(JSON.parse).filter(e => e.Type === 'agent.server_pinned')
  const changes = [['default', 'B'], ['B'], null]
  assert.deepEqual(pins.map(e => JSON.parse(e.PayloadJson).serverPreference), [...changes, ...changes])

  await send('Page.navigate', {url: origin + '/tasks/T-1'})
  const editTitle = "document.querySelector('.form-grid label input:not([type])')?.value"
  await until(async () => await run(editTitle) === 'Alpha-title', 'Alpha form')
  await delay(1200)
  // Второй клиент переключает глобально активный проект, не перезагружая первую вкладку.
  await api('/api/projects/' + beta.id + '/switch', {})
  await until(() => run("document.body.innerText.includes('Project Beta')"), 'Beta project')
  await delay(400)
  const draft = await run(editTitle)
  const before = (await api('/api/board'))[0]
  assert.equal(before.title, 'Beta-title')
  console.log(JSON.stringify({active:'Beta', draft, before:before.title}))
  if (draft === 'Alpha-title') {
    await run("[...document.querySelectorAll('button')].find(e=>e.textContent.trim()==='Сохранить').click()")
    await delay(1000)
  }
  const after = (await api('/api/board'))[0]
  console.log(JSON.stringify({after:after.title, description:after.description}))
  assert.equal(after.title, 'Beta-title', 'A draft from Alpha overwrote Beta')
  assert.equal(after.description, 'Beta-description')
  assert.equal(draft, 'Beta-title', 'The form did not switch projects')
}

check().catch(error => {
  console.error(error)
  process.exitCode = 1
}).finally(() => {
  socket?.close()
  chrome.kill()
  host.kill()
})
