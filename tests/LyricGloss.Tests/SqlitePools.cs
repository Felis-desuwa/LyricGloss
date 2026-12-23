using LyricGloss.Core.Translation;
using Microsoft.Data.Sqlite;

namespace LyricGloss.Tests;

/// <summary>
/// 测试删临时库之前放开文件句柄：**只清这一个库的连接池，不许调 <c>SqliteConnection.ClearAllPools()</c>。**
///
/// Microsoft.Data.Sqlite 默认开连接池，<c>Dispose</c> 之后连接回到池里、文件还开着，删不掉；
/// 原来各个测试类就在 Dispose 里调 <c>ClearAllPools</c>。可那是全进程的，而 xunit 按类并行跑 ——
/// 它会伸进**别的测试类**正在打开的池里。实测 2026-09-30：整套连跑时偶尔有一个 <c>TranslationCache</c>
/// 刚打开就在建表那一步抛 <c>ObjectDisposedException: 'SQLitePCL.sqlite3'</c>（挂的是
/// <c>SongStructureStoreTests</c> 的构造函数，而它自己那个库是全新的 Guid 路径）；
/// 单独起一条线程不停 <c>ClearAllPools</c>、另一条连开 600 次库，照样挂 1 次，异常一模一样。
/// 看 9.0 的源码，开连接那一路不拿 <c>ClearPools</c> 的锁，而 <c>SqliteConnectionInternal.Activate</c>
/// 先置「在用」、后挂外层连接的弱引用 —— 两步之间这条连接看起来正是「外层已被回收的泄漏连接」，
/// 碰上 <c>ClearAllPools</c> 里的回收泄漏就被当场释放。窗口极窄，所以几十遍才撞上一次。
///
/// 清单个池不会伸到别人那里：池按连接串逐字分，各测试的临时库路径都带 Guid。
/// 测试里自己开的连接一律写 <c>Pooling=False</c>，关掉就放开文件，不进任何池，也就不用清。
/// </summary>
internal static class SqlitePools
{
    /// <summary>放开 <see cref="TranslationCache"/> 在 <paramref name="databasePath"/> 上用过的那个池。先 Dispose 掉缓存再调。</summary>
    public static void ReleaseCache(string databasePath)
    {
        using var connection = new SqliteConnection(TranslationCache.ConnectionStringFor(databasePath));
        SqliteConnection.ClearPool(connection);
    }
}
