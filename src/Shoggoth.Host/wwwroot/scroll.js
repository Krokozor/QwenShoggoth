// ── Умное «залипание» к концу чата (паттерн QP ChatView.xaml.cs:19-158) ─────
//
// Флаг «внизу» (stick) обновляется ТОЛЬКО реальным скроллом пользователя.
// Программные скроллы помечаются заранее (lastOffset выставляется в целевую
// позицию) и их scroll-события распознаются как «наши» — stick не перезаписывается.
// Рост контента (Blazor-патч DOM) ловится MutationObserver'ом: прилипли — тянем
// за собой стрим; уехал читать историю — не трогаем.
//
// history QP-багов, который здесь учтён:
// 1) рост контента имеет приоритет над скроллом пользователя → скролл вверх
//    проглатывался и тянул обратно (проверяем пользовательский скролл ПЕРВЫМ);
// 2) наш же программный скролл перезаписывал флаг «внизу=true» (пометка позиции).

const STICK_TOLERANCE = 8;
const stickStates = new Map(); // id -> { el, stick, lastOffset, observer, resizeObserver }

function stateFor(el, id) {
    let st = stickStates.get(id);
    if (st && st.el === el) return st;

    // Элемент подменён (навигация: страница чата уничтожена и создана заново —
    // id тот же, DOM-узел новый). Старые наблюдатели висят на мёртвом узле —
    // отцепляем и создаём состояние для нового элемента.
    if (st) {
        st.observer?.disconnect();
        st.resizeObserver?.disconnect();
    }

    st = { el, stick: true, lastOffset: el.scrollTop, observer: null, resizeObserver: null };
    stickStates.set(id, st);

    el.addEventListener('scroll', () => onScroll(el, st));

    // Рост контента ( Blazor патчит DOM: новые сообщения, тики стрима ).
    st.observer = new MutationObserver(() => maybeStick(el, st));
    st.observer.observe(el, { childList: true, subtree: true, characterData: true });

    // Resize окна: viewport чата меняет высоту — прилипшие держим у конца.
    st.resizeObserver = new ResizeObserver(() => maybeStick(el, st));
    st.resizeObserver.observe(el);

    return st;
}

function scrollToEnd(el, st) {
    st.lastOffset = Math.max(0, el.scrollHeight - el.clientHeight);
    el.scrollTop = st.lastOffset;
}

function onScroll(el, st) {
    const offset = el.scrollTop;
    const moved = Math.abs(offset - st.lastOffset) > 0.001;
    st.lastOffset = offset;

    // Позиция сместилась — это скролл ПОЛЬЗОВАТЕЛЯ (колесо/бар/клавиши):
    // он проверяется ПЕРВЫМ. Прилипли только если пользователь в самом конце;
    // сам долистал до конца — залипание вернулось.
    if (moved) {
        st.stick = offset + el.clientHeight >= el.scrollHeight - STICK_TOLERANCE;
        return;
    }

    // Позиция не менялась (наш программный скролл или рост контента/resize):
    // если прилипли — остаёмся у конца.
    if (st.stick) {
        maybeStick(el, st);
    }
}

function maybeStick(el, st) {
    if (!st.stick) return;
    if (el.scrollHeight - el.clientHeight > el.scrollTop + STICK_TOLERANCE) {
        scrollToEnd(el, st);
    }
}

/// force=true — открыть с конца независимо от позиции (отправка, первая загрузка,
/// пересборка истории). force=false — только если прилипли.
window.scrollToBottom = function (id, force) {
    const el = document.getElementById(id);
    if (!el) return;
    const st = stateFor(el, id);
    if (force) st.stick = true;
    if (!st.stick) return;
    scrollToEnd(el, st);
};

// Сброс состояния залипания (страница закрывается/агент сменился при том же id).
window.resetStickScroll = function (id) {
    const st = stickStates.get(id);
    if (!st) return;
    st.observer?.disconnect();
    st.resizeObserver?.disconnect();
    stickStates.delete(id);
};

// ── localStorage-хелперы ─────────────────────────────────────────────────────

window.getStoredSet = function (key) {
    try {
        return JSON.parse(localStorage.getItem(key) || '[]');
    } catch {
        return [];
    }
};

