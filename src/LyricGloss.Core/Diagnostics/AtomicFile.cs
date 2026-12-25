using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32.SafeHandles;

namespace LyricGloss.Core.Diagnostics;

/// <summary>
/// 整份替换一个小文件：要么是旧的那份、要么是新的那份，任何时刻断电、被强杀都不会留下半份。
///
/// 做法：同目录写一个临时文件 → 落盘 → 改名覆盖。
///
/// 改名走哪个接口是量出来的（2026-12-24，NTFS）：
/// <list type="bullet">
///   <item><c>File.Replace</c> 不用：没给备份文件名时有一种失败（ERROR_UNABLE_TO_MOVE_REPLACEMENT）是「旧文件已经没了、
///         新文件还叫临时名」，接着按失败清掉临时文件就两份都没了；</item>
///   <item><c>File.Move(overwrite)</c> 只当退路：目标只要被**任何人**开着就拒绝访问，哪怕对方开的时候写明了允许删除 ——
///         杀毒、索引、同步软件恰恰都是那样开的；</item>
///   <item>先用 POSIX 语义的改名（<c>FileRenameInfoEx</c>）：对方手里的句柄照旧读着旧的那份，名字当场换成新的。
///         FAT、网络盘不支持，那时退回 <c>File.Move</c>。</item>
/// </list>
/// 代价是文件自己的 ACL、隐藏属性不保留，配置与缓存文件用不着。
/// </summary>
public static unsafe class AtomicFile
{
    /// <summary>
    /// 目标被占着（杀毒扫描、同步软件上传）时隔多久再试，合计 120 毫秒。
    /// 界面线程上会调：这些占用通常几十毫秒就松手，松不了的等再久也是卡界面。
    /// </summary>
    public static readonly IReadOnlyList<int> DefaultRetryDelaysMs = [15, 35, 70];

    /// <summary>上次写到一半被杀掉留下的临时文件，过了这么久才清：别的登录会话里的同一个程序可能正在写。</summary>
    private static readonly TimeSpan LeftoverAge = TimeSpan.FromMinutes(10);

    private const string TempSuffix = ".tmp";

    /// <summary>写不进去返回 false，原文件原样不动；<paramref name="error"/> 是最后一次的原因。</summary>
    public static bool TryWrite(
        string path, ReadOnlySpan<byte> content, out Exception? error, IReadOnlyList<int>? retryDelaysMs = null)
    {
        var delays = retryDelaysMs ?? DefaultRetryDelaysMs;
        for (var attempt = 0; ; attempt++)
        {
            string? temp = null;
            try
            {
                // 有人把配置放在别处、这里只留一个符号链接：直接改名会把链接本身换成普通文件，
                // 所以写到它指着的那个目录里（同时保证临时文件与目标在同一个卷上）。
                var target = ResolveLink(path);
                var directory = Path.GetDirectoryName(Path.GetFullPath(target))!;
                Directory.CreateDirectory(directory);

                // 只读是用户自己设的：不去清它，也不用重试。
                if (IsReadOnly(target)) throw new ReadOnlyTargetException();

                temp = Path.Combine(directory, $"{Path.GetFileName(target)}.{Guid.NewGuid():N}{TempSuffix}");
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(content);

                    // 不落盘就改名的话，断电之后可能是「名字已经换了、内容还是一片 0」。
                    stream.Flush(flushToDisk: true);
                }

                if (!TryRenameOver(temp, target)) File.Move(temp, target, overwrite: true);
                error = null;
                return true;
            }
            catch (Exception ex) when (IsFileFailure(ex))
            {
                error = ex;
                DeleteQuietly(temp);
                if (attempt >= delays.Count || !WorthRetrying(ex)) return false;
                Thread.Sleep(delays[attempt]);
            }
        }
    }

    /// <summary>文件读写会抛的那一族（路径写错、没权限、被占着、盘满）。</summary>
    public static bool IsFileFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException;

    /// <summary>写日志用：只有类型与错误码。文件异常的消息里带着完整路径（含用户名），不写。</summary>
    public static string Describe(Exception? ex) =>
        ex is null ? "未知" : ex is ReadOnlyTargetException ? "文件是只读的" : $"{ex.GetType().Name} 0x{ex.HResult:X8}";

    /// <summary>清掉 <paramref name="path"/> 旁边很久以前写到一半的临时文件。启动时调一次。</summary>
    public static void CleanLeftovers(string path)
    {
        try
        {
            var target = ResolveLink(path);
            var directory = Path.GetDirectoryName(Path.GetFullPath(target))!;
            if (!Directory.Exists(directory)) return;

            foreach (var file in Directory.EnumerateFiles(directory, $"{Path.GetFileName(target)}.*{TempSuffix}"))
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > LeftoverAge) DeleteQuietly(file);
            }
        }
        catch (Exception ex) when (IsFileFailure(ex))
        {
            // 清不掉就留着，几 KB 的事。
        }
    }

    /// <summary>
    /// 改名盖过去，不管目标是不是正被人（以允许删除的方式）开着。不支持、或者对方不允许删除时返回 false，交给 File.Move 去报错。
    /// </summary>
    private static bool TryRenameOver(string from, string to)
    {
        using var file = CreateFileW(from, DeleteAccess, 7 /* 读 | 写 | 删都共享 */, 0, 3 /* OPEN_EXISTING */, 0, 0);
        if (file.IsInvalid) return false;

        // FILE_RENAME_INFO：Flags、RootDirectory（指针对齐）、FileNameLength（字节数）、FileName。
        var full = Path.GetFullPath(to);
        var lengthAt = nint.Size * 2;
        var nameAt = lengthAt + sizeof(uint);
        var size = nameAt + ((full.Length + 1) * sizeof(char));
        var buffer = (byte*)NativeMemory.AllocZeroed((nuint)size);
        try
        {
            *(uint*)buffer = RenameReplaceIfExists | RenamePosixSemantics;
            *(uint*)(buffer + lengthAt) = (uint)(full.Length * sizeof(char));
            full.CopyTo(new Span<char>(buffer + nameAt, full.Length));
            return SetFileInformationByHandle(file, FileRenameInfoEx, buffer, (uint)size);
        }
        finally
        {
            NativeMemory.Free(buffer);
        }
    }

    private const uint DeleteAccess = 0x0001_0000;
    private const int FileRenameInfoEx = 22;
    private const uint RenameReplaceIfExists = 0x1;
    private const uint RenamePosixSemantics = 0x2;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, void* info, uint size);

    private static string ResolveLink(string path)
    {
        try
        {
            return File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        }
        catch (Exception ex) when (IsFileFailure(ex))
        {
            // 文件还不存在时走到这里（第一次存盘）。
            return path;
        }
    }

    private static bool IsReadOnly(string path)
    {
        var info = new FileInfo(path);
        return info.Exists && info.IsReadOnly;
    }

    /// <summary>只有「被占着」一类等一等可能就好了；盘满、只读、路径不对再试也一样。</summary>
    private static bool WorthRetrying(Exception ex) => ex switch
    {
        ReadOnlyTargetException or PathTooLongException or DirectoryNotFoundException => false,
        UnauthorizedAccessException => true,
        IOException io => (io.HResult & 0xFFFF) is not (39 or 112),   // ERROR_HANDLE_DISK_FULL / ERROR_DISK_FULL
        _ => false,
    };

    private static void DeleteQuietly(string? path)
    {
        if (path is null) return;

        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (IsFileFailure(ex))
        {
            // 留给 CleanLeftovers。
        }
    }

    private sealed class ReadOnlyTargetException : IOException;
}
