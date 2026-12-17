using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;

namespace Shoggoth.Host.Components.Chat;

/// <summary>В DOM поле появляется раньше, чем InputFile подключит обработчик change.</summary>
public sealed class ChatInputFile : InputFile
{
    [Parameter] public EventCallback OnReady { get; set; }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        await base.OnAfterRenderAsync(firstRender);
        if (firstRender) await OnReady.InvokeAsync();
    }
}
