namespace LyricGloss.Bar;

/// <summary>
/// 歌词条在某个尺寸下的排版规格。纯数据、纯函数算出来，不碰任何控件 ——
/// 这样"拉窄之后先收哪一样"这件事能被直接测到，不必渲染一遍再肉眼看。
///
/// 让位顺序是刻意的：**译文永远最后被砍**。它是这个程序存在的理由，
/// 一个没有译文的歌词条还不如没有。往上依次是原文、歌名、艺人/专辑。
///
/// 宽度分五档（tier 4→0）：超宽 ≥1300｜宽 ≥1100｜标准 ≥520｜紧凑 ≥360｜迷你 &lt;360。
/// 高度分三档：极矮 &lt;120｜常态 120–190｜高 ≥190。
/// **1100 以下那三档（tier 0/1/2）的产出与加宽档之前逐个数字一致** ——
/// 阶梯只加两级，不重排已有的三级。三区分栏、控制带、并排、上一句只在加宽档里出现，
/// 而且**不是一过 1100 就分**：见 <see cref="ThreeZone"/> 与 <see cref="LyricWidth"/>。
/// </summary>
/// <param name="ThreeZone">
/// 三区分栏：左 封面 + 曲目｜中 歌词｜右 控制带。
/// 1700x128 这种窗口上，单栏排版会把短句挤在最左边、右侧七成宽度整片空着 ——
/// 这个标志就是告诉渲染层"横向铺开，别再堆成一列"。
///
/// **只在居中的中列不比门槛处的堆叠档给歌词的宽度窄时才成立**（<see cref="SplitsAt"/>）。
/// 原来一过 <see cref="BandWidth"/> 就分：两侧各留 <see cref="SideZoneMin"/>（约 260）之后，
/// 中列在 1122 宽处只剩 443–526，而 1099 宽的堆叠档给封面右边整列 927–985 ——
/// 门槛两侧给歌词的宽度差一倍，长句被截成「…」、左右两区空着一大片，
/// 用户反馈「显示区域自适应怎么失效了」（2026-11-24，1122×134、字号 20）。
/// 在 1100 处根本凑不出连续：控制带要占 242、还不能压着歌词，居中的中列再宽也宽不过
/// 「窗口 − 封面 − 2×控制带」。所以先堆叠，等中列自己长到那个宽度再分。
/// </param>
/// <param name="ControlBand">
/// 传输按钮（上一曲/播放/下一曲）与窗口按钮（眼睛/锁/齿轮/叉）合成一条右侧控制带。
/// 恒等于 <see cref="ThreeZone"/>：宽到要分栏，那些按钮就该收进右栏成为一条带，
/// 而不是继续浮在歌词上方。单独留一个字段是为了让渲染层读起来是"要不要画控制带"，
/// 而不是绕着"要不要分栏"去推。
/// </param>
/// <param name="SideBySide">
/// 原文与译文并排，不上下叠。
/// 高度放不下两行时，别处的让位顺序是**砍掉原文**；但宽度富余的时候没必要砍 ——
/// 横过来排，两样都留得住。这是整套排版里**唯一**一处把原文和译文并排的地方，
/// 别把它推广到窄档：窄条上并排等于两边各留半句，两个信息都读不全。
/// </param>
/// <param name="ShowPrevious">
/// 中轴上多显示一行「上一句」。拉高之后多出来的那一行给它。
///
/// **绝不能改成「下一句」。** 下一句要按时间轴预测现在唱到第几行，
/// 那是 README 三条硬约束里明令禁止的（禁止预测性切换）——
/// 上一句是已经观测到的事实，下一句是猜的。这两者在界面上只差一个词，
/// 在正确性上是两件完全不同的事。
/// </param>
/// <param name="PreviousSize">
/// 「上一句」的字号，= <c>OriginalSize * 0.77</c>；不显示时为 0。
/// 它是背景信息不是主角，明显小于原文才不会跟当前行抢注意力。
/// </param>
/// <param name="WindowButtonSize">眼睛 / 锁 / 齿轮 / 叉的边长。tier 0–3 是 24（现状），超宽档给 26。</param>
/// <param name="SideZoneMin">
/// 三区档下左右两栏各自**至少**要占的宽度（堆叠档为 0）。
///
/// 中列是 <c>Auto</c>，它会一直吃到自己的 MaxWidth 为止；渲染层必须拿这个数
/// 把中列封顶（<c>可用宽 - 2×SideZoneMin - 2×中区留白</c>），否则星列会被挤到
/// 比控制带还窄，而右对齐的控制带就朝左溢出、整段盖在歌词上。
/// 那是实测出来的 bug，不是理论风险。
/// </param>
/// <param name="MediaButtonSize">
/// 上一曲 / 播放 / 下一曲的边长。tier 0–2 是 26（现状），宽档 28，超宽档 30。
/// 比窗口按钮大一圈是刻意的：它们是这个条子上最常按的东西。
/// </param>
/// <param name="LyricWidth">
/// 给歌词（原文 / 译文 / 上一句）的宽度上限。**随窗口宽度连续、不减**，这是这个字段存在的理由。
///
/// 三段：
/// · 宽 &lt; <see cref="BandWidth"/>：堆叠档，封面右边那一整列（= 原来的排法，一个数没变）；
/// · 宽 ≥ <see cref="BandWidth"/> 但还没分三区：仍是堆叠档，歌词列**停在门槛那一刻的宽度**
///   （<see cref="LyricHeld"/>）—— 不停的话它会接着长，分三区那一下又是一次断崖；
/// · 三区档：居中中列的上限 = 可用宽 − 2×<see cref="SideZoneMin"/> − 2×<see cref="CenterGutter"/>。
///   分三区时它恰好追上第二段那个数，所以接得上。
///
/// 原来三区档还有一条「≤ 窗宽 52%」的上限，去掉了：有它的话中列要到 1785–1897 才追得上，
/// 1100 以上大半段都只能堆叠；没它是 1591–1703（高 96–200）。两侧照样各留 <see cref="SideZoneMin"/>，
/// 中区霸占不了整条。
/// </param>
/// <param name="LyricHeld">
/// 堆叠档里歌词列比它所在那一列窄（第二段）。渲染层只在这时给歌词区设上限并左对齐 ——
/// 1100 以下不设，免得布局取整让上限比实际列宽差零点几、把一句恰好放得下的歌词挤成省略号。
/// </param>
/// <param name="CenterGutter">三区档中区左右各留多宽（= 列间距 × 1.6）；堆叠档为 0。</param>
public sealed record BarLayout(
    double Padding,
    double CoverSize,
    double CoverRadius,
    double ColumnGap,
    double RowGap,
    bool ShowTitle,
    bool ShowMeta,
    bool ShowAlbum,
    bool ShowOriginal,
    bool ShowNotice,
    bool ShowMediaControls,
    double TitleSize,
    double MetaSize,
    double OriginalSize,
    double TranslationSize,
    int OriginalMaxLines,
    int TranslationMaxLines,
    int NoticeMaxLines,
    bool ThreeZone,
    bool ControlBand,
    bool SideBySide,
    bool ShowPrevious,
    double PreviousSize,
    double WindowButtonSize,
    double MediaButtonSize,
    double SideZoneMin,
    bool ShowRuby = false,
    double RubySize = 0,
    double LyricWidth = double.PositiveInfinity,
    bool LyricHeld = false,
    double CenterGutter = 0)
{
    /// <summary>
    /// 罗马音字号 = 原文字号 × 0.56，行高 = 字号 × 1.2，与原文之间 1px —— 逐位照设计稿「歌词条 · 罗马音」C。
    /// </summary>
    public const double RubyScale = 0.56;

    public const double RubyLineFactor = 1.2;

    public const double RubyGap = 1;

    /// <summary>原文头上那一条罗马音占多高（含与原文之间那 1px）。与渲染层 <c>RubyLineView</c> 用的是同一个式子。</summary>
    public static double RubyBand(double rubySize) => (rubySize * RubyLineFactor) + RubyGap;
    /// <summary>三档宽度的分界。宽的放得下三行元信息，窄的只剩歌名。</summary>
    public const double WideWidth = 520;
    public const double MediumWidth = 360;

    /// <summary>
    /// 超宽档的下界。到这个宽度已经不是"放得下"的问题，而是"再不铺开就全是空白"，
    /// 所以这一档同时放大字号、放大封面、放大按钮。
    /// </summary>
    public const double UltraWidth = 1300;

    /// <summary>
    /// 宽档的下界（字号放大 6%、传输按钮 28），也是**堆叠档的歌词列停止变宽**的地方
    /// （<see cref="LyricWidth"/> 第二段），**三区分栏最早**从这里起 —— 实际从哪里起看 <see cref="SplitsAt"/>。
    /// 低于它就老老实实单栏排：右栏要装下三个传输键加四个窗口键，
    /// 再窄就只能挤掉中轴的歌词 —— 那是本末倒置。
    ///
    /// **这个数是量出来的。** 第一版拍了 860，实测（离屏扫 820→1700，逐档记三个区的
    /// 左右边界）发现 860–1020 之间控制带整段压在歌词上，860 处重叠达 59px，
    /// 拖动时重叠量跟着宽度连续变，看起来就是右边在抽风。
    ///
    /// 反过来算：两侧各要 <see cref="SideZoneMin"/>（宽档 280），中间要留给歌词
    /// 至少 420 才配叫"歌词主场"，加上中区左右留白与 padding，正好落在 1100。
    /// 想调低它，先把 <see cref="SideZoneMin"/> 一起调低，否则重叠会原样回来。
    ///
    /// 「420 才配叫主场」后来被用户推翻了（2026-11-24）：1122 宽时中列 443–526，
    /// 而 1099 宽的堆叠档给歌词 927–985，一跨门槛歌词宽度砍掉一半。现在三区分栏要等中列
    /// 追上堆叠档在这里给的宽度（<see cref="SplitsAt"/>），这个常量只管字号档与歌词列停在哪。
    /// </summary>
    public const double BandWidth = 1100;

    /// <summary>极矮 / 常态的高度分界。低于它，上下两行原本就叠不下。</summary>
    public const double ShortHeight = 120;

    /// <summary>常态 / 高的高度分界。到这个高度多出来的那一行才拿去显示上一句。</summary>
    public const double TallHeight = 190;

    /// <summary>
    /// 行高系数。
    ///
    /// **渲染层必须把它显式写进 TextBlock.LineHeight。** 不写的话行高由字体自然度量决定，
    /// 中日文字体给的行盒比这个数大，于是这里算出"放得下"、实际却被切掉半行 ——
    /// 离屏目检时窄档下的译文正是这么少了一截。
    /// 写死之后这里的估算就是精确值，不是估算。
    /// </summary>
    public const double LineHeightFactor = 1.4;

    /// <summary>
    /// 卡片四周留给投影的那一圈，XAML 里是 <c>Root</c> 的 <c>Margin="6"</c>。
    ///
    /// **必须从可用高度里扣掉。** 这一圈不是内容区，可窗口的 ActualHeight 把它算在内 ——
    /// 不扣就等于每一档都凭空多出 12px，而多出来的那点正好够让排版以为再塞得下一行。
    /// 离屏目检 380x120 抓到的就是这个：算出来放得下，画出来译文被切掉半行。
    ///
    /// 改 XAML 里那个 Margin 就要同步改这里，两处是同一个数。
    /// </summary>
    public const double PlateInset = 6;

    /// <param name="hasLyric">
    /// 这一帧有没有歌词。没有的时候整套排版换一个重心：歌名放大当主角，
    /// 空出来的位置给"为什么没有歌词"那句提示 —— 只有歌名加一大片留白的卡片，
    /// 看起来就是坏了。
    /// </param>
    /// <param name="wantsRuby">
    /// 这首在标罗马音（帧上 <c>Ruby</c> 不是 null）。罗马音排在原文（与上一句）之后、曲名之前：
    /// 放不下的时候先收曲名 ——「逐词对齐」本来就是为了看读法，曲名收了「喜爱」星会挪到原文末尾。
    /// 并排档（极矮）不标：那一档原文与译文挤在一行里，头上再顶一条就不是「极矮」了。
    /// 不标的时候（默认）产出与加罗马音之前逐位相同。
    /// </param>
    public static BarLayout For(double width, double height, double fontSize, bool hasLyric = true, bool wantsRuby = false)
    {
        if (!double.IsFinite(width) || width <= 0) width = MediumWidth;
        if (!double.IsFinite(height) || height <= 0) height = 148;
        if (!double.IsFinite(fontSize) || fontSize <= 0) fontSize = 17;

        var tier = width >= UltraWidth ? 4
            : width >= BandWidth ? 3
            : width >= WideWidth ? 2
            : width >= MediumWidth ? 1
            : 0;

        // padding / columnGap / 封面上限这三样**必须随宽度连续**，不能按档跳。
        //
        // 它们全都进 available（= 高 - 投影留白 - 上下 padding），而封面是
        // Min(上限, available) —— 三个当中任何一个跳一下，封面就跟着跳一下。
        // 真机反馈原话：「这个封面的缩放不够平滑一格一格的」。
        //
        // 折线的拐点仍然是原来那五档的取值，所以每个门槛**上**的取值一个没变，
        // 只是中间原本的平台被填成了斜坡。
        var padding = Ramp(width, 11, 14, 18, 20, 24, 24);
        var columnGap = Ramp(width, 10, 12, 16, 18, 22, 22);
        var rowGap = tier >= 2 ? 5d : 3d;

        // 字号档位系数。宽档上字号不跟着涨的话，一条 1700px 的卡片里那点字会显得像误触缩小了。
        // **tier 0/1/2 必须是 1.0** —— 只要这里不是 1，下三档的每一个字号都会跟着漂。
        var scale = tier == 4 ? 1.15 : tier == 3 ? 1.06 : 1.0;
        var basis = fontSize * scale;

        var translationSize = basis * 0.86;
        var originalSize = basis;

        // 没有歌词时歌名比歌词还大一点：这时候它就是唯一的主角。
        var titleSize = hasLyric ? basis * 0.88 : basis * 1.18;
        var metaSize = hasLyric ? basis * 0.74 : basis * 0.80;

        var available = height - (PlateInset * 2) - (padding * 2);

        // 封面是正方形，不能高过内容区。太小就干脆不画（下面靠 CoverSize <= 0 判断）。
        //
        // **注意这个 Min 只会让封面变小、永远不会让它变大。** 上限表不加长的话，
        // 1600x150 那种窗口里封面还是 88，上下白白空掉十几像素 —— 那不是"高度不够"，
        // 是这张表压根没为宽窗口准备过更大的一档。前三档的上限与加宽档之前完全一样。
        // 上限本身也是连续的；超过超宽档之后接着缓慢长，封顶 200 ——
        // 再大就不是"卡片上的一张封面"，而是"一张封面旁边挂了几行字"了。
        var cover = CoverFor(width, available);

        // 按钮边长。窗口按钮只在超宽档大一号 —— 它们是低频操作，
        // 跟着涨只会在右上角堆出一片抢眼的图标。
        var windowButton = tier == 4 ? 26d : 24d;
        var mediaButton = tier == 4 ? 30d : tier == 3 ? 28d : 26d;

        // 两侧各自的下限。右边是**算出来的**，不是估的：
        //   传输簇 = 3 颗 + 底衬左右各 2
        //   竖线   = 1 + 左右各 20 的 Margin
        //   窗口簇 = 4 颗 + 眼睛后面 4 + 叉前面 7 + 底衬左右各 3
        // 左边是"封面 + 列间距 + 一个还读得出歌名的宽度"，160 以下歌名会被
        // 省略号截成两三个字，那还不如不显示。
        var rightNeed = (mediaButton * 3) + 4 + 41 + (windowButton * 4) + 11 + 6;
        var leftNeed = cover + columnGap + 160;
        var sideNeed = Math.Max(rightNeed, leftNeed);

        // 给歌词的宽度（见 LyricWidth 的说明）。堆叠档是封面右边那一整列；三区档是居中的中列，
        // 两侧各让出 sideNeed、中区左右各留 gutter（两块内容之间的距离，比 columnGap 宽一点）。
        // 三区档要等中列追上「堆叠档在门槛处给的宽度」才成立 —— 否则一跨门槛歌词宽度砍一半。
        var gutter = columnGap * 1.6;
        var bodyWidth = width - (PlateInset * 2) - (padding * 2);
        var stackedColumn = StackedColumn(bodyWidth, cover, columnGap);
        var centered = Math.Max(240, bodyWidth - (sideNeed * 2) - (gutter * 2));
        var held = StackedColumnAt(BandWidth, height);
        var threeZone = width >= BandWidth && centered >= held;
        var lyricWidth = threeZone ? centered
            : width >= BandWidth ? Math.Min(stackedColumn, held)
            : stackedColumn;
        var lyricHeld = !threeZone && lyricWidth < stackedColumn;
        var sideZoneMin = threeZone ? sideNeed : 0d;

        // 高度放不下两行时，窄档的做法是砍原文；宽档横过来排就都留得住。
        var sideBySide = threeZone && height < ShortHeight;

        // 高档多出来的那一行给「上一句」——**不是下一句**，下一句要预测，硬约束禁止。
        var showPrevious = threeZone && height >= TallHeight;
        var previousSize = showPrevious ? originalSize * 0.77 : 0d;

        // 第一行不收行间距，之后每一行都要 —— 渲染层用同一个 rowGap 当 Margin。
        double used;
        bool showOriginal, showTitle, showMeta, showNotice;
        var showRuby = false;
        var rubySize = originalSize * RubyScale;
        int translationMaxLines, originalMaxLines;
        var noticeMaxLines = 1;

        if (hasLyric)
        {
            // 按优先级依次往里排：译文 → 原文 →（上一句）→ 罗马音 → 歌名 → 艺人/专辑 → 折行余量。
            used = Line(translationSize);

            if (sideBySide)
            {
                // 并排时原文与译文占**同一行**，那一行的高度取两者行高的较大者。
                // 省下来的一整行高度让给歌名与艺人 —— 这正是并排换来的东西，
                // 不把预算改掉就等于白并了。
                //
                // 连这一行都放不下时仍然砍原文：并排是"宽度富余就不必砍"，
                // 不是"无论多矮都硬留"。译文那一行永远无条件排进去。
                var shared = Math.Max(Line(translationSize), Line(originalSize));
                showOriginal = shared <= available;
                used = showOriginal ? shared : Line(translationSize);
            }
            else
            {
                showOriginal = TryFit(ref used, available, Line(originalSize) + rowGap);
            }

            // 上一句是按档位定死的（不参与 TryFit），所以它的那一行必须**先**从预算里扣掉，
            // 否则下面的歌名、艺人会照着一份并不存在的余量往里排，画出来最底下被切掉。
            if (showPrevious) used += Line(previousSize) + rowGap;

            showRuby = wantsRuby && showOriginal && !sideBySide && TryFit(ref used, available, RubyBand(rubySize));

            if (threeZone)
            {
                // 三区档里曲名与艺人在**左区**、歌词在中区，两列并排 —— 各用各的高度。
                // 原来与堆叠档共用一份预算：字号 20、高 134 时歌词两行吃掉预算，曲名被收掉，
                // 左区只剩一张封面，旁边却按「封面 + 列间距 + 160」给曲名留着地方（离屏目检 1591×134 看到的）。
                // 曲名是左列第一行，上面不留行距；艺人在它下面隔一个行距。
                var info = 0d;
                showTitle = TryFit(ref info, available, Line(titleSize));
                showMeta = showTitle && TryFit(ref info, available, Line(metaSize) + rowGap);
            }
            else
            {
                showTitle = TryFit(ref used, available, Line(titleSize) + rowGap);
                // 艺人/专辑必须跟在歌名后面：meta 比 title 便宜，不加这个前提的话，
                // 矮到一定程度会出现"只有艺人没有歌名"的怪样子。
                showMeta = showTitle && TryFit(ref used, available, Line(metaSize) + rowGap);
            }

            showNotice = false;

            translationMaxLines = TryFit(ref used, available, Line(translationSize)) ? 2 : 1;
            // 并排那一档原文固定单行：一行的余量只够给其中一样折行，
            // 而这个程序里"其中一样"永远是译文。原文在旁边被省略号截一截还读得懂，
            // 译文截一截就等于没有。
            // 标罗马音时原文固定单行：逐词那一条是按一行排的，折到第二行就对不上头上的音了。
            originalMaxLines = showOriginal && !sideBySide && !showRuby && TryFit(ref used, available, Line(originalSize)) ? 2 : 1;
        }
        else
        {
            // 没有歌词：歌名 → 提示 → 艺人/专辑。
            // 提示排在艺人前面 —— 它说的是"为什么没有歌词、下一步该做什么"，
            // 比专辑名有用得多。
            //
            // 这一支不给「上一句」留预算：连当前这句都没有，上一句自然也没有，
            // 渲染层这时候一行都不会画。
            used = 0;
            showOriginal = false;
            translationMaxLines = 1;
            originalMaxLines = 1;

            showTitle = TryFit(ref used, available, Line(titleSize));
            if (!showTitle)
            {
                // 放大的歌名塞不下就退回常规字号再试一次 ——
                // 一张连歌名都没有的卡片毫无意义。
                titleSize = basis * 0.88;
                showTitle = TryFit(ref used, available, Line(titleSize));
            }

            showNotice = showTitle && TryFit(ref used, available, Line(metaSize) + rowGap);

            // 提示是一句完整的话，窄条上一行放不下。先把艺人排进去，
            // 剩下的余量再给提示折第二行 —— 反过来的话，宽卡片上艺人会莫名其妙消失。
            showMeta = showNotice && TryFit(ref used, available, Line(metaSize) + rowGap);
            if (showNotice && TryFit(ref used, available, Line(metaSize))) noticeMaxLines = 2;
        }

        // 专辑名从标准档起出现：更窄的条子上"艺人 · 专辑"会立刻被省略号截断，
        // 截断之后两个信息都读不全，不如只留艺人。
        // 判据写成 tier >= 2 而不是 tier == 2 —— 写死等号的话，比标准档更宽的
        // 两个新档反而会把专辑名弄丢，越宽显示得越少是说不通的。
        var showAlbum = showMeta && tier >= 2;

        // 传输控制浮在内容上方。条子小到一定程度时它会盖掉大半句译文 ——
        // 而译文是这个程序存在的理由，宁可没有那三个按钮（托盘和键盘都还能控制播放）。
        //
        // 三区分栏是个例外：那时候按钮在右栏的控制带里，压根不压着歌词，
        // 极矮档（走并排）右边本来就空得下，没有理由把它们收掉。
        var showMedia = width >= MediumWidth && (height >= ShortHeight || threeZone);

        return new BarLayout(
            padding, cover, CoverRadiusFor(cover), columnGap, rowGap,
            showTitle, showMeta, showAlbum, showOriginal, showNotice, showMedia,
            titleSize, metaSize, originalSize, translationSize,
            originalMaxLines, translationMaxLines, noticeMaxLines,
            threeZone, threeZone, sideBySide, showPrevious,
            previousSize, windowButton, mediaButton, sideZoneMin,
            showRuby, showRuby ? rubySize : 0,
            lyricWidth, lyricHeld, threeZone ? gutter : 0);
    }

    /// <summary>封面小于这个边长就不画（渲染层同一个门槛），文字列也就不再让出封面那一截。</summary>
    public const double MinCoverSize = 24;

    /// <summary>
    /// 三区分栏从多宽开始（这个高度下），= 第一个让居中中列不比门槛处堆叠档窄的宽度，按 1 DIP 找。
    /// 只给测试与说明用；排版自己逐次判，不查这张表。高 96–200 时是 1591–1703。
    /// </summary>
    public static double SplitsAt(double height)
    {
        for (var w = BandWidth; w <= 8000; w++)
        {
            if (For(w, height, 17).ThreeZone) return w;
        }

        return double.PositiveInfinity;
    }

    private static double CoverFor(double width, double available) =>
        Math.Min(Ramp(width, 48, 64, 88, 102, 132, 200), Math.Max(0, available));

    /// <summary>堆叠档里封面右边那一列多宽 —— 与渲染层 TextColumn 的左边距（封面 ≥ 24 才让）同一个判据。</summary>
    private static double StackedColumn(double bodyWidth, double cover, double columnGap) =>
        bodyWidth - (cover >= MinCoverSize ? cover + columnGap : 0);

    /// <summary>
    /// 某个宽度下堆叠档给歌词的宽度，与 <see cref="For"/> 里同一套 Ramp。
    /// 拿它取「门槛处」那个数：歌词列从那里起停住，三区档要追上它才分。
    /// </summary>
    private static double StackedColumnAt(double width, double height)
    {
        var padding = Ramp(width, 11, 14, 18, 20, 24, 24);
        var columnGap = Ramp(width, 10, 12, 16, 18, 22, 22);
        var available = height - (PlateInset * 2) - (padding * 2);
        return StackedColumn(width - (PlateInset * 2) - (padding * 2), CoverFor(width, available), columnGap);
    }

    /// <summary>
    /// 封面圆角。Apple Music 的封面圆角很小 —— 大约是边长的 8%，
    /// 再大就变成"圆角贴纸"，那不是 AM 的观感。
    /// </summary>
    private static double CoverRadiusFor(double size) => Math.Clamp(size * 0.08, 2, 10);

    /// <summary>
    /// 按宽度在六个锚点之间线性插值：<c>260 / MediumWidth / WideWidth / BandWidth /
    /// UltraWidth / 2400</c>。低于 260（窗口最小宽度）取第一个值，高于 2400 取最后一个。
    ///
    /// **存在的理由是"连续"，不是"好看"。** 这几个量原来是按档取常数的，
    /// 于是跨档那一瞬间封面会跳一下（16px / 24px / 30px 都有），拖动时肉眼很明显。
    /// 锚点取的就是原来每一档的那个常数，所以门槛上的取值没变 ——
    /// 变的只是门槛**之间**：原来是平的，现在是斜的。
    /// </summary>
    private static double Ramp(
        double width, double atMin, double atMedium, double atWide,
        double atBand, double atUltra, double atHuge)
    {
        const double Min = 260;    // AppSettings.MinBarWidth
        const double Huge = 2400;

        return width switch
        {
            <= Min => atMin,
            < MediumWidth => Lerp(Min, atMin, MediumWidth, atMedium, width),
            < WideWidth => Lerp(MediumWidth, atMedium, WideWidth, atWide, width),
            < BandWidth => Lerp(WideWidth, atWide, BandWidth, atBand, width),
            < UltraWidth => Lerp(BandWidth, atBand, UltraWidth, atUltra, width),
            < Huge => Lerp(UltraWidth, atUltra, Huge, atHuge, width),
            _ => atHuge,
        };
    }

    /// <summary>
    /// 两点之间线性插值。**先乘后除**：写成 <c>(x - x0) / (x1 - x0) * (y1 - y0)</c>
    /// 的话，端点上会差出最后一位（87.99999999999999 而不是 88），
    /// 而门槛上的取值是有测试逐位钉着的。
    /// </summary>
    private static double Lerp(double x0, double y0, double x1, double y1, double x) =>
        y0 + ((x - x0) * (y1 - y0) / (x1 - x0));

    /// <summary>一行占多高。与渲染层写进 TextBlock.LineHeight 的值必须是同一个。</summary>
    public static double Line(double fontSize) => fontSize * LineHeightFactor;

    private static bool TryFit(ref double used, double available, double cost)
    {
        if (used + cost > available) return false;
        used += cost;
        return true;
    }
}
