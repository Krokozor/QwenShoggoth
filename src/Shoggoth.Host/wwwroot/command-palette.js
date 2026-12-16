// Глобальный хоткей палитры команд (Cmd/Ctrl+K). Слушатель живёт здесь,
// потому что Blazor не ловит клавиши в документе до рендера компонента.
// Команда уходит в .NET-метод Toggle() палитры (CommandPalette.razor).
(function () {
    'use strict';

    let handler = null;

    function detach() {
        if (handler !== null) {
            window.removeEventListener('keydown', handler, true);
            handler = null;
        }
    }

    window.shoggothPalette = {
        attach: function (dotNetRef) {
            detach();
            handler = function (e) {
                if ((e.ctrlKey || e.metaKey) && !e.altKey && !e.shiftKey
                    && (e.key === 'k' || e.key === 'K' || e.code === 'KeyK')) {
                    // preventDefault: в Firefox Ctrl+K — «фокус в строку поиска».
                    e.preventDefault();
                    dotNetRef.invokeMethodAsync('Toggle');
                }
            };
            // capture: ловим до обработчиков, которые могут съесть клавишу.
            window.addEventListener('keydown', handler, true);
        },
        detach: detach,
    };
})();
