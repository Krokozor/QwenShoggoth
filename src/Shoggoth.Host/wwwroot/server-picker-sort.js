// SERVER_PREFERENCE: реордер «белого списка» в ServerPicker (Mode=Ordered).
// Образец — rail.js (тот же принцип: JS двигает ghost/placeholder, итоговый
// порядок отправляет в .NET, который перерисовывает список по @key; DOM
// остаётся под контролем Blazor).
//
// Отличие от rail.js: на странице может быть НЕСКОЛЬКО списков (по одному на
// тип фоновой джобы), поэтому не один dotNetRef, а реестр: каждый список
// .server-picker несёт data-picker-id и регистрируется через
// register(id, dotNetRef). При драге JS находит список строки и зовёт его.
//
// .NET → JS: serverPickerSort.register(id, dotNetRef) / unregister(id).
// JS → .NET: OnReorder(string[] ids) — новый порядок строк списка.
(function () {
    const refs = new Map();
    let drag = null;
    const DRAG_THRESHOLD = 4; // px до старта реордера (иначе — просто клик)

    // После состоявшегося драга браузер досылает click (mousedown был на grip,
    // mouseup — на строке): Blazor принял бы его за «убрать строку из списка»
    // (у строки висит @onclick RemoveAsync). Гасим первый click после драга —
    // это артефакт жеста, а не намерение юзера. Флаг сбрасывается и на
    // следующем pointerdown (если click так и не пришёл — жест оборвали).
    let suppressClick = false;

    function register(id, dotNetRef) {
        refs.set(id, dotNetRef);
    }

    function unregister(id) {
        refs.delete(id);
    }

    // Вызов .NET с защитой от «мёртвой» ссылки (компонент удалён / circuit
    // оборван) — как в rail.js: косметика реордера хост не роняет.
    function send(id, method, arg) {
        const dotNet = refs.get(id);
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
        // Реордер — только за grip, не за всю строку (иначе конфликт с чекбоксом
        // и кнопками «убрать/добавить»).
        const grip = e.target.closest('.server-picker-grip');
        if (!grip) {
            return;
        }
        const row = grip.closest('.server-picker-row');
        const list = row && row.parentElement;
        const picker = row && row.closest('.server-picker');
        const pickerId = picker && picker.dataset.pickerId;
        if (!row || !list || !pickerId) {
            return;
        }
        e.preventDefault();
        drag = {
            row,
            list,
            pickerId,
            itemId: row.dataset.serverId,
            startY: e.clientY,
            offsetY: 0,
            ghost: null,
            placeholder: null,
            started: false,
        };
        try {
            list.setPointerCapture(e.pointerId);
        } catch {
            // гард не критичен — драг едет на document-слушателях
        }
    }

    function startVisuals() {
        const d = drag;
        const rect = d.row.getBoundingClientRect();
        d.offsetY = d.startY - rect.top;

        const ghost = d.row.cloneNode(true);
        ghost.classList.add('server-picker-ghost');
        ghost.style.width = rect.width + 'px';
        ghost.style.left = rect.left + 'px';
        ghost.style.top = rect.top + 'px';
        document.body.appendChild(ghost);

        const placeholder = document.createElement('div');
        placeholder.className = 'server-picker-placeholder';
        placeholder.style.height = rect.height + 'px';
        d.list.insertBefore(placeholder, d.row);
        d.row.style.display = 'none';

        d.ghost = ghost;
        d.placeholder = placeholder;
        d.started = true;
        document.body.classList.add('server-picker-reordering');
    }

    function onPointerMove(e) {
        if (!drag) {
            return;
        }
        const d = drag;
        if (!d.started) {
            if (Math.abs(e.clientY - d.startY) < DRAG_THRESHOLD) {
                return;
            }
            startVisuals();
        }
        d.ghost.style.top = (e.clientY - d.offsetY) + 'px';

        const rows = Array.from(d.list.querySelectorAll('.server-picker-row'))
            .filter(r => r !== d.row);
        let placed = false;
        for (const r of rows) {
            const rect = r.getBoundingClientRect();
            if (e.clientY < rect.top + rect.height / 2) {
                d.list.insertBefore(d.placeholder, r);
                placed = true;
                break;
            }
        }
        if (!placed) {
            d.list.appendChild(d.placeholder);
        }
    }

    function onPointerUp() {
        if (!drag) {
            return;
        }
        const d = drag;
        drag = null;
        document.body.classList.remove('server-picker-reordering');

        // Клик без драга — ничего не коммитим.
        if (!d.started) {
            return;
        }

        // Новый порядок: строки в DOM-порядке, тащимая — на месте placeholder'а.
        const order = [];
        for (const child of d.list.children) {
            if (child === d.placeholder) {
                order.push(d.itemId);
            } else if (child.classList && child.classList.contains('server-picker-row') && child !== d.row) {
                order.push(child.dataset.serverId);
            }
        }

        d.ghost.remove();
        d.placeholder.remove();
        d.row.style.display = '';

        // Драг состоялся — гасим дославшийся click (см. suppressClick выше).
        suppressClick = true;

        if (order.length > 0) {
            send(d.pickerId, 'OnReorder', order);
        }
    }

    // Отмена указателя (браузер забрал жест): драг не состоялся — не коммитим,
    // строка возвращается на место, порядок не отправляется.
    function onPointerCancel() {
        if (!drag) {
            return;
        }
        const d = drag;
        drag = null;
        document.body.classList.remove('server-picker-reordering');
        if (d.started) {
            d.ghost.remove();
            d.placeholder.remove();
            d.row.style.display = '';
        }
    }

    // Новый жест сбрасывает флаг подавления: если предыдущий драг оборвали
    // (click не досылался), легитимный клик следующего жеста не проглотится.
    function onAnyPointerDown() {
        suppressClick = false;
    }

    // Capture-фаза на document: срабатывает раньше делегированного слушателя
    // Blazor (он вешается на document лениво, после нашего скрипта).
    function onClickCapture(e) {
        if (!suppressClick) {
            return;
        }
        suppressClick = false;
        e.stopPropagation();
        e.preventDefault();
    }

    document.addEventListener('pointerdown', onPointerDown);
    document.addEventListener('pointermove', onPointerMove);
    document.addEventListener('pointerup', onPointerUp);
    document.addEventListener('pointercancel', onPointerCancel);
    document.addEventListener('pointerdown', onAnyPointerDown, true);
    document.addEventListener('click', onClickCapture, true);

    window.serverPickerSort = { register, unregister };
})();