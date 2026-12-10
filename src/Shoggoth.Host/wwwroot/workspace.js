// Рабочее пространство V2 (WORKSPACE_V2.md): холст с нодами-чатами.
// Позиции нод: .NET рендерит auto-layout в data-auto-x/y + style.left/top;
// JS применяет сохранённые оверрайды (localStorage), тащит ноды, рисует рёбра,
// панорамирует и зумит. .NET-перерисовки переживают через MutationObserver.
(function () {
    'use strict';

    const STORAGE_KEY = 'shoggoth.workspace-layout-v1';
    const EDGE_STYLE_KEY = 'shoggoth.workspace-edge-style-v1';
    const FRESH_WINDOW_MS = 10000; // свежесть рёбер-потоков («пульс щупальца»)

    // Реестр пресетов рёбер (CHAT_STYLE_EDGES волна 4): один пресет = один
    // класс + одна функция пути. Селектор в ws-toolbar, выбор переживает
    // перезагрузку (localStorage). Без конструкторов из комбинаций — иначе
    // утонем в декартовом произведении.
    //
    // Функции пути получают якоря {x, y, dx, dy} — точки на периметре нод и
    // направление «центр → центр» (см. edgeBetween). Форма кривой зависит от
    // взаимного положения нод; якорь скользит по периметру непрерывно.
    const EDGE_STYLES = {
        line: {
            cls: 'ws-edge ws-edge--line',
            path: (a, b) => `M ${a.x} ${a.y} L ${b.x} ${b.y}`,
        },
        tentacle: {
            cls: 'ws-edge ws-edge--tentacle',
            path: tentaclePath,
        },
        pulse: {
            cls: 'ws-edge ws-edge--pulse',
            path: tentaclePath,
        },
        glow: {
            cls: 'ws-edge ws-edge--glow',
            path: tentaclePath,
        },
        // Живое щупальце: путь считается не функцией, а физикой — цепочка
        // Верле (см. SQUIRM/syncSquirm ниже). live: true — drawEdges
        // делегирует симуляции, rAF обновляет только атрибут d. path —
        // статичный фолбэк для prefers-reduced-motion.
        squirm: {
            cls: 'ws-edge ws-edge--squirm',
            path: tentaclePath,
            live: true,
        },
    };

    // ── Живое щупальце (squirm): физика Верле ─────────────────────────────
    // Каждое ребро = цепочка из SQUIRM.points точек с ограничениями
    // расстояния; концы прибиты к якорям на периметрах нод. «Пловецкая»
    // волна (две гармоники, случайная фаза на ребро) + лёгкая гравитация —
    // щупальца покачиваются и провисают; при драге ноды цепочка хлещет
    // следом (Верле сам даёт инерцию и запаздывание).
    const SQUIRM = {
        points: 12,      // звеньев цепочки
        slack: 1.06,     // провис: сумма звеньев чуть длиннее расстояния
        iterations: 3,   // итераций релаксации ограничений на кадр
        damping: 0.94,   // затухание скорости Верле
        gravity: 26,     // px/s² — «тонет в бездне»
        waveAmp: 150,    // px/s² — амплитуда «пловецкой» волны
        waveSpeed: 1.9,  // рад/с
    };

    // Щупальце: кубическая Безье. Управляющие точки оттягиваются от якоря по
    // направлению «центр своей ноды → центр чужой», поэтому кривая органична
    // при любом взаимном положении нод: ребёнок снизу «висит» как раньше,
    // ребёнок сверху «тянется» вверх, сосед сбоку соединяется горизонтально.
    // k клампим: короткие рёбра не скручиваются, длинные не превращаются в петлю.
    function tentaclePath(a, b) {
        const k = Math.min(130, Math.max(26, Math.hypot(b.x - a.x, b.y - a.y) * 0.42));
        const c1 = { x: a.x + a.dx * k, y: a.y + a.dy * k };
        const c2 = { x: b.x + b.dx * k, y: b.y + b.dy * k };
        return `M ${a.x} ${a.y} C ${c1.x} ${c1.y}, ${c2.x} ${c2.y}, ${b.x} ${b.y}`;
    }

    // Прямоугольник ноды в мировых координатах.
    function rectOf(node) {
        const p = pos(node);
        return { x: p.x, y: p.y, w: node.offsetWidth, h: node.offsetHeight };
    }

    // Якорь на границе ноды: точка периметра в направлении центра второй ноды
    // + единичное направление (для управляющих точек Безье). Якорь —
    // непрерывная функция направления: при перетаскивании ноды он СКОЛЬЗИТ
    // по периметру, а не прыгает между сторонами. «Перепрыгивание» происходит
    // ровно в углу, где сходятся два ребра, — и там оно незаметно: позиции
    // на обоих ребрах совпадают. Нормировка: луч из центра выходит за
    // периметр там, где max(|dx|/hw, |dy|/hh) = 1 — это и есть «нормализованное
    // значение» до смены ребра.
    function perimeterAnchor(rect, tx, ty) {
        const cx = rect.x + rect.w / 2;
        const cy = rect.y + rect.h / 2;
        let dx = tx - cx;
        let dy = ty - cy;
        if (dx === 0 && dy === 0) { dx = 0; dy = 1; } // центры совпали — вырожденный случай
        const len = Math.hypot(dx, dy);
        dx /= len;
        dy /= len;
        const t = 1 / Math.max(Math.abs(dx) / (rect.w / 2), Math.abs(dy) / (rect.h / 2));
        return { x: cx + dx * t, y: cy + dy * t, dx, dy };
    }

    // Ребро между двумя нодами: якоря на периметрах + направления «центр → центр».
    function edgeBetween(a, b) {
        const ca = { x: a.x + a.w / 2, y: a.y + a.h / 2 };
        const cb = { x: b.x + b.w / 2, y: b.y + b.h / 2 };
        return {
            from: perimeterAnchor(a, cb.x, cb.y),
            to: perimeterAnchor(b, ca.x, ca.y),
        };
    }

    let container = null; // .ws-canvas (viewport)
    let world = null;     // .ws-world (трансформируемый слой)
    let edgesSvg = null;  // svg для рёбер

    const state = {
        scale: 1,
        ox: 0,
        oy: 0,
        saved: {},        // id -> {x, y, w, h} оверрайды из localStorage
        dragging: null,
        resizing: null,
        panning: null,
        edgeStyle: 'line', // пресет рёбер (реестр выше)
        edgeTimer: null,   // id интервала перерисовки рёбер (гасится, audit)
        liveEdges: new Map(), // squirm: ключ ребра → {path, pts, якоря, фаза}
        liveRaf: null,        // squirm: id requestAnimationFrame
        liveLast: 0,          // squirm: метка времени предыдущего кадра
    };

    function init(canvasId) {
        container = document.getElementById(canvasId);
        if (!container) return;
        world = container.querySelector('.ws-world');
        edgesSvg = container.querySelector('.ws-edges');
        stopSquirm(); // audit: реинит после навигации — старая Map ссылается на мёртвый DOM
        loadSaved();
        loadEdgeStyle();
        applySaved();
        drawEdges();
        applyTransform();
        bind();
        observe();
        bindReducedMotion();

        // Периодическая перерисовка рёбер: «свежесть» потоков затухает по
        // времени, а data-атрибуты обновляются только при перерисовке .NET.
        // 3 c — пульс гаснет сам, без опроса сервера.
        // Аудит: таймер гасится сам, когда канвас отсоединён от DOM (уход со
        // страницы), и пересоздаётся при повторном init (навигация туда-обратно
        // без дублирования интервалов).
        if (state.edgeTimer) {
            clearInterval(state.edgeTimer);
            state.edgeTimer = null;
        }
        state.edgeTimer = setInterval(() => {
            if (!container || !container.isConnected) {
                clearInterval(state.edgeTimer);
                state.edgeTimer = null;
                return;
            }
            drawEdges();
        }, 3000);
    }

    function loadEdgeStyle() {
        try {
            const saved = localStorage.getItem(EDGE_STYLE_KEY);
            if (saved && EDGE_STYLES[saved]) state.edgeStyle = saved;
        } catch {
            // localStorage недоступен — дефолт (прямые линии).
        }
    }

    function loadSaved() {
        try {
            state.saved = JSON.parse(localStorage.getItem(STORAGE_KEY) || '{}');
        } catch {
            state.saved = {};
        }
    }

    function saveSaved() {
        localStorage.setItem(STORAGE_KEY, JSON.stringify(state.saved));
    }

    function nodes() {
        return world ? Array.from(world.querySelectorAll('.ws-node')) : [];
    }

    // .NET кладёт auto-layout в data-auto-x/y; style.left/top может быть
    // переопределён JS — оригиналом считаем именно data-атрибуты.
    function autoPos(node) {
        return {
            x: parseFloat(node.dataset.autoX || 0),
            y: parseFloat(node.dataset.autoY || 0),
        };
    }

    function applySaved() {
        nodes().forEach(node => {
            const p = state.saved[node.dataset.agentId];
            if (!p) return;
            if (p.x !== undefined) node.style.left = p.x + 'px';
            if (p.y !== undefined) node.style.top = p.y + 'px';
            if (p.w) node.style.width = p.w + 'px';
            if (p.h) node.style.height = p.h + 'px';
        });
    }

    function drawEdges() {
        if (!edgesSvg) return;
        const style = EDGE_STYLES[state.edgeStyle] || EDGE_STYLES.line;
        // Живое щупальце: пути постоянные, их двигает физика (rAF) — при
        // драге/ресайзе обновляем только якоря, SVG не пересоздаём.
        if (style.live && !prefersReducedMotion()) {
            syncSquirm(style);
            return;
        }
        stopSquirm();
        while (edgesSvg.firstChild) edgesSvg.removeChild(edgesSvg.firstChild);
        const byId = {};
        const rects = {};
        nodes().forEach(n => {
            byId[n.dataset.agentId] = n;
            rects[n.dataset.agentId] = rectOf(n);
        });
        const now = Date.now();
        nodes().forEach(n => {
            const parentId = n.dataset.parent;
            if (!parentId || !byId[parentId]) return;
            // Иерархия спавна: якоря — точки на периметрах в направлении
            // друг на друга, при перетаскивании скользят по краю нод без
            // скачков. «Толстые ленивые щупальца», пресет задаёт форму пути.
            const hier = edgeBetween(rects[parentId], rects[n.dataset.agentId]);
            addEdge(style, hier.from, hier.to);
            // Рёбра-потоки (CHAT_STYLE_EDGES волна 4): data-flow-in=
            // "fromId:epochMs,..." — кто писал в эту ноду. Тоже от границы
            // к границе (не из центра в центр — линия не режет ноды).
            // Свежесть считает JS (now - ts): атрибут не протухает между
            // перерисовками .NET.
            (n.dataset.flowIn || '').split(',').forEach(entry => {
                const [fromId, ts] = entry.split(':');
                if (!fromId || fromId === n.dataset.agentId) return;
                if (!byId[fromId]) return;
                const fresh = ts && now - Number(ts) <= FRESH_WINDOW_MS;
                const flow = edgeBetween(rects[fromId], rects[n.dataset.agentId]);
                addEdge(style, flow.from, flow.to,
                    'ws-edge ws-edge-flow' + (fresh ? ' ws-edge-fresh' : ''));
            });
        });
    }

    function addEdge(style, from, to, cls) {
        const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
        path.setAttribute('d', style.path(from, to));
        path.setAttribute('class', cls || style.cls);
        edgesSvg.appendChild(path);
    }

    // ── squirm: живое щупальце (физика Верле) ──────────────────────────────
    // Публичное API не меняет: пресет ведёт себя как остальные, только путь
    // живёт в симуляции. Жизненный цикл: syncSquirm (десктоп-дифф рёбер из
    // drawEdges) → ensureSquirmLoop (rAF) → stepSquirm (кадры). Останавливается
    // сам: канвас отсоединён, рёбер не осталось, стиль сменили (stopSquirm).

    function prefersReducedMotion() {
        return !!(window.matchMedia &&
            window.matchMedia('(prefers-reduced-motion: reduce)').matches);
    }

    // Дифф: желаемые рёбра (тот же обход, что в статичном drawEdges:
    // иерархия спавна + потоки сообщений) ↔ Map живых цепочек. Новые —
    // создаём, пропавшие — удаляем, у живых обновляем якоря и классы
    // (свежесть потока пересчитывается тем же 3-секундным таймером).
    function syncSquirm(style) {
        const byId = {};
        const rects = {};
        nodes().forEach(n => {
            byId[n.dataset.agentId] = n;
            rects[n.dataset.agentId] = rectOf(n);
        });
        const now = Date.now();
        const desired = new Map();
        nodes().forEach(n => {
            const parentId = n.dataset.parent;
            if (parentId && byId[parentId]) {
                const e = edgeBetween(rects[parentId], rects[n.dataset.agentId]);
                desired.set('h:' + parentId + '>' + n.dataset.agentId,
                    { cls: style.cls, from: e.from, to: e.to });
            }
            (n.dataset.flowIn || '').split(',').forEach(entry => {
                const [fromId, ts] = entry.split(':');
                if (!fromId || fromId === n.dataset.agentId || !byId[fromId]) return;
                const fresh = ts && now - Number(ts) <= FRESH_WINDOW_MS;
                const e = edgeBetween(rects[fromId], rects[n.dataset.agentId]);
                desired.set('f:' + fromId + '>' + n.dataset.agentId, {
                    cls: 'ws-edge ws-edge-flow' + (fresh ? ' ws-edge-fresh' : ''),
                    from: e.from, to: e.to,
                });
            });
        });
        for (const [key, sim] of state.liveEdges) {
            if (!desired.has(key)) {
                sim.path.remove();
                state.liveEdges.delete(key);
            }
        }
        for (const [key, d] of desired) {
            let sim = state.liveEdges.get(key);
            if (!sim) {
                sim = makeSquirmEdge(d.cls, d.from, d.to);
                state.liveEdges.set(key, sim);
            } else {
                sim.path.setAttribute('class', d.cls);
                sim.ax = d.from.x;
                sim.ay = d.from.y;
                sim.bx = d.to.x;
                sim.by = d.to.y;
            }
        }
        ensureSquirmLoop();
    }

    function makeSquirmEdge(cls, from, to) {
        const n = SQUIRM.points;
        const dx = to.x - from.x;
        const dy = to.y - from.y;
        const len = Math.hypot(dx, dy) || 1;
        const px = -dy / len; // перпендикуляр — начальный изгиб дуги
        const py = dx / len;
        const pts = [];
        for (let i = 0; i < n; i++) {
            const t = i / (n - 1);
            const bend = Math.sin(t * Math.PI) * Math.min(14, len * 0.08);
            const x = from.x + dx * t + px * bend;
            const y = from.y + dy * t + py * bend;
            pts.push({ x, y, px: x, py: y });
        }
        const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
        path.setAttribute('class', cls);
        edgesSvg.appendChild(path);
        return {
            path,
            pts,
            ax: from.x, ay: from.y, // якоря (цели для концов цепочки)
            bx: to.x, by: to.y,
            phase: Math.random() * Math.PI * 2, // у каждого щупальца свой ритм
        };
    }

    function stepSquirm(dt, now) {
        const t = now * 0.001;
        const dt2 = dt * dt;
        state.liveEdges.forEach(sim => {
            const pts = sim.pts;
            const n = pts.length;
            const dx = sim.bx - sim.ax;
            const dy = sim.by - sim.ay;
            const dist = Math.hypot(dx, dy) || 1;
            const perpX = -dy / dist; // перпендикуляр «якорь→якорь»
            const perpY = dx / dist;
            const rest = dist * SQUIRM.slack / (n - 1);
            // Концы прибиты к якорям (скользят по периметру нод).
            pts[0].x = sim.ax; pts[0].y = sim.ay;
            pts[n - 1].x = sim.bx; pts[n - 1].y = sim.by;
            // Интегрирование: Верле + гравитация + «пловецкая» волна
            // (две гармоники — движение не механическое).
            for (let i = 1; i < n - 1; i++) {
                const p = pts[i];
                const wave =
                    Math.sin(t * SQUIRM.waveSpeed + sim.phase + i * 0.75) * 0.7 +
                    Math.sin(t * SQUIRM.waveSpeed * 0.53 + sim.phase * 1.7 + i * 0.35) * 0.3;
                const vx = (p.x - p.px) * SQUIRM.damping;
                const vy = (p.y - p.py) * SQUIRM.damping;
                p.px = p.x;
                p.py = p.y;
                p.x += vx + perpX * wave * SQUIRM.waveAmp * dt2;
                p.y += vy + (perpY * wave * SQUIRM.waveAmp + SQUIRM.gravity) * dt2;
            }
            // Ограничения расстояния: концы неподвижны, средние делят
            // поправку пополам; несколько итераций — цепочка почти не тянется.
            for (let iter = 0; iter < SQUIRM.iterations; iter++) {
                for (let i = 0; i < n - 1; i++) {
                    const p = pts[i];
                    const q = pts[i + 1];
                    let ddx = q.x - p.x;
                    let ddy = q.y - p.y;
                    const d = Math.hypot(ddx, ddy);
                    if (d === 0) continue;
                    const diff = (d - rest) / d;
                    ddx *= diff;
                    ddy *= diff;
                    if (i === 0) {                 // p прибит
                        q.x -= ddx; q.y -= ddy;
                    } else if (i + 1 === n - 1) {  // q прибит
                        p.x += ddx; p.y += ddy;
                    } else {
                        p.x += ddx * 0.5; p.y += ddy * 0.5;
                        q.x -= ddx * 0.5; q.y -= ddy * 0.5;
                    }
                }
            }
            sim.path.setAttribute('d', squirmPath(pts));
        });
    }

    // Catmull-Rom → кубические Безье: гладкое щупальце через все точки.
    function squirmPath(pts) {
        const n = pts.length;
        let d = 'M ' + round1(pts[0].x) + ' ' + round1(pts[0].y);
        for (let i = 0; i < n - 1; i++) {
            const p0 = pts[i > 0 ? i - 1 : 0];
            const p1 = pts[i];
            const p2 = pts[i + 1];
            const p3 = pts[i + 2 < n ? i + 2 : n - 1];
            d += ' C ' + round1(p1.x + (p2.x - p0.x) / 6) + ' ' +
                 round1(p1.y + (p2.y - p0.y) / 6) + ', ' +
                 round1(p2.x - (p3.x - p1.x) / 6) + ' ' +
                 round1(p2.y - (p3.y - p1.y) / 6) + ', ' +
                 round1(p2.x) + ' ' + round1(p2.y);
        }
        return d;
    }

    function round1(v) {
        return Math.round(v * 10) / 10;
    }

    function ensureSquirmLoop() {
        if (state.liveRaf !== null || state.liveEdges.size === 0) return;
        state.liveLast = performance.now();
        const tick = (now) => {
            state.liveRaf = null;
            // Audit: канвас отсоединён от DOM (уход со страницы) — гасим.
            if (!container || !container.isConnected || state.liveEdges.size === 0) {
                stopSquirm();
                return;
            }
            // Скрытая вкладка: браузер сам ставит rAF на паузу; при возврате
            // now прыгает — dt клампим, физика не взрывается.
            const dt = Math.min(0.033, Math.max(0.001, (now - state.liveLast) / 1000));
            state.liveLast = now;
            stepSquirm(dt, now);
            state.liveRaf = requestAnimationFrame(tick);
        };
        state.liveRaf = requestAnimationFrame(tick);
    }

    function stopSquirm() {
        if (state.liveRaf !== null) {
            cancelAnimationFrame(state.liveRaf);
            state.liveRaf = null;
        }
        state.liveEdges.clear();
    }

    // prefers-reduced-motion на ходу (Accessibility): переключили —
    // squirm мгновенно становится статичным щупальцем. Слушаем один раз.
    let motionQueryBound = false;
    function bindReducedMotion() {
        if (motionQueryBound || !window.matchMedia) return;
        motionQueryBound = true;
        const mq = window.matchMedia('(prefers-reduced-motion: reduce)');
        const onChange = () => {
            if (container && container.isConnected) drawEdges();
        };
        if (mq.addEventListener) mq.addEventListener('change', onChange);
        else if (mq.addListener) mq.addListener(onChange);
    }

    function pos(node) {
        return {
            x: parseFloat(node.style.left || node.dataset.autoX || 0),
            y: parseFloat(node.style.top || node.dataset.autoY || 0),
        };
    }

    function applyTransform() {
        if (world) {
            world.style.transform =
                `translate(${state.ox}px, ${state.oy}px) scale(${state.scale})`;
        }
    }

    function bind() {
        // Зум колесом к курсору.
        container.addEventListener('wheel', (e) => {
            // Колесо над телом ноды скроллит чат, а не зумит канву.
            if (e.target.closest('.ws-node-body')) return;
            // Колесо над системным доком скроллит сам док (SYSTEM_DOCK).
            if (e.target.closest('.sysdock')) return;
            e.preventDefault();
            const rect = container.getBoundingClientRect();
            const mx = e.clientX - rect.left;
            const my = e.clientY - rect.top;
            const factor = e.deltaY < 0 ? 1.12 : 1 / 1.12;
            const next = Math.min(2.5, Math.max(0.25, state.scale * factor));
            state.ox = mx - (mx - state.ox) * (next / state.scale);
            state.oy = my - (my - state.oy) * (next / state.scale);
            state.scale = next;
            applyTransform();
        }, { passive: false });

        container.addEventListener('pointerdown', (e) => {
            // Кнопки/ссылки внутри нод (свернуть, полный чат) не трогаем:
            // setPointerCapture + preventDefault выше съедают их клик,
            // и Blazor-обработчик (@onclick) никогда не срабатывает.
            if (e.target.closest('button, a, input, select, textarea')) return;

            // Системный док: свои клики и скролл, не панорама канвы (SYSTEM_DOCK).
            if (e.target.closest('.sysdock')) return;

            // Правый нижний угол ноды — ресайз: тянем ширину/высоту,
            // размеры уезжают в оверрайды вместе с позицией.
            const handle = e.target.closest('.ws-resize');
            if (handle) {
                const node = handle.closest('.ws-node');
                state.resizing = {
                    id: node.dataset.agentId,
                    node,
                    startX: e.clientX,
                    startY: e.clientY,
                    startW: node.offsetWidth,
                    startH: node.offsetHeight,
                };
                container.setPointerCapture(e.pointerId);
                e.preventDefault();
                return;
            }

            const header = e.target.closest('.ws-node-header');
            if (header) {
                const node = header.closest('.ws-node');
                const p = state.saved[node.dataset.agentId] || autoPos(node);
                state.dragging = {
                    id: node.dataset.agentId,
                    node,
                    startX: e.clientX,
                    startY: e.clientY,
                    origX: p.x,
                    origY: p.y,
                    moved: false,
                };
                container.setPointerCapture(e.pointerId);
                e.preventDefault();
                return;
            }

            if (!e.target.closest('.ws-node')) {
                state.panning = {
                    startX: e.clientX,
                    startY: e.clientY,
                    ox: state.ox,
                    oy: state.oy,
                };
                container.setPointerCapture(e.pointerId);
            }
            // Клик по телу ноды отдаём Blazor (кнопки/сворачивание).
        });

        container.addEventListener('pointermove', (e) => {
            if (state.resizing) {
                const r = state.resizing;
                const w = Math.max(260, r.startW + (e.clientX - r.startX) / state.scale);
                const h = Math.max(140, r.startH + (e.clientY - r.startY) / state.scale);
                r.w = w;
                r.h = h;
                r.node.style.width = w + 'px';
                r.node.style.height = h + 'px';
                drawEdges();
            } else if (state.dragging) {
                const dx = (e.clientX - state.dragging.startX) / state.scale;
                const dy = (e.clientY - state.dragging.startY) / state.scale;
                if (Math.abs(dx) > 2 || Math.abs(dy) > 2) state.dragging.moved = true;
                const x = state.dragging.origX + dx;
                const y = state.dragging.origY + dy;
                state.dragging.node.style.left = x + 'px';
                state.dragging.node.style.top = y + 'px';
                // Оверрайды мержим: перетаскивание не должно стирать w/h.
                state.saved[state.dragging.id] = {
                    ...(state.saved[state.dragging.id] || {}),
                    x,
                    y,
                };
                drawEdges();
            } else if (state.panning) {
                state.ox = state.panning.ox + (e.clientX - state.panning.startX);
                state.oy = state.panning.oy + (e.clientY - state.panning.startY);
                applyTransform();
            }
        });

        container.addEventListener('pointerup', () => {
            if (state.dragging && state.dragging.moved) saveSaved();
            if (state.resizing) {
                if (state.resizing.w) {
                    const entry = state.saved[state.resizing.id] || {};
                    state.saved[state.resizing.id] = {
                        ...entry,
                        w: state.resizing.w,
                        h: state.resizing.h,
                    };
                    saveSaved();
                }
                state.resizing = null;
            }
            state.dragging = null;
            state.panning = null;
        });
    }

    function observe() {
        // После перерисовки .NET: вернуть оверрайды и перерисовать рёбра.
        const observer = new MutationObserver(() => {
            requestAnimationFrame(() => {
                applySaved();
                drawEdges();
            });
        });
        observer.observe(world, { childList: true });
    }

    window.workspace = {
        init,
        // Пресет рёбер графа (CHAT_STYLE_EDGES волна 4): смена на ходу,
        // выбор переживает перезагрузку. Неизвестное имя — игнор.
        setEdgeStyle(name) {
            if (!EDGE_STYLES[name]) return;
            state.edgeStyle = name;
            try {
                localStorage.setItem(EDGE_STYLE_KEY, name);
            } catch {
                // localStorage недоступен — косметика не критична.
            }
            drawEdges();
        },
        getEdgeStyle() {
            return state.edgeStyle;
        },
        resetLayout() {
            state.saved = {};
            saveSaved();
            nodes().forEach(node => {
                const a = autoPos(node);
                node.style.left = a.x + 'px';
                node.style.top = a.y + 'px';
                node.style.width = '';
                node.style.height = '';
            });
            drawEdges();
        },
        // Залипание скролла нод к концу: force — принудительно (первая
        // отрисовка/отправка), иначе — только если пользователь у конца.
        pinBodies(force) {
            if (!world) return;
            world.querySelectorAll('.ws-node-body').forEach(el => {
                if (force || el.scrollHeight - el.scrollTop - el.clientHeight < 40) {
                    el.scrollTop = el.scrollHeight;
                }
            });
        },
        fit() {
            const ns = nodes();
            if (ns.length === 0 || !container) return;
            let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
            ns.forEach(n => {
                const p = pos(n);
                minX = Math.min(minX, p.x);
                minY = Math.min(minY, p.y);
                maxX = Math.max(maxX, p.x + n.offsetWidth);
                maxY = Math.max(maxY, p.y + n.offsetHeight);
            });
            const rect = container.getBoundingClientRect();
            const pad = 60;
            const w = maxX - minX + pad * 2;
            const h = maxY - minY + pad * 2;
            const scale = Math.min(1.5, Math.min(rect.width / w, rect.height / h));
            state.scale = Math.max(0.25, scale);
            state.ox = pad - minX * state.scale + (rect.width - w * state.scale) / 2;
            state.oy = pad - minY * state.scale + (rect.height - h * state.scale) / 2;
            applyTransform();
        },
    };
})();