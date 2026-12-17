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
const snapshot = path.join(root, 'data', 'notifications.json')
fs.mkdirSync(path.dirname(snapshot))
fs.writeFileSync(snapshot, JSON.stringify([{Id:1, Source:'Система', Text:'Старый выход', Ts:new Date(), Link:'/processes'}]))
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
  const alpha = (await api('/api/projects')).find(p => p.name === 'Project Alpha')
  await api('/api/projects/' + alpha.id + '/switch', {})
  await until(() => run("document.querySelector('.project-name').textContent === 'Project Alpha'"), 'Alpha active')
  await run(`${note}.click()`)
  await until(() => run("document.querySelector('main > .empty-state')?.innerText.includes('Project Beta')"), 'Beta exit hint')
  assert.match(await run("document.querySelector('main > .empty-state').innerText"), /Project Alpha/)
  assert.equal(await run("document.querySelectorAll('.notif-panel, main > .panel, main > .toolbar, main .data-table').length"), 0)
  assert.equal((await api('/api/projects')).find(p => p.active).id, alpha.id)
  await api('/api/projects/' + beta.id + '/switch', {})
  await until(() => run(`${row}?.innerText.includes('вышел')`), 'Beta exit after switch')
}

check().catch(error => {
  console.error(error)
  process.exitCode = 1
}).finally(() => {
  socket?.close()
  chrome.kill()
  host.kill()
})
