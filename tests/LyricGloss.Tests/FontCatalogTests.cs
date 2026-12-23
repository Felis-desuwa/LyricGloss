using LyricGloss.Settings;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 字体表的往返测试。
///
/// 界面上显示中文名（楷体），配置里存族名（KaiTi），两者转换错一次，
/// 表现就是"设置里选的字体保存后变回默认" —— 这类错很难在使用中定位。
/// </summary>
public class FontCatalogTests
{
    [Fact]
    public void 至少列得出一款字体()
    {
        Assert.NotEmpty(Run(() => FontCatalog.Installed));
    }

    [Fact]
    public void 显示名与族名可以来回换()
    {
        var choice = Run(() => FontCatalog.Installed[0]);

        Assert.Equal(choice.Family, FontCatalog.ToFamily(choice.Display));
        Assert.Equal(choice.Display, FontCatalog.ToDisplay(choice.Family));
    }

    [Fact]
    public void 认得出没装的预设字体()
    {
        // 从别的机器同步过来的配置可能带着本机没有的字体，
        // 至少要显示成中文名，而不是甩一串英文族名给用户。
        Assert.Equal("华文行楷", Run(() => FontCatalog.ToDisplay("STXingkai")));
    }

    [Fact]
    public void 认不出的名字原样保留()
    {
        Assert.Equal("Some Unknown Font", Run(() => FontCatalog.ToFamily("Some Unknown Font")));
    }

    /// <summary>
    /// 枚举系统字体要走 WPF 的字体栈，只能在 STA 线程上跑。xunit 默认是 MTA。
    /// 走 <see cref="StaThread"/> 那把全进程的锁：凡是在 STA 线程上碰 WPF 的都排这一队，不单开口子（见那边的注释）。
    /// </summary>
    private static T Run<T>(Func<T> action) => StaThread.Call(action);
}
