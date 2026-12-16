// USER_ATTENTION (волны 1–3): сигналы «агент закончил / спрашивает / упал».
// Сервер — AttentionService (кольцевой буфер, /ui/attention). Клиент — seen-
// состояние, пресеты и назначения в localStorage этого браузера (та же
// философия, что у UiPrefs: настройки наблюдения пер-браузерные). Опрос раз
// в 4 c: сигналы редкие, таймер дешевле подписки на хаб со всех страниц.
//
// Пресет: { marker, color, glow (0..3), sound, soundData, image }.
// Встроенные имена зарезервированы: off / mark / glow. Пользовательские —
// в shoggoth.attention-presets-v1 (редактор в Настройках → Внимание,
// экспорт/импорт JSON — «не продвигать свой стиль»).
(function () {
    'use strict';

    const SEEN_KEY = 'shoggoth.attention-seen-v1';
    const ASSIGN_KEY = 'shoggoth.attention-assign-v1';
    const PRESETS_KEY = 'shoggoth.attention-presets-v1';
    const MUTE_KEY = 'shoggoth.attention-mute-v1';
    // Личные настройки UI (UiPrefs.StorageKey в C#): отсюда берём размер
    // стикера над нодой (Настройки → Интерфейс → Внимание).
    const UI_PREFS_KEY = 'shoggoth.ui-prefs-v1';
    const STICKER_SIZE_DEFAULT = 48;
    const STICKER_SIZE_MIN = 24;
    const STICKER_SIZE_MAX = 160;
    const POLL_MS = 4000;

    const BUILTIN = {
        off: { marker: '', glow: 0 },
        mark: { marker: '!', glow: 0 },
        glow: { marker: '!', glow: 2 },
    };

    let items = [];
    let seeded = false;          // первая выгрузка сделана — старые сигналы не звенят
    const notified = new Set();  // ключи agent:ts, уже увиденные этим табом
    let audioCtx = null;

    function readJson(key, def) {
        try {
            const v = JSON.parse(localStorage.getItem(key) || '');
            return v === null || v === undefined ? def : v;
        } catch {
            return def;
        }
    }

    function writeJson(key, value) {
        try {
            localStorage.setItem(key, JSON.stringify(value));
        } catch {
            // localStorage недоступен (приватный режим/квота) — сигналы
            // деградируют до «без маркеров», чат продолжает работать.
        }
    }

    function seenMap() { return readJson(SEEN_KEY, {}); }
    function assignMap() { return readJson(ASSIGN_KEY, {}); }
    function presets() { return readJson(PRESETS_KEY, {}); }

    // Размер стикера над нодой (px) из UiPrefs; битый/старый JSON → дефолт.
    // Кап 24–160 — чтобы юзер не схлопнул кнопку в точку и не раздул её
    // на весь канвас (значения вне диапазона зажимаем, как и в настройке).
    function stickerSize() {
        const v = readJson(UI_PREFS_KEY, null);
        const n = v && typeof v.AttentionStickerSize === 'number'
            ? v.AttentionStickerSize
            : STICKER_SIZE_DEFAULT;
        return Math.min(STICKER_SIZE_MAX, Math.max(STICKER_SIZE_MIN, Math.round(n)));
    }

    function presetFor(agentId) {
        const name = assignMap()[agentId];
        if (!name) return BUILTIN.off;
        return BUILTIN[name] || presets()[name] || BUILTIN.off;
    }

    function markSeen(agentId) {
        const s = seenMap();
        s[agentId] = Date.now();
        writeJson(SEEN_KEY, s);
    }

    // Последний сигнал на агента (для маркера и колокольчика).
    function latestByAgent() {
        const latest = {};
        for (const it of items) {
            if (!latest[it.agent] || it.ts > latest[it.agent].ts) latest[it.agent] = it;
        }
        return latest;
    }

    // ── Звук ─────────────────────────────────────────────────────────────
    // Встроенные — WebAudio-сигналы (без файлов); «свой» — data-URL из
    // редактора пресетов. Autoplay-политика: контекст резюмится на первом
    // жесте юзера (один раз).
    function ensureAudio() {
        if (!audioCtx && (window.AudioContext || window.webkitAudioContext)) {
            audioCtx = new (window.AudioContext || window.webkitAudioContext)();
        }
        if (audioCtx && audioCtx.state === 'suspended') audioCtx.resume();
        return audioCtx;
    }

    function playSound(def) {
        if (readJson(MUTE_KEY, false)) return;
        const kind = def.sound;
        if (!kind) return;
        if (kind === 'custom') {
            if (def.soundData) new Audio(def.soundData).play().catch(() => {});
            return;
        }
        const ctx = ensureAudio();
        if (!ctx) return;
        const t = ctx.currentTime;
        const beep = (freq, start, dur, type, gainV) => {
            const o = ctx.createOscillator();
            const g = ctx.createGain();
            o.type = type || 'sine';
            o.frequency.value = freq;
            g.gain.setValueAtTime(gainV || 0.12, t + start);
            g.gain.exponentialRampToValueAtTime(0.001, t + start + dur);
            o.connect(g);
            g.connect(ctx.destination);
            o.start(t + start);
            o.stop(t + start + dur);
        };
        if (kind === 'ping') beep(880, 0, 0.15);
        else if (kind === 'chime') { beep(660, 0, 0.18); beep(990, 0.12, 0.22); }
        else if (kind === 'alarm') { beep(440, 0, 0.12, 'square'); beep(440, 0.18, 0.12, 'square'); beep(440, 0.36, 0.16, 'square'); }
    }

    // Новый сигнал после первой выгрузки — звякнуть (если у пресета есть звук).
    function playNewItems(seen) {
        const current = new Set();
        for (const it of items) {
            const key = it.agent + ':' + it.ts;
            current.add(key);
            if (notified.has(key)) continue;
            notified.add(key);
            if (!seeded) continue; // старое на табе не звенит
            if (it.ts > (seen[it.agent] || 0)) playSound(presetFor(it.agent));
        }
        // Подчистка: серверный буфер ограничен (Cap), ключи вытесненных
        // сигналов больше не вернутся — иначе Set рос бы всю жизнь вкладки.
        for (const key of notified) {
            if (!current.has(key)) notified.delete(key);
        }
    }

    // ── Маркеры нод /workspace ───────────────────────────────────────────
    // Кнопка отрисована Razor-ом (Blazor её знает и не трёт при ре-рендере);
    // здесь только видимость/содержимое/размер по seen-состоянию и пресету.
    // Стикер живёт НАД нодой (за пределами чата) — CSS .ws-attention-marker;
    // размер — настройка «Внимание» через --ws-attn-size.
    function refreshMarkers(latest, seen) {
        const size = stickerSize();
        document.querySelectorAll('.ws-node[data-agent-id]').forEach(node => {
            const btn = node.querySelector('.ws-attention-marker');
            if (!btn) return;
            const id = node.dataset.agentId;
            const def = presetFor(id);
            const on = !!latest[id] && latest[id].ts > (seen[id] || 0)
                && (!!def.marker || !!def.image);
            btn.hidden = !on;
            btn.style.setProperty('--ws-attn-size', size + 'px');
            node.classList.remove('ws-attention-glow', 'g1', 'g2', 'g3');
            node.style.removeProperty('--ws-attn-color');
            if (!on) {
                btn.textContent = '';
                const img = btn.querySelector('img');
                if (img) img.remove();
                return;
            }
            // Сначала чистим содержимое, потом добавляем img: textContent=''
            // после appendChild снёс бы только что вставленную картинку.
            btn.textContent = '';
            let img = btn.querySelector('img');
            if (def.image) {
                if (!img) {
                    img = document.createElement('img');
                    img.style.objectFit = 'contain';
                    btn.appendChild(img);
                }
                // Размер дублируется атрибутами и инлайн-стилем: стикер
                // не раздувается до натурального 256px даже со старым
                // CSS в кэше вкладки (инцидент: стикер перекрывал UI).
                // Кнопка имеет padding 5px — картинка на 10px меньше.
                // Ставится на каждом refresh: настройка могла поменяться.
                const px = Math.max(12, size - 10);
                img.width = px;
                img.height = px;
                img.style.width = px + 'px';
                img.style.height = px + 'px';
                img.src = def.image;
                img.alt = '';
            } else {
                btn.textContent = def.marker || '!';
            }
            if (def.color) {
                btn.style.color = def.color;
                btn.style.borderColor = def.color;
                node.style.setProperty('--ws-attn-color', def.color);
            }
            if (def.glow > 0) node.classList.add('ws-attention-glow', 'g' + def.glow);
        });
    }

    // ── Колокольчик в хедере ноды: выбор пресета этого агента ────────────
    // Кнопка отрисована Razor-ом (Workspace.razor); здесь — состояние
    // (🔕 выкл / 🔔 пресет назначен) и меню выбора. Меню добавляется в body:
    // Blazor его не трогает, и ноды/канва его не обрезают.
    let pickMenu = null; // { el, agentId }

    function closePickMenu() {
        if (!pickMenu) return;
        pickMenu.el.remove();
        pickMenu = null;
    }

    // Отображаемое имя агента из хедера ноды (первый текстовый узел за
    // возможными 👤/🔒-маркерами).
    function agentNameOf(node) {
        const t = node && node.querySelector('.ws-node-title');
        if (!t) return '';
        for (const n of t.childNodes) {
            if (n.nodeType === 3 && n.textContent.trim()) return n.textContent.trim();
        }
        return '';
    }

    function describePreset(def) {
        const parts = [];
        if (def.image) parts.push('стикер');
        else if (def.marker) parts.push('«' + def.marker + '»');
        if (def.glow) parts.push('свечение ' + def.glow);
        if (def.sound) parts.push(def.sound === 'custom' ? 'свой звук' : def.sound);
        if (def.color) parts.push('цвет');
        return parts.join(', ');
    }

    // Состояние кнопок-колокольчиков: 🔕 при «выкл», 🔔 когда назначен
    // реальный пресет (встроенный mark/glow или свой из localStorage).
    function refreshPickButtons() {
        const assign = assignMap();
        const customs = presets();
        document.querySelectorAll('.ws-attention-pick').forEach(btn => {
            const node = btn.closest('.ws-node');
            const id = node && node.dataset.agentId;
            const name = id ? assign[id] : null;
            const on = !!(name && name !== 'off' && (BUILTIN[name] || customs[name]));
            btn.textContent = on ? '🔔' : '🔕';
            btn.classList.toggle('on', on);
            btn.title = on
                ? 'Оповещения: ' + name + ' — нажмите, чтобы изменить'
                : 'Оповещения выключены — нажмите, чтобы выбрать пресет';
        });
    }

    function openPickMenu(agentId, btn) {
        closePickMenu();
        const current = assignMap()[agentId] || 'off';

        const menu = document.createElement('div');
        menu.className = 'popup-menu ws-pick-menu';

        const head = document.createElement('div');
        head.className = 'ws-pick-menu-head';
        head.textContent = 'Оповещения · ' + (agentNameOf(btn.closest('.ws-node')) || agentId);
        menu.appendChild(head);

        const options = [
            { key: 'off', label: 'выкл', desc: 'тишина' },
            { key: 'mark', label: 'метка', desc: 'значок на ноде' },
            { key: 'glow', label: 'метка + свечение', desc: '' },
        ];
        for (const [name, def] of Object.entries(presets())) {
            options.push({ key: name, label: name, desc: describePreset(def) });
        }

        for (const opt of options) {
            const b = document.createElement('button');
            b.dataset.preset = opt.key;
            if (opt.key === current) b.className = 'active';
            const label = document.createElement('span');
            label.textContent = (opt.key === current ? '✓ ' : '') + opt.label;
            b.appendChild(label);
            if (opt.desc) {
                const d = document.createElement('span');
                d.className = 'ws-pick-desc';
                d.textContent = opt.desc;
                b.appendChild(d);
            }
            menu.appendChild(b);
        }

        const foot = document.createElement('div');
        foot.className = 'ws-pick-foot';
        foot.textContent = 'Редактор пресетов: Настройки → Интерфейс';
        menu.appendChild(foot);

        menu.addEventListener('click', (e) => {
            const b = e.target.closest('button[data-preset]');
            if (!b) return;
            const map = assignMap();
            const key = b.dataset.preset;
            if (key === 'off') delete map[agentId];
            else map[agentId] = key;
            writeJson(ASSIGN_KEY, map);
            closePickMenu();
            refresh(); // маркеры/колокольчик — сразу, не дожидаясь опроса
        });

        document.body.appendChild(menu);

        // Позиция: под кнопкой, прижата к вьюпорту (вниз не влезает — наверх).
        const r = btn.getBoundingClientRect();
        const mw = menu.offsetWidth, mh = menu.offsetHeight;
        let left = Math.min(r.left, window.innerWidth - mw - 8);
        left = Math.max(8, left);
        let top = r.bottom + 4;
        if (top + mh > window.innerHeight - 8) top = Math.max(8, r.top - mh - 4);
        menu.style.left = left + 'px';
        menu.style.top = top + 'px';

        pickMenu = { el: menu, agentId };
    }

    // Клик вне меню / Escape — закрыть. Capture-фаза: раньше обработчиков
    // workspace.js (меню висит в body, на канву кликать нельзя — оно бы
    // осталось висеть поверх при панораме).
    document.addEventListener('pointerdown', (e) => {
        if (!pickMenu) return;
        if (pickMenu.el.contains(e.target) || e.target.closest('.ws-attention-pick')) return;
        closePickMenu();
    }, true);
    document.addEventListener('keydown', (e) => {
        if (e.key === 'Escape') closePickMenu();
    });

    // ── Секция «внимание» в сайдбаре (в потоке, не поповер) ────────────────
    // UI-ревью 2026-12-16 (#14): заголовок «Внимание · N» — кнопка сворачивания
    // списка (клик по карточке ниже по-прежнему ведёт в чат агента).
    let sectionCollapsed = false;

    function refreshSection(latest, seen) {
        const section = document.getElementById('attention-section');
        if (!section) return;

        const ids = Object.keys(latest)
            .filter(id => latest[id].ts > (seen[id] || 0))
            .sort((a, b) => latest[b].ts - latest[a].ts);
        document.title = ids.length > 0 ? `(${ids.length}) Shoggoth` : 'Shoggoth';

        section.hidden = ids.length === 0;
        section.textContent = '';
        if (ids.length === 0) return;

        const head = document.createElement('div');
        head.className = 'attention-section-head';
        const title = document.createElement('button');
        title.type = 'button';
        title.className = 'attention-section-title';
        title.textContent = 'Внимание · ' + ids.length + (sectionCollapsed ? ' ▸' : ' ▾');
        title.title = sectionCollapsed
            ? 'Показать, на что внимание'
            : 'Свернуть список (карточки ниже — кликабельны: открывают чат)';
        title.setAttribute('aria-expanded', sectionCollapsed ? 'false' : 'true');
        title.addEventListener('click', () => {
            sectionCollapsed = !sectionCollapsed;
            refresh();
        });
        const mute = document.createElement('button');
        mute.className = 'btn btn-xs';
        mute.id = 'attention-mute';
        mute.title = readJson(MUTE_KEY, false) ? 'Включить звук' : 'Выключить звук';
        // Иконка — состояние: 🔇 когда звук выключен, 🔊 когда звучит.
        mute.textContent = readJson(MUTE_KEY, false) ? '🔇' : '🔊';
        head.append(title, mute);
        section.appendChild(head);
        section.classList.toggle('collapsed', sectionCollapsed);

        for (const id of ids) {
            const it = latest[id];
            // Карточка = div с двумя кнопками: .attention-open («открыть чат»)
            // и .attention-dismiss («✕ — скрыть без перехода»). Вложенные
            // <button> недопустимы, поэтому внешний элемент — div.
            const row = document.createElement('div');
            row.className = 'attention-item';
            row.dataset.agent = id;

            const open = document.createElement('button');
            open.className = 'attention-open';
            open.type = 'button';
            open.title = 'Открыть чат на последнем сообщении';
            const name = document.createElement('strong');
            name.textContent = it.name || id;
            const meta = document.createElement('span');
            meta.className = 'muted';
            const kind = it.kind === 'question' ? 'спрашивает'
                : it.kind === 'failure' ? 'упал' : 'закончил';
            meta.textContent = kind + ' · ' + fmtTime(it.ts);
            const snippet = document.createElement('span');
            snippet.className = 'attention-snippet';
            snippet.textContent = it.snippet || '';
            open.append(name, meta, snippet);

            const dismiss = document.createElement('button');
            dismiss.className = 'attention-dismiss';
            dismiss.type = 'button';
            dismiss.textContent = '✕';
            dismiss.title = 'Скрыть (не открывать чат)';
            dismiss.setAttribute('aria-label', 'Скрыть оповещение');

            row.append(open, dismiss);
            section.appendChild(row);
        }
    }

    function fmtTime(ts) {
        const d = new Date(ts);
        return String(d.getHours()).padStart(2, '0') + ':' + String(d.getMinutes()).padStart(2, '0');
    }

    function refresh() {
        let seen = seenMap();
        const latest = latestByAgent();

        // На странице чата агента юзер читает — считаем прочитанным. Пишем в
        // хранилище только когда появился сигнал новее seen: иначе каждые 4 c
        // опроса обновляли бы метку впустую (лишняя запись localStorage).
        const m = location.pathname.match(/^\/agents\/([^/]+)\/chat\/?$/);
        if (m) {
            const id = decodeURIComponent(m[1]);
            const lastTs = latest[id] ? latest[id].ts : 0;
            if (lastTs > (seen[id] || 0)) {
                markSeen(id);
                seen = seenMap();
            }
        }

        refreshMarkers(latest, seen);
        refreshSection(latest, seen);
        refreshPickButtons();
        playNewItems(seen);
        seeded = true;
    }

    async function poll() {
        try {
            const r = await fetch('/ui/attention', { cache: 'no-store' });
            if (r.ok) items = await r.json();
        } catch {
            // Сервер недоступен — оставляем последний снимок.
        }
        refresh();
    }

    // ── Клики ────────────────────────────────────────────────────────────
    // Маркер и элемент колокольчика — одноразовые кнопки «прочитано + открыть
    // чат на последнем сообщении» (решение владельца 2026-12-13). У карточки
    // секции «Внимание» есть и ✕ — «прочитано» БЕЗ перехода в чат.
    document.addEventListener('click', (e) => {
        // Колокольчик ноды: открыть/закрыть меню выбора пресета.
        const pick = e.target.closest('.ws-attention-pick');
        if (pick) {
            const node = pick.closest('.ws-node');
            const id = node && node.dataset.agentId;
            if (id) {
                if (pickMenu && pickMenu.agentId === id) closePickMenu();
                else openPickMenu(id, pick);
            }
            return;
        }

        const marker = e.target.closest('.ws-attention-marker');
        if (marker) {
            const node = marker.closest('.ws-node');
            const id = node && node.dataset.agentId;
            if (id) {
                markSeen(id);
                refresh();
                location.href = '/agents/' + encodeURIComponent(id) + '/chat';
            }
            return;
        }

        // ✕ на карточке секции «Внимание»: отметить прочитанным и убрать,
        // НЕ переходя в чат. Проверка раньше .attention-item — ✕ лежит внутри.
        const dismiss = e.target.closest('.attention-dismiss');
        if (dismiss) {
            const card = dismiss.closest('.attention-item');
            if (card && card.dataset.agent) {
                markSeen(card.dataset.agent);
                refresh();
            }
            return;
        }

        const item = e.target.closest('.attention-item');
        if (item && item.dataset.agent) {
            markSeen(item.dataset.agent);
            refresh();
            location.href = '/agents/' + encodeURIComponent(item.dataset.agent) + '/chat';
            return;
        }

        if (e.target.closest('#attention-mute')) {
            writeJson(MUTE_KEY, !readJson(MUTE_KEY, false));
            refresh();
        }
    });

    // Autoplay-политика: разблокировать аудио на первом жесте.
    document.addEventListener('pointerdown', () => ensureAudio(), { once: true });

    // Экспорт пресетов (кнопка в Настройках): blob + download.
    window.attentionExport = function (text) {
        const blob = new Blob([text], { type: 'application/json' });
        const a = document.createElement('a');
        a.href = URL.createObjectURL(blob);
        a.download = 'shoggoth-attention-presets.json';
        document.body.appendChild(a);
        a.click();
        a.remove();
        URL.revokeObjectURL(a.href);
    };

    poll();
    setInterval(poll, POLL_MS);
})();