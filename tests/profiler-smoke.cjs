// Дымовой тест атрибуции long tasks в UI-профайлере (profiler.js).
// Гоняется в чистом node: браузерные глобалы застаблены, колбэк longtask-
// наблюдателя перехвачен и вызывается синтетическими записями. Проверяет:
// явные спаны (trace/mark), авто-спаны обёрток rAF/таймеров, fallback'и
// (attribution[] браузера → «blazor/браузер»), агрегацию и selfCallbacks.
// Запуск: node tests/profiler-smoke.cjs
const assert = require('node:assert/strict')
const fs = require('node:fs')
const path = require('node:path')

const profilerPath = path.join(__dirname, '..', 'src', 'Shoggoth.Host', 'wwwroot', 'profiler.js')
assert(fs.existsSync(profilerPath), 'profiler.js not found: ' + profilerPath)

// ── застаны браузерных глобалов ──────────────────────────────────────────────
const timeOrigin = Date.now()
const perfStub = { timeOrigin, now: () => Date.now() - timeOrigin, memory: undefined }

function ctxStub() {
  const o = {}
  for (const f of ['clearRect', 'fillRect', 'beginPath', 'moveTo', 'lineTo', 'stroke',
    'fillText', 'setLineDash', 'setTransform']) o[f] = () => {}
  return o
}
function fakeEl() {
  return {
    className: '', hidden: false, innerHTML: '', title: '', textContent: '',
    style: {}, offsetLeft: 0, offsetTop: 0, clientWidth: 748,
    classList: { add() {}, remove() {}, toggle() {} },
    addEventListener() {}, removeEventListener() {},
    appendChild(c) { return c },
    querySelector() { return fakeEl() },
    querySelectorAll() { return [] },
    getContext() { return ctxStub() },
    closest() { return null },
  }
}

let timerSeq = 0
const timers = new Map()
const fakeSetTimeout = (fn, ms) => { const id = ++timerSeq; timers.set(id, { fn, ms, interval: false }); return id }
const fakeSetInterval = (fn, ms) => { const id = ++timerSeq; timers.set(id, { fn, ms, interval: true }); return id }
const fakeClear = (id) => { timers.delete(id) }

let rafSeq = 0
const rafs = new Map()
const fakeRaf = (fn) => { const id = ++rafSeq; rafs.set(id, fn); return id }

let longtaskCb = null
class FakePerfObserver { constructor(cb) { longtaskCb = cb } observe() {} disconnect() {} }
class FakeMutationObserver { constructor() {} observe() {} disconnect() {} }

function fireLongtask(entries) {
  assert(longtaskCb, 'longtask observer not registered')
  longtaskCb({ getEntries: () => entries })
}
// Запись longtask, накрывающая спан [span.start, span.end] с отступами.
function fireCovering(span, padBefore = 10, padAfter = 30) {
  fireLongtask([{
    startTime: span.start - timeOrigin - padBefore,
    duration: (span.end - span.start) + padBefore + padAfter,
    attribution: [{ name: 'unknown' }],
  }])
}
function busy(ms) { const end = Date.now() + ms; while (Date.now() < end) { /* spin */ } }
function lastSpan(name) { return uiProfiler.spans().filter((s) => s.name === name).pop() }

// window === globalThis, как в браузере: обёртки profiler.js заменяют и
// глобальные requestAnimationFrame/setTimeout/setInterval.
Object.assign(globalThis, {
  window: globalThis,
  document: {
    body: fakeEl(), documentElement: fakeEl(),
    createElement: () => fakeEl(), createTextNode: (t) => ({ t }),
    getElementsByTagName: () => ({ length: 42 }),
  },
  performance: perfStub,
  MutationObserver: FakeMutationObserver,
  PerformanceObserver: FakePerfObserver,
  requestAnimationFrame: fakeRaf,
  setTimeout: fakeSetTimeout,
  setInterval: fakeSetInterval,
  clearInterval: fakeClear,
  clearTimeout: fakeClear,
  addEventListener() {}, removeEventListener() {},
  innerWidth: 1920, innerHeight: 1080, devicePixelRatio: 1,
  getComputedStyle: () => ({ getPropertyValue: () => '' }),
  localStorage: { getItem: () => null, setItem: () => {} },
  location: { href: 'http://localhost:5080/' },
})

require(profilerPath)
const uiProfiler = globalThis.uiProfiler
assert(uiProfiler, 'uiProfiler not exported')
for (const m of ['trace', 'mark', 'markEnd', 'spans', 'stats']) {
  assert.equal(typeof uiProfiler[m], 'function', 'uiProfiler.' + m + ' missing')
}

// ── 1. внешний fallback: спанов нет, attribution unknown ─────────────────────
let sn = perfStub.now()
fireLongtask([{ startTime: sn - 200, duration: 100, attribution: [{ name: 'unknown', containerType: 'document' }] }])
let stats = uiProfiler.stats()
assert.equal(stats.longtasks, 1)
assert.equal(stats.topSources[0].label, 'blazor/браузер')
assert.equal(stats.topSources[0].cat, 'external')

