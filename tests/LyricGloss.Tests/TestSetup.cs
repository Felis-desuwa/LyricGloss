using System.Runtime.CompilerServices;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Translation;

namespace LyricGloss.Tests;

/// <summary>
/// 测试跑起来之前先把诊断日志关掉，并且不让测试碰用户的开机自启注册表与真实的 cache.db。
///
/// <c>Log</c> 写的是固定路径 <c>%LOCALAPPDATA%\LyricGloss\lyricgloss.log</c> ——
/// 也就是用户排障时要看的那一份。测试里那些假指纹（FP-A / FP-MINI …）混进去之后，
/// 真实的时间线会被切得七零八落，而排障的第一步恰恰是读这个文件。
/// </summary>
internal static class TestSetup
{
    internal static readonly Func<ModelListRequest, CancellationToken, Task<ModelList>> NoModels =
        (_, _) => Task.FromResult(ModelList.Failed("测试里不联网"));

    [ModuleInitializer]
    internal static void Initialize()
    {
        Log.SetEnabled(false);

        // **光关开关不够。** 构造 SettingsWindow 时会按一份默认配置调
        // Log.SetEnabled(true)，于是后面跑的测试照样往用户的真实日志里写 ——
        // 实测 2026-09-12：lyricgloss.prev.log 末尾混进了一串 FP-A / FP-MINI，
        // 时间正好是跑测试的那几秒，而那份 prev 正是用来查 Apple Music 卡死的证据。
        // 路径直接指到临时目录，谁再把开关打开都写不进去。
        Log.UsePathForTests(System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "lyricgloss-tests-" + Environment.ProcessId, "lyricgloss.log"));

        // 同一类问题的第三处：真实的 cache.db。设置窗口一构造就按 TranslationCache.DefaultPath 开库读用量，
        // 而开库本身会跑建表 / 迁移 —— 实测 2026-09-22 跑完一遍测试，用户真实的库里多了两张空表。
        // 指到每个测试进程一份的临时库。要读真实库的测试（环境变量开关、拷副本）自己拼路径，不走 DefaultPath。
        TranslationCache.UsePathForTests(System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "lyricgloss-tests-" + Environment.ProcessId, "cache.db"));

        // 第四处：settings.json。「藏起 Apple Music」「点叉收起歌词条」的测试会走到 AppSettings.Save，
        // 而那份文件里存着用户此刻是不是藏着 Apple Music、原位在哪 —— 写坏了就是一个找不回来的窗口。
        // 测试自己的配置各设 StorePath（并行的测试类不写同一个文件）；这一行兜住忘了设的。
        LyricGloss.Settings.AppSettings.UsePathForTests(System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "lyricgloss-tests-" + Environment.ProcessId, "settings.json"));

        // 同一类问题的另一处：设置窗口关窗时写开机自启注册表（HKCU\...\Run），而没 Show 过的窗口
        // Close() 照样触发 Closed。测试配置的 StartWithWindows 都是 false，于是每条构造再关闭设置窗口的测试
        // 都会删掉开发者真实的自启项（换成 true 的话则会把 testhost.exe 写进去）。
        LyricGloss.SettingsWindow.AutoStartWriter = _ => { };

        // 「翻译」页一打开就会向服务商要模型列表。测试不联网：默认给一个失败，要看列表的测试自己换。
        LyricGloss.SettingsWindow.FetchModels = NoModels;

        // 清完缓存会刷新左栏的状态卡，那要走 UIA 去找 Apple Music —— 测试不许碰用户正开着的那个窗口。
        LyricGloss.SettingsWindow.ProbeStatus = () => Task.FromResult((false, -1));
    }
}
