// Browser overlay (BROWSER.md §6/§7.2, волна 3): takeover-стрим вкладки агента.
// WS /ws/browser/{agentId}: бинарные фреймы → <img>, JSON-ввод → сервер
// (mouse/wheel/key). Сервер на время сессии держит гард: мутящие тулзы агента
// отклоняются, read-only работают.
window.browserOverlay = (() => {
    let ws = null;
    let wrap = null;
    let dotNet = null;
    let objectUrl = null;
    let lastMoveSent = 0;
    // OnOverlayClosed дёргается один раз за сессию: серверный отказ приходит
    // текстом, затем close — второй вызов с null затёр бы сообщение об ошибке.
    let notified = false;

    function send(obj) {
        if (ws && ws.readyState === WebSocket.OPEN) {
            ws.send(JSON.stringify(obj));
        }
    }

    function frameImg() {
        return wrap ? wrap.querySelector('img') : null;
    }

    // Экранная точка → координаты вьюпорта браузера (натуральный размер кадра).
    function toViewport(e) {
        const img = frameImg();
        if (!img) return null;
        const rect = img.getBoundingClientRect();
        if (rect.width === 0 || rect.height === 0 || !img.naturalWidth) return null;
        return {
            x: (e.clientX - rect.left) * (img.naturalWidth / rect.width),
            y: (e.clientY - rect.top) * (img.naturalHeight / rect.height),
        };
    }

    function onMouse(e) {
        const p = toViewport(e);
        if (!p) return;
        const event = e.type === 'mousedown' ? 'down' : e.type === 'mouseup' ? 'up' : 'move';
        if (event === 'move') {
            // Троттлинг ~30 Гц:mousemove — чаще не нужно, канал бережём.
            const now = performance.now();
            if (now - lastMoveSent < 33) return;
            lastMoveSent = now;
        }
        send({
            kind: 'mouse',
            event,
            x: Math.round(p.x),
            y: Math.round(p.y),
            button: e.button === 2 ? 'right' : e.button === 1 ? 'middle' : 'left',
        });
    }

    function onWheel(e) {
        e.preventDefault();
        send({ kind: 'wheel', deltaX: e.deltaX, deltaY: e.deltaY });
    }

    function onContextMenu(e) {
        e.preventDefault(); // правый клик — в браузер, не контекст-меню UI
    }

    // e.code → имя клавиши Playwright: KeyA → a, Digit1 → 1; остальное — e.key.
    function keyName(e) {
        if (e.code.startsWith('Key')) return e.code[3].toLowerCase();
        if (e.code.startsWith('Digit')) return e.code[5];
        return e.key;
    }

    function onKey(e, type) {
        e.preventDefault(); // клавиши — в браузер, не прокрутка/фокус UI
        send({ kind: 'key', event: type, key: keyName(e), repeat: e.repeat });
    }

    function onKeyDown(e) { onKey(e, 'down'); }
    function onKeyUp(e) { onKey(e, 'up'); }

    async function start(agentId, wrapEl, dotNetRef) {
        stop();
        wrap = wrapEl;
        dotNet = dotNetRef;
        notified = false;

        const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
        ws = new WebSocket(`${proto}//${location.host}/ws/browser/${encodeURIComponent(agentId)}`);
        ws.binaryType = 'blob';

        ws.onmessage = (e) => {
            if (typeof e.data === 'string') {
                try {
                    const msg = JSON.parse(e.data);
                    if (msg.type === 'error' && dotNet) {
                        notified = true;
                        dotNet.invokeMethodAsync('OnOverlayClosed', msg.message);
                    }
                } catch {
                    // не JSON — игнор
                }
                return;
            }
            const img = frameImg();
            if (!img) return;
            if (objectUrl) URL.revokeObjectURL(objectUrl);
            objectUrl = URL.createObjectURL(e.data);
            img.src = objectUrl;
        };

        ws.onclose = (e) => {
            if (dotNet && !notified) {
                notified = true;
                // Грубое закрытие (сервер лёг/сеть) — иначе оверлей молча
                // вернётся в режим просмотра без объяснения.
                dotNet.invokeMethodAsync(
                    'OnOverlayClosed',
                    e && e.wasClean ? null : 'Соединение с браузером потеряно');
            }
        };

        wrap.addEventListener('mousemove', onMouse);
        wrap.addEventListener('mousedown', onMouse);
        wrap.addEventListener('mouseup', onMouse);
        wrap.addEventListener('wheel', onWheel, { passive: false });
        wrap.addEventListener('contextmenu', onContextMenu);
        wrap.addEventListener('keydown', onKeyDown);
        wrap.addEventListener('keyup', onKeyUp);
        wrap.focus();
    }

    function stop() {
        if (wrap) {
            wrap.removeEventListener('mousemove', onMouse);
            wrap.removeEventListener('mousedown', onMouse);
            wrap.removeEventListener('mouseup', onMouse);
            wrap.removeEventListener('wheel', onWheel);
            wrap.removeEventListener('contextmenu', onContextMenu);
            wrap.removeEventListener('keydown', onKeyDown);
            wrap.removeEventListener('keyup', onKeyUp);
            wrap = null;
        }
        if (ws) {
            ws.onclose = null; // намеренное закрытие — не дёргать Blazor
            ws.close();
            ws = null;
        }
        if (objectUrl) {
            URL.revokeObjectURL(objectUrl);
            objectUrl = null;
        }
        dotNet = null;
    }

    return { start, stop };
})();