// Рабочее пространство V2 (WORKSPACE_V2.md): холст с нодами-чатами.
// Позиции нод: .NET рендерит auto-layout в data-auto-x/y + style.left/top;
// JS применяет сохранённые оверрайды (localStorage), тащит ноды, рисует рёбра,
// панорамирует и зумит. .NET-перерисовки переживают через MutationObserver.
(function () {
    'use strict';

    const STORAGE_KEY = 'shoggoth.workspace-layout-v1';

    let container = null; // .ws-canvas (viewport)
    let world = null;     // .ws-world (трансформируемый слой)
    let edgesSvg = null;  // svg для рёбер

    const state = {
        scale: 1,
        ox: 0,
        oy: 0,
        saved: {},    // id -> {x, y, w, h} оверрайды из localStorage
        dragging: null,
        resizing: null,
        panning: null,
    };

    function init(canvasId) {
        container = document.getElementById(canvasId);
        if (!container) return;
        world = container.querySelector('.ws-world');
        edgesSvg = container.querySelector('.ws-edges');
        loadSaved();
        applySaved();
        drawEdges();
        applyTransform();
        bind();
        observe();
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
        const byId = {};
        nodes().forEach(n => { byId[n.dataset.agentId] = n; });
        nodes().forEach(n => {
            const parentId = n.dataset.parent;
            if (!parentId || !byId[parentId]) return;
            const parent = byId[parentId];
            const x1 = pos(parent).x + parent.offsetWidth / 2;
            const y1 = pos(parent).y + parent.offsetHeight;
            const x2 = pos(n).x + n.offsetWidth / 2;
            const y2 = pos(n).y;
            const line = document.createElementNS('http://www.w3.org/2000/svg', 'line');
            line.setAttribute('x1', x1);
            line.setAttribute('y1', y1);
            line.setAttribute('x2', x2);
            line.setAttribute('y2', y2);
            line.setAttribute('class', 'ws-edge');
            edgesSvg.appendChild(line);
        });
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