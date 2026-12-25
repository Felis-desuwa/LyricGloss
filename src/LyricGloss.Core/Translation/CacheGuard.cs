using System.IO;
using LyricGloss.Core.Diagnostics;
using Microsoft.Data.Sqlite;

namespace LyricGloss.Core.Translation;

/// <summary>
/// 读写 <see cref="TranslationCache"/> 的一道兜底：出错就按「没有缓存」往下走，绝不让异常冒到界面线程上去。
///
/// 界面线程上有十来处直接读写库，原来有的兜了、有的漏了：库里坏一页，一放歌就整个退出。
/// 现在都从这里过。缓存是附加的东西 —— 读不出来，最坏是多翻一遍；写不进去，最坏是下次再翻一遍。
///
/// - 日志只记做什么、异常类型与 SQLite 错误码。**不记 <c>Message</c>**：里面可能带路径或内容。同一处同一种错误不刷屏。
/// - 读到损坏的页（<see cref="TranslationCache.IsDamage"/>）时留个记号，下次启动会检查、确认坏了就重建。
/// - 库被别的程序占着时，每碰一次要等满连接的忙等时限（见 <see cref="TranslationCache.BusyTimeoutSeconds"/>）。
///   采集每 200ms 一拍，拍拍都等的话界面就卡死了，所以碰上一次之后歇 <see cref="BusyRestMs"/>，这期间当场降级。
///
/// 任何线程都能用。
/// </summary>
public sealed class CacheGuard
{
    /// <summary>库被占用之后歇多久。拍的：比忙等时限长得多，又不至于让一次短暂的占用拖掉一整首歌。</summary>
    public const long BusyRestMs = 10_000;

    private const int SqliteBusy = 5;
    private const int SqliteLocked = 6;

    private readonly TranslationCache _cache;
    private readonly Func<long> _clock;
    private readonly Action<string, string> _log;
    private long _restUntil = long.MinValue;
    private int _damageReported;

    /// <param name="clock">毫秒时钟，默认 <c>Environment.TickCount64</c>。</param>
    /// <param name="log">（去重分组, 内容），默认 <see cref="Log.WriteDeduped"/>。</param>
    public CacheGuard(TranslationCache cache, Func<long>? clock = null, Action<string, string>? log = null)
    {
        _cache = cache;
        _clock = clock ?? (static () => Environment.TickCount64);
        _log = log ?? Log.WriteDeduped;
    }

    /// <summary>第一次读到损坏的页时发一次（一次运行只发一次），在出错的那条线程上。</summary>
    public event Action? DamageFound;

    /// <summary>读。出错、或者正歇着，都返回 <paramref name="fallback"/>。</summary>
    /// <param name="what">在做什么，进日志（「读译文」）。别带歌名、歌词。</param>
    /// <param name="wait">歇着的时候也照样试。给后台线程，和一首歌只读一次、读不到就要花钱重翻的那一处。</param>
    public T Read<T>(string what, Func<TranslationCache, T> read, T fallback, bool wait = false)
    {
        if (!wait && Resting) return fallback;

        try
        {
            return read(_cache);
        }
        catch (Exception ex)
        {
            Report(what, ex);
            return fallback;
        }
    }

    /// <summary>写。返回写没写成。</summary>
    /// <param name="wait">
    /// 后台线程上的写传 true：等得起，歇着的时候也照样试。刚花钱翻好的译文不该因为库正忙就不存 —— 那等于下次再付一遍钱。
    /// </param>
    public bool Write(string what, Action<TranslationCache> write, bool wait = false)
    {
        if (!wait && Resting) return false;

        try
        {
            write(_cache);
            return true;
        }
        catch (Exception ex)
        {
            Report(what, ex);
            return false;
        }
    }

    private bool Resting => _clock() < Volatile.Read(ref _restUntil);

    private void Report(string what, Exception ex)
    {
        _log($"[缓存] {what}", $"失败，按没有缓存继续：{Describe(ex)}");

        if (ex is not SqliteException sqlite) return;

        if (sqlite.SqliteErrorCode is SqliteBusy or SqliteLocked)
        {
            Volatile.Write(ref _restUntil, _clock() + BusyRestMs);
            return;
        }

        if (!TranslationCache.IsDamage(sqlite)) return;

        _cache.MarkSuspect();
        if (Interlocked.Exchange(ref _damageReported, 1) != 0) return;
        _log("[缓存]", "库里有损坏的内容，下次启动会检查，确认坏了就换新库（旧文件留着）");
        DamageFound?.Invoke();
    }

    /// <summary>给日志用的错误描述：类型，SQLite 的再加「主错误码/扩展错误码」。不含 <c>Message</c>。</summary>
    public static string Describe(Exception ex) => ex is SqliteException sqlite
        ? $"SqliteException {sqlite.SqliteErrorCode}/{sqlite.SqliteExtendedErrorCode}"
        : ex.GetType().Name;
}

/// <summary>
/// 控制器启动时开缓存库的那一步：打开、检查、坏了就换新的，实在打不开就先用内存里的一份。
/// </summary>
/// <param name="Cache">总有一份能用的。</param>
/// <param name="Notice">要弹给用户看的一句话；一切正常时是空串。</param>
public sealed record OpenedCache(TranslationCache Cache, string Notice)
{
    /// <summary>
    /// 损坏（文件头、数据页）→ 旧文件改名留存、换新库。
    /// **别的打不开的原因（被占用、磁盘满、只读、没有权限）不是损坏，文件一个字节都不动**，这次运行先用内存里的一份：
    /// 原来构造函数直接抛出去，控制器起不来，用户只看到「启动失败」，歌词、歌词条、什么都没有。
    /// </summary>
    public static OpenedCache Open(string databasePath)
    {
        try
        {
            var cache = new TranslationCache(databasePath, verify: true);
            return new OpenedCache(cache, cache.RebuiltFrom is { } old ? RebuiltNotice(old) : string.Empty);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            Log.Write($"[缓存] 打不开，这次运行只在内存里存：{CacheGuard.Describe(ex)}");
            return new OpenedCache(
                TranslationCache.InMemory(),
                ex is SqliteException sqlite && TranslationCache.IsDamage(sqlite) ? DamagedButHeldNotice : UnavailableNotice);
        }
    }

    /// <summary>运行途中读到损坏的内容时弹的那一句（<see cref="CacheGuard.DamageFound"/>）。</summary>
    public const string DamagedNotice =
        "本机缓存文件有一部分坏了，读不出来的歌会重新翻译。重启 LyricGloss 时会检查一遍，确认坏了就换成新的，旧文件会留着。";

    /// <summary>坏了，但还有别的程序开着它，改不了名。</summary>
    internal const string DamagedButHeldNotice =
        "本机缓存文件坏了，但正被别的程序占着，换不成新的。这次运行里的译文和歌词档案不会存下来；关掉那个程序之后重启 LyricGloss。";

    internal const string UnavailableNotice =
        "本机缓存文件打不开，这次运行里的译文和歌词档案不会存下来。常见原因是磁盘满了、文件是只读的，或者被别的程序占着；处理好之后重启 LyricGloss。";

    private static string RebuiltNotice(string old) =>
        $"本机缓存文件坏了，已经换成新的，听过的歌要重新翻译、重新存档。旧文件没有删，还在原来的文件夹里，叫 {Path.GetFileName(old)}（里面有歌词和译文，不需要可以自己删）。";
}
