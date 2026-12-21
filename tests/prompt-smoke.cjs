// Живой smoke per-turn сборки промпта и индекса полок (SHELF_PROMPT).
// Фейковый LLM в том же процессе ловит тела chat/completions и отвечает
// одним чанком. Запуск: dotnet publish src/Shoggoth.Host -c Release -o <dir> &&
//   node tests/prompt-smoke.cjs <dir>/Shoggoth.Host.dll
// CHROME_BIN — chrome-headless-shell.exe (как в workspace-smoke.cjs).
const assert = require('node:assert/strict')
const fs = require('node:fs')
const http = require('node:http')
const os = require('node:os')
const path = require('node:path')
const {spawn} = require('node:child_process')

if (!process.argv[2]) {
  console.error('usage: node tests/prompt-smoke.cjs <dir>/Shoggoth.Host.dll')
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

const root = fs.mkdtempSync(path.join(os.tmpdir(), 'qs-prompt-smoke-'))
const dataDir = path.join(root, 'data')
const configDir = path.join(root, 'config')
fs.mkdirSync(dataDir, {recursive: true})
fs.mkdirSync(configDir, {recursive: true})

// Фейковый OpenAI-совместимый сервер: один текстовый чанк + finish stop + DONE.
const bodies = []
const fakeLlm = http.createServer((req, res) => {
  let data = ''
  req.on('data', chunk => { data += chunk })
  req.on('end', () => {
    if (req.url.includes('/chat/completions')) {
      bodies.push(data)
      res.writeHead(200, {'Content-Type': 'text/event-stream'})
      res.write('data: ' + JSON.stringify({choices: [{delta: {content: 'ok'}, finish_reason: 'stop'}]}) + '\n\n')
      res.write('data: [DONE]\n\n')
      res.end()
    } else {
      res.writeHead(404).end()
    }
  })
})

let host, chrome
async function start() {
  await new Promise(resolve => fakeLlm.listen(0, '127.0.0.1', resolve))
  const fakePort = fakeLlm.address().port
  host = spawn('dotnet', [dll, '--urls', 'http://127.0.0.1:0',
    '--Shoggoth:RepoRoot', root, '--Shoggoth:DataDirectory', dataDir,
    '--Shoggoth:ConfigDirectory', configDir,
    '--Shoggoth:ServerUrl', `http://127.0.0.1:${fakePort}/v1`],
    {cwd: path.dirname(dll), windowsHide: true, env: {...process.env, ASPNETCORE_ENVIRONMENT: 'Production'}})
  chrome = spawn(chromePath, ['--no-first-run', '--disable-gpu', '--remote-debugging-port=0',
    '--user-data-dir=' + path.join(root, 'profile'), 'about:blank'], {windowsHide: true})
}

let origin, port, socket, requestId = 0
const waiting = new Map()
const delay = ms => new Promise(resolve => setTimeout(resolve, ms))
const hostLog = []
const setStdout = () => {
  host.stdout.on('data', chunk => {
    hostLog.push(String(chunk))
    origin ??= String(chunk).match(/Now listening on: (http:\/\/127\.0\.0\.1:\d+)/)?.[1]
  })
  host.stderr.on('data', chunk => hostLog.push(String(chunk)))
  chrome.stderr.on('data', chunk => {
    port ??= String(chunk).match(/DevTools listening on ws:\/\/127\.0\.0\.1:(\d+)/)?.[1]
  })
}

async function until(predicate, label) {
  for (let i = 0; i < 200; i++) {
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

function systemPromptOf(body) {
  const messages = JSON.parse(body).messages
  return messages.filter(m => m.role === 'system').map(m => m.content).join('\n')
}

function toolNamesOf(body) {
  return (JSON.parse(body).tools ?? []).map(t => t.function.name)
}

async function api(url, body) {
  const res = await fetch(origin + url, body === undefined ? {} : {
    method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify(body)
  })
  assert(res.ok, url + ' HTTP ' + res.status)
  return res.json()
}

async function sendMessage(nodeId, text) {
  // Через API: тот же путь (inbox → wake → ход), что и кнопка композера.
  await api(`/api/agents/${nodeId}/messages`, {text})
}

async function check() {
  await start()
  setStdout()
  await until(() => origin && port, 'host and browser')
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
  await until(() => run(`!!window.workspace && document.querySelector('.ws-node[data-agent-id]')`), 'workspace')
  const nodeId = await run("document.querySelector('.ws-node[data-agent-id]:not(.ws-node-files)').dataset.agentId")

  // Ход 1: полка выключена — индекс показывает inactive, тулов браузера нет.
  await sendMessage(nodeId, 'привет')
  await until(() => bodies.length >= 1, 'first request')
  assert.match(systemPromptOf(bodies[0]), /\| browser \| inactive \|/)
  assert.doesNotMatch(systemPromptOf(bodies[0]), /\| browser \| active \|/)
  assert.equal(toolNamesOf(bodies[0]).some(n => n.startsWith('browser_')), false)

  // Активация полки browser из меню ноды.
  await run(`document.querySelector('.ws-node[data-agent-id="${nodeId}"] [aria-label="Операции над нодой"]').click()`)
  await until(() => run(`!!document.querySelector('.ws-node[data-agent-id="${nodeId}"] .popup-menu')`), 'node menu')
  await run(`[...document.querySelector('.ws-node[data-agent-id="${nodeId}"] .popup-menu').querySelectorAll('button')]
    .find(b => b.textContent.trim().startsWith('✗ browser'))?.click()`)
  await until(() => run(`[...document.querySelectorAll('button')].some(b => b.textContent.trim().startsWith('✓ browser'))`), 'shelf activated')

  // Ход 2: полка активна — индекс показывает active со списком тулов, тулы в запросе.
  await sendMessage(nodeId, 'ещё раз')
  await until(() => bodies.length >= 2, 'second request')
  assert.match(systemPromptOf(bodies[1]), /\| browser \| active \|/)
  assert.equal(toolNamesOf(bodies[1]).includes('browser_navigate'), true)
}

check().catch(error => {
  console.error(error)
  process.exitCode = 1
}).finally(() => {
  socket?.close()
  chrome?.kill()
  host?.kill()
  fakeLlm.close()
})
