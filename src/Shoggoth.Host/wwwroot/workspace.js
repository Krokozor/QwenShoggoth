// Рабочее пространство V2 (WORKSPACE_V2.md): холст с нодами-чатами.
// Позиции нод: .NET рендерит auto-layout в data-auto-x/y + style.left/top;
// JS применяет сохранённые оверрайды (localStorage), тащит ноды, рисует рёбра,
// панорамирует и зумит. .NET-перерисовки переживают через MutationObserver.
// WS_TIDY (2026-12-11): умный спавн (новая нода ищет свободное место спиралью
// от родительства, подъём z-index, панорама к ней) и кнопка «Навести
// порядок» — тидай по фактическим размерам нод с анимацией, авто-впиской и
// тостом «Отменить» (снапшот прошлой раскладки в localStorage).
(function () {
    'use strict';

    const STORAGE_KEY = 'shoggoth.workspace-layout-v1';
    const PREV_KEY = 'shoggoth.workspace-layout-prev-v1'; // снапшот для «Отменить»
    const EDGE_STYLE_KEY = 'shoggoth.workspace-edge-style-v1';
    // Личные настройки UI — зеркалирует UiPrefs.StorageKey (C#, Settings →
    // Анимации). Поменяли ключ на стороне C# — поменяйте и здесь.
    const UI_PREFS_KEY = 'shoggoth.ui-prefs-v1';
    const FRESH_WINDOW_MS = 10000; // свежесть рёбер-потоков («пульс щупальца»)
    const PULSE_DUR_MS = 1100;     // длительность бегущего импульса по щупальцу

    // Реестр пресетов рёбер (CHAT_STYLE_EDGES волна 4): один пресет = один
    // класс + одна функция пути. Селектор — в «Настройках → Интерфейс →
    // Пространство», выбор переживает перезагрузку (localStorage). Без
    // конструкторов из комбинаций — иначе утонем в декартовом произведении.
    //
    // Функции пути получают якоря {x, y, dx, dy} — точки на периметре нод и
    // направление «центр → центр» (см. edgeBetween). Форма кривой зависит от
    // взаимного положения нод; якорь скользит по периметру непрерывно.
    const EDGE_STYLES = {
        line: {
            cls: 'ws-edge ws-edge--line',
            path: (a, b) => `M ${a.x} ${a.y} L ${b.x} ${b.y}`,
        },
        // Статичное щупальце: ЗАЛИТЫЙ сужающийся конус (tentacleOutline по
        // сэмплированной Безье со статичным изгибом) — тот же язык формы,
        // что у squirm, но без физики. flowPath: рёбра-потоки остаются
        // тонкими штрихами — конус только для иерархии.
        tentacle: {
            cls: 'ws-edge ws-edge--tentacle',
            path: staticTentacle,
            flowPath: tentaclePath,
            filled: true,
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
        topZ: 0,             // z-order: взаимодействие с нодой поднимает её
        knownIds: new Set(), // реестр нод для детекта спавна (observe)
        panAnim: null,       // rAF авто-панорамы к только что заспавненной ноде
    };

    function init(canvasId) {
        container = document.getElementById(canvasId);
        if (!container) return;
        world = container.querySelector('.ws-world');
        edgesSvg = container.querySelector('.ws-edges');
        stopSquirm(); // audit: реинит после навигации — старая Map ссылается на мёртвый DOM
        hideToast(); // тост прошлой навигации висел в мёртвом DOM
        // audit: авто-панорам спавна (animatePan) — гасим при реините, иначе
        // хвост анимации спорил бы с вьюпортом новой страницы.
        if (state.panAnim) {
            cancelAnimationFrame(state.panAnim);
            state.panAnim = null;
        }
        loadSaved();
        loadEdgeStyle();
        applyMotionOverride();
        applySaved();
        // Реестр «уже видимых» нод: детект спавна (detectSpawns) срабатывает
        // только на реально новые ноды, а не на всё, что есть при загрузке.
        state.knownIds = new Set(nodes().map(n => n.dataset.agentId));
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

    // Минимальный размер окна канвы — единый источник истины: CSS-переменные
    // (--ws-node-min-w/--ws-node-min-h), фолбэк 400/300 если их нет.
    // Читаем от конкретного узла: кастомные свойства наследуются, поэтому
    // нода без своего переопределения получает значения :root, а переопределившая
    // (браузер-превью) — свои. Ожидаются px. Number.isFinite, а не «|| фолбэк»:
    // 0 — валидное значение переменной, а не отсутствие (NaN/пусто → фолбэк).
    function nodeMinSize(node) {
        const cs = getComputedStyle(node || document.documentElement);
        const px = (name, fallback) => {
            const v = parseFloat(cs.getPropertyValue(name));
            return Number.isFinite(v) ? v : fallback;
        };
        return { w: px('--ws-node-min-w', 400), h: px('--ws-node-min-h', 300) };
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
            // Старые оверрайды меньше минимума подтягиваем до него; минимум —
            // свой у ноды (браузер-превью переопределяет --ws-node-min-*).
            const resizable = !!node.querySelector('.ws-resize');
            const min = resizable ? nodeMinSize(node) : null;
            if (p.w) node.style.width = (resizable ? Math.max(min.w, p.w) : p.w) + 'px';
            if (p.h) node.style.height = (resizable ? Math.max(min.h, p.h) : p.h) + 'px';
        });
    }

    // Стрелка направления иерархии (TEAM_SETUP волна 2): «спускающееся дерево» —
    // маркер на конце ребра родитель→ребёнок (у ребёнка), видно кто кого породил.
    // Определяется один раз в <defs> (drawEdges сохраняет defs при очистке путей).
    function ensureArrowDefs() {
        if (!edgesSvg || edgesSvg.querySelector('defs')) return;
        const NS = 'http://www.w3.org/2000/svg';
        const defs = document.createElementNS(NS, 'defs');
        const marker = document.createElementNS(NS, 'marker');
        marker.setAttribute('id', 'ws-arrow');
        marker.setAttribute('viewBox', '0 0 10 10');
        marker.setAttribute('refX', '9');
        marker.setAttribute('refY', '5');
        marker.setAttribute('markerWidth', '7');
        marker.setAttribute('markerHeight', '7');
        marker.setAttribute('orient', 'auto');
        const tip = document.createElementNS(NS, 'path');
        tip.setAttribute('d', 'M 0 0 L 10 5 L 0 10 z');
        tip.setAttribute('fill', 'var(--accent, #6ea8fe)');
        marker.appendChild(tip);
        defs.appendChild(marker);
        edgesSvg.appendChild(defs);
    }

    function drawEdges() {
        if (!edgesSvg) return;
        ensureArrowDefs();
        const style = EDGE_STYLES[state.edgeStyle] || EDGE_STYLES.line;
        // Живое щупальце: пути постоянные, их двигает физика (rAF) — при
        // драге/ресайзе обновляем только якоря, SVG не пересоздаём.
        // prefers-reduced-motion: статичные сужающиеся щупальца.
        if (style.live) {
            if (prefersReducedMotion()) {
                stopSquirm();
                renderStaticSquirm(style);
            } else {
                syncSquirm(style);
            }
            return;
        }
        stopSquirm();
        // Очистка путей с сохранением <defs> (маркер стрелки) — не пересоздаём.
        for (let i = edgesSvg.childNodes.length - 1; i >= 0; i--) {
            const child = edgesSvg.childNodes[i];
            if (child.nodeName !== 'defs') edgesSvg.removeChild(child);
        }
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
            // Стрелка (marker-end) — от родителя к ребёнку (TEAM_SETUP).
            const hier = edgeBetween(rects[parentId], rects[n.dataset.agentId]);
            // Залитый пресет: marker-end не ставим (на замкнутом контуре
            // маркер сел бы в основание и смотрел бы назад) — вместо него
            // жало-стрелка на кончике.
            addEdge(style, hier.from, hier.to, null, !style.filled);
            if (style.filled) addStinger(hier.from, hier.to);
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

    function addEdge(style, from, to, cls, marker) {
        const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
        // Залитые пресеты (tentacle) рисуют иерархию конусом; рёбра-потоки
        // остаются тонкими штрихами (flowPath).
        const pathFn = cls && style.flowPath ? style.flowPath : style.path;
        path.setAttribute('d', pathFn(from, to));
        path.setAttribute('class', cls || style.cls);
        if (marker) path.setAttribute('marker-end', 'url(#ws-arrow)');
        edgesSvg.appendChild(path);
    }

    // ── squirm: живое щупальце (физика Верле) ──────────────────────────────
    // Публичное API не меняет: пресет ведёт себя как остальные, только путь
    // живёт в симуляции. Жизненный цикл: syncSquirm (десктоп-дифф рёбер из
    // drawEdges) → ensureSquirmLoop (rAF) → stepSquirm (кадры). Останавливается
    // сам: канвас отсоединён, рёбер не осталось, стиль сменили (stopSquirm).

    // Глобальная опция приложения (Настройки → Анимации): игнорировать
    // системное «уменьшение движения». Тот же localStorage-ключ, что у
    // страницы настроек (UI_PREFS_KEY = UiPrefs.StorageKey). Юзер мог выключить
    // анимации в Windows ради ресурсов (под LLM), но всё равно хотеть тентакли.
    function ignoreReducedMotion() {
        try {
            const p = JSON.parse(localStorage.getItem(UI_PREFS_KEY) || 'null');
            return !!(p && p.IgnoreReducedMotion);
        } catch {
            return false;
        }
    }

    function prefersReducedMotion() {
        if (ignoreReducedMotion()) return false;
        return !!(window.matchMedia &&
            window.matchMedia('(prefers-reduced-motion: reduce)').matches);
    }

    // CSS тоже уважает prefers-reduced-motion (app.css: .ws-node--moving /
    // .ws-node--spawn). Класс на <html> включает оверрайд там
    // (html:not(.motion-override)) — ставим при init, опция читается
    // из localStorage, навигация на страницу = свежий init.
    function applyMotionOverride() {
        document.documentElement.classList.toggle(
            'motion-override', ignoreReducedMotion());
    }

    // Дифф: желаемые рёбра (тот же обход, что в статичном drawEdges:
    // иерархия спавна + потоки сообщений) ↔ Map живых цепочек. Новые —
    // создаём, пропавшие — удаляем, у живых обновляем якоря и классы
    // (свежесть потока пересчитывается тем же 3-секундным таймером).
    function syncSquirm(style) {
        // SVG принадлежит squirm-режиму эксклюзивно: убираем «осиротевшие»
        // пути от статичных пресетов (смена стиля line/tentacle/… → squirm —
        // drawEdges для live-стиля не чистит SVG целиком) и от статичного
        // рендера prefers-reduced-motion. Отслеживаем только то, что живёт в
        // state.liveEdges; <defs> (маркер стрелки) не трогаем.
        const owned = new Set();
        state.liveEdges.forEach(sim => {
            owned.add(sim.path);
            if (sim.comet) owned.add(sim.comet);
        });
        for (let i = edgesSvg.childNodes.length - 1; i >= 0; i--) {
            const child = edgesSvg.childNodes[i];
            if (child.nodeName !== 'defs' && !owned.has(child)) {
                edgesSvg.removeChild(child);
            }
        }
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
                    {
                        cls: style.cls, from: e.from, to: e.to, marker: false,
                        filled: true, parentId, childId: n.dataset.agentId,
                    });
            }
            (n.dataset.flowIn || '').split(',').forEach(entry => {
                const [fromId, ts] = entry.split(':');
                if (!fromId || fromId === n.dataset.agentId || !byId[fromId]) return;
                // Прямая пара «родитель↔ребёнок» уже показана щупальцем (импульс
                // вниз/вверх) — отдельное тонкое ребро было бы дублем.
                if (fromId === parentId) return;
                if (byId[fromId].dataset.parent === n.dataset.agentId) return;
                const fresh = ts && now - Number(ts) <= FRESH_WINDOW_MS;
                const e = edgeBetween(rects[fromId], rects[n.dataset.agentId]);
                desired.set('f:' + fromId + '>' + n.dataset.agentId, {
                    cls: 'ws-edge ws-edge-flow' + (fresh ? ' ws-edge-fresh' : ''),
                    from: e.from, to: e.to, marker: false, filled: false,
                });
            });
        });
        for (const [key, sim] of state.liveEdges) {
            if (!desired.has(key)) {
                sim.path.remove();
                if (sim.comet) sim.comet.remove();
                state.liveEdges.delete(key);
            }
        }
        for (const [key, d] of desired) {
            let sim = state.liveEdges.get(key);
            if (!sim) {
                sim = makeSquirmEdge(d.cls, d.from, d.to, d.marker, d.filled,
                    d.parentId, d.childId);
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

    function makeSquirmEdge(cls, from, to, marker, filled, parentId, childId) {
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
        if (marker) path.setAttribute('marker-end', 'url(#ws-arrow)');
        edgesSvg.appendChild(path);
        // Импульс «директор↔подчиненный»: для щупальца — световой комет,
        // бегущий по осевой от основания к кончику (вниз) или обратно (вверх).
        let comet = null;
        if (filled) {
            comet = document.createElementNS('http://www.w3.org/2000/svg', 'path');
            comet.setAttribute('class', 'ws-tentacle-comet');
            comet.style.display = 'none';
            edgesSvg.appendChild(comet);
        }
        const now = Date.now();
        return {
            path,
            comet,
            pts,
            filled: !!filled, // true — щупальце (залитый конус), false — линия потока
            parentId: parentId || null,
            childId: childId || null,
            seenDown: now, // последний обработанный timestamp «вниз» (parent→child)
            seenUp: now,   // …и «вверх» (child→parent)
            pulse: null,   // { dir: +1|-1, start } — бегущий импульс
            energy: 0,     // 0..1 — подхлёст физики на время импульса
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
                // Энергия импульса (директор↔подчиненный) подхлёстывает волну:
                // щупальце «чуёт» в момент передачи, затем затухает.
                const amp = SQUIRM.waveAmp * (1 + (sim.energy || 0) * 1.8);
                p.x += vx + perpX * wave * amp * dt2;
                p.y += vy + (perpY * wave * amp + SQUIRM.gravity) * dt2;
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
            sim.path.setAttribute('d', sim.filled ? tentacleOutline(pts) : squirmPath(pts));
        });
    }

    // Catmull-Rom → кубические Безье через все точки. move=true — начать с M,
    // false — продолжить C-сегментами от текущей точки (замкнутый контур).
    function catmullRom(pts, move) {
        const n = pts.length;
        let d = move ? 'M ' + round1(pts[0].x) + ' ' + round1(pts[0].y) : '';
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

    // Гладкая осевая линия через все точки (рёбра-потоки: тонкий штрих).
    function squirmPath(pts) {
        return catmullRom(pts, true);
    }

    // Залитое «щупальце»: замкнутый контур вокруг цепочки, ширина сужается
    // от толстого основания (родитель) к тонкому кончику (ребёнок). Именно
    // сужение делает ребро похожим на щупальце, а не на червя равной толщины.
    // Конструкция: нормали к цепочке → левый/правый края → Catmull-Rom по
    // краям + крышки у основания и кончика.
    // base/tip — ширина у основания/кончика: у squirm родные 6/0.5, у
    // статичного пресета тело толще и кончик тупее (иначе на обычном зуме
    // конус читается как волосок, а не как щупальце).
    function tentacleOutline(pts, base = 6, tip = 0.5) {
        const n = pts.length;
        const BASE = base;   // px — ширина у основания
        const TIP = tip;     // px — ширина у кончика
        const left = [];
        const right = [];
        for (let i = 0; i < n; i++) {
            const t = i / (n - 1);
            // (1-t)^0.8: у основания держится толстой, к кончику сужается.
            const w = (TIP + (BASE - TIP) * Math.pow(1 - t, 0.8)) / 2;
            const prev = pts[i > 0 ? i - 1 : 0];
            const next = pts[i < n - 1 ? i + 1 : n - 1];
            let tx = next.x - prev.x;
            let ty = next.y - prev.y;
            const len = Math.hypot(tx, ty) || 1;
            tx /= len; ty /= len;
            const nx = -ty, ny = tx; // нормаль к касательной
            left.push({ x: pts[i].x + nx * w, y: pts[i].y + ny * w });
            right.push({ x: pts[i].x - nx * w, y: pts[i].y - ny * w });
        }
        // Замкнутый контур: левый край основание→кончик, крышка кончика,
        // правый край кончик→основание, замыкание (Z) по основанию.
        let d = catmullRom(left, true);
        d += ' L ' + round1(right[n - 1].x) + ' ' + round1(right[n - 1].y);
        d += catmullRom(right.slice().reverse(), false);
        return d + ' Z';
    }

    // Сэмплинг цепочки щупальца: кубическая Безье (те же управляющие точки,
    // что у tentaclePath) + статичный перпендикулярный изгиб (sin t·π,
    // амплитуда как в makeSquirmEdge). Изгиб не даёт кривой выродиться в
    // палку, когда ноды выстроены в линию, и не требует физики.
    function sampleTentacle(a, b) {
        const k = Math.min(130, Math.max(26, Math.hypot(b.x - a.x, b.y - a.y) * 0.42));
        const c1 = { x: a.x + a.dx * k, y: a.y + a.dy * k };
        const c2 = { x: b.x + b.dx * k, y: b.y + b.dy * k };
        const dx = b.x - a.x;
        const dy = b.y - a.y;
        const len = Math.hypot(dx, dy) || 1;
        const px = -dy / len;
        const py = dx / len;
        const bend = Math.min(10, len * 0.06);
        const pts = [];
        const N = 12;
        for (let i = 0; i < N; i++) {
            const t = i / (N - 1);
            const mt = 1 - t;
            const w = Math.sin(t * Math.PI) * bend;
            pts.push({
                x: mt * mt * mt * a.x + 3 * mt * mt * t * c1.x + 3 * mt * t * t * c2.x + t * t * t * b.x + px * w,
                y: mt * mt * mt * a.y + 3 * mt * mt * t * c1.y + 3 * mt * t * t * c2.y + t * t * t * b.y + py * w,
            });
        }
        return pts;
    }

    // Статичное щупальце (залитый конус): язык формы squirm-а без физики —
    // пресет tentacle и prefers-reduced-motion. Тело толще squirm-овского
    // (11px у основания) и кончик тупой (2.5px): на обычном зуме тонкий конус
    // (6/0.5) читается как кривая линия, а не как щупальце.
    function staticTentacle(a, b) {
        return tentacleOutline(sampleTentacle(a, b), 11, 2.5);
    }

    // «Жвало» — наконечник стрелки на кончике залитого щупальца. SVG-маркер
    // (marker-end) на замкнутом контуре сел бы в его последнюю вершину
    // (основание) и смотрел бы назад, поэтому стрелка — отдельный треугольник
    // по касательной к кончику.
    function addStinger(a, b) {
        const pts = sampleTentacle(a, b);
        const p = pts[pts.length - 1];
        const q = pts[pts.length - 2];
        let dx = p.x - q.x;
        let dy = p.y - q.y;
        const len = Math.hypot(dx, dy) || 1;
        dx /= len;
        dy /= len;
        const size = 9;
        const bx = p.x - dx * size * 0.4;
        const by = p.y - dy * size * 0.4;
        const px = -dy;
        const py = dx;
        const w = size * 0.6;
        const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
        path.setAttribute('d',
            `M ${round1(p.x + dx * size * 0.6)} ${round1(p.y + dy * size * 0.6)} ` +
            `L ${round1(bx + px * w)} ${round1(by + py * w)} ` +
            `L ${round1(bx - px * w)} ${round1(by - py * w)} Z`);
        path.setAttribute('class', 'ws-edge-stinger');
        edgesSvg.appendChild(path);
    }

    function round1(v) {
        return Math.round(v * 10) / 10;
    }

    // ── Импульсы «директор↔подчиненный» по щупальцам ────────────────────────
    // Когда между родителем и ребёнком появляется новое сообщение (в любую
    // сторону), по щупальцу бежит вспышка: основание→кончик (вниз, делегирование
    // / промпт директору→подчинённому) или кончик→основание (вверх, отчёт).
    // ЦветDirection указывает; физика одновременно «подхлёстывает» щупальце
    // (energy). Оценивается каждый rAF-кадр: data-flow-in обновляет .NET на
    // Hub.Changed, а мы читаем атрибут напрямую — задержка ≈ один кадр.

    function updatePulses() {
        const now = Date.now();
        const byId = {};
        nodes().forEach(n => { byId[n.dataset.agentId] = n; });
        state.liveEdges.forEach(sim => {
            if (!sim.filled || !sim.parentId) return;
            const child = byId[sim.childId];
            const parent = byId[sim.parentId];
            if (!child || !parent) return;
            const downTs = latestTs(child.dataset.flowIn, sim.parentId);
            const upTs = latestTs(parent.dataset.flowIn, sim.childId);
            let newPulse = null;
            if (downTs > sim.seenDown) {
                sim.seenDown = downTs;
                newPulse = { dir: 1, ts: downTs };
            }
            if (upTs > sim.seenUp) {
                sim.seenUp = upTs;
                if (!newPulse || upTs >= newPulse.ts) newPulse = { dir: -1, ts: upTs };
            }
            if (newPulse) {
                sim.pulse = { dir: newPulse.dir, start: now };
                sim.energy = 1;
            }
            if (sim.pulse) {
                const p = (now - sim.pulse.start) / PULSE_DUR_MS;
                if (p >= 1) {
                    sim.pulse = null;
                    sim.energy = 0;
                    if (sim.comet) sim.comet.style.display = 'none';
                } else {
                    sim.energy = 1 - p;
                    renderComet(sim, p);
                }
            }
        });
    }

    // Последний timestamp из «id:ts,id:ts» для конкретного id (0 — нет связи).
    function latestTs(flowIn, id) {
        if (!flowIn) return 0;
        let best = 0;
        flowIn.split(',').forEach(entry => {
            const parts = entry.split(':');
            if (parts[0] === id) {
                const v = Number(parts[1]) || 0;
                if (v > best) best = v;
            }
        });
        return best;
    }

    // Точка на ломаной при параметре t (0..1) — линейная интерполяция звена.
    function pointAt(pts, t) {
        const n = pts.length;
        const idx = Math.min(1, Math.max(0, t)) * (n - 1);
        const i0 = Math.min(n - 2, Math.floor(idx));
        const f = idx - i0;
        const a = pts[i0];
        const b = pts[i0 + 1];
        return { x: a.x + (b.x - a.x) * f, y: a.y + (b.y - a.y) * f };
    }

    // «Комета» — короткий светлый отрезок осевой щупальца, бегущий от основания
    // к кончику (dir=+1, вниз) или обратно (dir=-1, вверх). Рисуется поверх
    // щупальца, цвет — по направлению.
    function renderComet(sim, p) {
        if (!sim.comet) return;
        const dir = sim.pulse.dir;
        const center = dir > 0 ? p : 1 - p;
        const half = 0.10; // половина длины «кометы» в параметрах осевой
        const t0 = Math.max(0, center - half);
        const t1 = Math.min(1, center + half);
        const steps = 6;
        let d = '';
        for (let i = 0; i <= steps; i++) {
            const pt = pointAt(sim.pts, t0 + (t1 - t0) * (i / steps));
            d += (i === 0 ? 'M ' : ' L ') + round1(pt.x) + ' ' + round1(pt.y);
        }
        sim.comet.setAttribute('d', d);
        const color = dir > 0 ? '#acd4ff' : '#8ff0b4';
        sim.comet.setAttribute('stroke', color);
        sim.comet.style.color = color; // drop-shadow(currentColor) — свечение в цвет
        sim.comet.style.display = '';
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
            updatePulses();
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

    // Статичный рендер squirm для prefers-reduced-motion: иерархия — залитые
    // щупальца, потоки — тонкие штриховые осевые. Те же классы, что и в
    // физическом режиме, поэтому CSS не меняется.
    function renderStaticSquirm(style) {
        for (let i = edgesSvg.childNodes.length - 1; i >= 0; i--) {
            const child = edgesSvg.childNodes[i];
            if (child.nodeName !== 'defs') edgesSvg.removeChild(child);
        }
        const byId = {};
        const rects = {};
        nodes().forEach(n => {
            byId[n.dataset.agentId] = n;
            rects[n.dataset.agentId] = rectOf(n);
        });
        const now = Date.now();
        nodes().forEach(n => {
            const parentId = n.dataset.parent;
            if (parentId && byId[parentId]) {
                const e = edgeBetween(rects[parentId], rects[n.dataset.agentId]);
                addEdgePath(style.cls, staticTentacle(e.from, e.to));
            }
            (n.dataset.flowIn || '').split(',').forEach(entry => {
                const [fromId, ts] = entry.split(':');
                if (!fromId || fromId === n.dataset.agentId || !byId[fromId]) return;
                // Прямая пара «родитель↔ребёнок» уже показана щупальцем —
                // отдельное тонкое ребро было бы дублем (как в syncSquirm).
                if (fromId === parentId) return;
                if (byId[fromId].dataset.parent === n.dataset.agentId) return;
                const fresh = ts && now - Number(ts) <= FRESH_WINDOW_MS;
                const e = edgeBetween(rects[fromId], rects[n.dataset.agentId]);
                addEdgePath('ws-edge ws-edge-flow' + (fresh ? ' ws-edge-fresh' : ''),
                    tentaclePath(e.from, e.to));
            });
        });
    }

    function addEdgePath(cls, d) {
        const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
        path.setAttribute('d', d);
        path.setAttribute('class', cls);
        edgesSvg.appendChild(path);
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

    // ── z-order (E) ─────────────────────────────────────────────────────────
    // Любое взаимодействие с нодой поднимает её наверх: «закопанные» окна
    // не прячутся под соседями. Ноды живут внутри .ws-world (transform —
    // stacking context), так что z-index сравнивается только между ними.

    function raise(node) {
        state.topZ += 1;
        node.style.zIndex = String(state.topZ);
    }

    // ── Умный спавн (A) ─────────────────────────────────────────────────────
    // MutationObserver ловит появление нового .ws-node; для ноды без
    // пользовательского оверрайда ищем ближайшее свободное место (спираль
    // от якоря — нода-родитель, иначе центроид нод, иначе центр вьюпорта),
    // сохраняем его в оверрайды, поднимаем z-index и, если нода вне вьюпорта,
    // плавно панорамируем к ней. Пульс-хайлайт — «вот она, новая».

    function detectSpawns() {
        const current = new Set();
        nodes().forEach(n => current.add(n.dataset.agentId));
        const fresh = [];
        current.forEach(id => {
            if (!state.knownIds.has(id)) fresh.push(id);
        });
        state.knownIds = current;
        fresh.forEach(id => {
            const node = nodes().find(n => n.dataset.agentId === id);
            if (node && !state.saved[id]) placeSpawn(node);
        });
    }

    // Спираль Золотого угла от якоря: первое место, не пересекающее ни один
    // чужой прямоугольник (с паддингом). Радиус растёт как √i — спираль
    // покрывает площадь равномерно. Фолбэк — линейный сдвиг вправо.
    function findFreeSpot(cx, cy, w, h, others, pad) {
        const fits = (x, y) => !others.some(r =>
            x - pad < r.x + r.w && x + w + pad > r.x &&
            y - pad < r.y + r.h && y + h + pad > r.y);
        const GOLDEN = Math.PI * (3 - Math.sqrt(5));
        for (let i = 0; i < 900; i++) {
            const radius = i === 0 ? 0 : 26 * Math.sqrt(i);
            const angle = i * GOLDEN;
            const x = cx - w / 2 + Math.cos(angle) * radius;
            const y = cy - h / 2 + Math.sin(angle) * radius;
            if (fits(x, y)) return { x, y };
        }
        for (let i = 1; i <= 40; i++) {
            const x = cx - w / 2 + i * (w + pad * 2);
            if (fits(x, cy - h / 2)) return { x, y: cy - h / 2 };
        }
        return { x: cx - w / 2, y: cy - h / 2 };
    }

    function placeSpawn(node) {
        const w = node.offsetWidth;
        const h = node.offsetHeight;
        const others = [];
        nodes().forEach(n => {
            if (n !== node) others.push(rectOf(n));
        });

        // Якорь: под родителем; иначе центроид нод; иначе центр вьюпорта.
        let cx;
        let cy;
        const parentId = node.dataset.parent;
        const parentEl = parentId
            ? nodes().find(n => n.dataset.agentId === parentId)
            : null;
        if (parentEl) {
            const pr = rectOf(parentEl);
            cx = pr.x + pr.w / 2;
            cy = pr.y + pr.h + 40 + h / 2;
        } else if (others.length > 0) {
            let sx = 0;
            let sy = 0;
            others.forEach(r => {
                sx += r.x + r.w / 2;
                sy += r.y + r.h / 2;
            });
            cx = sx / others.length;
            cy = sy / others.length;
        } else {
            const rect = container.getBoundingClientRect();
            cx = (rect.width / 2 - state.ox) / state.scale;
            cy = (rect.height / 2 - state.oy) / state.scale;
        }

        const spot = findFreeSpot(cx, cy, w, h, others, 32);
        node.style.left = spot.x + 'px';
        node.style.top = spot.y + 'px';
        state.saved[node.dataset.agentId] = {
            ...(state.saved[node.dataset.agentId] || {}),
            x: spot.x,
            y: spot.y,
        };
        saveSaved();
        raise(node);
        panIntoView(node);
        if (!prefersReducedMotion()) {
            node.classList.add('ws-node--spawn');
            setTimeout(() => node.classList.remove('ws-node--spawn'), 1600);
        }
    }

    // Плавная панорама (easeOutCubic, ~280 мс). Ручной пан отменяет её.
    function animatePan(toX, toY) {
        if (state.panAnim) cancelAnimationFrame(state.panAnim);
        const fromX = state.ox;
        const fromY = state.oy;
        const start = performance.now();
        const tick = (now) => {
            const t = Math.min(1, (now - start) / 280);
            const e = 1 - Math.pow(1 - t, 3);
            state.ox = fromX + (toX - fromX) * e;
            state.oy = fromY + (toY - fromY) * e;
            applyTransform();
            state.panAnim = t < 1 ? requestAnimationFrame(tick) : null;
        };
        state.panAnim = requestAnimationFrame(tick);
    }

    function panIntoView(node) {
        if (!container) return;
        const rect = container.getBoundingClientRect();
        const p = pos(node);
        const sx = p.x * state.scale + state.ox;
        const sy = p.y * state.scale + state.oy;
        const sw = node.offsetWidth * state.scale;
        const sh = node.offsetHeight * state.scale;
        const m = 48;
        let dx = 0;
        let dy = 0;
        if (sx < m) dx = m - sx;
        else if (sx + sw > rect.width - m) dx = rect.width - m - (sx + sw);
        if (sy < m) dy = m - sy;
        else if (sy + sh > rect.height - m) dy = rect.height - m - (sy + sh);
        if (dx !== 0 || dy !== 0) animatePan(state.ox + dx, state.oy + dy);
    }

    // ── Тидай по фактическим размерам (C) ───────────────────────────────────
    // Дерево из data-parent. Высота уровня = max offsetHeight нод уровня +
    // зазор; листья получают слоты по своей ширине; родитель центрируется
    // над детьми и клампится в диапазон поддерева — перекрытия между
    // поддеревьями невозможны by construction. В отличие от .NET-раскладки
    // (фиксированные слоты 460×480), знает реальные размеры: свёрнутые,
    // заресайженные и «Закреплённые файлы» (height: auto).

    function computeTidyPositions() {
        const HGAP = 60;
        const VGAP = 60;
        const ns = nodes();
        const byId = new Map(ns.map(n => [n.dataset.agentId, n]));
        const children = new Map();
        const roots = [];
        ns.forEach(n => {
            const pid = n.dataset.parent;
            if (pid && pid !== n.dataset.agentId && byId.has(pid)) {
                if (!children.has(pid)) children.set(pid, []);
                children.get(pid).push(n);
            } else {
                roots.push(n);
            }
        });

        // Глубина + высота уровня по реальным offsetHeight.
        const depth = new Map();
        const levelH = [];
        const setDepth = (n, d) => {
            depth.set(n, d);
            levelH[d] = Math.max(levelH[d] || 0, n.offsetHeight);
            (children.get(n.dataset.agentId) || []).forEach(k => setDepth(k, d + 1));
        };
        roots.forEach(r => setDepth(r, 0));
        const yOf = [];
        let acc = 0;
        for (let d = 0; d < levelH.length; d++) {
            yOf[d] = acc;
            acc += (levelH[d] || 140) + VGAP;
        }

        // X: place(n, left) возвращает правый край поддерева.
        const posMap = new Map();
        const place = (n, left) => {
            const kids = children.get(n.dataset.agentId) || [];
            const ownW = n.offsetWidth;
            if (kids.length === 0) {
                posMap.set(n, { x: left, w: ownW });
                return left + ownW + HGAP;
            }
            let cur = left;
            kids.forEach(k => { cur = place(k, cur); });
            const kidsEnd = cur - HGAP; // правый край последнего ребёнка
            const c0 = posMap.get(kids[0]);
            const c1 = posMap.get(kids[kids.length - 1]);
            const center = (c0.x + c0.w / 2 + c1.x + c1.w / 2) / 2;
            let x = center - ownW / 2;
            // Родитель не выезжает за левую границу поддерева; если он шире
            // детей — выходит вправо, но возврат это учитывает (сосед не
            // наедет).
            x = Math.max(left, Math.min(x, kidsEnd - ownW));
            posMap.set(n, { x, w: ownW });
            return Math.max(kidsEnd, x + ownW) + HGAP;
        };
        let left = 0;
        roots.forEach(r => { left = place(r, left); });

        const out = new Map();
        posMap.forEach((v, n) => {
            out.set(n.dataset.agentId, { x: v.x, y: yOf[depth.get(n)] });
        });
        return out;
    }

    // Плавный переезд нод в новые позиции (класс .ws-node--moving = CSS
    // transition на left/top). prefers-reduced-motion — мгновенно.
    function moveNodes(positions, onDone) {
        const els = new Map(nodes().map(n => [n.dataset.agentId, n]));
        const animate = !prefersReducedMotion();
        if (animate) els.forEach(n => n.classList.add('ws-node--moving'));
        positions.forEach((p, id) => {
            const node = els.get(id);
            if (!node) return;
            node.style.left = p.x + 'px';
            node.style.top = p.y + 'px';
            // Оверрайды мержим: перестройка не стирает размеры пользователя.
            state.saved[id] = { ...(state.saved[id] || {}), x: p.x, y: p.y };
        });
        saveSaved();
        drawEdges();
        if (animate) {
            setTimeout(() => {
                els.forEach(n => n.classList.remove('ws-node--moving'));
                if (onDone) onDone();
            }, 340);
        } else if (onDone) {
            onDone();
        }
    }

    // ── Тост (undo и подсказки) ─────────────────────────────────────────────
    // Живёт внутри .ws-canvas (position: relative), поверх .ws-world —
    // transform канвы создаёт stacking context, z-index нод до тоста не
    // достаёт. Автоскрытие через 8 с.

    let toastEl = null;
    let toastTimer = null;

    function hideToast() {
        if (toastTimer) {
            clearTimeout(toastTimer);
            toastTimer = null;
        }
        if (toastEl) {
            toastEl.remove();
            toastEl = null;
        }
    }

    function showToast(text, actionLabel, action) {
        if (!container) return;
        hideToast();
        toastEl = document.createElement('div');
        toastEl.className = 'ws-toast';
        const span = document.createElement('span');
        span.textContent = text;
        toastEl.appendChild(span);
        if (actionLabel && action) {
            const btn = document.createElement('button');
            btn.className = 'btn btn-xs';
            btn.textContent = actionLabel;
            btn.addEventListener('click', () => {
                hideToast();
                action();
            });
            toastEl.appendChild(btn);
        }
        container.appendChild(toastEl);
        toastTimer = setTimeout(hideToast, 8000);
    }

    // Откат раскладки к снапшоту PREV_KEY (тост «Отменить» после resetLayout
    // и публичный workspace.restoreLayout). Снапшот хранит оверрайды ДО
    // перестройки: ноды из снапшота возвращаются на сохранённые позиции, а
    // ноды вне его (до перестройки стояли в auto-layout, либо заспавнились
    // после) — на позиции auto-layout: откат полный, а не частичный.
    // Пустой снапшот ({}) — оверрайдов до перестройки не было — валидный
    // случай: все ноды уходят в auto-layout. «Нечего откатывать» — только
    // если снапшота нет вовсе (localStorage не сохранил/подменён).
    function restoreLayoutSnapshot() {
        let snap = null;
        try {
            snap = JSON.parse(localStorage.getItem(PREV_KEY) || 'null');
        } catch {
            snap = null;
        }
        if (!snap || typeof snap !== 'object' || Array.isArray(snap)) {
            showToast('Предыдущей раскладки нет — откатывать нечего');
            return;
        }
        state.saved = snap;
        const els = nodes();
        const animate = !prefersReducedMotion();
        if (animate) els.forEach(n => n.classList.add('ws-node--moving'));
        // Ноды вне снапшота — в auto-layout (.NET data-auto-x/y): без этого
        // откат возвращал бы только ноды с оверрайдами, остальные оставались
        // бы в позициях перестройки.
        els.forEach(node => {
            if (snap[node.dataset.agentId]) return;
            const a = autoPos(node);
            node.style.left = a.x + 'px';
            node.style.top = a.y + 'px';
        });
        applySaved();
        saveSaved();
        drawEdges();
        if (animate) {
            setTimeout(() => {
                els.forEach(n => n.classList.remove('ws-node--moving'));
                fitView();
            }, 340);
        } else {
            fitView();
        }
        showToast('Раскладка восстановлена');
    }

    // Вписать все ноды во вьюпорт (публичный workspace.fit; используется и
    // внутри — после тидея/отката, чтобы всё было видно).
    function fitView() {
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
    }

    function bind() {
        // Зум колесом к курсору.
        container.addEventListener('wheel', (e) => {
            // Колесо над телом ноды (или над замком скролла на нём) скроллит
            // чат, а не зумит канву.
            if (e.target.closest('.ws-node-body, .ws-node-log')) return;
            // Зум отменяет авто-пан спавна (animatePan) — анимация не спорит.
            if (state.panAnim) {
                cancelAnimationFrame(state.panAnim);
                state.panAnim = null;
            }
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
            // z-order (E): любое взаимодействие с нодой (включая кнопки внутри)
            // поднимает её наверх — до раннего выхода ниже.
            const nodeEl = e.target.closest('.ws-node');
            if (nodeEl) raise(nodeEl);

            // Кнопки/ссылки внутри нод (свернуть, полный чат) не трогаем:
            // setPointerCapture + preventDefault выше съедают их клик,
            // и Blazor-обработчик (@onclick) никогда не срабатывает.
            if (e.target.closest('button, a, input, select, textarea')) return;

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
                    // Минимумы считаем один раз на жест: getComputedStyle на
                    // каждый pointermove — лишний перерасчёт стиля на кадр.
                    min: nodeMinSize(node),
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
                // Ручная панорама отменяет авто-пан спавна (animatePan).
                if (state.panAnim) {
                    cancelAnimationFrame(state.panAnim);
                    state.panAnim = null;
                }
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
                const w = Math.max(r.min.w, r.startW + (e.clientX - r.startX) / state.scale);
                const h = Math.max(r.min.h, r.startH + (e.clientY - r.startY) / state.scale);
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

        // TEAM_SETUP волна 2: drag-and-drop из палитры. dragover с
        // preventDefault делает канву валидной зоной сброса (иначе drop не
        // сработает); сам drop обрабатывает Blazor (@ondrop на .ws-canvas).
        container.addEventListener('dragover', (e) => {
            e.preventDefault();
            if (e.dataTransfer) e.dataTransfer.dropEffect = 'copy';
        });
    }

    function observe() {
        // После перерисовки .NET: вернуть оверрайды, разложить свежий спавн
        // (умное место + z-order + панорама) и перерисовать рёбра.
        const observer = new MutationObserver(() => {
            requestAnimationFrame(() => {
                applySaved();
                detectSpawns();
                drawEdges();
            });
        });
        observer.observe(world, { childList: true });
    }

    // Состояние замка скролла (🔒/🔓). Тот же ключ localStorage, что у страницы
    // чата агента (AgentChat.razor: shoggoth.chat.lock.<agentId>) — замок общий
    // для ноды канвы и полного чата. Нет записи — закрыт (дефолт); localStorage
    // недоступен — тоже закрыт (дефолт, косметика не ломает залипание).
    function isChatLocked(agentId) {
        if (!agentId) return true;
        try {
            return localStorage.getItem('shoggoth.chat.lock.' + agentId) !== '0';
        } catch {
            return true;
        }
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
        // Чтение сохранённого стиля прямо из localStorage — для страницы
        // настроек: state.edgeStyle наполняется лишь после workspace.init
        // (на канве), а здесь его ещё не было.
        getEdgeStyleSaved() {
            try {
                return localStorage.getItem(EDGE_STYLE_KEY);
            } catch {
                return null;
            }
        },
        // «Навести порядок»: тидай по фактическим размерам нод (computeTidyPositions),
        // плавный переезд, авто-вписка, тост «Отменить» — прошлая раскладка
        // снапшотится в PREV_KEY и не теряется.
        resetLayout() {
            if (!container) return;
            try {
                localStorage.setItem(PREV_KEY, JSON.stringify(state.saved));
            } catch {
                // localStorage недоступен — откат не сохраним, не критично.
            }
            moveNodes(computeTidyPositions(), fitView);
            showToast('Раскладка перестроена по фактическим размерам нод',
                'Отменить', restoreLayoutSnapshot);
        },
        // Откат раскладки к снапшоту (тост «Отменить» после resetLayout).
        restoreLayout() {
            restoreLayoutSnapshot();
        },
        // Залипание скролла нод к концу: force — принудительно (первая
        // отрисовка/отправка), иначе — только если пользователь у конца.
        // Замок (🔒/🔓, ключ shoggoth.chat.lock.<agentId> — общий со страницей
        // чата агента): открыт — ноду на новые сообщения не тянем. force
        // замок игнорирует — та же семантика, что на странице чата: отправка
        // всегда открывает конец чата.
        pinBodies(force) {
            if (!world) return;
            world.querySelectorAll('.ws-node-body').forEach(el => {
                const node = el.closest('.ws-node');
                if (!force && !isChatLocked(node ? node.dataset.agentId : null)) return;
                if (force || el.scrollHeight - el.scrollTop - el.clientHeight < 40) {
                    el.scrollTop = el.scrollHeight;
                }
            });
        },
        fit() {
            fitView();
        },
        // TEAM_SETUP волна 2: id ноды под точкой вьюпорта (clientX/clientY)
        // или null. Нужно drop-обработчику, чтобы понять — бросили на ноду
        // (ребёнок) или в пустое место (корень). Учитывает pan/zoom (визуально).
        nodeAtPoint(clientX, clientY) {
            const el = document.elementFromPoint(clientX, clientY);
            const node = el && el.closest ? el.closest('.ws-node') : null;
            return node && node.dataset.agentId ? node.dataset.agentId : null;
        },
    };
})();