using System.Diagnostics;
using System.Windows.Automation;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;

namespace UiaProbe;

/// <summary>
/// 判定 CurrentLine 标记为何滞后：是 Apple Music 的 UIA provider 本身不更新，
/// 还是我们的 CacheRequest 读到了客户端缓存里的旧值。
///
/// 做法是同一时刻用两条路径读同一棵树：
///   A) 带 CacheRequest 的 FindAll（生产代码用的路径）
///   B) 不带任何缓存、逐个元素访问 .Current（每次都走跨进程实时查询）
///
/// 两者一致且都滞后 → 是 Apple Music 的行为，必须换判定路径；
/// A 滞后而 B 正确    → 是我们的缓存用错了，改代码即可。
/// </summary>
internal static class StalenessCheck
{
    private const int Seconds = 30;

    public static void Run(LyricSelectors selectors)
    {
        var arbiter = new HostArbiter(selectors);
        arbiter.Tick();

        var host = arbiter.ActiveHost;
        if (host is null || !host.RefreshEligibility())
        {
            Console.WriteLine("没有打开歌词页的宿主。请先在 Apple Music 中打开歌词页。");
            return;
        }

        var panel = UiaLyricsReader.FindPanel(host.Window, selectors);
        if (panel is null)
        {
            Console.WriteLine("找不到歌词面板。");
            return;
        }

        var condition = new OrCondition(
            new PropertyCondition(AutomationElement.AutomationIdProperty, "Line"),
            new PropertyCondition(AutomationElement.AutomationIdProperty, "CurrentLine"));

        Console.WriteLine("=== CurrentLine 滞后性检查 ===");
        Console.WriteLine("A = 带 CacheRequest（生产路径）   B = 无缓存实时查询");
        Console.WriteLine();
        Console.WriteLine("说明：总行数在同一首歌内变化 => 树在做虚拟化，下标不是稳定的行号。");
        Console.WriteLine();
        Console.WriteLine("时间          总行数  A高亮  B高亮  可见区间   指纹      A高亮可见?");
        Console.WriteLine("------------  ------  -----  -----  ---------  --------  ---------");

        var deadline = DateTime.UtcNow.AddSeconds(Seconds);
        var lastKey = string.Empty;

        while (DateTime.UtcNow < deadline)
        {
            var (cachedIndex, visibleFrom, visibleTo, cachedVisible, total, fingerprint) =
                ReadCached(panel, condition);
            var (liveIndex, _) = ReadLive(panel, condition);

            var key = $"{total}|{cachedIndex}|{liveIndex}|{visibleFrom}..{visibleTo}|{fingerprint}";
            if (key != lastKey)
            {
                Console.WriteLine(
                    $"{DateTime.Now:HH:mm:ss.fff}  {total,6}  {Fmt(cachedIndex),5}  {Fmt(liveIndex),5}  " +
                    $"{visibleFrom,3}..{visibleTo,-4}  {fingerprint}  {(cachedIndex < 0 ? "-" : cachedVisible ? "是" : "否 <-- 滞后")}");
                lastKey = key;
            }

            Thread.Sleep(400);
        }

        Console.WriteLine();
        Console.WriteLine("判读：");
        Console.WriteLine("  · 指纹不变而总行数在变 → 树在虚拟化，下标不是稳定行号（bug 在我方）。");
        Console.WriteLine("  · 总行数与指纹都稳定，但高亮下标不动 → Apple Music 自身不更新该标记。");
        Console.WriteLine("  · 指纹变化 → 换歌了，这一段数据不作数。");
    }

    private static (int Index, int From, int To, bool CurrentVisible, int Total, string Fingerprint) ReadCached(
        AutomationElement panel, Condition condition)
    {
        var request = new CacheRequest
        {
            TreeScope = TreeScope.Element,
            AutomationElementMode = AutomationElementMode.None,
        };
        request.Add(AutomationElement.AutomationIdProperty);
        request.Add(AutomationElement.BoundingRectangleProperty);
        request.Add(AutomationElement.NameProperty);

        AutomationElementCollection found;
        using (request.Activate())
        {
            found = panel.FindAll(TreeScope.Descendants, condition);
        }

        var texts = new System.Text.StringBuilder();
        var index = -1;
        var from = -1;
        var to = -1;
        var currentVisible = false;

        for (var i = 0; i < found.Count; i++)
        {
            var element = found[i];
            var rect = element.Cached.BoundingRectangle;
            var visible = !rect.IsEmpty && !double.IsInfinity(rect.Width) && rect.Width > 0;

            texts.Append(element.Cached.Name).Append('|');

            if (visible)
            {
                if (from < 0) from = i;
                to = i;
            }

            if (element.Cached.AutomationId != "CurrentLine") continue;
            index = i;
            currentVisible = visible;
        }

        var hash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(texts.ToString())))[..8];

        return (index, from, to, currentVisible, found.Count, hash);
    }

    /// <summary>不带任何缓存，逐元素走实时跨进程查询。慢得多，但读到的一定是当下的值。</summary>
    private static (int Index, double Ms) ReadLive(AutomationElement panel, Condition condition)
    {
        var sw = Stopwatch.StartNew();
        var found = panel.FindAll(TreeScope.Descendants, condition);

        var index = -1;
        for (var i = 0; i < found.Count; i++)
        {
            if (found[i].Current.AutomationId != "CurrentLine") continue;
            index = i;
            break;
        }

        sw.Stop();
        return (index, sw.Elapsed.TotalMilliseconds);
    }

    private static string Fmt(int index) => index < 0 ? "无" : index.ToString();
}
