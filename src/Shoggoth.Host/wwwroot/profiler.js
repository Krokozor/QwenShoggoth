// ── UI-профайлер ─────────────────────────────────────────────────────────────
//
// Отвечает на «UI тормозит — когда и чем именно». Непрерывный лёгкий сбор:
// кольцевой буфер корзин по 250 мс (~160 с истории), сборщик отключается только
// на паузе. Панель с графиками по времени живёт ЦЕЛИКОМ на клиенте (canvas,
// перерисовка раз в 500 мс) — ни одного round-trip'а в Blazor-цикл, иначе
// профайлер сам стал бы источником тормозов.
//
// Что меряется:
//   • кадры — rAF-дельты: мс/кадр (max по корзине), длинные кадры >50 мс;
//   • long tasks — PerformanceObserver('longtask'): каждая задача с длительностью
//     и источником (см. «Атрибуция» ниже);
//   • мутации DOM — MutationObserver на весь документ: сколько узлов Blazor
//     дёрнул за секунду (шторм перерисовок виден сразу);
//   • размер DOM — getElementsByTagName('*').length (рост = утечка/раздувание);
//   • JS-heap — performance.memory (Chrome), МБ.
//
// Атрибуция long tasks (вместо бесполезного «self · unknown»):
//   1. Явные спаны — uiProfiler.trace(name, fn) (синхронно) и mark(name) +
//      markEnd(id) (асинхронно): код помечает отрезки работы, задача
//      атрибутируется на пересечение окон по времени.
//   2. Авто-спаны — обёрнуты requestAnimationFrame/setTimeout/setInterval:
//      колбэк длиннее SPAN_MIN_MS пишется в буфер под именем функции (fn.name)
//      — «tick», «poll» и т.п. Колбэки самого профайлера пропускаются.
//   3. attribution[] браузера — имя скрипта, если он определим.
//   4. Иначе — «blazor/браузер» (внешнее: диффы Blazor, GC, layout).
//   У каждой задачи есть cat: app|raf|timer|script|external — цвет столбца
//   на графике и точка в списке источников.
//
// Открытие: кнопка-лаунчер (левый нижний угол) или Ctrl+Alt+P. Сбор идёт и с
// закрытой панелью — при открытии видна история, а не пустой график.
// Экспорт ⬇ — JSON со всеми корзинами, задачами и спанами (разбор задним числом).
//
// Публичный API: window.uiProfiler.{open, close, toggle, clear, stats,
// trace, mark, markEnd, spans}.

