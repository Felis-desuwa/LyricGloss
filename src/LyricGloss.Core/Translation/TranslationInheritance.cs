namespace LyricGloss.Core.Translation;

/// <summary>
/// 把已经译好的译文按**原文逐字相同**迁移到另一份指纹的歌词上。
///
/// 存在的理由是主窗口与迷你播放器的歌词行数并不一致（实测同一首歌 58 行 vs 57 行），
/// 于是两边的 <c>DocFingerprint</c> 天然不同。切到迷你播放器时旧译文整份失效，
/// 程序会按新指纹重新发起一次整曲翻译 —— 用户看到的就是"点完迷你播放器要等好几秒
/// 译文才出现"，那几秒全部是模型的往返时间，与采集、仲裁、渲染都无关。
///
/// 这里**没有**放松零容错行对齐：渲染路径原本就要求
/// <c>translationSource[i] == snapshot.Lines[i].Text</c> 逐字相同才肯显示，
/// 迁移用的正是同一个判据，只是把它从"按下标比"改成"按文本查"。
/// 一行译文能被迁移过来，当且仅当它的原文与新歌词里那一行一模一样。
/// </summary>
public static class TranslationInheritance
{
    /// <summary>
    /// 认定"这是同一首歌的另一份排版"所需的最低迁移比例。
    ///
    /// 没有这道闸的话，两首毫不相干的歌只要共用一句 "Oh oh oh" 就会被判定为可迁移，
    /// 于是整份译文以一行命中的姿态被采纳、其余全标缺失，白白多走一趟补译。
    /// 主窗口与迷你播放器之间的实际重合度在 95% 以上，0.6 留了充足余量。
    /// </summary>
    private const double MinAdoptRatio = 0.6;

    /// <summary>迁移至少要够到这么多行才有意义。</summary>
    private const int MinAdoptLines = 2;

    /// <summary>
    /// 尝试迁移，**先看两边是不是同一种目标语言**：不是就不迁移，照常重翻。
    ///
    /// 迁移过来的译文会按新指纹再存一份。原来这里不看语言，存的时候用的又是设置里此刻的值：
    /// 手上是简体译文、设置已经切到繁體时，在主窗口与迷你播放器之间切一次，简体就存成了繁體的。
    /// </summary>
    /// <param name="previousStamp">手上那份是按什么翻的。</param>
    /// <param name="wanted">现在要的是按什么翻的。</param>
    public static TranslationResult? Inherit(
        TranslationResult previous,
        IReadOnlyList<string> previousSource,
        TranslationStamp previousStamp,
        string newFingerprint,
        IReadOnlyList<string> newSource,
        TranslationStamp wanted) =>
        previousStamp.CanCarryOverTo(wanted) ? Inherit(previous, previousSource, newFingerprint, newSource) : null;

    /// <summary>
    /// 尝试迁移（只看原文，不看语言 —— 程序里一律走上面那个）。不成立时返回 null，调用方照常走正常的翻译流程。
    ///
    /// 返回的结果可能是不完整的（<see cref="TranslationResult.MissingIndices"/> 非空）：
    /// 那表示新歌词里多出来的行在旧译文里查不到，交给既有的补译路径去补，
    /// 而不是为了这几行把整首重翻一遍。
    /// </summary>
    internal static TranslationResult? Inherit(
        TranslationResult previous,
        IReadOnlyList<string> previousSource,
        string newFingerprint,
        IReadOnlyList<string> newSource)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(previousSource);
        ArgumentNullException.ThrowIfNull(newSource);

        if (newSource.Count == 0) return null;
        if (newFingerprint.Length == 0) return null;

        // 指纹相同就不该走到这里；真走到了说明调用方状态错乱，宁可不迁移。
        if (string.Equals(newFingerprint, previous.DocFingerprint, StringComparison.Ordinal)) return null;

        // 译文数组与它的原文数组必须严格等长，否则下面按下标取原文就是在错位。
        if (previous.Lines.Count == 0 || previous.Lines.Count != previousSource.Count) return null;

        var resolved = BuildLookup(previous, previousSource);
        if (resolved.Count == 0) return null;

        var lines = new string[newSource.Count];
        var missing = new List<int>();
        var candidates = 0;
        var adopted = 0;

        for (var i = 0; i < newSource.Count; i++)
        {
            var text = newSource[i];

            // 空行不需要译文，也不该算进重合度的分母 —— 它在哪首歌里都成立，没有区分力。
            if (text.Length == 0)
            {
                lines[i] = string.Empty;
                continue;
            }

            candidates++;

            if (resolved.TryGetValue(text, out var translation))
            {
                lines[i] = translation;
                adopted++;
                continue;
            }

            lines[i] = string.Empty;
            missing.Add(i);
        }

        if (candidates == 0 || adopted < MinAdoptLines) return null;
        if ((double)adopted / candidates < MinAdoptRatio) return null;

        // Usage 归零：这份译文一个 token 都没花，累计用量统计里不该再记一遍。
        return new TranslationResult(newFingerprint, lines, previous.Engine, missing, TokenUsage.None);
    }

    /// <summary>
    /// 原文 → 译文。只收"已经有结论"的行。
    ///
    /// 空译文有两种含义：判定为已是中文/纯语气词（结论就是不显示，可以迁移），
    /// 以及需译却没译出来（记在 MissingIndices 里，不能迁移，否则缺失状态会被抹掉，
    /// 那几行从此永远不会再补）。这里靠 MissingIndices 把两者分开。
    ///
    /// 同一句原文重复出现时只取第一次的译文。这不构成错位 ——
    /// 取到的仍然是**这句原文**的译文，只是可能来自副歌的另一次出现。
    /// </summary>
    private static Dictionary<string, string> BuildLookup(
        TranslationResult previous, IReadOnlyList<string> previousSource)
    {
        var missing = previous.MissingIndices.Count == 0
            ? null
            : new HashSet<int>(previous.MissingIndices);

        var lookup = new Dictionary<string, string>(previousSource.Count, StringComparer.Ordinal);
        for (var i = 0; i < previousSource.Count; i++)
        {
            var text = previousSource[i];
            if (text.Length == 0) continue;
            if (missing is not null && missing.Contains(i)) continue;

            lookup.TryAdd(text, previous.Lines[i]);
        }

        return lookup;
    }
}
