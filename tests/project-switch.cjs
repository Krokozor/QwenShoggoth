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
const widgets = []
const root = fs.mkdtempSync(path.join(os.tmpdir(), 'qs-ui-check-'))
const dataDir = path.join(root, 'data')
const configDir = path.join(root, 'config')
widgets.push({Surface:'workspace-node', Id:'browser', Side:'right', Visible:false, Order:1})
widgets.push({surface:'agents-card', id:'menu', side:'left', visible:true, order:1},
             {surface:'agents-card', id:'todo', side:'left', visible:true, order:0},
             {surface:'agents-card', id:'state', visible:false})
fs.mkdirSync(configDir)
fs.writeFileSync(path.join(configDir, 'toolbar.json'), JSON.stringify({widgets}))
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
  await api('/api/agents/' + (await api('/api/agents'))[0].id + '/todo', {todos:[{content:'Проверить длинное название задачи в меню', status:'in_progress'}]})
  await send('Emulation.setDeviceMetricsOverride', {width:640, height:900, deviceScaleFactor:1, mobile:false})
  await send('Page.navigate', {url: origin + '/agents'})
  await until(() => run("!!window.uiPrefs?._handler && !!document.querySelector('.agent-head .spacer')"), 'agent card')
  assert.equal(await run(`document.querySelectorAll('.agent-head .badge[class*="state-"]').length`), 0, 'agents-card state')
  assert(await run(`!!document.querySelector('.agent-head .badge[title^="TODO"] ~ .popup-group ~ .spacer')`), 'TODO before menu on the left')
  await run(`document.querySelector('.agent-head [aria-label="Операции над агентом"]').click()`)
  await until(() => run("document.querySelector('.agent-head .popup-menu')?.getBoundingClientRect().right <= innerWidth"), 'menu fits')
  await send('Emulation.clearDeviceMetricsOverride')
  await send('Page.navigate', {url: origin + '/workspace'})
  await until(() => run(`!!document.querySelector('.ws-node-header:has(.badge[class*="state-"]) button[aria-label="Операции над нодой"]')`), 'Workspace state and menu')
  await send('Page.navigate', {url: origin + '/settings'})
  await until(() => run("location.pathname === '/settings' && !!window.uiPrefs?._handler"), 'settings')
  await run(`[...document.querySelectorAll('button')].find(e => e.innerText.trim() === 'Интерфейс').click()`)
  await until(() => run("document.querySelectorAll('.toolbar-constructor').length === 2"), 'independent editors')
  await run(`[...document.querySelectorAll('summary')].find(e => e.innerText.trim() === 'Карточки агентов').click()`)
  const card = "document.querySelector('details[open] .toolbar-constructor')"
  assert.match(await run(`${card}.querySelector('.tc-preview h4').innerText`), /карточк/i)
  const badges = `[...${card}.querySelectorAll('.tc-preview .badge')].filter(e => e.innerText.trim()).length`
  assert.equal(await run(badges), 6, 'conditional card badges')
  const toolbar = path.join(configDir, 'toolbar.json')
  await run(`${card}.querySelector('.toolbar button').click()`)
  await until(async () => await run(badges) === 7, 'state restored in preview')
  assert.equal(fs.readFileSync(toolbar, 'utf8'), JSON.stringify({widgets}), 'reset stays local')
  const drag = (target, type) => run(`${target}.dispatchEvent(new DragEvent('${type}', {bubbles:true}))`)
  for (const type of ['dragstart', 'drop', 'dragend']) await drag(`${card}.querySelector('.tc-item')`, type)
  await drag("document.querySelector('.toolbar-constructor .tc-item')", 'dragstart')
  await drag(`${card}.querySelector('.tc-palette')`, 'drop')
  await run(`${card}.querySelector('.toolbar .btn-primary').click()`)
  await until(() => JSON.parse(fs.readFileSync(toolbar, 'utf8')).Widgets?.some(w => w.Surface === 'agents-card' && w.Id === 'state' && w.Visible && w.Order === 0), 'saved state first')
  assert.deepEqual(JSON.parse(fs.readFileSync(toolbar, 'utf8')).Widgets.find(w => w.Id === 'browser'), widgets.find(w => w.Id === 'browser'))
  await send('Page.navigate', {url: origin + '/agents'})
  await until(() => run(`!!document.querySelector('.agent-card .agent-head .badge[class*="state-"]')`), 'state restored on agent card')
  await api('/api/projects', {name:'Project Alpha'})
  assert.equal((await api('/api/board', {title:'Alpha-title', description:'Alpha-description'})).id, 'T-1')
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
