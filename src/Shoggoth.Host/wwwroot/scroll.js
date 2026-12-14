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

// ── Вставка картинки из буфера в поле ввода чата (Ctrl+V) ────────────────────
//
// Blazor-события не несут данные буфера обмена, поэтому paste перехватывается
// здесь: картинка кодируется в base64 и уходит на сервер ([JSInvokable]
// OnPastedImage на странице чата). Валидация (MIME/размер) и сохранение в
// uploads/ — на сервере, те же, что у 📎. Текст/не-картинки не трогаем —
// обычная вставка работает как обычно.
//
// Слушатель — делегированный (document), как autogrow/Enter выше: элемент
// поля пересоздаётся при перерисовке страницы, ссылка на него не живуча.
// Привязка (attach) идемпотентна — страница чата вызывает её после рендера.

window.chatPaste = {
    attach(el, dotNetRef) {
        if (el) {
            el.__chatPasteRef = dotNetRef;
        }
    },
};

document.addEventListener('paste', async (e) => {
    const el = e.target;
    if (!(el instanceof HTMLTextAreaElement) || !el.__chatPasteRef) {
        return;
    }

    const items = e.clipboardData ? e.clipboardData.items : null;
    if (!items) {
        return;
    }

    // Картинки из буфера (файлы-картинки; скриншоты тоже приходят как file).
    const images = [];
    for (const item of items) {
        if (item.kind !== 'file') {
            continue;
        }
        const file = item.getAsFile();
        if (file && file.type && file.type.startsWith('image/')) {
            images.push(file);
        }
    }
    if (images.length === 0) {
        return;
    }

    // Картинка — в вложения, не в текст: гасим дефолтную вставку.
    e.preventDefault();

    for (const file of images) {
        try {
            const bytes = new Uint8Array(await file.arrayBuffer());
            let binary = '';
            const chunk = 0x8000; // стек-безопасно для больших картинок
            for (let i = 0; i < bytes.length; i += chunk) {
                binary += String.fromCharCode.apply(null, bytes.subarray(i, i + chunk));
            }
            await el.__chatPasteRef.invokeMethodAsync(
                'OnPastedImage', btoa(binary), file.type, file.name || '');
        } catch {
            // сервер/компонент недоступны — best-effort
        }
    }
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
