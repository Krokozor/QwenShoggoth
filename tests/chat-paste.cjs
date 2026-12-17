// Опциональная проверка. Node 22+, Playwright с locator.drop и выбранным браузером.
// node tests/chat-paste.cjs <путь к опубликованной Shoggoth.Host.dll> [chromium|firefox|webkit|chrome|msedge]
const assert = require('node:assert/strict')
const fs = require('node:fs')
const os = require('node:os')
const path = require('node:path')
const { spawn } = require('node:child_process')
const { chromium, firefox, webkit } = require('playwright')

const dll = path.resolve(process.argv[2])
assert(fs.existsSync(dll))
const root = fs.mkdtempSync(path.join(os.tmpdir(), 'qs-paste-'))
for (const dir of ['config', 'data', 'workspaces']) fs.mkdirSync(path.join(root, dir))
const limit = 65536
fs.writeFileSync(path.join(root, 'config/tools.json'), JSON.stringify({ Multimodal: { MaxUploadBytes: limit } }))
const host = spawn('dotnet', [dll, '--urls', 'http://127.0.0.1:0', '--Shoggoth:RepoRoot', root,
  '--Shoggoth:DataDirectory', path.join(root, 'data'), '--Shoggoth:ConfigDirectory', path.join(root, 'config'),
  '--Shoggoth:WorkspaceDirectory', path.join(root, 'workspaces'), '--Shoggoth:ServerUrl', 'http://127.0.0.1:1/v1'],
  { cwd: path.dirname(dll), windowsHide: true, env: { ...process.env, ASPNETCORE_ENVIRONMENT: 'Production' } })
let browser, log = ''
host.stdout.on('data', chunk => { log += chunk })
host.stderr.pipe(process.stderr)

async function run() {
  for (let i = 0; i < 200 && !log.includes('Now listening on:') && host.exitCode === null; i++)
    await new Promise(resolve => setTimeout(resolve, 100))
  const origin = log.match(/Now listening on: (http:\/\/127\.0\.0\.1:\d+)/)?.[1]
  assert(origin, log)
  const engine = process.argv[3] || 'chromium'
  browser = ['chrome', 'msedge'].includes(engine)
    ? await chromium.launch({ channel: engine })
    : await ({ chromium, firefox, webkit })[engine].launch()
  const ctx = await browser.newContext({ baseURL: origin })
  async function create(url, data) {
    const response = await ctx.request.post(url, { data })
    assert(response.ok(), await response.text())
    return response.json()
  }
  await create('/api/projects', { name: 'Проверка вставки' })
  const worker = name => create('/api/agents', { profileId: 'worker', name, persistent: true })
  await worker('Первый')
  const { id } = await worker('Второй')
  for (const route of ['/agents/' + id + '/chat', '/agents', '/workspace']) {
    const page = await ctx.newPage()
    page.setDefaultTimeout(8000)
    assert((await page.goto(route)).ok(), route)
    const selector = route === '/workspace' ? '.ws-node[data-agent-id="' + id + '"]'
      : route === '/agents' ? '.agent-card:has(a[href="/agents/' + id + '/chat"])' : 'body'
    const view = page.locator(selector)
    const input = view.locator('textarea[data-autogrow]')
    const chip = view.locator('.attach-chip')
    // Дождаться интерактивного рендера Blazor и сравнить с обычным выбором того же файла.
    const picker = view.locator('input[data-chat-pick][data-chat-ready]')
    await picker.waitFor({ state: 'attached' })
    const name = 'Отчёт 1 ' + route.split('/').pop() + '.txt'
    const buffer = Buffer.alloc(limit, 65)
    await picker.setInputFiles({ name, mimeType: 'text/plain', buffer })
    await chip.locator('button').click()
    await chip.waitFor({ state: 'detached' })
    const paste = (name, size, mode = 'paste') => input.evaluate((el, { name, size, mode }) => {
      el.focus()
      const data = new DataTransfer()
      data.items.add(new File(['A'.repeat(size)], name, { type: 'text/plain' }))
      // Firefox игнорирует clipboardData в конструкторе ClipboardEvent.
      const event = new ClipboardEvent('paste', { bubbles: true, cancelable: true })
      const value = mode === 'items' ? { items: data.items, files: [] }
        : mode === 'blocked' ? { types: ['Files'], files: [] } : data
      Object.defineProperty(event, 'clipboardData', { value })
      return !el.dispatchEvent(event)
    }, { name, size, mode })
    await input.fill('Черновик')
    assert(await input.evaluate(el => ['paste', 'drop'].every(type => {
      const event = new Event(type, { bubbles: true, cancelable: true })
      const data = new DataTransfer()
      data.setData('text/plain', 'Текст')
      Object.defineProperty(event, type === 'paste' ? 'clipboardData' : 'dataTransfer', { value: data })
      return el.dispatchEvent(event)
    })))
    assert(await paste(name, limit, 'blocked'))
    await view.locator('[data-upload-notice]').filter({ hasText: 'Выберите их через 📄' }).waitFor({ state: 'visible' })
    assert.equal(await chip.count(), 0)
    for (const mode of ['items', 'drop']) {
      const filename = mode + '-' + name
      if (mode === 'drop') await input.drop({ files: { name: filename, mimeType: 'text/plain', buffer } })
      else assert(await paste(filename, limit, mode))
      await chip.waitFor({ state: 'attached' })
      assert.equal(await page.locator('.attach-chip').count(), 1)
      assert((await chip.innerText()).includes(filename))
      await chip.locator('button').click()
      await chip.waitFor({ state: 'detached' })
    }
    await paste(name, limit)
    await chip.waitFor({ state: 'attached' })
    await paste('over-' + name, limit + 1)
    await view.getByText('Файл крупнее лимита').first().waitFor({ state: 'visible' })
    assert.equal(await input.inputValue(), 'Черновик')
    assert.equal(await page.locator('.attach-chip').count(), 1)
    assert((await chip.innerText()).includes(name))
    const files = fs.readdirSync(path.join(root, 'data'), { recursive: true })
    assert(!files.some(p => p.endsWith('_over-' + name)))
    const uploads = files.filter(p => p.endsWith(name))
    assert.equal(uploads.length, 4)
    assert.equal(uploads.filter(p => p.endsWith('_' + name)).length, 2)
    for (const file of uploads) {
      assert(file.includes(path.join('agents', id, 'uploads')))
      assert(buffer.equals(fs.readFileSync(path.join(root, 'data', file))))
    }
    await chip.locator('button').click()
    await chip.waitFor({ state: 'detached' })
    await page.close()
    console.log('OK', route)
  }
}
run().catch(error => { console.error(error); process.exitCode = 1 }).finally(async () => {
  if (host.exitCode === null) host.kill()
  await browser?.close()
})
