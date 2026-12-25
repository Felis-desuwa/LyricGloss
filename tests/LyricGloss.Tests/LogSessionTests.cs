using System.IO;
using LyricGloss.Core.Diagnostics;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 日志的路径与开关是整个进程一份的，核对日志文件内容的测试不能与别的一起跑：
/// 构造设置窗口就会按默认配置把日志打开，那时谁写一行都会落进正在核对的那个文件。
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public class LogStateCollection
{
    public const string Name = "日志的全局状态";
}

/// <summary>
/// 启动时的日志交接。
///
/// 这一条之所以值得一个测试：它坏掉的时候一点动静都没有，要等到下一次崩溃或挂起、
/// 用户重开程序、你去翻日志，才发现挂起之前那一段已经没了。2026-09-12 就是这样 ——
/// 启动时一句 <c>Log.Clear()</c> 把「未响应」之前的日志删得一干二净。
/// </summary>
[Collection(LogStateCollection.Name)]
public class LogSessionTests
{
    [Fact]
    public void 新会话把上一次的日志留成prev而不是删掉()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lyricgloss-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var original = Log.Path;

        try
        {
            Log.SetEnabled(false);
            Log.UsePathForTests(Path.Combine(dir, "lyricgloss.log"));

            // 直接写文件而不是走 Log.Write：测试进程里日志是全局关着的（TestSetup），
            // 为这一条去把它打开，会让并行跑的其它测试往这里 —— 或者还原路径之后往
            // 用户真实的日志里 —— 写东西。
            File.WriteAllText(Log.Path, "上一次会话的最后一句");
            Log.BeginSession();

            Assert.Equal("上一次会话的最后一句", File.ReadAllText(Log.PreviousPath));
            Assert.False(File.Exists(Log.Path), "新会话应当从空文件写起");

            // 再开一次：prev 只留一份，被上一轮覆盖，不会越攒越多。
            File.WriteAllText(Log.Path, "这一次会话的最后一句");
            Log.BeginSession();
            Assert.Equal("这一次会话的最后一句", File.ReadAllText(Log.PreviousPath));

            // 没有上一次（第一次启动）时什么都不做，也不抛。
            Log.BeginSession();
            Assert.Equal("这一次会话的最后一句", File.ReadAllText(Log.PreviousPath));
        }
        finally
        {
            Log.UsePathForTests(original);
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
