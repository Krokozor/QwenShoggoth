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
  const alpha = await api('/api/projects', {name:'Project Alpha'})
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
    assert.deepEqual(Object.keys(await run(layout)).filter(id => id !== '__files').sort(), agents.map(a => a.id).sort())
  }
  assert.deepEqual(await run(layout), positions, 'Beta node positions changed after switching back')
  await api('/api/agents/' + worker.id + '/kill', {})
  await until(async () => !(await run(layout))[worker.id], 'Worker removed from Beta workspace')
}

check().catch(error => {
  console.error(error)
  process.exitCode = 1
}).finally(() => {
  socket?.close()
  chrome.kill()
  host.kill()
})
