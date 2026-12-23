using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LyricGloss.Core.Lyrics;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace LyricGloss.Tests;

/// <summary>
/// 与评估用的 Python 参考实现逐位对拍。**只在设了环境变量时跑**：没设时直接返回（输出里记一行「跳过」）；
/// **设了而目录或数据文件缺失时失败** —— 设了变量说明人是想对拍的，静默返回的话在测试报告里
/// 和真的 0 差异分不出来（xunit 2 没有运行时跳过，返回就是「通过」），文件名拼错也会得到两条绿灯。
///
/// <c>LYRICGLOSS_CHORUS_REF</c> 指向一个目录（在仓库外），里面是参考实现导出的两份文件：
/// <list type="bullet">
///   <item><c>synthetic.json</c>：合成曲式 3000 首（3 个种子 × 1000，行是抽象记号）+ 每首的期望标记与诊断；</item>
///   <item><c>real_expected.json</c>：本机档案每一行 <c>archives</c> 的期望标记与诊断，
///         按 (track_key 的 SHA-256, 指纹) 对应，**只有下标与数字，没有一个字的歌词**。
///         歌词原文由这条测试自己只读打开 <c>%LOCALAPPDATA%\LyricGloss\cache.db</c> 取。</item>
/// </list>
///
/// 输出只有计数（docs/DEVELOPMENT.md：日志与诊断不写歌词）。任何数据文件都不许进仓库。
///
/// 实测 2026-09-22：合成 3000 首 0 差异；本机档案 91 行 0 差异。
/// </summary>
public class ChorusDetectorDifferentialTests
{
    private readonly ITestOutputHelper _output;

    public ChorusDetectorDifferentialTests(ITestOutputHelper output) => _output = output;

    private string? ReferenceDirectory()
    {
        var dir = Environment.GetEnvironmentVariable("LYRICGLOSS_CHORUS_REF");
        if (string.IsNullOrEmpty(dir))
        {
            _output.WriteLine("跳过：未设 LYRICGLOSS_CHORUS_REF");
            return null;
        }

        Assert.True(Directory.Exists(dir), $"LYRICGLOSS_CHORUS_REF 指向的目录不存在：{dir}");
        return dir;
    }

    private sealed record Expected(
        int[] Marked, string Reason, int N, int Block, int Fixed, int Occ, int Sections, int MarkedCount, int Trimmed);

    private static Expected Read(JsonElement e) => new(
        e.GetProperty("marked").EnumerateArray().Select(x => x.GetInt32()).ToArray(),
        e.GetProperty("reason").GetString()!,
        e.GetProperty("n").GetInt32(),
        e.GetProperty("block").GetInt32(),
        e.GetProperty("fixed").GetInt32(),
        e.GetProperty("occ").GetInt32(),
        e.GetProperty("sections").GetInt32(),
        e.GetProperty("markedCount").GetInt32(),
        e.GetProperty("trimmed").GetInt32());

    private static string ReasonCode(ChorusReason reason) => reason switch
    {
        ChorusReason.Short => "short",
        ChorusReason.NoRepeat => "no_repeat",
        ChorusReason.Degenerate => "degenerate",
        ChorusReason.OneSection => "one_section",
        ChorusReason.Weak => "weak",
        _ => "ok",
    };

    /// <summary>标记集合、原因码、诊断数字全部一致才算对上。</summary>
    private static bool Same(ChorusMap map, Expected expected) =>
        map.MarkedIndices().SequenceEqual(expected.Marked)
        && ReasonCode(map.Reason) == expected.Reason
        && map.NonBlankLines == expected.N
        && map.BlockLength == expected.Block
        && map.FixedCount == expected.Fixed
        && map.Occurrences == expected.Occ
        && map.Sections == expected.Sections
        && map.MarkedCount == expected.MarkedCount
        && map.TrimmedPrefix == expected.Trimmed;

    [Fact]
    public void 合成三千首与参考实现逐位相同()
    {
        if (ReferenceDirectory() is not { } dir) return;

        var path = Path.Combine(dir, "synthetic.json");
        Assert.True(File.Exists(path), $"设了 LYRICGLOSS_CHORUS_REF 但缺 {Path.GetFileName(path)}：{path}");

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        int total = 0, mismatches = 0, found = 0;
        foreach (var song in doc.RootElement.EnumerateArray())
        {
            var lines = song.GetProperty("lines").EnumerateArray().Select(x => x.GetString()!).ToArray();
            var map = ChorusDetector.Detect(lines);
            total++;
            if (map.IsFound) found++;
            if (!Same(map, Read(song))) mismatches++;
        }

        _output.WriteLine($"合成 {total} 首，检出 {found}，差异 {mismatches}");
        Assert.True(total >= 3000, $"只读到 {total} 首");
        Assert.Equal(0, mismatches);
    }

    [Fact]
    public void 本机档案与参考实现逐位相同()
    {
        if (ReferenceDirectory() is not { } dir) return;

        var expectedPath = Path.Combine(dir, "real_expected.json");
        var db = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LyricGloss", "cache.db");
        Assert.True(File.Exists(expectedPath), $"设了 LYRICGLOSS_CHORUS_REF 但缺 {Path.GetFileName(expectedPath)}：{expectedPath}");
        Assert.True(File.Exists(db), $"本机没有歌词档案（{db}），对不了拍");

        using var doc = JsonDocument.Parse(File.ReadAllText(expectedPath));
        var expected = new Dictionary<(string, string), Expected>();
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            expected[(row.GetProperty("trackKeyHash").GetString()!, row.GetProperty("fingerprint").GetString()!)] = Read(row);
        }

        // 只读打开：这是用户的真实档案，测试绝不能改它。
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = db,
            Mode = SqliteOpenMode.ReadOnly,
        }.ToString());
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT track_key, fingerprint, source_json FROM archives";
        using var reader = command.ExecuteReader();

        int total = 0, compared = 0, mismatches = 0, missing = 0, found = 0;
        while (reader.Read())
        {
            total++;
            var trackHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(reader.GetString(0)))).ToLowerInvariant();
            var lines = JsonSerializer.Deserialize<string[]>(reader.GetString(2)) ?? [];
            var map = ChorusDetector.Detect(lines);
            if (map.IsFound) found++;

            if (!expected.TryGetValue((trackHash, reader.GetString(1)), out var want))
            {
                // 导出之后库里多了新档案（这台机器在正常使用）。不算差异，只计数。
                missing++;
                continue;
            }

            compared++;
            if (!Same(map, want)) mismatches++;
        }

        _output.WriteLine($"档案 {total} 行，对拍 {compared}，检出 {found}，差异 {mismatches}，导出后新增 {missing}");
        Assert.True(compared > 0, "一行都没对上 —— 期望文件与库不是同一份");
        Assert.Equal(0, mismatches);
    }
}
