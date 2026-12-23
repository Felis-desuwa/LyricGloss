using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using LyricGloss.Core.Diagnostics;

namespace LyricGloss.Core.Audio;

/// <summary>默认输出设备上开着音频会话的一个进程（同一进程的几个会话已经并成一条）。</summary>
public readonly record struct AudioSessionProcess(int Pid, string Name, bool InAppleMusicPackage, bool Active, float Peak);

/// <summary>
/// 环回捕获对准谁。<see cref="Pid"/> 为 0 = 整个系统的混音（读不到 Apple Music 自己的声音时退回这里）。
/// <see cref="Basis"/> 是给日志看的理由，只有进程名与判据，没有别的。
/// </summary>
public readonly record struct LoopbackTarget(int Pid, string Name, string Basis)
{
    public bool IsProcess => Pid != 0;

    public static LoopbackTarget SystemMix(string why) => new(0, string.Empty, why);

    public override string ToString() => IsProcess ? $"{Name} pid={Pid}，依据：{Basis}" : $"整个系统的混音（{Basis}）";
}

/// <summary>
/// Apple Music 的声音是哪个进程放出来的。
///
/// **不是 AppleMusic.exe。** 实测 2026-11-21（Apple Music 1.1792.39942.0，Windows 11 26200，放着歌、Discord 同时在出声）：
/// 默认输出设备上 AppleMusic.exe 只有一个 Inactive、峰值 0 的会话；真正在出声的是同一个包里的 <c>AMPLibraryAgent.exe</c>
/// （Active，峰值 0.13–0.19）。它是包清单里声明的进程外 COM 服务器（命令行 <c>-Embedding</c>），由 svchost（DcomLaunch）拉起，
/// **不是 AppleMusic.exe 的子进程** —— 所以按「AppleMusic.exe 及其子进程」做按进程捕获只会录到一片 0（实测 3 秒全是 0），
/// OBS 的「应用程序音频捕获」录不到 Apple Music 也是同一个原因（它按窗口取 PID）。按进程捕获 AMPLibraryAgent 那 3 秒是 −24.1 dBFS；
/// 同一时刻「除它以外的所有声音」（Discord 等）是 −26.6 dBFS、峰值 0.638 —— 别的程序几乎和音乐一样响，柱子被它们带着跳。
///
/// 所以按「包里哪个进程**此刻在出声**」认，不写死成 AMPLibraryAgent：哪天 Apple 把播放挪回主进程或换个进程名，
/// 这里照样认得出。只有包里谁都没在出声（刚开始放、会话还没变 Active）时才按进程名找 AMPLibraryAgent。
/// 包外的进程（Discord、浏览器……）**永远不选**，再响也不选 —— 选了就是把别的程序的声音当成音乐。
///
/// 只查音频服务（会话枚举、峰值表）与内核（进程映像路径），**不碰 Apple Music 的任何窗口或 UIA**。
/// 别的程序的会话只在内存里过一遍判断是不是 Apple Music 包里的，不记名字、不进日志。
/// </summary>
public static class AppleMusicAudio
{
    /// <summary>实测出声的那个进程名（不带 .exe）。只在包里谁都没在出声时用来兜底。</summary>
    public const string AgentName = "AMPLibraryAgent";

    /// <summary>
    /// Apple Music 的包目录名前缀（<c>…\WindowsApps\AppleInc.AppleMusicWin_1.1792.39942.0_x64__nzyj5cx40ttqa\</c>）。
    /// 版本号与发布者哈希都不写死，与 <c>AppleLyricsCache</c> 找缓存目录同一个办法。
    /// </summary>
    public const string PackageDirPrefix = @"\AppleInc.AppleMusicWin_";

    /// <summary>映像路径读不到（权限）时按名字认：包里已知的两个会出声的进程。</summary>
    private static readonly string[] KnownNames = [AgentName, "AppleMusic"];

