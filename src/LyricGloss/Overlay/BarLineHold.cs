namespace LyricGloss.Overlay;

/// <summary>
/// 歌词条上「两句之间停在刚唱过的那一句」的规则。控制器那边的来龙去脉见 <c>ApplyBarHold</c>。
///
/// 单独成类是为了能测：它错了不报错 —— 放得太早，句间又会跳回歌名；
/// 放得太晚，跳转之后会把一句早就无关的旧词挂在那里。
/// </summary>
internal sealed class BarLineHold
{
    public int Index { get; private set; } = -1;

    public string Fingerprint { get; private set; } = string.Empty;

    /// <summary>
    /// 这一拍该显示第几行。
    /// </summary>
    /// <param name="current">实时判出来的行，-1 = 判不出。</param>
    /// <param name="fingerprint">这一拍快照的指纹。</param>
    /// <param name="lineCount">这一拍快照的行数。</param>
    /// <param name="archiveMovedPast">
    /// 本机档案是否确定已经唱过了第 N 行。只在真要沿用时才问 —— 它要查档案、算位置。
    /// </param>
    public int Resolve(int current, string fingerprint, int lineCount, Func<int, bool> archiveMovedPast)
    {
        if (current >= 0)
        {
            Index = current;
            Fingerprint = fingerprint;
            return current;
        }

        if (Index < 0) return -1;
        if (!string.Equals(Fingerprint, fingerprint, StringComparison.Ordinal)) return -1;
        if (Index >= lineCount) return -1;
        if (archiveMovedPast(Index)) return -1;

        return Index;
    }

    public void Clear()
    {
        Index = -1;
        Fingerprint = string.Empty;
    }
}
