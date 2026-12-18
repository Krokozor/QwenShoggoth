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
const snapshot = path.join(root, 'data', 'notifications.json')
fs.mkdirSync(path.dirname(snapshot))
fs.writeFileSync(snapshot, JSON.stringify([{Id:1, Source:'Система', Text:'Старый выход', Ts:new Date(), Link:'/processes'}]))
const dataDir = path.join(root, 'data')
widgets.push({surface:'workspace-node', id:'state', side:'right', visible:true, order:1},
             {surface:'workspace-node', id:'menu', side:'left', visible:true, order:1})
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

async function checkProjectReload() {
  const url = origin + '/agents?view=projects#selection'
  await send('Page.navigate', {url})
  async function openMenu(project) {
    await until(() => run(`location.href === '${url}' && !!window.uiPrefs?._handler`), 'interactive ' + url)
    assert.equal(await run("document.querySelector('.project-name').textContent"), project)
    await run("document.querySelector('.project-switcher > button').click()")
    await until(() => run("!!document.querySelector('.project-menu')"), 'project menu')
  }
  const documentId = async () => (await send('Page.getFrameTree')).frameTree.frame.loaderId
  async function reload(action, project) {
    const previous = await documentId()
    await run(action)
    await until(async () => await documentId() !== previous, 'new document for ' + project)
    await openMenu(project)
    assert.equal(await run("performance.getEntriesByType('navigation')[0].type"), 'reload')
  }

  await openMenu('Project Beta')
  await reload(`[...document.querySelectorAll('.project-menu button')]
    .find(e => e.textContent.trim() === 'Project Alpha').click()`, 'Project Alpha')
  await run("document.querySelector('.project-menu [title^=Создать]').click()")
  await until(() => run("!!document.querySelector('.modal input')"), 'create project')
  await run("document.querySelector('.modal input').focus()")
  await send('Input.insertText', {text:'Temporary'})
  await reload("document.querySelector('.modal .btn-primary').click()", 'Temporary')
  await run("document.querySelector('.project-menu .danger').click()")
  await until(() => run("!!document.querySelector('.modal .btn-danger')"), 'delete project')
  assert.equal(await run("document.querySelector('.modal strong').textContent"), 'Temporary')
  await reload("document.querySelector('.modal .btn-danger').click()", 'Project Alpha')
  assert.equal((await api('/api/projects')).some(p => p.name === 'Temporary'), false)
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
  await send('Page.navigate', {url: origin + '/workspace'})
  const agentHeader = "document.querySelector('.ws-node[data-agent-id]:not(.ws-node-files) .ws-node-header')"
  await until(() => run(`${agentHeader} && document.querySelector('.ws-world')?.style.transform`), 'interactive workspace')
  const sides = await run(`[...${agentHeader}.querySelectorAll('.popup-group, .badge[class*="state-"]')]
    .map(e => [e.matches('.popup-group') ? 'menu' : 'state', e.closest('.ws-header-actions') ? 'right' : 'left'])`)
  assert.deepEqual(sides, [['menu','left'], ['state','right']])
  assert.equal(await run(`${agentHeader}.closest('.ws-node').querySelector('.ws-node-footer button.btn-danger')?.disabled`), true)
  await run(`${agentHeader}.querySelector('[aria-label="Операции над нодой"]').click()`)
  await until(() => run(`!!${agentHeader}.querySelector('.popup-menu')`), 'node menu')
  assert.ok(await run(`${agentHeader}.querySelector('.popup-menu').getBoundingClientRect().left >=
    document.querySelector('.ws-canvas').getBoundingClientRect().left`), 'Menu clipped by the canvas')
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
  const fireDrag = (target, type) => run(`${target}.dispatchEvent(new DragEvent('${type}', {bubbles:true}))`)
  for (const type of ['dragstart', 'drop', 'dragend']) await fireDrag(`${card}.querySelector('.tc-item')`, type)
  await fireDrag("document.querySelector('.toolbar-constructor .tc-item')", 'dragstart')
  await fireDrag(`${card}.querySelector('.tc-palette')`, 'drop')
  await run(`${card}.querySelector('.toolbar .btn-primary').click()`)
  await until(() => JSON.parse(fs.readFileSync(toolbar, 'utf8')).Widgets?.some(w => w.Surface === 'agents-card' && w.Id === 'state' && w.Visible && w.Order === 0), 'saved state first')
  assert.deepEqual(JSON.parse(fs.readFileSync(toolbar, 'utf8')).Widgets.find(w => w.Id === 'browser'), widgets.find(w => w.Id === 'browser'))
  await send('Page.navigate', {url: origin + '/agents'})
  await until(() => run(`!!document.querySelector('.agent-card .agent-head .badge[class*="state-"]')`), 'state restored on agent card')
  const alpha = await api('/api/projects', {name:'Project Alpha'})
  assert.equal((await api('/api/board', {title:'Alpha-title', description:'Alpha-description'})).id, 'T-1')

  async function openWorkspace(route) {
    await send('Page.navigate', {url: origin + route})
    await until(() => run(`location.pathname === '${route}' && document.querySelector('.ws-world')?.style.transform`), 'Workspace')
  }
  const rect = selector => run(`document.querySelector('${selector}').getBoundingClientRect().toJSON()`)
  async function nodeBox() {
    const {x, y, width, height} = await rect('.ws-node')
    return {x, y, width, height}
  }
  async function drag(selector, dx, dy) {
    const box = await rect(selector)
    const x = box.x + box.width / 2
    const y = box.y + 4 // Верхний отступ заголовка свободен от кнопок.
    const mouse = (type, x, y, buttons) => send('Input.dispatchMouseEvent', {type, x, y, button:'left', buttons, clickCount:1})
    await mouse('mousePressed', x, y, 1)
    await mouse('mouseMoved', x + dx, y + dy, 1)
    await mouse('mouseReleased', x + dx, y + dy, 0)
  }

  // Первая ручная правка узла — размер. Сохранённых координат ещё нет.
  await send('Emulation.setDeviceMetricsOverride', {width:1440, height:1000, deviceScaleFactor:1, mobile:false})
  await openWorkspace('/workspace')
  const {x, y, width, height} = await nodeBox()
  await drag('.ws-resize', 80, 20)
  const resized = {x, y, width:width + 80, height:height + 20}
  assert.deepEqual(await nodeBox(), resized)
  await drag('.ws-node-header', 120, 16) // Оставляем зазор до узла закреплённых файлов.
  const moved = {...resized, x:x + 120, y:y + 16}
  assert.deepEqual(await nodeBox(), moved, 'First drag after resize')
  await openWorkspace('/')
  assert.deepEqual(await nodeBox(), moved, 'Workspace geometry after reopening')
  await send('Emulation.clearDeviceMetricsOverride')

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

  const {overlap, hitsTitle} = await run(`(() => {
    const title = document.querySelector('main h1')
    const bell = document.querySelector('.notif-toggle[aria-expanded="false"]').getBoundingClientRect()
    const range = document.createRange()
    range.selectNodeContents(title.firstChild)
    const text = range.getBoundingClientRect()
    const overlap = text.left < bell.right && bell.left < text.right &&
      text.top < bell.bottom && bell.top < text.bottom
    range.setEnd(title.firstChild, 1)
    const first = range.getBoundingClientRect()
    const target = document.elementFromPoint(first.x + first.width / 2, first.y + first.height / 2)
    return {overlap, hitsTitle: title.contains(target)}
  })()`)
  assert.equal(overlap, false, 'The notification button overlaps the task title')
  assert.equal(hitsTitle, true, 'Clicking the first letter misses the task title')

  // На узком экране панель виджетов переезжает в верхний левый угол.
  await send('Emulation.setDeviceMetricsOverride', {width: 768, height: 940, deviceScaleFactor: 1, mobile: false})
  await run("localStorage.setItem('shoggoth.rail.v1', JSON.stringify({Hidden: true}))")
  await run("Blazor.navigateTo('/workspace')")
  await until(() => run("!!document.querySelector('.rail-hidden .ws-rail-tab')"), 'Hidden rail')
  assert(await run(`(() => {
    const tab = document.querySelector('.rail-hidden .ws-rail-tab')
    const r = tab.getBoundingClientRect()
    return tab.contains(document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2))
  })()`), 'Clicking the restore button misses the hidden rail')

  const worker = await api('/api/agents', {name:'Worker', profileId:'worker', persistent:true})
  await send('Page.navigate', {url: origin + '/workspace'})
  const ready = "document.querySelector('.ws-world')?.style.transform"
  await until(() => run(ready), 'Beta workspace')
  const layout = `Object.fromEntries([...document.querySelectorAll('.ws-node[data-agent-id]')]
    .map(n => [n.dataset.agentId, [n.offsetLeft, n.offsetTop]]))`
  const positions = await run(layout)
  for (const project of [alpha, beta]) {
    // Даже краткий рендер чужого агента до замены канвы запускает раскладку в старом проекте.
    await run(`(() => {
      const world = window.oldWorld = document.querySelector('.ws-world')
      const ids = () => [...world.querySelectorAll('.ws-node[data-agent-id]')].map(n => n.dataset.agentId)
      const original = new Set(ids())
      window.foreignIds = []
      new MutationObserver(() => {
        for (const id of ids()) if (!original.has(id)) window.foreignIds.push(id)
      }).observe(world, {childList:true, subtree:true, attributes:true, attributeFilter:['data-agent-id']})
    })()`)
    await api('/api/projects/' + project.id + '/switch', {})
    await until(() => run(`!window.oldWorld.isConnected && ${ready} &&
      document.querySelector('.project-name')?.textContent === ${JSON.stringify(project.name)}`), project.name)
    assert.deepEqual(await run('window.foreignIds'), [], 'Foreign agent rendered on the previous canvas')
    const agents = await api('/api/agents')
    // На канвасе живут не только агенты: узел __files и щупальце TODO-плана
    // (todo-<agentId>, см. feat 9eba347) — не записи /api/agents.
    assert.deepEqual(Object.keys(await run(layout)).filter(id => id !== '__files' && !id.startsWith('todo-')).sort(), agents.map(a => a.id).sort())
  }
  assert.deepEqual(await run(layout), positions, 'Beta node positions changed after switching back')
  await api('/api/agents/' + worker.id + '/kill', {})
  await until(async () => !(await run(layout))[worker.id], 'Worker removed from Beta workspace')

  const agent = await api('/api/agents', {name:'Process test', profileId:'worker', persistent:true})
  const detach = path.join(dataDir, 'projects', beta.id, 'agents', agent.id, 'detach')
  fs.mkdirSync(detach, {recursive:true})
  const child = spawn(process.execPath, ['-e', 'process.stdin.resume()'], {windowsHide:true})
  const row = `[...document.querySelectorAll('.data-table tbody tr')].find(r => r.cells[0].innerText === '${child.pid}')`
  try {
    const record = {Pid:child.pid, Command:'node', StartedAt:new Date().toISOString(), Alive:true}
    fs.writeFileSync(path.join(detach, 'processes.json'), JSON.stringify([record]))
    await send('Page.navigate', {url: origin + '/processes'})
    await until(() => run(`!!window.uiPrefs?._handler && /жив.*убить/s.test(${row}?.innerText)`), 'live process')
  } finally {
    child.stdin.end()
  }
  await until(() => run(`${row}?.innerText.includes('вышел')`), 'process exit without refresh')
  assert.doesNotMatch(await run(`${row}.innerText`), /убить/)
  await run("document.querySelector('.notif-toggle').click()")
  const note = `document.querySelector('a.notif-text[href="/processes?project=${beta.id}"]')`
  await until(() => run(`${note}?.innerText.includes('pid ${child.pid} ')`), 'Beta exit link')
  assert.equal(await run(`${note}.closest('.notif-body').querySelector('strong').innerText`), 'Система · Project Beta')
  assert(await run("[...document.querySelectorAll('div.notif-text')].some(e => e.innerText === 'Старый выход')"))
  // alpha уже захвачен выше при создании проекта (#84); повторный поиск не нужен.
  await api('/api/projects/' + alpha.id + '/switch', {})
  await until(() => run("document.querySelector('.project-name').textContent === 'Project Alpha'"), 'Alpha active')
  await run(`${note}.click()`)
  await until(() => run("document.querySelector('main > .empty-state')?.innerText.includes('Project Beta')"), 'Beta exit hint')
  assert.match(await run("document.querySelector('main > .empty-state').innerText"), /Project Alpha/)
  assert.equal(await run("document.querySelectorAll('.notif-panel, main > .panel, main > .toolbar, main .data-table').length"), 0)
  assert.equal((await api('/api/projects')).find(p => p.active).id, alpha.id)
  await api('/api/projects/' + beta.id + '/switch', {})
  await until(() => run(`${row}?.innerText.includes('вышел')`), 'Beta exit after switch')
  await run(`localStorage.setItem('shoggoth.chat.lock.${agent.id}', '0')`)
  await send('Page.enable')
  const {identifier} = await send('Page.addScriptToEvaluateOnNewDocument', {source:`addEventListener('DOMContentLoaded', () => {
    const read = window.getItem
    window.getItem = key => key === 'shoggoth.chat.draft.${agent.id}' ? new Promise(resolve => window.finishDraft = resolve) : read(key)
  })`})
  for (const route of ['/agents', '/agents/' + agent.id + '/chat', '/workspace']) {
    await send('Page.navigate', {url: origin + route})
    await until(() => run('!!window.finishDraft'), 'reading draft ' + route)
    await run(`const el = document.querySelector('textarea[data-paste-agent="${agent.id}"]')
      for (el.value of ['dt', 'drt', 'drat', 'draft']) el.dispatchEvent(new Event('input', {bubbles:true}))
      el.setSelectionRange(4, 4)`)
    await click('.project-switcher > button')
    await until(() => run("!!document.querySelector('.project-menu')"), 'project menu')
    assert.equal(await run(`el.selectionStart`), 4, 'Caret moved ' + route)
    if (route === '/workspace') {
      await run(`el.dispatchEvent(new KeyboardEvent('keydown', {key:'Enter', bubbles:true}))`)
      await until(() => run(`el.value === ''`), 'sent draft')
    }
    await run("window.finishDraft('old draft'); window.finishDraft = null")
    await click('.project-switcher > button')
    await until(() => run("!document.querySelector('.project-menu')"), 'menu closed')
    if (route !== '/agents') await until(() => run("!!document.querySelector('.chat-lock:not(.locked)')"), 'saved scroll lock')
    assert.equal(await run(`el.value`), route === '/workspace' ? '' : 'draft', 'Late restore ' + route)
  }
  await send('Page.removeScriptToEvaluateOnNewDocument', {identifier})
}

check().then(checkProjectReload).catch(error => {
  console.error(error)
  process.exitCode = 1
}).finally(() => {
  socket?.close()
  chrome.kill()
  host.kill()
})