    public static bool IsInPackage(string? imagePath) =>
        !string.IsNullOrEmpty(imagePath) && imagePath.Contains(PackageDirPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 纯函数：从会话列表里挑。规则（顺序即优先级）：
    /// <list type="number">
    ///   <item>包里的进程、会话 Active，峰值最高的那个（峰值相同先 AMPLibraryAgent）；</item>
    ///   <item>包里没有进程在出声：按名字找到的 AMPLibraryAgent（<paramref name="agentPid"/>，0 = 没在跑）；</item>
    ///   <item>都没有：系统混音。</item>
    /// </list>
    /// </summary>
    public static LoopbackTarget Choose(IReadOnlyList<AudioSessionProcess> sessions, int agentPid)
    {
        AudioSessionProcess? best = null;
        foreach (var session in sessions)
        {
            if (!session.InAppleMusicPackage || !session.Active || session.Pid == 0) continue;
            if (best is not { } current
                || session.Peak > current.Peak
                || (session.Peak == current.Peak && IsAgent(session.Name) && !IsAgent(current.Name)))
            {
                best = session;
            }
        }

        if (best is { } chosen) return new LoopbackTarget(chosen.Pid, chosen.Name, "正在出声");
        if (agentPid != 0) return new LoopbackTarget(agentPid, AgentName, "按进程名（包里还没有进程在出声）");
        return LoopbackTarget.SystemMix("没找到 Apple Music 出声的进程");
    }

    private static bool IsAgent(string name) => string.Equals(name, AgentName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 现查一遍。**在捕获线程（MTA）上调**，几毫秒：一次会话枚举 + 每个会话一次读峰值、一次 OpenProcess。
    /// 任何一步失败都当没有，最坏退回系统混音 —— 这是附加的精度，不许让捕获起不来。
    /// </summary>
    public static LoopbackTarget Find()
    {
        IReadOnlyList<AudioSessionProcess> sessions;
        try
        {
            sessions = ReadSessions();
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or ArgumentException)
        {
            Log.WriteDeduped("[频谱]", $"枚举音频会话失败：{ex.GetType().Name} 0x{ex.HResult:X8}");
            sessions = [];
        }

        return Choose(sessions, FindAgentPid());
    }

    /// <summary>
    /// 默认输出设备上每个进程的会话（同一 PID 的几个会话并成一条：Active 取或、峰值取最大）。
    /// 公开是给 <c>UiaProbe --audio-sources</c> 用的；程序里只经 <see cref="Find"/> 走。
    /// </summary>
    public static IReadOnlyList<AudioSessionProcess> ReadSessions()
    {
        object? enumeratorObject = null;
        IMMDevice? device = null;
        object? managerObject = null;
        IAudioSessionEnumerator? sessions = null;
        var byPid = new Dictionary<int, AudioSessionProcess>();

        try
        {
            enumeratorObject = Activator.CreateInstance(
                Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"))!);
            if (enumeratorObject is not IMMDeviceEnumerator enumerator
                || enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 0 /* eConsole */, out device) != 0
                || device is null)
            {
                return [];
            }

            var iid = typeof(IAudioSessionManager2).GUID;
            if (device.Activate(ref iid, 23 /* CLSCTX_ALL */, 0, out managerObject) != 0
                || managerObject is not IAudioSessionManager2 manager
                || manager.GetSessionEnumerator(out sessions) != 0
                || sessions is null
                || sessions.GetCount(out var count) != 0)
            {
                return [];
            }

            for (var i = 0; i < count; i++)
            {
                if (sessions.GetSession(i, out var sessionObject) != 0 || sessionObject is null) continue;

                try
                {
                    if (sessionObject is not IAudioSessionControl2 control) continue;
                    // 只认 S_OK：跨进程的会话回的是成功码 AUDCLNT_S_NO_SINGLE_PROCESS（0x0889000D，不是 0），
                    // 给的 PID 只是最初建会话的那个进程，按它认会认错（本机 Apple Music 那个「|#%b{…}」分组会话，
                    // 两次枚举分别报过 9584 与 48416）。pid 0 = 系统声音那个会话。
                    if (control.GetProcessId(out var pid) != 0 || pid == 0) continue;
                    control.GetState(out var state);

                    var peak = 0f;
                    if (sessionObject is IAudioMeterInformation meter && meter.GetPeakValue(out var p) == 0) peak = p;

                    var (name, inPackage) = Identify((int)pid);
                    var entry = new AudioSessionProcess((int)pid, name, inPackage, state == 1 /* AudioSessionStateActive */, peak);
                    if (byPid.TryGetValue(entry.Pid, out var seen))
                    {
                        entry = entry with { Active = entry.Active || seen.Active, Peak = Math.Max(entry.Peak, seen.Peak) };
                    }

                    byPid[entry.Pid] = entry;
                }
                finally
                {
                    Release(sessionObject);
                }
            }

            return [.. byPid.Values];
        }
        finally
        {
            Release(sessions);
            Release(managerObject);
            Release(device);
            Release(enumeratorObject);
        }
    }

    /// <summary>按名字找 AMPLibraryAgent；映像路径读得到时还要在 Apple Music 的包目录里（同名的别的程序不算）。</summary>
    private static int FindAgentPid()
    {
        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName(AgentName);
        }
        catch (InvalidOperationException)
        {
            return 0;
        }

        var found = 0;
        foreach (var process in processes)
        {
            using (process)
            {
                if (found != 0) continue;
                var path = ImagePath(process.Id);
                if (path is null || IsInPackage(path)) found = process.Id;
            }
        }

        return found;
    }

    private static (string Name, bool InPackage) Identify(int pid)
    {
        var path = ImagePath(pid);
        if (path is not null)
        {
            return (System.IO.Path.GetFileNameWithoutExtension(path), IsInPackage(path));
        }

        // 读不到路径（多半是权限）：只认得出包里已知的那两个名字。
        try
        {
            using var process = Process.GetProcessById(pid);
            var name = process.ProcessName;
            return (name, KnownNames.Contains(name, StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return (string.Empty, false);
        }
    }

    /// <summary>进程映像的完整路径。只读内核里的进程信息，不给对方发任何消息。</summary>
    internal static string? ImagePath(int pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == 0) return null;

        try
        {
            var buffer = new StringBuilder(1024);
            var size = buffer.Capacity;
            return QueryFullProcessImageName(handle, 0, buffer, ref size) ? buffer.ToString(0, size) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static void Release(object? instance)
    {
        if (instance is null || !Marshal.IsComObject(instance)) return;

        try
        {
            Marshal.ReleaseComObject(instance);
        }
        catch (ArgumentException)
        {
            // 已经被释放过。
        }
    }

    // ==================== Win32 / COM ====================

    private const int ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(int access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
    private static extern bool QueryFullProcessImageName(nint process, int flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out nint devices);

        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? device);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, int clsCtx, nint activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    }

    [ComImport]
    [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(nint sessionGuid, int flags, out nint control);

        [PreserveSig] int GetSimpleAudioVolume(nint sessionGuid, int flags, out nint volume);

        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator? enumerator);
    }

    [ComImport]
    [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);

        [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object? session);
    }

    [ComImport]
    [Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int state);

        [PreserveSig] int GetDisplayName(out nint name);

        [PreserveSig] int SetDisplayName(nint name, nint context);

        [PreserveSig] int GetIconPath(out nint path);

        [PreserveSig] int SetIconPath(nint path, nint context);

        [PreserveSig] int GetGroupingParam(out Guid grouping);

        [PreserveSig] int SetGroupingParam(nint grouping, nint context);

        [PreserveSig] int RegisterAudioSessionNotification(nint client);

        [PreserveSig] int UnregisterAudioSessionNotification(nint client);

        [PreserveSig] int GetSessionIdentifier(out nint id);

        [PreserveSig] int GetSessionInstanceIdentifier(out nint id);

        [PreserveSig] int GetProcessId(out uint pid);
    }

    [ComImport]
    [Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float peak);
    }
}
