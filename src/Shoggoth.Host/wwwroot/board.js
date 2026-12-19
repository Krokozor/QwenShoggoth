// KANBAN_VISIBILITY волна 4: «оживление» горошин в аквариуме ноды-доски.
//
// Разделение ответственности:
//   - Blazor (BoardNode.razor) владеет ПОЗИЦИЕЙ горошины: left/top = домашний
//     слот сетки; CSS-переход по left/top = ДРЕЙФ при смене статуса.
//   - этот скрипт добавляет ПЛАВАНИЕ: смещение через transform (независимое
//     свойство — не конфликтует с дрейфом по left/top).
//
// Плавание индивидуальное: фаза/частоты/амплитуда — стабильный хэш от id задачи,
// поэтому у каждого кружка свой ритм и он не «прыгает» при ре-рендере Blazor
// (transform ставится каждый кадр, но параметры от id неизменны).
//
// Уважает настройку «Анимации: ноды и рёбра» (shoggoth.workspace-anim-v1, тот
// же ключ, что у workspace.js): выключена — transform сброшен, горошины стоят.
// И prefers-reduced-motion (паритет с workspace.js): при reduce и без
// motion-override (опция «игнорировать уменьшение движения») — тоже стоим.
//
// Движение — лиссажу: разные частоты по X и Y дают плавную петлю без повторения.
(function () {
    'use strict';

    const ANIM_KEY = 'shoggoth.workspace-anim-v1';
    const params = new Map(); // taskId -> { ampX, ampY, freqX, freqY, phaseX, phaseY }

    // FNV-1a — детерминированный хэш (тот же принцип, что StableHash в C#):
    // параметры плавания должны быть стабильны между кадрами и перезагрузками.
    function hash(s) {
        let h = 2166136261;
        for (let i = 0; i < s.length; i++) {
            h ^= s.charCodeAt(i);
            h = Math.imul(h, 16777619);
        }
        return h >>> 0;
    }

    function paramsFor(id) {
        let p = params.get(id);
        if (!p) {
            const h = hash(id);
            // Беззнаковые сдвиги (>>>): h — unsigned 32 бит, обычный >> для
            // h >= 2^31 давал отрицательные значения, и % уводил амплитуду
            // ниже 3 px, частоту — ниже заявленной (до 0.1 rad/s), а фазу —
            // в минус. С >>> все диапазоны из комментариев держатся.
            p = {
                ampX: 3 + (h % 3),                     // 3–5 px
                ampY: 3 + ((h >>> 2) % 3),            // 3–5 px
                freqX: 0.5 + ((h >>> 4) % 6) * 0.1,   // 0.5–1.0 rad/s (период ~6–12 с)
                freqY: 0.6 + ((h >>> 7) % 6) * 0.1,   // 0.6–1.1 rad/s (иначе — лиссажу)
                phaseX: (h % 628) / 100,              // 0–2π
                phaseY: ((h >>> 9) % 628) / 100,      // 0–2π
            };
            params.set(id, p);
        }
        return p;
    }

    // localStorage читаем не каждый кадр, а раз в 0.5 с (переключение в
    // настройках подхватывается с задержкой до полсекунды — незаметно).
    let cachedEnabled = null;
    let lastEnabledCheck = 0;
    function animEnabled(t) {
        if (cachedEnabled !== null && t - lastEnabledCheck < 500) return cachedEnabled;
        lastEnabledCheck = t;
        let saved = null;
        try { saved = localStorage.getItem(ANIM_KEY); } catch { /* приватный режим */ }
        const reduceMotion = window.matchMedia &&
            window.matchMedia('(prefers-reduced-motion: reduce)').matches &&
            !document.documentElement.classList.contains('motion-override');
        cachedEnabled = (saved === null || saved === '1') && !reduceMotion;
        return cachedEnabled;
    }

    // Плавание по стилю. Параметры — из paramsFor (стабильны от id), стиль
    // только перевешивает амплитуды/частоты и форму движения.
    function motionFor(style, p, time) {
        let ox = p.ampX * Math.sin(time * p.freqX + p.phaseX);
        let oy = p.ampY * Math.sin(time * p.freqY + p.phaseY);
        let scale = '';
        switch (style) {
            case 'aquarium':
                // Покачивание на поверхности: мало по X, заметно по Y,
                // медленный второй гармоник — «нырки» под воду.
                ox = p.ampX * 0.6 * Math.sin(time * p.freqX * 0.8 + p.phaseX);
                oy = (p.ampY * 1.3 + 1) * Math.sin(time * p.freqY * 0.7 + p.phaseY)
                    + 1.2 * Math.sin(time * 0.23 + p.phaseX);
                break;
            case 'spores':
                // Squash & stretch: масштаб по X и Y в противофазе (эллипс
                // «дышит»), медленный дрейф.
                ox *= 0.8; oy *= 0.8;
                scale = ' scale(' + (1 + 0.13 * Math.sin(time * 1.15 + p.phaseY)).toFixed(3)
                    + ',' + (1 + 0.13 * Math.sin(time * 1.15 + p.phaseY + Math.PI)).toFixed(3) + ')';
                break;
            case 'abyss':
                // Медленный подъём планктона: низкие частоты, дрейф вверх-вниз.
                ox = p.ampX * 0.7 * Math.sin(time * 0.3 + p.phaseX);
                oy = p.ampY * 0.8 * Math.sin(time * 0.4 + p.phaseY)
                    + 2 * Math.sin(time * 0.22 + p.phaseX);
                break;
            default: // classic — исходный лиссажу
                break;
        }
        return 'translate(' + ox.toFixed(2) + 'px,' + oy.toFixed(2) + 'px)' + scale;
    }

    function tick(t) {
        // Скрипт грузится на всех страницах (App.razor): без аквариума на
        // странице нечего анимировать — не тратим querySelectorAll каждый кадр.
        const aquarium = document.querySelector('.board-aquarium');
        if (!aquarium) {
            // Аквариума нет — кеш параметров плавания не нужен (иначе Map
            // держал бы id задач всех когда-либо виденных досок).
            params.clear();
            requestAnimationFrame(tick);
            return;
        }
        const enabled = animEnabled(t);
        const time = t / 1000;
        // Стиль доски: читаем один раз за кадр с аквариума (motionFor).
        const style = aquarium.dataset.boardStyle || 'classic';
        const peas = document.querySelectorAll('.board-pea[data-task-id]');
        const seen = new Set();
        for (let i = 0; i < peas.length; i++) {
            const el = peas[i];
            seen.add(el.dataset.taskId);
            if (!enabled) {
                // Анимации выключены — сбрасываем смещение один раз (дальше
                // style.transform уже пуст, пропускаем).
                if (el.style.transform) el.style.transform = '';
                continue;
            }
            el.style.transform = motionFor(style, paramsFor(el.dataset.taskId), time);
        }
        // Задачи, ушедшие с доски, — из кеша параметров: иначе Map росла бы
        // со всеми когда-либо виденными id за сессию.
        for (const id of params.keys()) {
            if (!seen.has(id)) params.delete(id);
        }
        requestAnimationFrame(tick);
    }

    requestAnimationFrame(tick);
})();