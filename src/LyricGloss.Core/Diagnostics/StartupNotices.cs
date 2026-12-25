namespace LyricGloss.Core.Diagnostics;

/// <summary>
/// 启动时要跟用户说的几件事合成一条气泡。
///
/// 托盘气泡是后一条顶掉前一条的：设置文件坏了、数据库重建过、「显示译文」关着，各弹各的就只看得见最后一条，
/// 而最要紧的（API Key 要重填）恰恰是最先说的那条。
/// </summary>
public static class StartupNotices
{
    /// <summary>系统气泡正文的上限（NOTIFYICONDATA.szInfo 256 个字，含结尾的 0），超出的会被悄悄截掉。</summary>
    public const int MaxLength = 255;

    /// <summary>
    /// 按传进来的先后排（要紧的放前面），空的跳过，一条一行。全空返回 null。
    /// 放不下时整条不放、末尾说还有几条在日志里 —— 截半句话的话，丢的多半是「要做什么」那一截。
    /// </summary>
    public static string? Compose(params IEnumerable<string?> messages)
    {
        var all = messages.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m!.Trim()).ToList();
        if (all.Count == 0) return null;

        var whole = string.Join('\n', all);
        if (whole.Length <= MaxLength) return whole;

        var shown = new List<string>();
        var length = 0;
        foreach (var message in all)
        {
            var tail = Tail(all.Count - shown.Count - 1);
            if (length + message.Length + 1 + tail.Length > MaxLength) break;
            shown.Add(message);
            length += message.Length + 1;
        }

        // 第一条自己就放不下：只好截它，别一条都不说。
        if (shown.Count == 0)
        {
            var rest = all.Count > 1 ? "\n" + Tail(all.Count - 1) : string.Empty;
            return all[0][..(MaxLength - rest.Length - 1)] + "…" + rest;
        }

        return string.Join('\n', shown) + "\n" + Tail(all.Count - shown.Count);
    }

    private static string Tail(int count) => $"还有 {count} 条提示，见日志。";
}
