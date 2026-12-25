namespace LyricGloss.Core.Interop;

/// <summary>
/// 像素判出来的「最深那一行」要不要采信：**按行号的连续性挑**，不让一拍的错判跳到远处去。
/// 纯状态 + 外面给的钟（毫秒），只在采集线程上用；<see cref="HighlightDetector"/> 每拍调一次。
///
/// 为什么要它（日志实测 2026-12-05，Apple Music 1.1792）：最深的那一块有时落在**别的行**的矩形里，比值、深度和真高亮一模一样：
/// <list type="bullet">
///   <item>逐字歌词每换一句，都有一到三拍判成「新的那一句 + 8」（7 → 15 → 7、8 → 16 → 8 … 29 → 38 → 30），
///         3 分钟里 24 次、每次 0.26–0.79 秒。歌词条上就是换句之前闪出一句别处的歌词，
///         主歌时那句恰好是副歌（红的）、副歌时恰好是主歌（白的）—— 用户报的「每次下一句之前都闪一句随机歌词」；</item>
///   <item>逐行歌词也有（旧日志 1645 拍里 116 次，+8 / −7 最多）；间奏时还会整段停在「上一句 + 8」上十几秒；</item>
///   <item>指针在面板上滚动浏览时，比值 1.6 上下、判到哪一行都有。</item>
/// </list>
/// 前两种的成因 2026-12-24 查清了：右下角浮着的「歌词选项」按钮和当前行一样黑，现在量之前就抠掉（<see cref="LyricOverlays"/>）。
/// 这一层留着挡剩下的（滚动浏览、动画途中），只按行号挡：
/// <list type="number">
///   <item>最深的是上一次采信的那一行或它的下一行 → 照收（正常唱下去永远走这一条，与加它之前逐位相同）；</item>
///   <item>最深的在别处，而下一行 / 上一次那一行**自己也够格**（比值过门槛）→ 取下一行 / 留在上一次那一行。
///         **最多这样 <see cref="ConfirmMs"/>**：最深的一直在别处、还一句句往下走，错的就是手上这一行。原来没有这个上限，
///         参照错到按钮压着的那一行上之后（它每一拍都够格），「下一行也够格」让它跟着真的那一句一路错下去，25 秒才出来；</item>
///   <item>都不够格 → 这一拍判不出（-1，歌词条停在刚唱过的那一句，只滞后）；同一处（或从那里顺着往下走）连续站满
///         <see cref="ConfirmMs"/> 才认这次跳转。实测的错判最长 0.79 秒；
///         **指针在歌词面板里时一律不认跳转** —— 点歌词跳转走的是 <c>afterJump</c>，这时候的跳行只会是浏览造成的错判。</item>
///   <item>这样认下的跳转是**暂定的**：<see cref="TentativeMs"/> 内最深的回到跳转前那一行起的两行之内，立刻改回去。
///         逐行歌词的间奏会整段停在「上一句 + 8」上十几秒（站得稳，挡不住），等下一句开唱时最深的回到「上一句 + 1」——
///         不立刻改回去的话，又要按跳转再等 <see cref="ConfirmMs"/>，错的那句多挂 1.5 秒。真跳过去了的话，跳转前那一带不会再是最深的。</item>
/// </list>
/// 真的跳转（拖进度条、点歌词、切歌、单曲循环回开头）有 <c>afterJump</c>（SMTC 位置跳变 / 面板点击 / 换歌都进急速档）：
/// 那一拍之后 <see cref="JumpGraceMs"/> 内照原来的办法直接采信最深的那一行。SMTC 没报出来的跳转晚 <see cref="ConfirmMs"/> 才跟上 —— 滞后的一侧。
///
/// **这不是「只能前进」的棘轮**：往回跳、单曲循环照样认，只是要么有跳转信号、要么站稳了才认。
/// </summary>
public sealed class HighlightContinuity
{
    /// <summary>跳到别处要连续站稳这么久才认。实测的错判最长 791ms（逐字歌词换句时三拍），留一倍余量。</summary>
    public const long ConfirmMs = 1_500;

    /// <summary>同时至少要这么多拍（急速档 50ms 一拍时 1.5 秒早就够了拍数，常态档 200ms 一拍时时长先到）。</summary>
    public const int ConfirmTicks = 3;

    /// <summary>有跳转信号之后这么久里，照原来的办法直接采信最深的那一行（跳过去之后头一两拍还可能判到别处，要能马上改回来）。</summary>
    public const long JumpGraceMs = 1_500;

    /// <summary>
    /// 这么久没被调过（歌词页关了 / 换了宿主，采集没在判高亮）就把上一次采信的那一行忘掉：
    /// 重新打开时已经唱到别处，拿关掉之前那一行当参照，正确的那一行反倒成了「跳转」。空闲档 1 秒一拍，取它的三倍。
    /// </summary>
    public const long ForgetAfterMs = 3_000;

    /// <summary>没有跳转信号、靠站稳认下的跳转，这么久里还许改回跳转前那一带。旧日志里间奏的错判最长约 14 秒，取一倍多。</summary>
    public const long TentativeMs = 30_000;

    /// <summary>刚往下走了一行、最深的这么快又回到上一行，而新的那行自己不够格：刚才那一下走早了，退回去。实测隔一拍（240ms）。</summary>
    public const long StepBackMs = 1_000;

