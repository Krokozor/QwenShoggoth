// Дымовой прогон канвы /workspace после декомпозиции (WORKSPACE_DECOMPOSE).
// Запуск: dotnet publish src/Shoggoth.Host -c Release -o <dir> &&
//   node tests/workspace-smoke.cjs <dir>/Shoggoth.Host.dll
// CHROME_BIN — chrome-headless-shell.exe (по умолчанию ищется в
// ms-playwright, версия берётся из окружения, не захардкожена).
const assert = require('node:assert/strict')
const fs = require('node:fs')
const os = require('node:os')
const path = require('node:path')
const {spawn} = require('node:child_process')

if (!process.argv[2]) {
  console.error('usage: node tests/workspace-smoke.cjs <dir>/Shoggoth.Host.dll')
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

const root = fs.mkdtempSync(path.join(os.tmpdir(), 'qs-workspace-smoke-'))
const dataDir = path.join(root, 'data')
const configDir = path.join(root, 'config')
fs.mkdirSync(dataDir, {recursive: true})
fs.mkdirSync(configDir, {recursive: true})
// В стенде только локальный адрес-заглушка. Разрешаем отправку без ручного выбора.
fs.writeFileSync(path.join(configDir, 'server-preference.json'), JSON.stringify({allowAutoSelection: true}))
// Виджет приоритетов выключен по дефолту — включаем для smoke.
fs.writeFileSync(path.join(configDir, 'toolbar.json'), JSON.stringify({widgets: [
  {surface: 'workspace-node', id: 'priorities', side: 'right', visible: true, order: 1},
]}))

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

  await send('Page.navigate', {url: origin + '/workspace'})
  await until(() => run(`!!window.workspace && document.querySelector('.ws-world')?.style.transform
    && document.querySelector('.ws-node[data-agent-id]')`), 'interactive workspace')
  // Каждая нода — ровно один элемент: специальные ноды (__files/__board/
  // todo-*/browser-*) не должны падать в AgentNode-ветку (регрессия else).
  const ids = await run(`[...document.querySelectorAll('.ws-node[data-agent-id]')].map(n => n.dataset.agentId)`)
  assert.deepEqual(ids, [...new Set(ids)], 'duplicate .ws-node elements: ' + JSON.stringify(ids))

  // Пресеты канвы: window.workspace API + localStorage.
  await run(`window.workspace.setEdgeStyle('squirm')`)
  assert.equal(await run('window.workspace.getEdgeStyle()'), 'squirm')
  assert.equal(await run("localStorage.getItem('shoggoth.workspace-edge-style-v1')"), 'squirm')
  await run(`window.workspace.setSpawnStyle('spiral')`)
  assert.equal(await run('window.workspace.getSpawnStyle()'), 'spiral')
  await run('window.workspace.setAnimEnabled(false)')
  assert.equal(await run('window.workspace.getAnimEnabled()'), false)
  await run('window.workspace.setSquirmEco(true)')
  assert.equal(await run('window.workspace.getSquirmEco()'), true)
  await run('window.workspace.setBg({dustCount: 42})')
  assert.equal(await run('window.workspace.getBg().dustCount'), 42)
  await run('window.workspace.setNodeSep(false)')
  assert.equal(await run("window.workspace.getNodeSepSaved()"), '0')

  // Композер ноды: атрибуты контракта scroll.js + сохранение драфта.
  const nodeId = await run("document.querySelector('.ws-node[data-agent-id]:not(.ws-node-files)').dataset.agentId")
  const composer = `document.querySelector('.ws-node[data-agent-id="${nodeId}"] textarea[data-autogrow]')`
  await until(() => run(`!!${composer}`), 'node composer')
  assert.equal(await run(`${composer}.dataset.pasteAgent`), nodeId)
  assert.equal(await run(`${composer}.dataset.draftKey`), 'shoggoth.chat.draft.' + nodeId)
  await run(`${composer}.focus()`)
  await send('Input.insertText', {text: 'привет'})
  await delay(2600) // троттл драфта ChatComposer — 2 с
  assert.equal(await run(`localStorage.getItem('shoggoth.chat.draft.${nodeId}')`), 'привет')

  // Пока HTTP-ответ задержан, Enter не должен отправить текст отдельно.
  // После сворачивания и раскрытия ноды файл остаётся у того же агента.
  const node = `document.querySelector('.ws-node[data-agent-id="${nodeId}"]')`
  const sendButton = `${node}.querySelector('.ws-node-footer .btn-primary')`
  const chip = `${node}.querySelector('.attach-chip')`
  const collapse = `${node}.querySelector('[title="свернуть/развернуть"]')`
  await run(`{
    const original = window.fetch
    window.fetch = async (...args) => {
      const response = await original(...args)
      if (!response.url.endsWith('/attachments')) return response
      window.fetch = original
      return new Promise(resolve => window.finishUpload = () => resolve(response))
    }
    const clipboardData = new DataTransfer()
    clipboardData.items.add(new File(['test'], 'sample.txt', {type:'text/plain'}))
    ${composer}.dispatchEvent(new ClipboardEvent('paste', {clipboardData, bubbles:true}))
  }`)
  await until(() => run(`!!window.finishUpload && ${sendButton}.disabled`), 'upload started')
  await run(`${composer}.dispatchEvent(new KeyboardEvent('keydown', {key:'Enter', bubbles:true}))`)
  await run(`${collapse}.click()`)
  await until(() => run(`${node}.classList.contains('collapsed')`), 'collapse during upload')
  await run('window.finishUpload()')
  await until(() => run(`${chip}?.textContent.includes('sample.txt') && !${sendButton}.disabled`), 'paste completed')
  assert.equal(await run(`${chip}.getClientRects().length`), 0)
  await run(`${collapse}.click()`)
  await until(() => run(`${chip}?.getClientRects().length > 0`), 'attached file after expand')
  assert.equal(await run(`${composer}.value`), 'привет')

  // Панель приоритетов: кнопка в шапке ноды → панель с data-priorities-for.
  await run(`document.querySelector('.ws-node[data-agent-id="${nodeId}"] [aria-label="Приоритеты агента"]').click()`)
  await until(() => run(`!!document.querySelector('.ws-priorities-panel')`), 'priorities panel')
  assert.equal(await run("document.querySelector('.ws-priorities-panel').dataset.prioritiesFor"), nodeId)

  // fit/resetLayout вызываются без исключений.
  await run('window.workspace.fit()')
  await run('window.workspace.resetLayout()')
  await delay(300)

  // Спавн через API → нода появляется на канве.
  const worker = await api('/api/agents', {name: 'Smoke worker', profileId: 'worker', persistent: true})
  await until(() => run(`!!document.querySelector('.ws-node[data-agent-id="${worker.id}"]')`), 'spawned node')

  // Серия input до первого ответа Blazor не должна сдвигать курсор.
  // В карточках дополнительно задерживаем восстановление из localStorage.
  await send('Page.enable')
  await send('Page.addScriptToEvaluateOnNewDocument', {source:`addEventListener('DOMContentLoaded', () => {
    const read = window.getItem
    window.getItem = key => key === 'shoggoth.chat.draft.${worker.id}'
      ? new Promise(resolve => window.finishDraft = resolve) : read(key)
  })`})
  for (const route of ['/agents', '/agents/' + worker.id + '/chat', '/workspace']) {
    await send('Page.navigate', {url: origin + route})
    const fullChat = route.endsWith('/chat')
    const field = `document.querySelector('textarea[data-paste-agent="${worker.id}"]')`
    await until(() => run(fullChat ? `!!${field}?.__chatPasteRef` : '!!window.finishDraft'), 'composer ' + route)
    await run(`{
      const el = ${field}
      el.focus()
      for (el.value of ['dt', 'drt', 'drat', 'draft']) el.dispatchEvent(new Event('input', {bubbles:true}))
      el.setSelectionRange(4, 4)
      document.querySelector('.project-switcher > button').click()
    }`)
    await until(() => run("!!document.querySelector('.project-menu')"), 'project menu')
    assert.equal(await run(`${field}.selectionStart`), 4, 'Caret moved ' + route)
    if (fullChat) continue
    if (route === '/workspace') {
      await run(`${field}.dispatchEvent(new KeyboardEvent('keydown', {key:'Enter', bubbles:true}))`)
      await until(() => run(`${field}.value === ''`), 'sent draft')
    }
    await run("window.finishDraft('old draft')")
    await run("document.querySelector('.project-switcher > button').click()")
    await until(() => run("!document.querySelector('.project-menu')"), 'menu closed')
    assert.equal(await run(`${field}.value`), route === '/workspace' ? '' : 'draft', 'Late restore ' + route)
  }
}

check().catch(error => {
  console.error(error)
  process.exitCode = 1
}).finally(() => {
  socket?.close()
  chrome.kill()
  host.kill()
})
