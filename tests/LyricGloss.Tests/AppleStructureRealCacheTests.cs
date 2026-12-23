using System.IO;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Translation;
using LyricGloss.Overlay;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace LyricGloss.Tests;

/// <summary>
/// 在这台机器的真实数据上把段落结构来源（补录那条路）整个走一遍。**只在设了 <c>LYRICGLOSS_REAL_APPLE_CACHE=1</c> 时跑**：
/// 没设时直接返回（输出里记一行「跳过」）；设了而找不到 Apple Music 缓存或 cache.db 时失败 ——
/// 设了变量说明人是想量的，静默返回的话在测试报告里和「量过了、没问题」分不出来。
///
/// 真实的 <c>cache.db</c> 只读它的一份**副本**（补录会往副本里写 song_structure，那是副本自己的事），用完即删；
/// Apple 的缓存只读 <c>ttmlLyrics*</c>。输出只有计数。与 <c>UiaProbe --chorus-eval</c> 互补：
/// 那个量的是 Core 的扫描与评估，这个量的是 App 这一层的补录、采信闸与落库。
///
/// 实测 2026-09-22：档案指纹 85 个，补录新存 57 份（= 能对上的不同 TTML），行数不符 0。
/// </summary>
public class AppleStructureRealCacheTests
{
    private readonly ITestOutputHelper _output;

    public AppleStructureRealCacheTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void 真实缓存上补录档案里见过的歌()
    {
        if (Environment.GetEnvironmentVariable("LYRICGLOSS_REAL_APPLE_CACHE") != "1")
        {
            _output.WriteLine("跳过：未设 LYRICGLOSS_REAL_APPLE_CACHE=1");
            return;
        }

        var roots = AppleLyricsCache.FindCacheRoots();
        Assert.NotEmpty(roots);

        // 自己拼真实库的路径：测试进程里 TranslationCache.DefaultPath 被 TestSetup 指到了临时库。
        var real = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LyricGloss", "cache.db");
        Assert.True(File.Exists(real), "找不到 cache.db");

        var copy = Path.Combine(Path.GetTempPath(), $"lyricgloss-real-structure-{Guid.NewGuid():N}.db");
        File.Copy(real, copy);
        try
        {
            var logs = new List<string>();
            using (var store = new TranslationCache(copy))
            {
                // 副本里可能已经有上一次补录的结果（如果真实库里已经有这张表的话）：清掉再量。
                using (var connection = new SqliteConnection($"Data Source={copy};Pooling=False"))
                {
                    connection.Open();
                    using var command = connection.CreateCommand();
                    command.CommandText = "DELETE FROM song_structure";
                    command.ExecuteNonQuery();
                }

                var archived = store.ListArchiveFingerprints().Count;
                using (var source = new AppleStructureSource(store, () => true, logs.Add, startWorker: false))
                {
                    source.Pump();
                }

                var stored = store.CountStructures();
                _output.WriteLine($"档案指纹 {archived}，补录后 song_structure {stored} 行");
                foreach (var line in logs) _output.WriteLine(line);

                Assert.True(stored > 0, "一份都没补录上");
                Assert.True(stored <= archived);
                Assert.Contains(logs, l => l.StartsWith("[副歌] Apple 段落标注 补录 "));
                Assert.All(logs, l => Assert.DoesNotContain("\n", l));
            }
        }
        finally
        {
            SqlitePools.ReleaseCache(copy);
            File.Delete(copy);
        }
    }
}
