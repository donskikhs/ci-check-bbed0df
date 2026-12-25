using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Donskikh.Core.Library;

/// <summary>
/// Корзина Windows через <c>IFileOperation</c>. Одних флагов мало: FOF_ALLOWUNDO и FOFX_RECYCLEONDELETE значат «в Корзину,
/// если получится», а с FOF_NOCONFIRMATION файл, который не помещается, или файл с диска без Корзины стирается молча.
/// Поэтому перед удалением Windows спрашивает <see cref="Sink.PreDeleteItem"/>, и без отметки «можно в Корзину»
/// (TSF_DELETE_RECYCLE_IF_POSSIBLE) операция прерывается — так же делает Chromium.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsTrash : ITrash
{
    private const uint Silent = 0x4, NoConfirmation = 0x10, AllowUndo = 0x40, NoErrorUi = 0x400,
        /// Не уносить «связанные» файлы (страница.htm + папка «страница_files»).
        NoConnectedElements = 0x2000,
        /// Если Windows всё же соберётся стереть насовсем — спросит человека, несмотря на NoConfirmation.
        WantNukeWarning = 0x4000,
        RecycleOnDelete = 0x80000, EarlyFailure = 0x100000;

    internal const uint Flags = Silent | NoConfirmation | AllowUndo | NoErrorUi | NoConnectedElements | WantNukeWarning | RecycleOnDelete | EarlyFailure;

    private const int SharingViolation = 32, AccessDenied = 5;

    public (TrashReason Reason, string? Detail)? Check(string path)
    {
        if (PathCanon.IsRemote(path)) return (TrashReason.Network, null);
        try
        {
            var type = new DriveInfo(Path.GetPathRoot(path)!).DriveType;
            if (type is not (DriveType.Fixed or DriveType.Removable)) return (TrashReason.NoTrash, null);
            var info = new FileInfo(path);
            if (!info.Exists) return (TrashReason.NotFound, null); // у пропавшего файла «установлены» все атрибуты разом
            // Файл «только в облаке» (OneDrive): Windows удаляет его из облака, минуя Корзину этого компьютера.
            const FileAttributes recallOnOpen = (FileAttributes)0x40000, recallOnAccess = (FileAttributes)0x400000;
            if ((info.Attributes & (FileAttributes.Offline | recallOnOpen | recallOnAccess)) != 0) return (TrashReason.CloudOnly, null);
            return Settings(path, info.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return (TrashReason.Other, ex.Message);
        }
    }

    /// <summary>Свойства Корзины: «Уничтожать файлы сразу», её размер, запрет политикой.</summary>
    private static (TrashReason, string?)? Settings(string path, long size)
    {
        const string explorer = @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket", policy = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var rules = hive.OpenSubKey(policy);
            if (rules?.GetValue("NoRecycleFiles") is int and not 0) return (TrashReason.TrashDisabled, null);
        }
        if (WinFile.VolumeGuid(path) is not { } volume) return null;
        using var key = Registry.CurrentUser.OpenSubKey($@"{explorer}\Volume\{volume}");
        if (key?.GetValue("NukeOnDelete") is int and not 0) return (TrashReason.TrashDisabled, null);
        if (key?.GetValue("MaxCapacity") is int and > 0 and var megabytes && size > megabytes * 1024L * 1024) return (TrashReason.TooBig, null);
        return null;
    }

    /// <summary>
    /// Подтверждённый файл остаётся открытым до конца переноса: записать в него нельзя, а дескриптор показывает, куда он
    /// делся. Подменить имя между последней проверкой (<see cref="Sink.PreDeleteItem"/>) и самим переносом Windows не
    /// мешает — тогда дескриптор не окажется в Корзине, и запись не удаляется (<see cref="TrashReason.OtherFile"/>).
    /// </summary>
    public TrashMove Move(string path, FileIdentity expected, Func<TrashObstacle?> last)
    {
        if (Check(path) is var (reason, detail)) return new TrashMove(false, Reason: reason, Detail: detail);
        // Плеер отпускает файл в фоне, а тег-ридер или антивирус держат его доли секунды — немного ждём.
        var held = Take(path, out var code);
        for (var i = 0; code == SharingViolation && i < 15; i++)
        {
            held.Dispose();
            Thread.Sleep(100);
            held = Take(path, out code);
        }
        using var file = held;
        if (code != 0) return new TrashMove(false, Reason: code switch
        {
            SharingViolation => TrashReason.Busy,
            AccessDenied => TrashReason.NoPermission,
            2 or 3 => TrashReason.NotFound,
            _ => TrashReason.Other,
        }, Detail: WinFile.Message(code));
        if (WinFile.Identity(file) != expected) return new TrashMove(false, Reason: TrashReason.Changed);

        TrashMove? result = null;
        var thread = new Thread(() =>
        {
            try { result = Recycle(path, expected, file, last); }
            catch (Exception ex) // COM не создался, ошибка оболочки: файл остаётся, причина — человеку
            {
                AppLog.Error("Корзина", ex);
                result = new TrashMove(false, Detail: ex.Message);
            }
        })
        { IsBackground = true, Name = "DONSKIKH trash" };
        thread.SetApartmentState(ApartmentState.STA); // IFileOperation работает только в STA
        thread.Start();
        thread.Join();
        return result!;
    }

    private static SafeFileHandle Take(string path, out int code)
    {
        code = WinFile.ProbeDelete(path);
        return code == 0 ? WinFile.Hold(path, out code) : new SafeFileHandle(-1, ownsHandle: false);
    }

    private static TrashMove Recycle(string path, FileIdentity expected, SafeFileHandle file, Func<TrashObstacle?> last)
    {
        var shellItem = typeof(IShellItem).GUID;
        Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, 0, ref shellItem, out var item));
        var operation = (IFileOperation)(Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("3ad05575-8857-4850-9277-11b85bdb8e09"), throwOnError: true)!)
            ?? throw new InvalidOperationException("IFileOperation"));
        try
        {
            // Оболочка сама правит имена (точка и пробел на конце) — чужой файл вместо нашего не удаляем.
            // Сверяется сам файл, а не текст пути: короткие имена 8.3 оболочка раскрывает.
            if (PathOf(item) is not { } parsed || FileIdentity.Read(parsed) != expected)
                return new TrashMove(false, Reason: FileIdentity.Read(path) == expected ? TrashReason.Other : TrashReason.Changed);
            var sink = new Sink(expected, last);
            Marshal.ThrowExceptionForHR(operation.SetOperationFlags(Flags));
            Marshal.ThrowExceptionForHR(operation.DeleteItem(item, sink));
            var hr = operation.PerformOperations();
            var aborted = operation.GetAnyOperationsAborted(out var any) < 0 || any;
            if (sink.Obstacle is { } kept) return new TrashMove(false, Reason: kept.Reason, Detail: kept.Detail);
            if (sink.Recycled && Verdict(WinFile.FinalPath(file), sink.Location) is { Moved: false } other) return other;
            if (hr < 0 || sink.Result < 0 || aborted || !sink.Recycled)
                return new TrashMove(false, Detail: Marshal.GetExceptionForHR(hr < 0 ? hr : sink.Result)?.Message);
            return Verdict(WinFile.FinalPath(file), sink.Location);
        }
        finally
        {
            Marshal.FinalReleaseComObject(operation);
            Marshal.FinalReleaseComObject(item);
        }
    }

    /// <summary>Тот ли файл ушёл: <paramref name="held"/> — где теперь подтверждённый, <paramref name="named"/> — что назвала Корзина.</summary>
    internal static TrashMove Verdict(string? held, string? named)
    {
        static string Name(string path) => path[(path.LastIndexOf('\\') + 1)..];
        if (held == null) return new TrashMove(false, named, TrashReason.Unconfirmed);
        var ours = held.Contains(@"\$Recycle.Bin\", StringComparison.OrdinalIgnoreCase)
            && (named == null || Name(named).Equals(Name(held), StringComparison.OrdinalIgnoreCase));
        return ours ? new TrashMove(true, held) : new TrashMove(false, named, TrashReason.OtherFile);
    }

    private static string? PathOf(IShellItem? item)
    {
        if (item == null || item.GetDisplayName(0x80058000 /* SIGDN_FILESYSPATH */, out var text) < 0) return null;
        try { return Marshal.PtrToStringUni(text); }
        finally { Marshal.FreeCoTaskMem(text); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string path, nint context, ref Guid iid, out IShellItem item);

    /// <summary>Ответы Windows об одном файле. Всё, кроме удаления в Корзину, прерывает операцию.</summary>
    [ComVisible(true)]
    internal sealed class Sink(FileIdentity expected, Func<TrashObstacle?> last) : IFileOperationProgressSink
    {
        private const int Ok = 0, Abort = unchecked((int)0x80004004);
        private const uint RecycleIfPossible = 0x80;

        /// <summary>Почему операция прервана до удаления.</summary>
        public TrashObstacle? Obstacle { get; private set; }
        /// <summary>Windows назвала файл в Корзине; если стёрла насовсем, называть нечего.</summary>
        public bool Recycled { get; private set; }
        public int Result { get; private set; }
        public string? Location { get; private set; }

        public int PreDeleteItem(uint flags, IShellItem item)
        {
            // Исключение наружу, в COM, не выпускать: ответ на любое — «прервать».
            try
            {
                Obstacle = (flags & RecycleIfPossible) == 0 ? new(TrashReason.NoTrash) : last()
                    // Отпечаток — последним: чтение листов занимает время.
                    ?? (PathOf(item) is { } path && FileIdentity.Read(path) == expected ? null : new(TrashReason.Changed));
            }
            catch (Exception ex)
            {
                AppLog.Error("Корзина: последняя проверка", ex);
                Obstacle = new(TrashReason.Other, ex.Message);
            }
            return Obstacle == null ? Ok : Abort;
        }

        public int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem? created)
        {
            Recycled = created != null;
            Result = result;
            Location = PathOf(created);
            return Ok;
        }

        public int StartOperations() => Ok;
        public int FinishOperations(int result) => Ok;
        public int PreRenameItem(uint flags, IShellItem item, string? name) => Abort;
        public int PostRenameItem(uint flags, IShellItem item, string? name, int result, IShellItem? created) => Ok;
        public int PreMoveItem(uint flags, IShellItem item, IShellItem folder, string? name) => Ok;
        public int PostMoveItem(uint flags, IShellItem item, IShellItem folder, string? name, int result, IShellItem? created) => Ok;
        public int PreCopyItem(uint flags, IShellItem item, IShellItem folder, string? name) => Abort;
        public int PostCopyItem(uint flags, IShellItem item, IShellItem folder, string? name, int result, IShellItem? created) => Ok;
        public int PreNewItem(uint flags, IShellItem folder, string? name) => Ok;
        public int PostNewItem(uint flags, IShellItem folder, string? name, string? template, uint attributes, int result, IShellItem? created) => Ok;
        public int UpdateProgress(uint total, uint done) => Ok;
        public int ResetTimer() => Ok;
        public int PauseTimer() => Ok;
        public int ResumeTimer() => Ok;
    }
}

