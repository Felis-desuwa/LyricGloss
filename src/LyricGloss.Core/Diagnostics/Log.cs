using System.Globalization;
using System.IO;
using System.Text;

namespace LyricGloss.Core.Diagnostics;

/// <summary>
/// 轻量诊断日志，写到 %LOCALAPPDATA%\LyricGloss\lyricgloss.log。
///
/// 刻意**不记录任何歌词文本** —— 排障需要的是"抓到几行、指纹是什么、判定到第几行、
/// 翻译走到哪一步"，这些都不需要歌词内容，日志里也不该留一整首歌。
///
/// 每行只带 HH:mm:ss.fff，日期靠单独的 "===== yyyy-MM-dd =====" 分隔行给出：
/// 程序常驻托盘，一天几万行，每行重复一遍日期纯属浪费；但跨零点后不给日期，
/// 23:59 和次日 00:01 的两行看起来就是连着的，读日志会直接读错。
/// </summary>
public static class Log
{
    private static readonly object Gate = new();
    private static string? _path;
    private static bool _enabled = true;

    /// <summary>单个日志文件的大小上限，超过就轮转一次，避免长期运行撑爆磁盘。</summary>
    private const long MaxBytes = 2 * 1024 * 1024;

    /// <summary>
    /// 已写出日期分隔行的那一天。default（0001-01-01）不可能等于真实日期，
    /// 所以进程启动后的第一条日志天然会带上分隔行，不用额外的"是否首次"标志。
    /// </summary>
    private static DateOnly _lastDateStamp;

    /// <summary>
    /// <see cref="WriteDeduped"/> 在内容一直不变时的补记间隔。
    /// 取 10 秒：足够短，能让人看出"程序还活着只是值没变"；
    /// 又足够长，不会把稳态下的日志重新灌满。
    /// </summary>
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(10);

    /// <summary>按 channel 记录上一条内容与被抑制次数。channel 只有个位数，Dictionary 够用。</summary>
    private static readonly Dictionary<string, DedupeState> Dedupe = new(StringComparer.Ordinal);

    public static string Path => _path ??= System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LyricGloss", "lyricgloss.log");

    /// <summary>上一次会话的日志。只留一份，下次启动时被覆盖。</summary>
    public static string PreviousPath => System.IO.Path.Combine(
        System.IO.Path.GetDirectoryName(Path)!, "lyricgloss.prev.log");

    /// <summary>测试专用：把日志改写到临时目录，免得测试挪动用户真实的日志文件。</summary>
    internal static void UsePathForTests(string path)
    {
        lock (Gate)
        {
            _path = path;
            ResetDedupeLocked();
        }
    }

    /// <summary>
    /// 开关日志。关之前先把攒着的抑制计数落盘，否则这些次数永远丢失，
    /// 日志会停在一条看不出重复了多少次的记录上；重开时把去重状态和日期分隔行一并作废，
    /// 因为中间这段空白里发生过什么无从得知，拿关闭前的内容继续比对会漏记变化。
    /// </summary>
    public static void SetEnabled(bool enabled)
    {
        lock (Gate)
        {
            if (_enabled == enabled) return;

            if (!enabled) FlushSuppressedLocked();
            _enabled = enabled;
            if (enabled) ResetDedupeLocked();
        }
    }

