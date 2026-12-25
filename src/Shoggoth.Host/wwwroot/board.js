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
// (параметры от id неизменны). При смене статуса Blazor сохраняет ссылку по @key.
// Настройки движения применяет workspace.js к канве, включая reduced-motion.
//
// Движение — лиссажу: разные частоты по X и Y дают плавную петлю без повторения.
(function () {
    'use strict';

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
        const h = hash(id);
        // Беззнаковые сдвиги сохраняют диапазоны и для h >= 2^31.
        return {
            ampX: 3 + (h % 3),                     // 3–5 px
            ampY: 3 + ((h >>> 2) % 3),            // 3–5 px
            freqX: 0.5 + ((h >>> 4) % 6) * 0.1,   // 0.5–1.0 rad/s (период ~6–12 с)
            freqY: 0.6 + ((h >>> 7) % 6) * 0.1,   // 0.6–1.1 rad/s (иначе — лиссажу)
            phaseX: (h % 628) / 100,              // 0–2π
            phaseY: ((h >>> 9) % 628) / 100,      // 0–2π
        };
    }

    // Плавание по стилю. Параметры — из paramsFor (стабильны от id), стиль
    // только перевешивает амплитуды/частоты и форму движения.
    function motionFor(style, p, time) {
        let ox, oy;
        let scale = '';
        switch (style) {
            case 'aquarium':
                // Покачивание на поверхности: мало по X, заметно по Y,
                // медленный второй гармоник — «нырки» под воду.
                ox = p.ampX * 0.6 * Math.sin(time * p.freqX * 0.8 + p.phaseX);
                oy = (p.ampY * 1.3 + 1) * Math.sin(time * p.freqY * 0.7 + p.phaseY)
                    + 1.2 * Math.sin(time * 0.23 + p.phaseX);
                break;
            case 'abyss':
                // Медленный подъём планктона: низкие частоты, дрейф вверх-вниз.
                ox = p.ampX * 0.7 * Math.sin(time * 0.3 + p.phaseX);
                oy = p.ampY * 0.8 * Math.sin(time * 0.4 + p.phaseY)
                    + 2 * Math.sin(time * 0.22 + p.phaseX);
                break;
            default:
                ox = p.ampX * Math.sin(time * p.freqX + p.phaseX);
                oy = p.ampY * Math.sin(time * p.freqY + p.phaseY);
                if (style === 'spores') {
                    // Дыхание споры растягивает одну ось и сжимает другую.
                    ox *= 0.8;
                    oy *= 0.8;
                    const stretch = 0.13 * Math.sin(time * 1.15 + p.phaseY);
                    scale = ' scale(' + (1 + stretch).toFixed(3) + ',' + (1 - stretch).toFixed(3) + ')';
                }
        }
        return 'translate(' + ox.toFixed(2) + 'px,' + oy.toFixed(2) + 'px)' + scale;
    }

    // Слой живёт ровно столько, сколько тело доски. При виртуализации
    // браузер сам вызывает disconnectedCallback, в том числе при навигации.
    customElements.define('board-pea-layer', class extends HTMLElement {
        connectedCallback() {
            const board = this.closest('.board-aquarium');
            const canvas = this.closest('.ws-canvas');
            if (!board || !canvas) return;

            let visible = false;
            let peas = [];
            let lastDraw = 0;
            const tick = now => {
                this.frame = requestAnimationFrame(tick);
                // Между обновлениями точка проходит доли пикселя. Фаза от
                // времени сохраняет скорость на экранах с разной частотой.
                if (now - lastDraw < 64) return;
                lastDraw = now;
                const style = board.dataset.boardStyle;
                const time = now / 1000;
                for (const { el, params, phase, blobPhase, blobDuration } of peas) {
                    el.style.transform = motionFor(style, params, time);
                    if (style === 'abyss') {
                        el.style.opacity = (0.8 - 0.2 * Math.cos((time + phase) * Math.PI / 2)).toFixed(3);
                    } else if (style === 'spores') {
                        // Контур меняется вместе с позицией. Отдельная CSS-анимация
                        // пересчитывала радиусы всех спор на каждом кадре экрана.
                        const wave = Math.cos((time + blobPhase) * 2 * Math.PI / blobDuration);
                        const radius = 50 + Math.round(12 * wave);
                        const opposite = 100 - radius;
                        el.style.borderRadius = `${radius}% ${opposite}% / ${opposite}% ${radius}%`;
                    }
                }
            };

            const refresh = (changes = []) => {
                cancelAnimationFrame(this.frame);
                const disabled = canvas.hasAttribute('data-motion-off');
                board.toggleAttribute('data-still', disabled || !visible);
                if (!peas.length || changes.some(change => change.type === 'childList')) {
                    peas = Array.from(this.querySelectorAll('.board-pea[data-task-id]'), el => ({
                        el, params: paramsFor(el.dataset.taskId),
                        phase: -parseFloat(el.style.getPropertyValue('--pulse-delay')) || 0,
                        blobPhase: -parseFloat(el.style.getPropertyValue('--blob-delay')) || 0,
                        blobDuration: parseFloat(el.style.getPropertyValue('--blob-duration')) || 5,
                    }));
                }
                // За экраном достаточно остановить цикл. При смене пресета
                // та же ссылка не должна сохранить старый пульс или контур.
                const style = board.dataset.boardStyle;
                for (const { el } of peas) {
                    if (disabled) el.style.transform = '';
                    if (disabled || style !== 'abyss') el.style.opacity = '';
                    if (disabled || style !== 'spores') el.style.borderRadius = '';
                }
                if (visible && !disabled && peas.length) this.frame = requestAnimationFrame(tick);
            };
            // style меняется каждый кадр. Нас интересуют только состав, пресет и настройки.
            this.changes = new MutationObserver(refresh);
            this.changes.observe(this, { childList: true });
            this.changes.observe(board, { attributeFilter: ['data-board-style'] });
            this.changes.observe(canvas, { attributeFilter: ['data-motion-off'] });
            this.visibility = new IntersectionObserver(entries => {
                visible = entries.at(-1).isIntersecting;
                refresh();
            });
            this.visibility.observe(board);
        }

        disconnectedCallback() {
            cancelAnimationFrame(this.frame);
            this.changes?.disconnect();
            this.visibility?.disconnect();
        }
    });
})();