// ── 2. атрибуция по attribution[] браузера (имя скрипта) ─────────────────────
sn = perfStub.now()
fireLongtask([{
  startTime: sn - 100, duration: 80,
  attribution: [{ name: 'http://localhost:5080/_framework/blazor.web.js', containerType: 'document' }],
}])
stats = uiProfiler.stats()
const scriptSrc = stats.topSources.find((s) => s.label === 'blazor.web.js')
assert(scriptSrc, 'script attribution not found')
assert.equal(scriptSrc.cat, 'script')

// ── 3. авто-спан обёртки setTimeout: имя функции вместо «unknown» ────────────
function pollTick() { busy(30) }
const tid = globalThis.setTimeout(pollTick, 10) // обёрнутый → в timers лежит wrapped
assert.equal(typeof tid, 'number')
timers.get(tid).fn() // эмулируем срабатывание таймера
const tickSpan = lastSpan('pollTick')
assert(tickSpan, 'pollTick span not recorded')
assert.equal(tickSpan.cat, 'timer')
fireCovering(tickSpan)
stats = uiProfiler.stats()
assert(stats.topSources.some((s) => s.label === 'pollTick' && s.cat === 'timer'),
  'pollTick not attributed to longtask')

// ── 4. явный синхронный спан trace(name, fn) ─────────────────────────────────
const ret = uiProfiler.trace('heavy-parse', () => { busy(30); return 42 })
assert.equal(ret, 42, 'trace must return fn result')
fireCovering(lastSpan('heavy-parse'))
stats = uiProfiler.stats()
assert(stats.topSources.some((s) => s.label === 'heavy-parse' && s.cat === 'app'),
  'heavy-parse not attributed')

// ── 5. явный асинхронный спан mark/markEnd ───────────────────────────────────
const mid = uiProfiler.mark('stream-render')
busy(20)
uiProfiler.markEnd(mid)
fireCovering(lastSpan('stream-render'))
stats = uiProfiler.stats()
assert(stats.topSources.some((s) => s.label === 'stream-render' && s.cat === 'app'),
  'stream-render not attributed')

// ── 6. открытый mark (без markEnd) тоже кандидат на атрибуцию ────────────────
uiProfiler.mark('open-work')
sn = perfStub.now()
fireLongtask([{ startTime: sn - 5, duration: 70, attribution: [{ name: 'unknown' }] }])
stats = uiProfiler.stats()
assert(stats.topSources.some((s) => s.label === 'open-work' && s.cat === 'app'),
  'open span not attributed')

// ── 7. явный спан приоритетнее авто-спана при пересечении ────────────────────
// Два спана с одним окном задачи (таймер-спан и явный mark) — задача должна
// уйти на app-спан, несмотря на равное пересечение. Чистим состояние: открытый
// mark из теста 6 иначе «прилипнет» к задаче как валидный кандидат.
uiProfiler.clear()
function mixedTick() { busy(25) }
const mid2 = globalThis.setTimeout(mixedTick, 5)
timers.get(mid2).fn()
const mixedSpan = lastSpan('mixedTick')
const openId = uiProfiler.mark('explicit-win')
busy(25)
uiProfiler.markEnd(openId)
// Окно задачи накрывает оба спана (пересечение у обоих ~25 мс ≥ minOv).
fireLongtask([{
  startTime: mixedSpan.start - timeOrigin - 5,
  duration: 60,
  attribution: [{ name: 'unknown' }],
}])
stats = uiProfiler.stats()
const mixedSrc = stats.topSources.find((s) => s.label === 'explicit-win' || s.label === 'mixedTick')
assert(mixedSrc, 'mixed task not attributed')
assert.equal(mixedSrc.label, 'explicit-win', 'app span must win over timer span')

// ── 8. прозрачность обёрток: строковый таймер и clearTimeout ─────────────────
const sid = globalThis.setTimeout('alert(1)', 5) // не функция → passthrough
assert.equal(typeof sid, 'number')
assert(timers.has(sid))
globalThis.clearTimeout(sid)
assert(!timers.has(sid))

// ── 9. агрегация: один источник ×N ───────────────────────────────────────────
uiProfiler.clear()
assert.equal(uiProfiler.stats().longtasks, 0)
sn = perfStub.now()
fireLongtask([{ startTime: sn - 10, duration: 60, attribution: [{ name: 'unknown' }] }])
fireLongtask([{ startTime: sn - 5, duration: 70, attribution: [{ name: 'unknown' }] }])
stats = uiProfiler.stats()
assert.equal(stats.longtasks, 2)
assert.equal(stats.topSources[0].count, 2)
assert.equal(stats.topSources[0].label, 'blazor/браузер')

// ── 10. свои таймеры профайлера не порождают спанов (selfCallbacks) ──────────
const bucketTimer = [...timers.values()].find((t) => t.interval && t.ms === 250)
assert(bucketTimer, 'closeBucket interval not registered')
const spansBefore = uiProfiler.spans().length
bucketTimer.fn()
assert.equal(uiProfiler.spans().length, spansBefore, 'closeBucket must not create a span')
assert.equal(uiProfiler.stats().samples, 1, 'closeBucket should have pushed a bucket')

console.log('profiler-smoke: OK')