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
    // Порядок методов повторяет vtable 1-в-1 (включая переобъявленные в
    // IFileOpenDialog методы IFileDialog — они занимают отдельные слоты).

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
    [Guid("D57C75F1-D1AD-42DC-9F46-832D2B83C9B7")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOpenDialog : IFileDialog
    {
        [PreserveSig] int SetOptions(uint fFlags);
        [PreserveSig] int GetOptions(out uint pcfFlags);
        [PreserveSig] int SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
        [PreserveSig] int SetFileTypeIndex(uint iFileType);
        [PreserveSig] int GetFileTypeIndex(out uint piFileType);
        [PreserveSig] int Advise(IntPtr pfde, out uint pdwCookie);
        [PreserveSig] int Unadvise(uint dwCookie);
        [PreserveSig] int SetDefaultFolder(IShellItem psi);
        [PreserveSig] int SetFolder(IShellItem psi);
        [PreserveSig] int GetFolder(out IShellItem ppsi);
        [PreserveSig] new int GetCurrentSelection(out IShellItem ppsi);
        [PreserveSig] new int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        [PreserveSig] new int GetFileName(out IntPtr pszName);
        [PreserveSig] int SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
        [PreserveSig] int SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
        [PreserveSig] int SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        [PreserveSig] int GetResult(out IShellItem ppsi);
        [PreserveSig] int AddPlace(IShellItem psi, int fdDefaultPlace);
        [PreserveSig] new int SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
        [PreserveSig] new int Close(int hr);
        [PreserveSig] new int SetClientGuid(Guid guid);
        [PreserveSig] new int ClearClientData();
        [PreserveSig] new int SetFilter(IntPtr pFilter);
        [PreserveSig] int GetResults(out IntPtr ppenum);
        [PreserveSig] int GetSelectedItems(out IntPtr ppsai);
    }

    [ComImport]
    [Guid("42F8559B-82B0-4B68-810C-8D1AE98595E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialog : IModalWindow
    {
        [PreserveSig] int GetFolderType(out Guid pgft);
        [PreserveSig] int SetFolderType(Guid gft);
        [PreserveSig] int GetCurrentSelection(out IShellItem ppsi);
        [PreserveSig] int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        [PreserveSig] int GetFileName(out IntPtr pszName);
        [PreserveSig] int SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
        [PreserveSig] int Close(int hr);
        [PreserveSig] int SetClientGuid(Guid guid);
        [PreserveSig] int ClearClientData();
        [PreserveSig] int SetFilter(IntPtr pFilter);
    }

    [ComImport]
    [Guid("CD3F7888-6967-431F-8EAA-548FC3D73718")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IModalWindow
    {
        [PreserveSig] int Show(IntPtr hwndOwner);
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