using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Shoggoth.Host;

/// <summary>
/// Нативный выбор папки (Windows): IFileOpenDialog с FOS_PICKFOLDERS —
/// современное системное диалоговое окно «Папка» вместо ручного ввода пути.
///
/// Хост кроссплатформенный (TFM net10.0, без UseWindowsForms/UseWPF),
/// поэтому диалог — чистый COM-interop: ни одного нового PackageReference.
/// Вне Windows PickAsync возвращает null — UI оставляет ручной ввод пути.
///
/// Диалог живёт на выделенном STA-потоке (COM требует STA-апартаменты);
/// вызывающий поток (цикл Blazor) не блокируется — результат приходит
/// через TaskCompletionSource.
/// </summary>
public static class FolderPicker
{
    /// <summary>
    /// Открывает нативный диалог выбора папки. Возвращает выбранный путь
    /// или null (отмена, ошибка, не-Windows).
    /// </summary>
    /// <param name="initialDirectory">
    /// Стартовая папка (существующий путь) — диалог откроется в ней;
    /// null/пусто/не существует — стандартная стартовая точка.
    /// </param>
    /// <param name="title">Заголовок окна диалога.</param>
    public static Task<string?> PickAsync(string? initialDirectory, string title)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Task.FromResult<string?>(null);
        }

        return PickOnStaThreadAsync(initialDirectory, title);
    }

    // Отдельный метод с аннотацией: лямбда STA-потока наследует платформенный
    // контекст enclosing-метода, и CA1416 видит guard выше (в PickAsync).
    [SupportedOSPlatform("windows")]
    private static Task<string?> PickOnStaThreadAsync(string? initialDirectory, string title)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                tcs.SetResult(PickCore(initialDirectory, title));
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        })
        {
            IsBackground = true,
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    [SupportedOSPlatform("windows")]
    private static string? PickCore(string? initialDirectory, string title)
    {
        var dialog = (IFileOpenDialog)new FileOpenDialog();
        dialog.SetOptions(FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM);
        dialog.SetTitle(title);

        if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
        {
            if (TryCreateShellItem(initialDirectory, out var folder))
            {
                dialog.SetFolder(folder);
                Marshal.ReleaseComObject(folder);
            }
        }

        // Show: S_OK/S_FALSE — диалог закрылся ( hard-fail — нет). Отмена
        // различается по GetResult: при отмене он вернёт ошибку или пустой item.
        if (dialog.Show(IntPtr.Zero) < 0)
        {
            return null;
        }

        if (dialog.GetResult(out var item) < 0 || item is null)
        {
            return null;
        }

        IntPtr pszPath = IntPtr.Zero;
        try
        {
            if (item.GetDisplayName(SIGDN_FILESYSPATH, out pszPath) < 0 || pszPath == IntPtr.Zero)
            {
                return null;
            }

            return Marshal.PtrToStringUni(pszPath);
        }
        finally
        {
            if (pszPath != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(pszPath);
            }

            Marshal.ReleaseComObject(item);
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool TryCreateShellItem(string path, out IShellItem item)
    {
        try
        {
            var riid = typeof(IShellItem).GUID;
            SHCreateItemFromParsingName(path, IntPtr.Zero, ref riid, out item);
            return item is not null;
        }
        catch (COMException)
        {
            item = null!;
            return false;
        }
    }

    // ── COM-интерфейс IFileOpenDialog (shelldialog.h) ──────────────────────
    // ПЛОСКИЙ интерфейс: все методы объявлены в точном порядке реального vtable
    // COM-объекта FileOpenDialog, без наследования от IFileDialog/IModalWindow.
    //
    // Почему плоско: CLR раскладывает vtable иерархии [ComImport]-интерфейсов
    // (IFileOpenDialog : IFileDialog : IModalWindow) НЕ так же, как реальный
    // COM-объект — вызовы уходят в соседние слоты vtable (проверено: SetOptions
    // попадал в Unadvise, GetFolder — в SetFolder и т.д.). Плоское объявление
    // гарантирует, что метод с индексом N занимает слот vtable 3+N.
    //
    // Реальный vtable FileOpenDialog (IID_IFileOpenDialog):
    //   слоты 0-2   IUnknown (QueryInterface/AddRef/Release) — добавляет рантайм
    //   слот 3      IModalWindow::Show
    //   слоты 4-26  IFileDialog (23 метода: SetFileTypes … SetFilter)
    //   слоты 27-28 IFileOpenDialog (GetResults, GetSelectedItems)

    private const uint FOS_PICKFOLDERS = 0x00000020;
    private const uint FOS_FORCEFILESYSTEM = 0x00000040;
    private const uint SIGDN_FILESYSPATH = 0x80058000;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    [SupportedOSPlatform("windows")]
    private static extern void SHCreateItemFromParsingName(
        string pszPath, IntPtr pbc, ref Guid riid, out IShellItem ppv);

    [ComImport]
    [Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
    private class FileOpenDialog
    {
    }

    [ComImport]
    [Guid("D57C7288-D4AD-4768-BE02-9D969532D960")] // IID_IFileOpenDialog
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOpenDialog
    {
        // слот 3 — IModalWindow::Show
        [PreserveSig] int Show(IntPtr hwndOwner);
        // слоты 4-26 — IFileDialog
        [PreserveSig] int SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
        [PreserveSig] int SetFileTypeIndex(uint iFileType);
        [PreserveSig] int GetFileTypeIndex(out uint piFileType);
        [PreserveSig] int Advise(IntPtr pfde, out uint pdwCookie);
        [PreserveSig] int Unadvise(uint dwCookie);
        [PreserveSig] int SetOptions(uint fFlags);
        [PreserveSig] int GetOptions(out uint pfFlags);
        [PreserveSig] int SetDefaultFolder(IShellItem psi);
        [PreserveSig] int SetFolder(IShellItem psi);
        [PreserveSig] int GetFolder(out IShellItem ppsi);
        [PreserveSig] int GetCurrentSelection(out IShellItem ppsi);
        [PreserveSig] int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        [PreserveSig] int GetFileName(out IntPtr pszName);
        [PreserveSig] int SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
        [PreserveSig] int SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
        [PreserveSig] int SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        [PreserveSig] int GetResult(out IShellItem ppsi);
        [PreserveSig] int AddPlace(IShellItem psi, int fdDefaultPlace);
        [PreserveSig] int SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
        [PreserveSig] int Close(int hr);
        [PreserveSig] int SetClientGuid(Guid guid);
        [PreserveSig] int ClearClientData();
        [PreserveSig] int SetFilter(IntPtr pFilter);
        // слоты 27-28 — IFileOpenDialog
        [PreserveSig] int GetResults(out IntPtr ppenum);
        [PreserveSig] int GetSelectedItems(out IntPtr ppsai);
    }

    [ComImport]
    [Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetParent(out IShellItem ppsi);
        [PreserveSig] int GetDisplayName(uint sigdnName, out IntPtr ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
    }
}