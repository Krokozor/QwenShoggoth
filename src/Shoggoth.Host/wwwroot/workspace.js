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
    const EDGE_STYLES = {
        line: {
            cls: 'ws-edge ws-edge--line',
            path: (x1, y1, x2, y2) => `M ${x1} ${y1} L ${x2} ${y2}`,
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
    };

    // Щупальце: кубическая Безье — управляющие точки «тянутся» вертикально,
    // кривая органичная. k клампим: короткие рёбра не скручиваются, длинные
    // не превращаются в петлю.
    function tentaclePath(x1, y1, x2, y2) {
        const k = Math.min(120, Math.max(30, (y2 - y1) * 0.5));
        return `M ${x1} ${y1} C ${x1} ${y1 + k}, ${x2} ${y2 - k}, ${x2} ${y2}`;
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
    };

    function init(canvasId) {
        container = document.getElementById(canvasId);
        if (!container) return;
        world = container.querySelector('.ws-world');
        edgesSvg = container.querySelector('.ws-edges');
        loadSaved();
        loadEdgeStyle();
        applySaved();
        drawEdges();
        applyTransform();
        bind();
        observe();

        // Периодическая перерисовка рёбер: «свежесть» потоков затухает по
        // времени, а data-атрибуты обновляются только при перерисовке .NET.
        // 3 c — пульс гаснет сам, без опроса сервера.
        setInterval(() => {
            if (container && container.isConnected) drawEdges();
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
        while (edgesSvg.firstChild) edgesSvg.removeChild(edgesSvg.firstChild);
        const style = EDGE_STYLES[state.edgeStyle] || EDGE_STYLES.line;
        const byId = {};
        nodes().forEach(n => { byId[n.dataset.agentId] = n; });
        const now = Date.now();
        nodes().forEach(n => {
            const parentId = n.dataset.parent;
            if (!parentId || !byId[parentId]) return;
            const parent = byId[parentId];
            // Иерархия спавна: низ родителя → верх ребёнка («толстые ленивые
            // щупальца», пресет задаёт форму пути).
            addEdge(style,
                pos(parent).x + parent.offsetWidth / 2,
                pos(parent).y + parent.offsetHeight,
                pos(n).x + n.offsetWidth / 2,
                pos(n).y);
            // Рёбра-потоки (CHAT_STYLE_EDGES волна 4): data-flow-in=
            // "fromId:epochMs,..." — кто писал в эту ноду. Свежесть считает
            // JS (now - ts): атрибут не протухает между перерисовками .NET.
            (n.dataset.flowIn || '').split(',').forEach(entry => {
                const [fromId, ts] = entry.split(':');
                if (!fromId || fromId === n.dataset.agentId) return;
                const from = byId[fromId];
                if (!from) return;
                const fresh = ts && now - Number(ts) <= FRESH_WINDOW_MS;
                addEdge(style,
                    pos(from).x + from.offsetWidth / 2,
                    pos(from).y + from.offsetHeight / 2,
                    pos(n).x + n.offsetWidth / 2,
                    pos(n).y + n.offsetHeight / 2,
                    'ws-edge ws-edge-flow' + (fresh ? ' ws-edge-fresh' : ''));
            });
        });
    }

    function addEdge(style, x1, y1, x2, y2, cls) {
        const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
        path.setAttribute('d', style.path(x1, y1, x2, y2));
        path.setAttribute('class', cls || style.cls);
        edgesSvg.appendChild(path);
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