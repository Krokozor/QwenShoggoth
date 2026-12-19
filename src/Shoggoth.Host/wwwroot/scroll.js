// ── Скролл чата к концу (управляется замком на странице чата) ────────────────
//
// Авто-скролл полностью на стороне сервера (AgentChat.razor):
//   🔒 замок закрыт — сервер дёргает scrollToBottom на КАЖДОМ новом сообщении;
//   🔓 замок открыт  — авто-скролла нет, пользователь скроллит свободно.
//
// Старое «залипание» (MutationObserver + флаг stick на рост контента) убрано:
// оно дёргало чат на любой патч DOM (тики стрима, resize, перерисовки) и
// конфликтовало со скроллом пользователя. Теперь перемещение вниз — только
// по факту нового сообщения, явным решением сервера.
//
// Докручивание (фикс «не до конца»): сервер дёргает scrollToBottom ДО того,
// как Blazor вставит новый DOM-узел, а высота растёт ещё и от картинок/
// подсветки кода — одного присваивания scrollTop не хватает. Поэтому после
// вызова container держится у низа короткой rAF-петлёй (до 500 мс): пока
// высота контента ещё меняется, низ догоняется. Ручное движение пользователя
// (колесо/тач/клавиши) сразу отменяет докручивание — как и договаривались:
// автоскролл только по факту нового сообщения, не вопреки пользователю.

window.scrollToBottom = function (id) {
    const el = document.getElementById(id);
    if (!el) return;

    const settle = () => { el.scrollTop = el.scrollHeight; };
    settle();

    // Двойной rAF: первый кадр — Blazor ещё не вставил новый узел, второй —
    // уже вставил; петля добивает низ, пока высота не стабилизируется.
    let frames = 0;
    let lastHeight = -1;
    let cancelled = false;

    const cancel = () => { cancelled = true; };
    const opts = { passive: true, capture: true };
    window.addEventListener('wheel', cancel, opts);
    window.addEventListener('touchstart', cancel, opts);
    window.addEventListener('keydown', cancel, opts);

    const cleanup = () => {
        window.removeEventListener('wheel', cancel, opts);
        window.removeEventListener('touchstart', cancel, opts);
        window.removeEventListener('keydown', cancel, opts);
    };

    const tick = () => {
        if (cancelled) { cleanup(); return; }
        if (++frames > 30) { cleanup(); return; } // ~500 мс при 60 fps
        if (el.scrollHeight !== lastHeight) {
            lastHeight = el.scrollHeight;
            settle();
        } else if (frames > 2) {
            // Высота стабильна пару кадров — докрутили, отцепляемся.
            cleanup();
            return;
        }
        requestAnimationFrame(tick);
    };
    requestAnimationFrame(() => requestAnimationFrame(tick));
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
    try {
        localStorage.setItem(key, JSON.stringify(value));
    } catch {
        // localStorage недоступен (приватный режим/квота) — не роняем вызывающего.
    }
};

window.setItem = function (key, value) {
    try {
        localStorage.setItem(key, value);
        if (key === 'shoggoth.ui-prefs-v1') {
            window.dispatchEvent(new CustomEvent('shoggoth:ui-prefs', { detail: value }));
        }
    } catch {
        // localStorage недоступен (приватный режим/квота) — драфт не критичен
    }
};