// Порядок методов — таблица вызовов COM (shobjidl_core.h): менять нельзя.

[ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellItem
{
    [PreserveSig] int BindToHandler(nint context, ref Guid handler, ref Guid iid, out nint result);
    [PreserveSig] int GetParent(out IShellItem parent);
    [PreserveSig] int GetDisplayName(uint kind, out nint name);
    [PreserveSig] int GetAttributes(uint mask, out uint attributes);
    [PreserveSig] int Compare(IShellItem other, uint hint, out int order);
}

[ComImport, Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFileOperationProgressSink
{
    [PreserveSig] int StartOperations();
    [PreserveSig] int FinishOperations(int result);
    [PreserveSig] int PreRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string? name);
    [PreserveSig] int PostRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string? name, int result, IShellItem? created);
    [PreserveSig] int PreMoveItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name);
    [PreserveSig] int PostMoveItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, int result, IShellItem? created);
    [PreserveSig] int PreCopyItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name);
    [PreserveSig] int PostCopyItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, int result, IShellItem? created);
    [PreserveSig] int PreDeleteItem(uint flags, IShellItem item);
    [PreserveSig] int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem? created);
    [PreserveSig] int PreNewItem(uint flags, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name);
    [PreserveSig] int PostNewItem(uint flags, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name,
        [MarshalAs(UnmanagedType.LPWStr)] string? template, uint attributes, int result, IShellItem? created);
    [PreserveSig] int UpdateProgress(uint total, uint done);
    [PreserveSig] int ResetTimer();
    [PreserveSig] int PauseTimer();
    [PreserveSig] int ResumeTimer();
}

[ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFileOperation
{
    [PreserveSig] int Advise(IFileOperationProgressSink sink, out uint cookie);
    [PreserveSig] int Unadvise(uint cookie);
    [PreserveSig] int SetOperationFlags(uint flags);
    [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
    [PreserveSig] int SetProgressDialog(nint dialog);
    [PreserveSig] int SetProperties(nint properties);
    [PreserveSig] int SetOwnerWindow(nint window);
    [PreserveSig] int ApplyPropertiesToItem(IShellItem item);
    [PreserveSig] int ApplyPropertiesToItems(nint items);
    [PreserveSig] int RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, IFileOperationProgressSink? sink);
    [PreserveSig] int RenameItems(nint items, [MarshalAs(UnmanagedType.LPWStr)] string name);
    [PreserveSig] int MoveItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, IFileOperationProgressSink? sink);
    [PreserveSig] int MoveItems(nint items, IShellItem folder);
    [PreserveSig] int CopyItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, IFileOperationProgressSink? sink);
    [PreserveSig] int CopyItems(nint items, IShellItem folder);
    [PreserveSig] int DeleteItem(IShellItem item, IFileOperationProgressSink? sink);
    [PreserveSig] int DeleteItems(nint items);
    [PreserveSig] int NewItem(IShellItem folder, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name,
        [MarshalAs(UnmanagedType.LPWStr)] string? template, IFileOperationProgressSink? sink);
    [PreserveSig] int PerformOperations();
    [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
}
