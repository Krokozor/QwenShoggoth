// Тема оформления (тёмная/светлая/системная). Предпочтение — localStorage
// этого браузера (как UiPrefs: наблюдатели разные). Без записи — системная
// (prefers-color-scheme). Атрибут data-theme на <html> переключает палитру
// в app.css ([data-theme="light"] переопределяет CSS-переменные).
//
// Скрипт подключается в <head> до отрисовки body — темы не мигают.
(function () {
    'use strict';

    const KEY = 'shoggoth.theme'; // 'dark' | 'light' | 'system'
    const media = window.matchMedia('(prefers-color-scheme: light)');

    function readPref() {
        try { return localStorage.getItem(KEY) || 'system'; } catch { return 'system'; }
    }

    function apply() {
        const pref = readPref();
        const theme = pref === 'light' || pref === 'dark'
            ? pref
            : (media.matches ? 'light' : 'dark');
        document.documentElement.setAttribute('data-theme', theme);
    }

    // Системная тема переключается в ОС — следуем в реальном времени.
    media.addEventListener('change', apply);

    window.shoggothTheme = {
        get: readPref,
        set: function (pref) {
            try { localStorage.setItem(KEY, pref); } catch { /* приватный режим */ }
            apply();
        },
    };

    apply();
})();