(function () {
    'use strict';
    if (window.uiProfiler && window.uiProfiler.__loaded) return;

    const BUCKET_MS = 250;
    const MAX_BUCKETS = 640;        // ~160 с истории
    const MAX_TASKS = 400;
    const LONG_FRAME_MS = 50;       // кадр дольше — джанк
    const GAP_MS = 1000;            // дельта больше — вкладка была скрыта, не джанк
    const POS_KEY = 'shoggoth.uipanel-pos';
    const MAX_SPANS = 1200;         // буфер именованных отрезков для атрибуции
    const SPAN_MIN_MS = 2;          // авто-спаны короче — не пишем (иначе тики
                                    // анимаций вытеснят полезную историю)
    const MIN_OVERLAP_MS = 15;      // мин. пересечение спана с задачей

    // ── состояние ────────────────────────────────────────────────────────────
    let buckets = [];               // закрытые корзины
    let tasks = [];                 // отдельные long tasks {t(epoch), dur, label, cat}
    let paused = false;
    let panelOpen = false;
    let windowSec = 60;
    let drawTimer = 0;
    let spans = [];                 // закрытые спаны {name, cat, start, end}, epoch мс
    const openSpans = new Map();    // mark() без markEnd(): id → {name, cat, start}
    let spanSeq = 0;
    const selfCallbacks = new Set();// колбэки самого профайлера — авто-обёртка пропускает

    let acc = newAcc();
    function newAcc() {
        return {
            frames: 0, frameSum: 0, frameMax: 0, longFrames: 0,
            muts: 0, added: 0, removed: 0, tasks: 0, taskMs: 0,
        };
    }

    // ── спаны и атрибуция long tasks ───────────────────────────────────────────

    const nowEpoch = () => performance.timeOrigin + performance.now();

    function pushSpan(name, cat, start, end) {
        spans.push({ name, cat, start, end });
        if (spans.length > MAX_SPANS) spans.splice(0, spans.length - MAX_SPANS);
    }

    // Явная атрибуция: синхронная обёртка над отрезком работы. Для асинхронного
    // — mark(name) … markEnd(id). Спаны trace/mark всегда пишутся (без порога).
    function trace(name, fn) {
        const t0 = nowEpoch();
        try { return fn(); } finally { pushSpan(String(name || 'span'), 'app', t0, nowEpoch()); }
    }

    function mark(name) {
        const id = ++spanSeq;
        openSpans.set(id, { name: String(name || 'span'), cat: 'app', start: nowEpoch() });
        // mark без markEnd (забыли/исключение) — выкидываем самые старые.
        if (openSpans.size > 64) openSpans.delete(openSpans.keys().next().value);
        return id;
    }

    function markEnd(id) {
        const s = openSpans.get(id);
        if (!s) return;
        openSpans.delete(id);
        pushSpan(s.name, s.cat, s.start, nowEpoch());
    }

    // Лучший спан под окном задачи [start, end]: сначала явные (cat=app), затем
    // по наибольшему пересечению; при равенстве — короче (точнее). Открытые
    // спаны считаем идущими до конца задачи. minOv отсекает случайные короткие
    // пересечения (иначе 177-мс задача «припишется» к 4-мс колбэку).
    function attribute(start, end) {
        const minOv = Math.max(MIN_OVERLAP_MS, (end - start) * 0.25);
        let best = null;
        const consider = (name, cat, sStart, sEnd) => {
            const ov = Math.min(end, sEnd) - Math.max(start, sStart);
            if (ov < minOv) return;
            const app = cat === 'app';
            const dur = sEnd - sStart;
            if (!best
                || (app && !best.app)
                || (app === best.app && (ov > best.ov || (ov === best.ov && dur < best.dur)))) {
                best = { name, cat, app, ov, dur };
            }
        };
        for (const s of spans) consider(s.name, s.cat, s.start, s.end);
        for (const s of openSpans.values()) consider(s.name, s.cat, s.start, end);
        return best;
    }

    // Имя скрипта из attribution[]: первое не-"unknown"; иначе контейнер, если
    // он не document (документ — это мы, ничего не говорит).
    function pickAttribution(entry) {
        const list = entry.attribution;
        if (!list) return '';
        for (const a of list) if (a && a.name && a.name !== 'unknown') return shortUrl(a.name);
        for (const a of list) {
            if (a && a.containerType && a.containerType !== 'document' && a.containerType !== 'unknown') return a.containerType;
        }
        return '';
    }

    function shortUrl(u) {
        try { return new URL(u, location.href).pathname.split('/').pop() || u; }
        catch { return u; }
    }

    // Авто-спаны: прозрачные обёртки rAF/setTimeout/setInterval. Колбэк
    // длиннее SPAN_MIN_MS пишется под именем функции (fn.name) — «tick»,
    // «poll» и т.п. вместо «unknown». Колбэки профайлера (selfCallbacks)
    // пропускаем. this/аргументы/возвращаемый id — как у оригинала.
    function wrapTimers() {
        const mk = (orig, cat) => function (fn, ...rest) {
            if (typeof fn !== 'function' || selfCallbacks.has(fn)) return orig(fn, ...rest);
            const wrapped = function (...args) {
                const t0 = performance.now();
                try { return fn.apply(this, args); }
                finally {
                    const dur = performance.now() - t0;
                    if (!paused && dur >= SPAN_MIN_MS) {
                        pushSpan(fn.name || (cat === 'raf' ? 'rAF' : 'таймер'), cat, nowEpoch() - dur, nowEpoch());
                    }
                }
            };
            return orig(wrapped, ...rest);
        };
        window.requestAnimationFrame = mk(window.requestAnimationFrame.bind(window), 'raf');
        window.setTimeout = mk(window.setTimeout.bind(window), 'timer');
        window.setInterval = mk(window.setInterval.bind(window), 'timer');
    }
    wrapTimers();

    // Группировка задач окна по источнику (для списка «виновников», сводки и stats).
    function topGroups(winTasks) {
        const groups = new Map();
        for (const t of winTasks) {
            let g = groups.get(t.label);
            if (!g) { g = { label: t.label, cat: t.cat, n: 0, total: 0, worst: 0, last: 0 }; groups.set(t.label, g); }
            g.n++; g.total += t.dur;
            if (t.dur > g.worst) g.worst = t.dur;
            if (t.t > g.last) g.last = t.t;
        }
        return [...groups.values()].sort((a, b) => b.total - a.total);
    }

    function catColor(cat, C) {
        if (cat === 'app') return C.err;
        if (cat === 'raf') return C.accent;
        if (cat === 'timer' || cat === 'script') return C.warn;
        return C.muted;
    }

    // ── сборщики ─────────────────────────────────────────────────────────────

    // Кадры: rAF-петля считает дельты между кадрами. Петля крутится всегда
    // (idle-стоимость близка к нулю), чтобы история была полной.
    let lastTs = 0;
    function onFrame(ts) {
        requestAnimationFrame(onFrame);
        if (!lastTs) { lastTs = ts; return; }
        const delta = ts - lastTs;
        lastTs = ts;
        if (paused || delta <= 0 || delta > GAP_MS) return;
        acc.frames++;
        acc.frameSum += delta;
        if (delta > acc.frameMax) acc.frameMax = delta;
        if (delta > LONG_FRAME_MS) acc.longFrames++;
    }
    selfCallbacks.add(onFrame); // петля кадров — своя, авто-обёртку не требует

    requestAnimationFrame(onFrame);

    // Мутации DOM: только счёт — никаких querySelector'ов в колбэке.
    const mo = new MutationObserver((muts) => {
        if (paused) return;
        for (const m of muts) {
            acc.muts++;
            for (const n of m.addedNodes) if (n.nodeType === 1) acc.added++;
            for (const n of m.removedNodes) if (n.nodeType === 1) acc.removed++;
        }
    });
    mo.observe(document.documentElement, {
        subtree: true, childList: true, attributes: true, characterData: true,
    });

    // Long tasks: Firefox/Safari без 'longtask' — профайлер работает без них.
    // Источник задачи: спаны (trace/mark + авто-обёртки rAF/таймеров) →
    // attribution[] браузера → «blazor/браузер» (внешнее).
    try {
        new PerformanceObserver((list) => {
            if (paused) return;
            for (const e of list.getEntries()) {
                const start = performance.timeOrigin + e.startTime;
                const end = start + e.duration;
                const hit = attribute(start, end);
                let label, cat;
                if (hit) {
                    label = hit.name;
                    cat = hit.cat;
                } else {
                    const script = pickAttribution(e);
                    if (script) { label = script; cat = 'script'; }
                    else { label = 'blazor/браузер'; cat = 'external'; }
                }
                tasks.push({ t: start, dur: Math.round(e.duration), label, cat });
                acc.tasks++;
                acc.taskMs += e.duration;
            }
            if (tasks.length > MAX_TASKS) tasks.splice(0, tasks.length - MAX_TASKS);
        }).observe({ entryTypes: ['longtask'] });
    } catch { /* нет longtask — не критично */ }

    // Закрытие корзины: раз в BUCKET_MS. DOM-обход и heap — здесь, не в rAF.
    function closeBucket() {
        if (paused) return;
        const mem = performance.memory;
        buckets.push({
            t: Date.now() - BUCKET_MS,
            frames: acc.frames,
            frameAvg: acc.frames ? +(acc.frameSum / acc.frames).toFixed(1) : 0,
            frameMax: Math.round(acc.frameMax),
            longFrames: acc.longFrames,
            muts: acc.muts, added: acc.added, removed: acc.removed,
            tasks: acc.tasks, taskMs: Math.round(acc.taskMs),
            dom: document.getElementsByTagName('*').length,
            heap: mem ? +(mem.usedJSHeapSize / 1048576).toFixed(1) : null,
        });
        if (buckets.length > MAX_BUCKETS) {
            buckets.splice(0, buckets.length - MAX_BUCKETS);
        }
        acc = newAcc();
    }
    selfCallbacks.add(closeBucket);
    setInterval(closeBucket, BUCKET_MS);

    // ── панель ───────────────────────────────────────────────────────────────

    const panel = document.createElement('div');
    panel.className = 'uip-panel';
    panel.hidden = true;
    panel.innerHTML = `
        <div class="uip-head">
            <span class="uip-title">📊 UI-профайлер</span>
            <span class="uip-summary">сбор…</span>
            <span class="uip-actions">
                <button type="button" class="uip-btn uip-pause" title="Пауза сбора">⏸</button>
                <button type="button" class="uip-btn uip-clear" title="Очистить историю">🗑</button>
                <button type="button" class="uip-btn uip-export" title="Скачать JSON (корзины + long tasks + спаны)">⬇</button>
                <button type="button" class="uip-btn uip-close" title="Закрыть (Ctrl+Alt+P)">✕</button>
            </span>
        </div>
        <div class="uip-toolbar">
            <span class="uip-hint">окно:</span>
            <button type="button" class="uip-win" data-sec="30">30с</button>
            <button type="button" class="uip-win active" data-sec="60">60с</button>
            <button type="button" class="uip-win" data-sec="120">120с</button>
            <span class="uip-hint uip-hint-right">Ctrl+Alt+P — открыть/закрыть · сбор идёт и с закрытой панелью</span>
        </div>
        <div class="uip-charts">
            <canvas class="uip-canvas" data-chart="frames"></canvas>
            <canvas class="uip-canvas" data-chart="tasks"></canvas>
            <canvas class="uip-canvas" data-chart="dom"></canvas>
            <canvas class="uip-canvas" data-chart="heap"></canvas>
        </div>
        <div class="uip-offenders">
            <div class="uip-offenders-title">Источники long tasks в окне (&gt;50 мс блокируют главный поток), по сумме:</div>
            <div class="uip-offenders-list"></div>
        </div>`;
    document.body.appendChild(panel);

    const head = panel.querySelector('.uip-head');
    const summaryEl = panel.querySelector('.uip-summary');
    const pauseBtn = panel.querySelector('.uip-pause');
    const listEl = panel.querySelector('.uip-offenders-list');
    const heapWrap = panel.querySelector('[data-chart="heap"]');
    const canvases = {
        frames: panel.querySelector('[data-chart="frames"]'),
        tasks: panel.querySelector('[data-chart="tasks"]'),
        dom: panel.querySelector('[data-chart="dom"]'),
        heap: heapWrap,
    };
    const CHART_H = { frames: 130, tasks: 84, dom: 104, heap: 64 };

    const launcher = document.createElement('button');
    launcher.type = 'button';
    launcher.className = 'uip-launcher';
    launcher.title = 'UI-профайлер — графики по времени (Ctrl+Alt+P)';
    launcher.textContent = '📊';
    launcher.addEventListener('click', toggle);
    document.body.appendChild(launcher);

    // ── управление ───────────────────────────────────────────────────────────

    function open() {
        if (panelOpen) return;
        panelOpen = true;
        panel.hidden = false;
        launcher.classList.add('active');
        restorePos();
        sizeCanvases();
        draw();
        selfCallbacks.add(draw); // цикл отрисовки — свой, авто-обёртку не требует
        drawTimer = setInterval(draw, 500);
    }

    function close() {
        if (!panelOpen) return;
        panelOpen = false;
        panel.hidden = true;
        launcher.classList.remove('active');
        clearInterval(drawTimer);
        drawTimer = 0;
    }

    function toggle() { panelOpen ? close() : open(); }

    pauseBtn.addEventListener('click', () => {
        paused = !paused;
        pauseBtn.textContent = paused ? '▶' : '⏸';
        pauseBtn.title = paused ? 'Возобновить сбор' : 'Пауза сбора';
        if (!paused) acc = newAcc();
    });

    panel.querySelector('.uip-clear').addEventListener('click', () => {
        buckets = [];
        tasks = [];
        spans = [];
        openSpans.clear();
        acc = newAcc();
        draw();
    });

    panel.querySelector('.uip-export').addEventListener('click', () => {
        const payload = {
            exportedAt: new Date().toISOString(),
            userAgent: navigator.userAgent,
            windowSec,
            buckets,
            longTasks: tasks,
            spans: spans.slice(-300),
        };
        const blob = new Blob([JSON.stringify(payload)], { type: 'application/json' });
        const url = URL.createObjectURL(blob);
        const a = document.createElement('a');
        a.href = url;
        a.download = `shoggoth-uiprofiler-${new Date().toISOString().replace(/[:.]/g, '-')}.json`;
        document.body.appendChild(a);
        a.click();
        a.remove();
        URL.revokeObjectURL(url);
    });

    panel.querySelector('.uip-close').addEventListener('click', close);

    panel.querySelectorAll('.uip-win').forEach((btn) => {
        btn.addEventListener('click', () => {
            windowSec = +btn.dataset.sec;
            panel.querySelectorAll('.uip-win').forEach((b) => b.classList.toggle('active', b === btn));
            draw();
        });
    });

    window.addEventListener('keydown', (e) => {
        if (e.ctrlKey && e.altKey && e.code === 'KeyP') {
            e.preventDefault();
            toggle();
        }
    });

    // Перетаскивание за шапку; позиция — в localStorage. Слушатели move/up —
    // на window (не pointer capture): курсор может уйти за пределы шапки, а
    // setPointerCapture на синтетических событиях кидает NotFoundError.
    let drag = null;
    const onDragMove = (e) => {
        if (!drag) return;
        panel.style.left = Math.max(0, Math.min(window.innerWidth - 60, e.clientX - drag.dx)) + 'px';
        panel.style.top = Math.max(0, Math.min(window.innerHeight - 40, e.clientY - drag.dy)) + 'px';
        panel.style.right = 'auto';
        panel.style.bottom = 'auto';
    };
    const onDragUp = () => {
        if (!drag) return;
        drag = null;
        window.removeEventListener('pointermove', onDragMove);
        window.removeEventListener('pointerup', onDragUp);
        try {
            localStorage.setItem(POS_KEY, JSON.stringify({ left: panel.offsetLeft, top: panel.offsetTop }));
        } catch { /* приватный режим */ }
    };
    head.addEventListener('pointerdown', (e) => {
        if (e.target.closest('button')) return;
        drag = { dx: e.clientX - panel.offsetLeft, dy: e.clientY - panel.offsetTop };
        window.addEventListener('pointermove', onDragMove);
        window.addEventListener('pointerup', onDragUp);
    });

    function restorePos() {
        let left = 216;
        let top = 16;
        try {
            const pos = JSON.parse(localStorage.getItem(POS_KEY) || 'null');
            if (pos && Number.isFinite(pos.left) && Number.isFinite(pos.top)) {
                left = pos.left;
                top = pos.top;
            }
        } catch { /* дефолт выше */ }
        // Сохранённая позиция могла уехать за экран (окно уменьшили) — зажим.
        panel.style.left = Math.max(0, Math.min(window.innerWidth - 60, left)) + 'px';
        panel.style.top = Math.max(0, Math.min(window.innerHeight - 40, top)) + 'px';
    }

    let resizePending = false;
    function onResizeFrame() { resizePending = false; sizeCanvases(); draw(); }
    selfCallbacks.add(onResizeFrame);
    window.addEventListener('resize', () => {
        if (!panelOpen || resizePending) return;
        resizePending = true;
        requestAnimationFrame(onResizeFrame);
    });

    // ── отрисовка ────────────────────────────────────────────────────────────

    function cssVar(name, fallback) {
        // Единая реализация — window.cssVar из workspace.js (грузится раньше,
        // App.razor); DRY-аудит 2026-12-26 §2.4.
        return window.cssVar(getComputedStyle(document.documentElement), name, fallback);
    }

    function sizeCanvases() {
        const dpr = window.devicePixelRatio || 1;
        for (const key of Object.keys(canvases)) {
            const c = canvases[key];
            const w = c.clientWidth || 748;
            const h = CHART_H[key];
            c.width = Math.max(1, Math.round(w * dpr));
            c.height = Math.round(h * dpr);
            c.style.height = h + 'px';
            c.getContext('2d').setTransform(dpr, 0, 0, dpr, 0, 0);
        }
    }

    function windowBuckets(now) {
        const t0 = now - windowSec * 1000;
        return buckets.filter((b) => b.t >= t0);
    }

    function draw() {
        if (!panelOpen) return;
        const now = Date.now();
        const win = windowBuckets(now);
        const C = {
            ok: cssVar('--ok', '#5cb87a'),
            warn: cssVar('--warn', '#e0a44c'),
            err: cssVar('--err', '#e06c6c'),
            accent: cssVar('--accent', '#6ea8fe'),
            muted: cssVar('--muted', '#9aa0ab'),
            border: cssVar('--border', '#2e323b'),
            text: cssVar('--text', '#e6e8ec'),
        };
        const font = '11px "Segoe UI", system-ui, sans-serif';

        drawFrames(canvases.frames, win, now, C, font);
        drawTasks(canvases.tasks, now, C, font);
        drawDom(canvases.dom, win, now, C, font);

        const hasHeap = win.some((b) => b.heap !== null);
        heapWrap.style.display = hasHeap ? '' : 'none';
        if (hasHeap) drawHeap(canvases.heap, win, now, C, font);

        updateSummary(win, now, C);
        updateOffenders(now, C);
    }

    // Общая подложка: горизонтальная сетка + вертикальные линии времени.
    function chartBase(ctx, w, h, now, C, font, label) {
        ctx.clearRect(0, 0, w, h);
        ctx.fillStyle = C.border;
        ctx.globalAlpha = 0.5;
        for (let i = 1; i < 4; i++) {
            const y = Math.round((h * i) / 4) + 0.5;
            ctx.beginPath();
            ctx.moveTo(0, y);
            ctx.lineTo(w, y);
            ctx.strokeStyle = C.border;
            ctx.stroke();
        }
        ctx.globalAlpha = 1;
        // Вертикальная сетка каждые 10 с.
        ctx.strokeStyle = C.border;
        for (let s = 10; s < windowSec; s += 10) {
            const x = Math.round(w - (s / windowSec) * w) + 0.5;
            ctx.beginPath();
            ctx.moveTo(x, 0);
            ctx.lineTo(x, h);
            ctx.stroke();
        }
        ctx.font = font;
        ctx.fillStyle = C.muted;
        if (label) ctx.fillText(label, 6, 12);
    }

    function timeLabels(ctx, w, h, now, C, font) {
        ctx.font = font;
        ctx.fillStyle = C.muted;
        for (let s = 0; s <= windowSec; s += Math.max(10, Math.round(windowSec / 6))) {
            const x = w - (s / windowSec) * w;
            const txt = s === 0 ? 'сейчас' : `−${s}с`;
            ctx.fillText(txt, Math.min(w - 34, Math.max(0, x - 12)), h - 4);
        }
    }

    function drawFrames(canvas, win, now, C, font) {
        const ctx = canvas.getContext('2d');
        const w = canvas.clientWidth || 748;
        const h = CHART_H.frames;
        chartBase(ctx, w, h, now, C, font, 'кадры, мс/кадр (max в корзине 250 мс)');

        let yMax = 50;
        for (const b of win) yMax = Math.max(yMax, b.frameMax);
        yMax = Math.ceil(yMax * 1.15);

        const plotH = h - 22;
        const barW = Math.max(1, (w / Math.max(1, win.length)) - 0.5);
        for (let i = 0; i < win.length; i++) {
            const b = win[i];
            const bh = Math.min(plotH, (b.frameMax / yMax) * plotH);
            const x = (i / Math.max(1, win.length)) * w;
            ctx.fillStyle = b.frameMax >= 50 ? C.err : b.frameMax >= 20 ? C.warn : C.ok;
            ctx.fillRect(x, h - 16 - bh, barW, bh);
        }

        // Референсы: 60 fps и порог джанк.
        ctx.setLineDash([4, 4]);
        ctx.strokeStyle = C.muted;
        let y60 = h - 16 - (16.7 / yMax) * plotH;
        ctx.beginPath(); ctx.moveTo(0, y60); ctx.lineTo(w, y60); ctx.stroke();
        ctx.fillStyle = C.muted;
        ctx.fillText('16.7 — 60 fps', 6, y60 - 3);
        ctx.strokeStyle = C.err;
        ctx.globalAlpha = 0.6;
        let y50 = h - 16 - (50 / yMax) * plotH;
        ctx.beginPath(); ctx.moveTo(0, y50); ctx.lineTo(w, y50); ctx.stroke();
        ctx.globalAlpha = 1;
        ctx.setLineDash([]);

        ctx.fillStyle = C.muted;
        ctx.fillText(`${yMax} мс`, w - 44, 12);
        timeLabels(ctx, w, h, now, C, font);
    }

    function drawTasks(canvas, now, C, font) {
        const ctx = canvas.getContext('2d');
        const w = canvas.clientWidth || 748;
        const h = CHART_H.tasks;
        const t0 = now - windowSec * 1000;
        const winTasks = tasks.filter((t) => t.t >= t0);
        chartBase(ctx, w, h, now, C, font, 'long tasks (>50 мс) · цвет столбца = источник задачи');

        if (winTasks.length === 0) {
            ctx.fillStyle = C.ok;
            ctx.fillText('long tasks нет — главный поток не блокировался', 6, h / 2);
            return;
        }

        let yMax = 100;
        for (const t of winTasks) yMax = Math.max(yMax, t.dur);
        yMax = Math.ceil(yMax * 1.1);
        const plotH = h - 20;

        for (const t of winTasks) {
            const x = ((t.t - t0) / (windowSec * 1000)) * w;
            const bw = Math.max(2, (t.dur / (windowSec * 1000)) * w);
            const bh = Math.min(plotH, (t.dur / yMax) * plotH);
            ctx.fillStyle = catColor(t.cat, C);
            ctx.fillRect(x, h - 14 - bh, Math.min(bw, w - x), bh);
        }

        ctx.fillStyle = C.muted;
        ctx.fillText(`${yMax} мс`, w - 44, 12);
        timeLabels(ctx, w, h, now, C, font);
    }

    function drawDom(canvas, win, now, C, font) {
        const ctx = canvas.getContext('2d');
        const w = canvas.clientWidth || 748;
        const h = CHART_H.dom;
        chartBase(ctx, w, h, now, C, font, 'мутации DOM/с (столбцы) · размер DOM (линия)');

        if (win.length === 0) return;

        // Мутации/с: корзина = 250 мс → ×4.
        let mutMax = 10;
        let domMin = Infinity;
        let domMax = -Infinity;
        for (const b of win) {
            mutMax = Math.max(mutMax, b.muts * 4);
            domMin = Math.min(domMin, b.dom);
            domMax = Math.max(domMax, b.dom);
        }
        mutMax = Math.ceil(mutMax * 1.1);
        if (domMax === domMin) { domMin = Math.max(0, domMin - 100); domMax += 100; }
        const pad = (domMax - domMin) * 0.15;
        domMin = Math.max(0, domMin - pad);
        domMax += pad;

        const plotH = h - 22;
        const barW = Math.max(1, (w / win.length) - 0.5);
        ctx.fillStyle = C.accent;
        ctx.globalAlpha = 0.8;
        for (let i = 0; i < win.length; i++) {
            const b = win[i];
            const bh = Math.min(plotH, ((b.muts * 4) / mutMax) * plotH);
            ctx.fillRect((i / win.length) * w, h - 16 - bh, barW, bh);
        }
        ctx.globalAlpha = 1;

        // Линия DOM (правая шкала).
        ctx.strokeStyle = C.warn;
        ctx.lineWidth = 1.5;
        ctx.beginPath();
        for (let i = 0; i < win.length; i++) {
            const b = win[i];
            const x = ((i + 0.5) / win.length) * w;
            const y = h - 16 - ((b.dom - domMin) / (domMax - domMin)) * plotH;
            if (i === 0) ctx.moveTo(x, y); else ctx.lineTo(x, y);
        }
        ctx.stroke();
        ctx.lineWidth = 1;

        ctx.fillStyle = C.muted;
        ctx.fillText(`пик мут/с: ${mutMax}`, w - 90, 12);
        timeLabels(ctx, w, h, now, C, font);
    }

    function drawHeap(canvas, win, now, C, font) {
        const ctx = canvas.getContext('2d');
        const w = canvas.clientWidth || 748;
        const h = CHART_H.heap;
        chartBase(ctx, w, h, now, C, font, 'JS heap, МБ');

        const pts = win.filter((b) => b.heap !== null);
        if (pts.length < 2) return;
        let lo = Infinity;
        let hi = -Infinity;
        for (const b of pts) { lo = Math.min(lo, b.heap); hi = Math.max(hi, b.heap); }
        if (hi === lo) { lo = Math.max(0, lo - 10); hi += 10; }
        const pad = (hi - lo) * 0.2;
        lo = Math.max(0, lo - pad);
        hi += pad;

        ctx.strokeStyle = C.accent;
        ctx.lineWidth = 1.5;
        ctx.beginPath();
        for (let i = 0; i < pts.length; i++) {
            const x = (i / (pts.length - 1)) * w;
            const y = h - 8 - ((pts[i].heap - lo) / (hi - lo)) * (h - 20);
            if (i === 0) ctx.moveTo(x, y); else ctx.lineTo(x, y);
        }
        ctx.stroke();
        ctx.lineWidth = 1;
        ctx.fillStyle = C.muted;
        ctx.fillText(`${pts[pts.length - 1].heap} МБ`, w - 52, 12);
    }

    function updateSummary(win, now, C) {
        const frames = win.reduce((s, b) => s + b.frames, 0);
        const fps = win.length ? Math.round(frames / (win.length * BUCKET_MS) * 1000) : 0;
        const worst = win.reduce((m, b) => Math.max(m, b.frameMax), 0);
        const t0 = now - windowSec * 1000;
        const winTasks = tasks.filter((t) => t.t >= t0);
        const taskMs = winTasks.reduce((s, t) => s + t.dur, 0);
        const mutPerSec = win.length ? Math.round(win.reduce((s, b) => s + b.muts, 0) * 4 / windowSec) : 0;
        const last = win.length ? win[win.length - 1] : null;
        const heap = last && last.heap !== null ? ` · heap ${last.heap} МБ` : '';
        const top = winTasks.length ? topGroups(winTasks)[0] : null;
        const topStr = top ? ` · топ: ${top.label} ×${top.n}` : '';
        summaryEl.textContent =
            `FPS ~${fps} · худший кадр ${worst} мс · longtasks ${winTasks.length} (${(taskMs / 1000).toFixed(1)} с)${topStr} · ` +
            `мут/с ${mutPerSec} · DOM ${last ? last.dom : '—'}${heap}`;
    }

    function updateOffenders(now, C) {
        const t0 = now - windowSec * 1000;
        const winTasks = tasks.filter((t) => t.t >= t0);
        listEl.textContent = '';
        if (winTasks.length === 0) {
            const div = document.createElement('div');
            div.className = 'uip-offender';
            div.textContent = 'нет — ок';
            listEl.appendChild(div);
            return;
        }
        const rows = topGroups(winTasks).slice(0, 8);
        for (const g of rows) {
            const row = document.createElement('div');
            row.className = 'uip-offender';
            const ago = ((now - g.last) / 1000).toFixed(1);
            row.innerHTML =
                `<span class="uip-off-time">−${ago}с</span>` +
                `<span class="uip-off-count">×${g.n}</span>` +
                `<span class="uip-off-dur">Σ ${g.total} мс</span>` +
                `<span class="uip-off-max">max ${g.worst}</span>` +
                `<span class="uip-off-src"></span>`;
            row.title = `${g.label} (${g.cat}): ${g.n} задач, сумма ${g.total} мс, максимум ${g.worst} мс`;
            const src = row.querySelector('.uip-off-src');
            const dot = document.createElement('i');
            dot.className = 'uip-dot';
            dot.style.background = catColor(g.cat, C);
            src.appendChild(dot);
            src.appendChild(document.createTextNode(g.label));
            listEl.appendChild(row);
        }
    }

    // ── публичный API ────────────────────────────────────────────────────────

    window.uiProfiler = {
        __loaded: true,
        open,
        close,
        toggle,
        clear() { buckets = []; tasks = []; spans = []; openSpans.clear(); acc = newAcc(); if (panelOpen) draw(); },
        get paused() { return paused; },
        // Атрибуция long tasks: синхронный отрезок под именем name.
        trace,
        // Асинхронный отрезок: mark(name) … markEnd(id).
        mark,
        markEnd,
        // Снимок буфера спанов (для отладки атрибуции).
        spans: () => spans.slice(),
        stats() {
            const now = Date.now();
            const win = windowBuckets(now);
            const frames = win.reduce((s, b) => s + b.frames, 0);
            const t0 = now - windowSec * 1000;
            const winTasks = tasks.filter((t) => t.t >= t0);
            const last = win.length ? win[win.length - 1] : null;
            return {
                fps: win.length ? Math.round(frames / (win.length * BUCKET_MS) * 1000) : 0,
                worstFrameMs: win.reduce((m, b) => Math.max(m, b.frameMax), 0),
                longtasks: winTasks.length,
                longtaskMs: winTasks.reduce((s, t) => s + t.dur, 0),
                mutPerSec: win.length ? Math.round(win.reduce((s, b) => s + b.muts, 0) * 4 / windowSec) : 0,
                domNodes: last ? last.dom : 0,
                heapMb: last ? last.heap : null,
                samples: win.length,
                topSources: topGroups(winTasks).slice(0, 5).map((g) => ({
                    label: g.label, cat: g.cat, count: g.n, totalMs: g.total, worstMs: g.worst,
                })),
            };
        },
    };
})();