// Подписка NotificationPanel на смену UiPrefs: свой CustomEvent (запись в этом
// же окне) + storage (соседняя вкладка). Обработчик один — панель в layout одна.
window.uiPrefs = {
    _handler: null,
    subscribe: function (dotNetRef) {
        this.unsubscribe();
        const notify = value => {
            dotNetRef.invokeMethodAsync('OnUiPrefsChanged', value ?? null).catch(() => {});
        };
        const onPrefs = e => notify(e.detail);
        const onStorage = e => {
            if (e.key === 'shoggoth.ui-prefs-v1') notify(e.newValue);
        };
        this._handler = { onPrefs, onStorage };
        window.addEventListener('shoggoth:ui-prefs', onPrefs);
        window.addEventListener('storage', onStorage);
    },
    unsubscribe: function () {
        if (!this._handler) return;
        window.removeEventListener('shoggoth:ui-prefs', this._handler.onPrefs);
        window.removeEventListener('storage', this._handler.onStorage);
        this._handler = null;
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

// ── Вставка и перетаскивание файлов в поле ввода чата (Ctrl+V / drag&drop) ────
//
// Blazor-события не несут данные буфера обмена, поэтому paste перехватывается
// здесь: ЛЮБОЙ файл (картинка, документ из проводника, скриншот) грузится на
// сервер HTTP-запросом (multipart → /api/agents/<id>/attachments). Картинка из
// whitelist станет multimodal-вложением, прочее — анонсом <attachment> (агент
// читает read_file'ом). Валидация (размер) и сохранение в uploads/ — на
// сервере. Текст/выделение не трогаем — обычная вставка работает как обычно.
//
// Файлы, перетащенные в поле (drag&drop), идут тем же путём загрузки
// (uploadFilesToComposer) — отдельный транспорт не нужен.
//
// Два режима привязки:
// - пер-элементный: chatPaste.attach(el, ref) — страница чата агента
//   (AgentChat.razor), один композер, ref → OnUploadedFile(path, mime, size,
//   name);
// - page-level: chatPaste.attachPage(ref) + атрибут data-paste-agent="<id>"
//   на textarea — страницы с несколькими композерами (Agents.razor,
//   Workspace.razor): JS маршрутизирует по атрибуту → OnUploadedFileForAgent(
//   agentId, path, mime, size, name). Атрибут живёт вместе с элементом —
//   перерисовка списка нод/карточек привязку не ломает.
//
// Слушатель — делегированный (document), как autogrow/Enter выше: элемент
// поля пересоздаётся при перерисовке страницы, ссылка на него не живуча.
// Привязка (attach/attachPage) идемпотентна — страницы вызывают её после рендера.
//
// ТРАНСПОРТ (фикс падения на больших скриншотах): файл уходит HTTP-загрузкой
// (fetch multipart → /api/agents/<id>/attachments, сервер пишет стримом), а не
// base64-строкой через SignalR: мегабайтный PNG в одном WebSocket-сообщении
// ронял цикл (лимит SignalR + ×4 объёма в JS-строках). Blazor получает только
// метаданные (путь/MIME/размер/имя) — чип вложения создаётся из них.

window.chatPaste = {
    _pageRef: null,

    attach(el, dotNetRef) {
        if (el) {
            el.__chatPasteRef = dotNetRef;
        }
    },

    attachPage(dotNetRef) {
        this._pageRef = dotNetRef;
    },
};

// Мостик к глобальной доске уведомлений (NotificationService через
// NotificationPanel): .NET-сторона регистрируется здесь, а JS постит подсказки,
// не зная про страницы/компоненты. Не зарегистрирован — тихий no-op. Используется,
// например, для подсказки «файл из буфера не читается» при вставке в чат.
window.chatNotify = {
    _ref: null,
    register(ref) {
        this._ref = ref;
    },
    unregister() {
        this._ref = null;
    },
    notify(source, text, severity) {
        if (this._ref) {
            this._ref.invokeMethodAsync('Notify', source, text, severity)
                .catch(() => { /* circuit мёртв — подсказка не критична */ });
        }
    },
};

// Общая загрузка файлов в буфер вложений — используется и Ctrl+V (paste), и
// drag&drop. Разрешает целевого агента (data-paste-agent) и способ доставки
// метаданных: пер-элементный ref (AgentChat → OnUploadedFile) либо page-level
// (Agents/Workspace → OnUploadedFileForAgent). Сервер валидирует размер и
// пишет файл в uploads/, сюда приходят только метаданные.
async function uploadFilesToComposer(files, el) {
    const elementRef = el.__chatPasteRef;
    const target = el.dataset.pasteAgent;
    const pageRef = window.chatPaste._pageRef;
    // Целевой агент нужен для URL загрузки; доставить метаданные — пер-элементным
    // ref либо page-level. Нет цели или некуда доставить — загружать некуда.
    if (!target || (!elementRef && !pageRef)) {
        return;
    }

    // Состояние загрузки (#101): счётчик на стороне компонента — блокирует
    // отправку на время загрузки, рисует спиннер, показывает ошибки. receiver =
    // elementRef (AgentChat) либо pageRef (Agents/Workspace). owner — элемент для
    // остановки пакета: у AgentChat это сам textarea (отваливается, когда сессию
    // убрали/компонент размонтирован), у page-level — контейнер ВСЕЙ страницы
    // (.agent-grid/.ws-world): переживает сворачивание карточки (textarea
    // исчезает, а черновик и догрузка живут на странице) и удаление отдельного
    // агента; отваливается только при уходе со страницы.
    const receiver = elementRef || pageRef;
    const owner = elementRef ? el : (el.closest('.agent-grid, .ws-world') || el);
    const signal = (started, error) => receiver
        .invokeMethodAsync('OnUploadState', target, started, error)
        .catch(() => { /* circuit мёртв */ });
    await signal(true, null);

    // Счётчик сбалансирован: signal(true) выше отработал безусловно (его .catch
    // глотает только мёртвый circuit, где финишный сигнал всё равно ни к чему).
    const errors = [];
    for (const file of files) {
        // Композер закрыли (чат/карточку свернули, агента убили) — остаток пакета
        // не трогаем, но именно break, НЕ return: нужно дойти до signal(false) в
        // конце функции, иначе счётчик компонента останется >0 и отправка будет
        // заблокирована. Устаревшие сигналы отсекает agentId-гард в OnUploadState,
        // мёртвый circuit/disposed-компонент проглотит .catch.
        if (!owner.isConnected) break;
        try {
            const form = new FormData();
            form.append('file', file, file.name || 'paste');
            const response = await fetch(`/api/agents/${encodeURIComponent(target)}/attachments`, {
                method: 'POST',
                body: form,
            });
            if (!response.ok) {
                // Лимит/агент — сервер вернул JSON {error}; показываем его.
                let message = `HTTP ${response.status}`;
                try {
                    const body = await response.json();
                    if (body && body.error) {
                        message = body.error;
                    }
                } catch { /* не-JSON — оставляем статус */ }
                throw new Error(message);
            }

            const info = await response.json();
            if (!owner.isConnected) break;
            if (elementRef) {
                await elementRef.invokeMethodAsync(
                    'OnUploadedFile', info.path, info.mime, info.size, info.name);
            } else {
                await pageRef.invokeMethodAsync(
                    'OnUploadedFileForAgent', target, info.path, info.mime, info.size, info.name);
            }
        } catch (err) {
            if (!owner.isConnected) break;
            errors.push(`Не удалось прикрепить ${file.name}: ${err.message}`);
            console.error('chatPaste: не удалось загрузить файл в буфер вложений', err);
        }
    }

    // Разряд счётчика ВСЕГДА (и при нормальном финише, и при досрочном break):
    // signal(true) выше отработал безусловно, иначе баланс счётчика собьётся.
    await signal(false, errors.join(' ') || null);
}

document.addEventListener('paste', async (e) => {
    const el = e.target;
    if (!(el instanceof HTMLTextAreaElement)) {
        return;
    }

    const items = e.clipboardData ? e.clipboardData.items : null;
    if (!items) {
        return;
    }

    // Файлы из буфера: копия из проводника, скриншоты — всё приходит как file.
    const files = [];
    let sawFileItem = false;
    for (const item of items) {
        if (item.kind !== 'file') {
            continue;
        }
        sawFileItem = true;
        const file = item.getAsFile();
        if (file) {
            files.push(file);
        }
    }
    if (files.length === 0) {
        // Браузер сообщил о файле, но байты не отдал (буфер вернул ссылку, а не
        // данные) — подсказка про кнопку 📄 через глобальную доску. Обычная
        // вставка текста (file-item'ов нет) — не наш случай, молча выходим.
        if (sawFileItem) {
            window.chatNotify?.notify('Вложения',
                'Браузер не отдал файл из буфера — прикрепите его кнопкой 📄.',
                'warning');
        }
        return;
    }

    // Файлы — в вложения, не в текст: гасим дефолтную вставку.
    e.preventDefault();
    await uploadFilesToComposer(files, el);
});

// Drag&drop файлов в поле ввода — тот же путь загрузки, что и у Ctrl+V.
// dragover обязан preventDefault'иться, иначе браузер не разрешит drop.
// Реагируем только на привязанные композеры (есть ref или data-paste-agent),
// чтобы не мешать перетаскиванию нод в Workspace.

// Визуальная подсветка поля: класс вешаем на dragover (только когда тащат
// ФАЙЛЫ), снимаем на dragleave/drop/dragend — куда бы перетаскивание ни
// закончилось. Стиль — textarea.paste-drop-hover в app.css.
let dropHoverEl = null;

function setDropHover(el) {
    if (dropHoverEl === el) {
        return;
    }
    if (dropHoverEl) {
        dropHoverEl.classList.remove('paste-drop-hover');
    }
    dropHoverEl = el;
    if (dropHoverEl) {
        dropHoverEl.classList.add('paste-drop-hover');
    }
}

document.addEventListener('dragover', (e) => {
    const el = e.target;
    if (!(el instanceof HTMLTextAreaElement)) {
        return;
    }
    if (!el.__chatPasteRef && !el.dataset.pasteAgent) {
        return;
    }
    e.preventDefault();
    if (e.dataTransfer) {
        e.dataTransfer.dropEffect = 'copy';
    }
    // Подсвечиваем только файловый drag: types читаемы во время перетаскивания
    // (getData — уже только на drop), Files там нет при drag текста/нод.
    if (e.dataTransfer && Array.from(e.dataTransfer.types).includes('Files')) {
        setDropHover(el);
    }
});

document.addEventListener('dragleave', (e) => {
    if (e.target === dropHoverEl) {
        setDropHover(null);
    }
});

// Перетаскивание закончилось где угодно (drop мимо поля, Escape, выход за
// окно) — гасим подсветку. dragend всплывает до document.
document.addEventListener('dragend', () => setDropHover(null));

document.addEventListener('drop', async (e) => {
    const el = e.target;
    if (!(el instanceof HTMLTextAreaElement)) {
        return;
    }
    if (!el.__chatPasteRef && !el.dataset.pasteAgent) {
        return;
    }
    if (!e.dataTransfer || !e.dataTransfer.files || e.dataTransfer.files.length === 0) {
        return;
    }
    e.preventDefault();
    setDropHover(null);
    await uploadFilesToComposer(Array.from(e.dataTransfer.files), el);
});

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
        // Сохраняем последнюю правку каждой ноды до перезагрузки, без ожидания Blazor.
        if (el.dataset.draftKey) window.setItem(el.dataset.draftKey, el.value);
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

// ── T-13: сохранение/восстановление позиции скролла ─────────────────────────
// Сохраняет позицию скролла в localStorage при прокрутке (debounced 500ms).
// Восстанавливает при загрузке страницы. Ключ: shoggoth.scroll.{elementId}

// Делегированный слушатель: scroll не всплывает, но ловится на document
// через capture:true. Вместо @onscroll в Blazor Server — иначе каждый тик
// прокрутки был бы round-trip'ом на сервер (событие circuit + вызов JS
// interop). Элемент помечается атрибутом data-scroll-save (идемпотентно
// переживает пересоздание DOM — в отличие от привязки к конкретному узлу).
document.addEventListener('scroll', (e) => {
    const el = e.target;
    if (el instanceof HTMLElement && el.hasAttribute('data-scroll-save')) {
        window.saveScrollPosition(el.id);
    }
}, { capture: true, passive: true });

let scrollSaveTimers = new Map();

window.saveScrollPosition = function (elementId) {
    const el = document.getElementById(elementId);
    if (!el) return;

    // Debounce: сохраняем только после остановки прокрутки (500ms).
    if (scrollSaveTimers.has(elementId)) {
        clearTimeout(scrollSaveTimers.get(elementId));
    }

    const timer = setTimeout(() => {
        try {
            localStorage.setItem(`shoggoth.scroll.${elementId}`, el.scrollTop.toString());
        } catch (e) {
            // localStorage может быть недоступен (приватный режим, quota).
        }
        scrollSaveTimers.delete(elementId);
    }, 500);

    scrollSaveTimers.set(elementId, timer);
};

window.restoreScrollPosition = function (elementId) {
    const el = document.getElementById(elementId);
    if (!el) return false;

    try {
        const saved = localStorage.getItem(`shoggoth.scroll.${elementId}`);
        if (saved !== null) {
            const pos = parseInt(saved, 10);
            if (!isNaN(pos) && pos >= 0) {
                el.scrollTop = pos;
                return true;
            }
        }
    } catch (e) {
        // localStorage может быть недоступен.
    }
    return false;
};

window.clearScrollPosition = function (elementId) {
    try {
        localStorage.removeItem(`shoggoth.scroll.${elementId}`);
    } catch (e) {
        // Игнорируем.
    }
};
