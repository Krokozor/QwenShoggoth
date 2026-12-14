// WORKSPACE_RAIL волна 2: реордер виджетов (grip в хедере) + ресайз ширины
// (ручка на левой кромке релса). Делегирование на document — элементы релса
// пересоздаёт Blazor, слушатели на них вешать нельзя.
//
// .NET → JS: rail.init(dotNetRef).
// JS → .NET: OnRailReorder(string[] order), OnRailResize(int width).
//
// Реальные виджеты не двигаем: при драге рисуем ghost (клон) и placeholder,
// итоговый порядок отправляем в .NET — он перерисует список по @key. Так DOM
// Blazor остаётся под контролем компонента (тот же принцип, что у workspace.js:
// JS правит live-стилями, .NET владеет состоянием).
(function () {
    let dotNet = null;
    let drag = null;

    const DEFAULT_WIDTH = 264;
    const DRAG_THRESHOLD = 4; // px до старта реордера (иначе — просто клик)
    const RESIZE_MOVE_THRESHOLD = 3; // px дрожания курсора — ещё не драг

    // Два последних ресайз-жеста за ручку: двигался ли указатель. Быстрые
    // драг+клик (или два драга) рождают dblclick — браузер шлёт click даже
    // после драга с pointer capture, — и ширина сбрасывалась бы к дефолту
    // поверх только что выставленной. Сброс разрешаем, только если оба
    // спаренных жеста были кликами (без движения).
    let resizeMovedPrev = false;
    let resizeMovedLast = false;

    // Кламп как в CSS (min max(220px, 18vw), max 40vw) — чтобы в state не
    // уезжало значение, которое CSS тут же режет.
    function clampWidth(px) {
        const min = Math.max(220, Math.round(window.innerWidth * 0.18));
        const max = Math.round(window.innerWidth * 0.40);
        return Math.max(min, Math.min(max, Math.round(px)));
    }

    function railEl() {
        return document.querySelector('.ws-rail');
    }

    function init(dotNetRef) {
        dotNet = dotNetRef;
    }

    // Вызов .NET с защитой от «мёртвой» ссылки: компонент релса мог удалиться
    // (навигация, обрыв circuit) — invokeMethodAsync отклонит промис. Косметика
    // релса хост не роняет и консоль мусором не засоряет.
    function send(method, arg) {
        if (!dotNet) {
            return;
        }
        try {
            dotNet.invokeMethodAsync(method, arg).catch(() => { /* ссылка мертва */ });
        } catch {
            // ссылка уже отсоединена — игнор
        }
    }

    function onPointerDown(e) {
        if (e.button !== 0 || drag) {
            return;
        }

        // Ресайз: ручка на левой кромке релса.
        const handle = e.target.closest('.ws-rail-resize');
        if (handle) {
            const rail = railEl();
            if (!rail) {
                return;
            }
            e.preventDefault();
            const rect = rail.getBoundingClientRect();
            drag = {
                type: 'resize',
                target: handle,
                right: rect.right,
                startWidth: rect.width,
                width: rect.width,
                startX: e.clientX,
                moved: false,
            };
            capture(handle, e);
            document.body.classList.add('rail-resizing');
            return;
        }

        // Реордер: только за grip, не за весь хедер (иначе конфликт с клик-туглом).
        const grip = e.target.closest('.rail-grip');
        if (!grip) {
            return;
        }
        const widget = grip.closest('.rail-widget');
        const scroll = widget && widget.parentElement;
        if (!widget || !scroll) {
            return;
        }
        e.preventDefault();
        drag = {
            type: 'reorder',
            target: scroll,
            widget,
            id: widget.dataset.railId,
            startY: e.clientY,
            offsetY: 0,
            ghost: null,
            placeholder: null,
            started: false,
        };
        capture(scroll, e);
    }

    // setPointerCapture может кинуть (нет активного указателя, элемент вне
    // дерева) — драг и так едет на document-слушателях, гард не критичен.
    function capture(el, e) {
        try {
            el.setPointerCapture(e.pointerId);
        } catch {
            // игнор — см. комментарий
        }
    }

    function startReorderVisuals(e) {
        const d = drag;
        const rect = d.widget.getBoundingClientRect();
        d.offsetY = d.startY - rect.top;

        const ghost = d.widget.cloneNode(true);
        ghost.classList.add('rail-ghost');
        ghost.style.width = rect.width + 'px';
        ghost.style.left = rect.left + 'px';
        ghost.style.top = rect.top + 'px';
        document.body.appendChild(ghost);

        const placeholder = document.createElement('div');
        placeholder.className = 'rail-placeholder';
        placeholder.style.height = rect.height + 'px';
        d.target.insertBefore(placeholder, d.widget);
        d.widget.style.display = 'none';

        d.ghost = ghost;
        d.placeholder = placeholder;
        d.started = true;
        document.body.classList.add('rail-reordering');
        void e;
    }

    function onPointerMove(e) {
        if (!drag) {
            return;
        }

        if (drag.type === 'resize') {
            // Сдвиг дальше дрожания курсора — это драг (для подавления
            // dblclick-сброса ширины).
            if (Math.abs(e.clientX - drag.startX) >= RESIZE_MOVE_THRESHOLD) {
                drag.moved = true;
            }
            drag.width = clampWidth(drag.right - e.clientX);
            const rail = railEl();
            if (rail) {
                rail.style.setProperty('--rail-width', drag.width + 'px');
            }
            return;
        }

        // Реордер: порог, потом ghost следует за курсором + placeholder между виджетами.
        if (!drag.started) {
            if (Math.abs(e.clientY - drag.startY) < DRAG_THRESHOLD) {
                return;
            }
            startReorderVisuals(e);
        }

        drag.ghost.style.top = (e.clientY - drag.offsetY) + 'px';

        const widgets = Array.from(drag.target.querySelectorAll('.rail-widget'))
            .filter(w => w !== drag.widget);
        let placed = false;
        for (const w of widgets) {
            const r = w.getBoundingClientRect();
            if (e.clientY < r.top + r.height / 2) {
                drag.target.insertBefore(drag.placeholder, w);
                placed = true;
                break;
            }
        }
        if (!placed) {
            drag.target.appendChild(drag.placeholder);
        }
    }

    function onPointerUp() {
        if (!drag) {
            return;
        }
        const d = drag;
        drag = null;
        document.body.classList.remove('rail-resizing', 'rail-reordering');

        if (d.type === 'resize') {
            // Копим историю движения за два последних жеста — для dblclick-гарда.
            resizeMovedPrev = resizeMovedLast;
            resizeMovedLast = d.moved;
            if (d.width !== d.startWidth) {
                send('OnRailResize', d.width);
            }
            return;
        }

        // Клик без драга — ничего не делаем.
        if (!d.started) {
            return;
        }

        // Новый порядок: виджеты в DOM-порядке, тащимый — на месте placeholder'а.
        const order = [];
        for (const child of d.target.children) {
            if (child === d.placeholder) {
                order.push(d.id);
            } else if (child.classList && child.classList.contains('rail-widget') && child !== d.widget) {
                order.push(child.dataset.railId);
            }
        }

        d.ghost.remove();
        d.placeholder.remove();
        d.widget.style.display = '';

        if (order.length > 0) {
            send('OnRailReorder', order);
        }
    }

    // Отмена указателя (браузер забрал жест — на десктопе редкость): драг не
    // состоялся, поэтому НЕ коммитим — реордер отменяется (виджет на место,
    // порядок не отправляется), ресайз возвращается к исходной ширине
    // (state не тронут: OnRailResize не вызывался).
    function onPointerCancel() {
        if (!drag) {
            return;
        }
        const d = drag;
        drag = null;
        document.body.classList.remove('rail-resizing', 'rail-reordering');

        if (d.type === 'resize') {
            const rail = railEl();
            if (rail) {
                rail.style.setProperty('--rail-width', d.startWidth + 'px');
            }
            // Отменённый указателем жест — точно «движение»: история флагов
            // dblclick-гарда обновляется на каждом пути завершения драга.
            resizeMovedPrev = resizeMovedLast;
            resizeMovedLast = true;
            return;
        }

        if (d.started) {
            d.ghost.remove();
            d.placeholder.remove();
            d.widget.style.display = '';
        }
    }

    // Двойной клик по ручке — сброс ширины к дефолту (клампнем: на узком
    // окне дефолт мог бы превысить 40vw — state и display разошлись бы).
    function onDblClick(e) {
        if (!e.target.closest('.ws-rail-resize')) {
            return;
        }
        // Если любой из двух спаренных жестов был драгом — это хвост
        // ресайза, а не двойной клик: ширину не трогаем.
        if (resizeMovedLast || resizeMovedPrev) {
            return;
        }
        e.preventDefault();
        const width = clampWidth(DEFAULT_WIDTH);
        const rail = railEl();
        if (rail) {
            rail.style.setProperty('--rail-width', width + 'px');
        }
        send('OnRailResize', width);
    }

    // Клавиатурная подстройка ширины (волна 3): ручка — role=separator,
    // стрелки ←/↑ шире, →/↓ уже, Home — сброс к дефолту.
    function onResizeKeydown(e) {
        const handle = e.target && e.target.closest ? e.target.closest('.ws-rail-resize') : null;
        if (!handle) {
            return;
        }
        const rail = railEl();
        if (!rail) {
            return;
        }

        const step = 8;
        let width = Math.round(rail.getBoundingClientRect().width);
        switch (e.key) {
            case 'ArrowLeft':
            case 'ArrowUp':
                width += step;
                break;
            case 'ArrowRight':
            case 'ArrowDown':
                width -= step;
                break;
            case 'Home':
                width = DEFAULT_WIDTH;
                break;
            default:
                return;
        }

        e.preventDefault();
        width = clampWidth(width);
        rail.style.setProperty('--rail-width', width + 'px');
        send('OnRailResize', width);
    }

    document.addEventListener('pointerdown', onPointerDown);
    document.addEventListener('pointermove', onPointerMove);
    document.addEventListener('pointerup', onPointerUp);
    document.addEventListener('pointercancel', onPointerCancel);
    document.addEventListener('dblclick', onDblClick);
    document.addEventListener('keydown', onResizeKeydown);

    window.rail = { init };
})();