    public static void Write(string message)
    {
        if (!_enabled) return;

        try
        {
            lock (Gate)
            {
                WriteLocked(message);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 日志写不进去绝不能影响主功能，直接放弃这一条。
        }
    }

    /// <summary>
    /// 带抑制计数的去重写入，输出形如 "{channel} {message}"。
    ///
    /// 调用方各自做"内容没变就不写"会造成误导：值一稳定，日志就整段空白，
    /// 看起来跟程序卡死一模一样（排障时已经因此得出过错误结论）。
    /// 这里把去重收到日志层，并保证三件事：变化时补记上一条被抑制了多少次、
    /// 长时间不变也每 <see cref="HeartbeatInterval"/> 补一行心跳、计数在同一把锁下维护。
    ///
    /// 注意心跳靠调用驱动：调用方自己不再调了就没有心跳 —— 那时的空白才是真的没在跑。
    /// </summary>
    /// <param name="channel">去重分组键，同时作为输出前缀，用调用方原有的前缀文本（如 "[采集]"）。</param>
    /// <param name="message">前缀之后的内容，只有它参与相同性比较。</param>
    public static void WriteDeduped(string channel, string message)
    {
        if (!_enabled) return;

        try
        {
            lock (Gate)
            {
                // 心跳只关心间隔，用 UTC 避开夏令时与手工改表带来的时间跳变。
                var now = DateTime.UtcNow;
                var known = Dedupe.TryGetValue(channel, out var state);

                if (known && string.Equals(state!.Message, message, StringComparison.Ordinal))
                {
                    state.Suppressed++;
                    if (now - state.LastWritten < HeartbeatInterval) return;

                    // 次数是"自上一条真实记录以来"的累计值，心跳不清零，
                    // 这样最后那条补记的数字和心跳里的数字是同一条时间线，不用做加法。
                    state.LastWritten = now;
                    WriteLocked($"{channel} （同上，已重复 {state.Suppressed} 次）");
                    return;
                }

                if (known && state!.Suppressed > 0)
                {
                    WriteLocked($"{channel} （上一条共重复 {state.Suppressed} 次）");
                }

                WriteLocked($"{channel} {message}");

                if (!known)
                {
                    state = new DedupeState();
                    Dedupe[channel] = state;
                }

                state!.Message = message;
                state.Suppressed = 0;
                state.LastWritten = now;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 同 Write：丢这一条即可。状态即便在写失败后也照常推进，
            // 否则磁盘一出问题就会退化成每次调用都试着重写，反而把故障放大。
        }
    }

    /// <summary>需在 <see cref="Gate"/> 内调用。日期分隔行与正文一次写出，避免中间被别的行插进来。</summary>
    private static void WriteLocked(string message)
    {
        var directory = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        // 轮转之后正文文件是空的，之前那条日期分隔行留在 .1 里了；
        // 不重置就会出现一份从头到尾没有任何日期的日志。
        if (Rotate()) _lastDateStamp = default;

        var now = DateTime.Now;
        var today = DateOnly.FromDateTime(now);
        var needStamp = today != _lastDateStamp;

        var builder = new StringBuilder();
        if (needStamp)
        {
            builder.Append("===== ")
                .Append(today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                .Append(" =====")
                .Append(Environment.NewLine);
        }

        // 固定用 InvariantCulture：日志是给人和 grep 看的，格式不该跟着系统区域设置变。
        builder.Append(now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture))
            .Append("  ")
            .Append(message)
            .Append(Environment.NewLine);

        File.AppendAllText(Path, builder.ToString(), Encoding.UTF8);

        // 写成功了才算这一天已标注，否则一次 IO 失败会让当天永远缺日期行。
        if (needStamp) _lastDateStamp = today;
    }

    /// <summary>需在 <see cref="Gate"/> 内调用。返回是否真的轮转过。</summary>
    private static bool Rotate()
    {
        var info = new FileInfo(Path);
        if (!info.Exists || info.Length < MaxBytes) return false;

        var backup = Path + ".1";
        if (File.Exists(backup)) File.Delete(backup);
        File.Move(Path, backup);
        return true;
    }

    /// <summary>需在 <see cref="Gate"/> 内调用。把各 channel 攒着的抑制次数补记出来。</summary>
    private static void FlushSuppressedLocked()
    {
        try
        {
            foreach (var (channel, state) in Dedupe)
            {
                if (state.Suppressed <= 0) continue;
                WriteLocked($"{channel} （上一条共重复 {state.Suppressed} 次）");
                state.Suppressed = 0;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 关日志这条路径不能因为写不进去而抛给调用方。
        }
    }

    /// <summary>需在 <see cref="Gate"/> 内调用。</summary>
    private static void ResetDedupeLocked()
    {
        Dedupe.Clear();
        _lastDateStamp = default;
    }

    /// <summary>
    /// 开始一次新会话：把上一次的日志挪到 <see cref="PreviousPath"/>，再从空文件写起。
    ///
    /// **不要改回启动时直接 <see cref="Clear"/>。** 程序被强杀或「未响应」被关掉之后重开，
    /// 正是最需要上一段日志的时候 —— 2026-09-12 那次挂起就是因为启动时清空了日志，
    /// 只能拿 WER 报告和代码倒推根因。只留一份，隐私上与原来同量级（日志里本来就没有歌词）。
    /// </summary>
    public static void BeginSession()
    {
        try
        {
            lock (Gate)
            {
                if (File.Exists(Path))
                {
                    if (File.Exists(PreviousPath)) File.Delete(PreviousPath);
                    File.Move(Path, PreviousPath);
                }

                ResetDedupeLocked();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 挪不动（被占用之类）就算了：丢一份旧日志好过启动失败。
        }
    }

    public static void Clear()
    {
        try
        {
            lock (Gate)
            {
                if (File.Exists(Path)) File.Delete(Path);
                if (File.Exists(PreviousPath)) File.Delete(PreviousPath);

                // 文件没了，"上一条"和已写过的日期行也就不存在了；
                // 不清掉的话新日志会缺日期行，还会把清空前的内容当作去重基准。
                ResetDedupeLocked();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 忽略
        }
    }

    /// <summary>单个 channel 的去重状态：上一条内容、之后被抑制的次数、上次真正写盘的时刻（UTC）。</summary>
    private sealed class DedupeState
    {
        public string Message = string.Empty;
        public int Suppressed;
        public DateTime LastWritten;
    }
}
