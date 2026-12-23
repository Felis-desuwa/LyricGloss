namespace LyricGloss.Settings;

/// <summary>
/// 设置窗口的页。宿主用它把窗口直接打开到某一页（深链接）：
/// 歌词条上的齿轮 → <see cref="Bar"/>；托盘与热键 → 本进程里上次停留的那一页。
///
/// 原来三个入口一律落在「翻译」页 —— 从歌词条点齿轮，第一眼看到的是 Ollama 地址。
/// </summary>
public enum SettingsPage
{
    General,
    Translation,
    Overlay,
    Bar,
    Hotkeys,
    Diagnostics,
}