window.setStoredSet = function (key, value) {
    localStorage.setItem(key, JSON.stringify(value));
};

window.setItem = function (key, value) {
    try {
        localStorage.setItem(key, value);
    } catch {
        // localStorage недоступен (приватный режим/квота) — драфт не критичен
    }
};

window.getItem = function (key) {
    try {
        return localStorage.getItem(key);
    } catch {
        return null;
    }
};

window.removeItem = function (key) {
    try {
        localStorage.removeItem(key);
    } catch {
        // см. выше
    }
};

// ── Буфер обмена и файлы ─────────────────────────────────────────────────────

window.copyToClipboard = function (text) {
    if (navigator.clipboard && window.isSecureContext) {
        return navigator.clipboard.writeText(text);
    }
    // Запасной путь для http:// на хостовой машине.
    const ta = document.createElement('textarea');
    ta.value = text;
    ta.style.position = 'fixed';
    ta.style.opacity = '0';
    document.body.appendChild(ta);
    ta.select();
    document.execCommand('copy');
    document.body.removeChild(ta);
    return Promise.resolve();
};

// ── Cross-link'и карточек тулз (TOOL_VISIBILITY волна 1) ──────────────────────

// Скролл к сообщению + короткая подсветка («↑ вызов» / «↓ результат»).
// Повторный клик перезапускает анимацию (remove + reflow + add).
window.flashMessage = function (id) {
    const el = document.getElementById(id);
    if (!el) return;
    el.scrollIntoView({ behavior: 'smooth', block: 'center' });
    el.classList.remove('flash');
    void el.offsetWidth;
    el.classList.add('flash');
    setTimeout(() => el.classList.remove('flash'), 1000);
};

// Принудительное состояние <details> для кнопки «развернуть/свернуть»:
// нативный toggle summary не связать с Blazor-состоянием без рассинхрона.
window.setDetailsOpen = function (el, open) {
    if (el) el.open = open;
};

// Скачать текст как файл (экспорт чата — обход «буфер режет длинное»).
window.downloadFile = function (filename, content) {
    const blob = new Blob([content], { type: 'text/markdown;charset=utf-8' });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = filename;
    document.body.appendChild(a);
    a.click();
    document.body.removeChild(a);
    URL.revokeObjectURL(url);
};

// ── Автовысота поля ввода сообщения ──────────────────────────────────────────
// textarea растит высоту по контенту (перенос строк вместо горизонтального
// скролла). Поле стоит внизу ноды/чата — когда растёт, «съедает» область
// сообщений (flex:1), т.е. визуально увеличивается ВВЕРХ. Делегирование события:
// не нужен @ref на каждую ноду. Потолок высоты — в CSS (max-height + скролл).

function autoGrow(el) {
    // Сброс в auto — иначе scrollHeight меряется от текущей (большой) высоты.
    el.style.height = 'auto';
    el.style.height = el.scrollHeight + 'px';
}

document.addEventListener('input', (e) => {
    const el = e.target;
    if (el instanceof HTMLTextAreaElement && el.hasAttribute('data-autogrow')) {
        autoGrow(el);
    }
});

// Enter в композере = отправка (@onkeydown на стороне Blazor), а не перенос
// строки. Иначе дефолт-действие вставляет «\n», генерирует oninput, и он перезаписывает
// уже очищенный драфт текстом «отправленное\n» — поле остаётся «неочищенным».
// В Blazor Server preventDefault из C#-обработчика приходит слишком поздно (дефолт
// выполняется до ответа сервера), поэтому гасим его здесь, на клиенте, синхронно.
// Shift+Enter — обычный перенос строки; IME-композицию (isComposing) не трогаем.
document.addEventListener('keydown', (e) => {
    if (e.key !== 'Enter' || e.shiftKey || e.isComposing) return;
    const el = e.target;
    if (el instanceof HTMLTextAreaElement && el.hasAttribute('data-autogrow')) {
        e.preventDefault();
    }
});

// Первичная подгонка после отрисовки (драфт, загруженный из localStorage).
window.autoGrowAll = function (selector) {
    document.querySelectorAll(selector).forEach((el) => {
        if (el instanceof HTMLTextAreaElement) {
            autoGrow(el);
        }
    });
};
