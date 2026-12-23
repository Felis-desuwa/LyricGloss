using System.Windows.Automation;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Lyrics;

namespace UiaProbe;

/// <summary>
/// <c>--panelpath</c>：从歌词面板往上走到窗口，打印每一层是什么。
///
/// **必须在歌词页开着时跑。** 面板在的时候，按 AutomationId 的搜索找到就停；
/// 面板不在时，同一个搜索会把整个窗口从头走到尾（专辑墙、播放列表那些几千项的
/// 虚拟化列表全在里面）。实测 2026-09-12：Apple Music 在我们启动 2 秒内卡死，
/// 界面线程满核空转在 Microsoft.UI.Xaml.dll 里，而那一拍正是面板不在时的整树遍历；
/// 我们退出之后它照样不恢复。
///
/// 往上走（GetParent）只有路径深度那么多次调用，不碰任何兄弟子树。
/// 每一层的兄弟数量是用来估"以后沿这条路往下找要付多少"的：
/// 某一层兄弟特别多，说明那一层就是列表，路径绝不能从那里走。
/// </summary>
internal static class PanelPathProbe
{
    public static void Run(HostArbiter arbiter, LyricSelectors selectors)
    {
        Console.WriteLine("=== 歌词面板路径（--panelpath）===");
        Console.WriteLine("  前提：歌词页必须开着。面板不在时这里会拒绝往下走，免得触发整树遍历。");

        foreach (var host in arbiter.Hosts)
        {
            Console.WriteLine();
            Console.WriteLine($"[{host.Kind}] hwnd=0x{host.Hwnd:X}");

            if (!host.RefreshEligibility())
            {
                Console.WriteLine($"  跳过：{host.IneligibleReason}");
                continue;
            }

            var panel = UiaLyricsReader.FindPanel(host.Window, selectors);
            if (panel is null)
            {
                Console.WriteLine("  找不到面板。");
                continue;
            }

            var chain = new List<AutomationElement>();
            var walker = TreeWalker.ControlViewWalker;
            var current = panel;
            var windowId = host.Window.GetRuntimeId();

            for (var depth = 0; depth < 60 && current is not null; depth++)
            {
                chain.Add(current);
                if (current.GetRuntimeId().SequenceEqual(windowId)) break;
                current = walker.GetParent(current);
            }

            chain.Reverse();
            Console.WriteLine($"  深度 {chain.Count - 1}（不含窗口本身）");

            for (var i = 0; i < chain.Count; i++)
            {
                var element = chain[i];
                string type, cls, id;
                try
                {
                    type = element.Current.ControlType.ProgrammaticName.Replace("ControlType.", "");
                    cls = element.Current.ClassName ?? "";
                    id = element.Current.AutomationId ?? "";
                }
                catch (ElementNotAvailableException)
                {
                    Console.WriteLine($"  {i,2}  <元素已失效>");
                    continue;
                }

                // 兄弟数量：只数父节点的直接子节点，不往下走。
                var siblings = "-";
                if (i > 0)
                {
                    try
                    {
                        siblings = chain[i - 1].FindAll(TreeScope.Children, Condition.TrueCondition).Count.ToString();
                    }
                    catch (ElementNotAvailableException)
                    {
                        siblings = "?";
                    }
                }

                Console.WriteLine($"  {i,2}  {type,-12} class={cls,-28} id={(id.Length > 0 ? id : "—"),-24} 同层 {siblings}");
            }
        }
    }
}
