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

window.scrollToBottom = function (id) {
    const el = document.getElementById(id);
    if (!el) return;
    el.scrollTop = el.scrollHeight;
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

// ── Вставка и перетаскивание файлов в поле ввода чата ────────────────────────
// InputFile заменяет свой набор доступных файлов при каждом change. Блокируем
// повтор синхронно, ещё до первого ответа Blazor. Новое значение data-chat-pick
// приходит после чтения всей группы (или ошибки) в конкретном композере.
function uploadNotice(picker, message) {
    const notice = picker.closest('[data-chat-composer]').querySelector('[data-upload-notice]');
    notice.textContent = message;
    notice.hidden = !message;
}

function uploadBusy(picker) {
    if (!picker.hasAttribute('data-chat-ready')) {
        uploadNotice(picker, 'Поле ещё загружалось. Повторите вставку или выбор файла.');
        return true;
    }
    if (picker.pendingPick !== picker.dataset.chatPick) return false;
    uploadNotice(picker, 'Загрузка ещё идёт. Повторите добавление файла после её завершения.');
    return true;
}

function guardChatPick(e) {
    if (!(e.target instanceof HTMLInputElement) || e.target.type !== 'file') return;
    const picker = e.target.closest('[data-chat-composer]')?.querySelector('input[data-chat-pick]');
    if (!picker) return;

    if (uploadBusy(picker)) {
        e.preventDefault();
        e.stopImmediatePropagation();
        return;
    }
    if (e.type !== 'change') return;

    // Не передаём в SignalR даже метаданные неограниченного списка файлов.
    if (e.target.files.length > Number(picker.dataset.maxFiles)) {
        e.stopImmediatePropagation();
        uploadNotice(picker, 'Слишком много файлов за раз (лимит ' + picker.dataset.maxFiles + ')');
        return;
    }
    uploadNotice(picker, '');
    picker.pendingPick = picker.dataset.chatPick;
}

document.addEventListener('click', guardChatPick, true);
document.addEventListener('change', guardChatPick, true);

function receiveChatFiles(e) {
    const data = e.clipboardData ?? e.dataTransfer;
    if (!(e.target instanceof HTMLTextAreaElement) || !data) return;
    const picker = e.target.closest('[data-chat-composer]')?.querySelector('input[data-chat-pick]');
    if (!picker) return;

    let files = data.files;
    const items = Array.from(data.items ?? []).filter(item => item.kind === 'file');
    const count = Math.max(files?.length ?? 0, items.length);
    if (!count && !data.types?.includes('Files')) return;
    e.preventDefault();
    if (e.type === 'dragover') return;
    if (e.type === 'drop') e.stopPropagation();
    if (uploadBusy(picker)) return;

    const unavailable = () => uploadNotice(picker, 'Не удалось прочитать файлы. Выберите их через 📄.');
    try {
        if (!count || items.some(item => item.webkitGetAsEntry?.()?.isDirectory)) return unavailable();
        if (files?.length !== count || files === picker.files) {
            const transfer = new DataTransfer();
            const source = files?.length === count ? files : items.map(item => item.getAsFile());
            for (const file of source) {
                if (!file) return unavailable();
                transfer.items.add(file);
            }
            files = transfer.files;
            if (files.length !== count) return unavailable();
        }
        picker.files = files;
        if (picker.files !== files) return unavailable();
        picker.dispatchEvent(new Event('change', { bubbles: true }));
    } catch {
        unavailable();
    }
}

document.addEventListener('paste', receiveChatFiles);
document.addEventListener('dragover', receiveChatFiles);
document.addEventListener('drop', receiveChatFiles, true);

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