    private int _accepted = -1;
    private long _steppedAtMs = long.MinValue;
    private int _tentativeFrom = -1;
    private long _tentativeAtMs;
    private long _lastCallMs = long.MinValue;
    private long _jumpUntilMs = long.MinValue;
    private int _pending = -1;
    private long _pendingSinceMs;
    private int _pendingTicks;

    /// <summary>上一次采信的行（-1 = 没有参照）。测试与诊断用。</summary>
    public int Accepted => _accepted;

    /// <summary>换歌了（指纹变了）：参照作废。</summary>
    public void Reset()
    {
        _accepted = -1;
        _tentativeFrom = -1;
        _steppedAtMs = long.MinValue;
        ClearPending();
    }

    /// <summary>这一拍采信哪一行。</summary>
    /// <param name="best">像素判出来、过了门槛的最深那一行；判不出是 -1。</param>
    /// <param name="passes">某一行自己过不过门槛（比值 ≥ 门槛、深度 ≥ 下限；指针底下那一行不参加，永远 false）。</param>
    /// <param name="afterJump">刚发生过跳转（急速档开着）。</param>
    /// <param name="pointerInPanel">鼠标指针在歌词面板里。</param>
    /// <param name="note">这一拍改了结论时说一句为什么（写进诊断日志；只有行号与毫秒）。没改是 null。</param>
    public int Choose(int best, Func<int, bool> passes, bool afterJump, bool pointerInPanel, long nowMs, out string? note)
    {
        ArgumentNullException.ThrowIfNull(passes);
        note = null;

        if (_lastCallMs != long.MinValue && nowMs - _lastCallMs > ForgetAfterMs) Reset();
        _lastCallMs = nowMs;

        if (afterJump) _jumpUntilMs = nowMs + JumpGraceMs;
        if (_tentativeFrom >= 0 && (afterJump || nowMs - _tentativeAtMs > TentativeMs)) _tentativeFrom = -1;

        if (best < 0)
        {
            ClearPending();
            return -1;
        }

        // 没有参照（刚开始、换了歌、刚打开歌词页）或刚跳转过：照原来的办法。
        if (_accepted < 0 || nowMs < _jumpUntilMs)
        {
            ClearPending();
            _tentativeFrom = -1;
            _accepted = best;
            return best;
        }

        if (best == _accepted || best == _accepted + 1)
        {
            ClearPending();
            if (best > _accepted) _steppedAtMs = nowMs;
            _accepted = best;
            return best;
        }

        // 长间奏一开始，歌词往上滚的那一瞬，行的位置已经是新的、画面还是旧的，刚唱完的那句落在下一行的位置里（2026-12-24 日志）。
        // 下一拍它就回来了（正在变淡）。不退的话，整段间奏歌词条都挂着还没唱的那句 —— 那次早了 19 秒。
        if (best == _accepted - 1 && _steppedAtMs != long.MinValue && nowMs - _steppedAtMs <= StepBackMs && !passes(_accepted))
        {
            ClearPending();
            note = $"{_accepted} 走早了，退回 {best}";
            _steppedAtMs = long.MinValue;
            _accepted = best;
            return best;
        }

        // 上一次是靠站稳认下的跳转，现在最深的回到了跳转前那一带：那次是错判（间奏），立刻改回来。
        if (_tentativeFrom >= 0 && best >= _tentativeFrom && best <= _tentativeFrom + 2)
        {
            ClearPending();
            note = $"回到跳转前那一带 {best}（{_accepted} 是错判）";
            _tentativeFrom = -1;
            _accepted = best;
            return best;
        }

        // 最深的在别处。同一处，或从那一处顺着往下走（错判站不稳；真唱到那儿了照样一句句往下唱）：接着计时。
        if (_pending >= 0 && (best == _pending || best == _pending + 1))
        {
            _pending = best;
            _pendingTicks++;
        }
        else
        {
            _pending = best;
            _pendingSinceMs = nowMs;
            _pendingTicks = 1;
        }

        var waited = nowMs - _pendingSinceMs;
        var steady = !pointerInPanel && waited >= ConfirmMs && _pendingTicks >= ConfirmTicks;

        // 下一行自己也够格就是它（换句那一拍新的一句刚起头、深度还浅）；上一次那一行还够格就留着（还没唱完 / 正在淡出）。
        var next = passes(_accepted + 1);
        var current = passes(_accepted);
        if (next && !steady)
        {
            note = $"最深行 {best} 离上一行 {_accepted} 太远，取下一行 {_accepted + 1}";
            _accepted++;
            return _accepted;
        }

        if (current && !steady)
        {
            note = $"最深行 {best} 离上一行 {_accepted} 太远，留在 {_accepted}";
            return _accepted;
        }

        if (pointerInPanel)
        {
            ClearPending();
            note = $"最深行 {best} 离上一行 {_accepted} 太远，指针在歌词面板里，不认跳行";
            return -1;
        }

        if (steady)
        {
            note = $"跳到 {best}（离上一行 {_accepted}，站稳 {waited}ms）";
            ClearPending();

            // 手上那一行还够格却不是最深的：错的是它，不留「改回去」的路 —— 留了就会又被它拉回去。
            _tentativeFrom = next || current ? -1 : _accepted;
            _tentativeAtMs = nowMs;
            _accepted = best;
            return best;
        }

        note = $"最深行 {best} 离上一行 {_accepted} 太远，待确认 {waited}ms";
        return -1;
    }

    private void ClearPending()
    {
        _pending = -1;
        _pendingTicks = 0;
    }
}
