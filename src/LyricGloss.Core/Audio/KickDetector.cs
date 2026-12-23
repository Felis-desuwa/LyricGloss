namespace LyricGloss.Core.Audio;

/// <summary>
/// 认出的一下底鼓。
/// </summary>
/// <param name="Offset">
/// 起音那一刻在**这一批**样本里的下标（按输入采样率）。可以是负数：起音落在上一批里、
/// 这一批才定下来（见 <see cref="KickTuning.ConfirmSeconds"/>）。
/// </param>
/// <param name="Strength">0–1，按最近几秒里最响的那一下归一。</param>
public readonly record struct KickHit(long Offset, double Strength);

/// <summary>
/// 诊断用（<c>UiaProbe --kick-live</c>）：底鼓段每涨起来一次记一条 —— 报了没有、没报是哪一道拦下的、
/// 对照段（250–900Hz，人声与旋律的地方）同时涨了多少。只有这几个数，不带任何样本。上线时不开。
/// </summary>
/// <param name="Sample">从开始数的样本号（过门限、或者涨得最多的那一刻）。</param>
/// <param name="Reported">报出去了没有。</param>
/// <param name="Reason">没报的原因：涨得不够 / 离上一下太近 / 没高出平均 / 太静 / 对照段涨得更多；报了是「报出」。</param>
/// <param name="Rise">底鼓段比 LagSeconds 之前涨了多少 dB。</param>
/// <param name="Threshold">当时的门限 dB。</param>
/// <param name="AboveBackground">此刻比这一段的平均电平高多少 dB。</param>
/// <param name="MidRise">对照段同期涨了多少 dB。</param>
/// <param name="SinceLast">离上一下报出的有多久（秒）。</param>
/// <param name="Strength">报出的强度；没报是 0。</param>
/// <param name="BeatMs">离最近的拍点多少毫秒；拍子还没锁住时是 -1。</param>
public readonly record struct KickTrace(
    long Sample, bool Reported, string Reason, double Rise, double Threshold, double AboveBackground,
    double MidRise, double SinceLast, double Strength, double BeatMs = -1);

/// <summary>
/// <see cref="KickDetector"/> 的参数。默认值就是上线用的，由 <c>UiaProbe --kick-sim</c> 扫出来
/// （包络 × 滞后 × 门限 32 组，见那里的表）；想改先重跑那张表。
/// </summary>
public sealed record KickTuning
{
    /// <summary>内部采样率（约）。</summary>
    public double TargetRate { get; init; } = 3000;

    /// <summary>底鼓那一段。</summary>
    public double LowCutHz { get; init; } = 35;

    public double HighCutHz { get; init; } = 130;

    /// <summary>
    /// 能量包络的时间常数。越短越快，但 55Hz 的纹波（110Hz）会在包络上抖出假的涨幅，贝斯每拨一下都像起音：
    /// 合成信号上（滞后 20ms、门限 7dB）6ms 时三段有贝斯的每分钟误报 4 / 86 / 52 次，12ms 时 0 / 50 / 0 次，代价是晚 5ms。
    /// </summary>
    public double EnvelopeSeconds { get; init; } = 0.012;

    /// <summary>涨幅按「此刻 − 这么久之前」算。太短，紧挨着的第二下（前一下的尾巴还没落下去）涨不够。</summary>
    public double LagSeconds { get; init; } = 0.02;

    /// <summary>涨幅至少这么多分贝才算。</summary>
    public double RiseDb { get; init; } = 7;

    /// <summary>门限 = max(<see cref="RiseDb"/>, <see cref="BusyOffsetDb"/> + <see cref="BusyFactor"/> × 最近的平均涨幅)。</summary>
    public double BusyFactor { get; init; } = 2.5;

    public double BusyOffsetDb { get; init; } = 3;

    /// <summary>「最近的平均涨幅」看多久。</summary>
    public double BusySeconds { get; init; } = 1.0;

    /// <summary>此刻要比这一段的平均电平（分贝域，<see cref="BackgroundSeconds"/>）高出这么多。</summary>
    public double AboveBackgroundDb { get; init; } = 4;

    public double BackgroundSeconds { get; init; } = 1.5;

    /// <summary>低于这个电平（这一段的能量，dBFS 量级）当静音，不认。</summary>
    public double SilenceDb { get; init; } = -70;

    /// <summary>
    /// 两下之间至少隔多久。同一下底鼓不会报两次靠的是「落下去才重新上膛」，这一条只是兜底；
    /// 原来 110ms，拍上放低门槛之后拍点上的贝斯偶尔被当成一下，紧跟着的切分底鼓（128 BPM 的十六分音符 117ms）
    /// 就被它挡掉了（合成信号「切分」那段 66%），80ms 时 82%。
    /// </summary>
    public double MinGapSeconds { get; init; } = 0.08;

    /// <summary>
    /// 过门限之后再听多久才定强度、才报出去。过门限那一刻底鼓还没响到头（55Hz 半个周期就要 9ms），当场定强度只能瞎猜。
    /// 它只影响强度与多晚报出，不影响认不认（扫过 4 / 8 / 14ms，命中与误报逐格相同）。
    /// 响轻交替、差 8.5dB 的两下（<c>KickDetectorTests.响的那一下比轻的强</c> 的信号）：4ms 时轻的十下里七下量成 1 ——
    /// 响的一下过门限早、量到的是刚起的那一截，轻的过门限晚、量到的已快到顶，偏差把 8.5dB 吃掉了；
    /// 8ms 时 1.00 / 0.44–0.51，12ms 0.38，16ms 0.35。代价是每多等 1ms 知道得晚 1ms（中位 21 → 28ms），
    /// 但画面按起音时刻算年龄，这一下踩多深不受影响，只是第一帧晚出来几毫秒。
    /// </summary>
    public double ConfirmSeconds { get; init; } = 0.008;

    /// <summary>
    /// 比最近最响的那一下低这么多分贝（按 <see cref="ConfirmSeconds"/> 那一刻量的）时强度落到 <see cref="MinStrength"/>。
    /// </summary>
    public double StrengthSpanDb { get; init; } = 8;

    /// <summary>「最近最响的那一下」每秒往下掉多少分贝：安静的段落里几秒之后强度就回到 1 附近。</summary>
    public double PeakDecayDbPerSecond { get; init; } = 4;

    /// <summary>认出来的一下最弱也有这么强 —— 认出来了就该看得见。</summary>
    public double MinStrength { get; init; } = 0.3;

    /// <summary>
    /// 对照段：人声、旋律、军鼓鼓身在这里，底鼓在这里几乎没有东西（起音时往下掉的那一截音高在 150Hz 上下，够不着 250Hz）。
    /// </summary>
    public double VetoLowHz { get; init; } = 250;

    public double VetoHighHz { get; init; } = 900;

    /// <summary>
    /// 底鼓段涨的分贝数减对照段涨的，低于这个就不报（人声、贝斯起音时两段一起涨）。负无穷 = 不看对照段。
    /// </summary>
    public double VetoDb { get; init; } = double.NegativeInfinity;

    /// <summary>
    /// 跟着拍子认（<see cref="BeatGrid"/>）：拍子锁住之后，拍点前后 <see cref="BeatWindowSeconds"/> 里门限放低到
    /// <see cref="RiseOnBeatDb"/>、「高出平均」放宽到 <see cref="AboveBackgroundOnBeatDb"/>、不看对照段；
    /// 拍与拍之间门限抬到 <see cref="RiseOffBeatDb"/>、对照段按 <see cref="OffBeatVetoDb"/> 拦。没锁住时照上面那一套。
    /// </summary>
    public bool FollowBeat { get; init; } = true;

    public double BeatWindowSeconds { get; init; } = 0.035;

    public double RiseOnBeatDb { get; init; } = 4.5;

    public double AboveBackgroundOnBeatDb { get; init; } = -2;

    public double RiseOffBeatDb { get; init; } = 8;

    /// <summary>拍与拍之间：底鼓段涨幅减对照段涨幅低于这个就不报（人声、旋律的起音）。</summary>
    public double OffBeatVetoDb { get; init; } = -3;

    /// <summary>
    /// 拍子锁住了、这一下却不在拍点上时，对照段一下涨了这么多、而且比这首歌里（拍上的）底鼓平时带起的多出
    /// <see cref="VoiceMarginDb"/>，就不算底鼓 —— 那是人声、旋律的起音。
    /// **拍子没锁住时不用它**：试过两种不看拍子的版本，都把真底鼓拦了 —— 只看「涨了 12dB」时，只有底鼓加镲的稀疏编配里
    /// 对照段平时一片安静，底鼓的「嗒」从静音涨上去 30–40dB；改成「比这首歌里底鼓平时多涨多少」时，开头一下误报把参照带偏，
    /// 之后的底鼓全被拦、参照再也更新不了（合成信号上 20 秒里只认出 4 下）。拍子锁住之后，参照只从拍上的底鼓来，拦的只是拍间的。真机第二次实测（2026-09-23 同一首歌）：后半段报出的里有 6 下对照段涨了 12–20dB、
    /// 离拍点 230–320ms 或拍子没锁住，用户说的「和人声混了」就是它们；那首歌里拍上的底鼓带起的对照段涨幅在 0–8dB。
    /// 第一版只看「涨了 12dB」，只有底鼓加镲的稀疏编配里对照段平时一片安静，底鼓那一下「嗒」就从静音涨上去 30dB，全被拦掉了。
    /// 拍上的不管（底鼓与人声同时起是常事，拍上那一下宁可认）。
    /// </summary>
    public double VoiceRiseDb { get; init; } = 12;

    public double VoiceMarginDb { get; init; } = 8;

    /// <summary>
    /// 拍点附近放低门槛的前提：最近这么久里有过一下「按原来那套（不看拍子）也算、而且落在拍上」的底鼓。
    /// 没有这一条的话，只有贝斯、只有人声的段落里拍子照样锁得住（贝斯也踩拍），拍上的每个贝斯音都会被当成底鼓
    /// （合成信号上「只有贝斯」那段每分钟 96 次）。
    /// </summary>
    public double KickEvidenceSeconds { get; init; } = 3;

    /// <summary>
    /// 拍子锁着时，拍上一下涨了这么多也算「最近真有底鼓」的证据（<see cref="KickEvidenceSeconds"/>），不看它高出平均多少。正无穷 = 不用这条。
    ///
    /// 第三次真机记录（2026-09-24，一首 128 BPM 的四拍子歌，90 秒 191 拍）：夹在两下之间漏掉的拍，全落在证据断掉的那几秒里 ——
    /// 那首歌低频一直很满，拍上的底鼓涨 13.8–26.6dB，峰值却只和 1.5 秒的平均差不多（高出 −2dB 上下），
    /// 按严格标准（还要高出平均 <see cref="AboveBackgroundDb"/>）一下都不算证据；3 秒没有证据就退回不看拍子的那一套，
    /// 那一套同样要高出平均，于是一下 25dB 的底鼓也被拦掉，直到碰上一下格外响的才接上。
    /// 拍上一下猛涨十几 dB 是底鼓的样子：连着的贝斯线涨不出这么多（起音 8ms、音与音之间不断），
    /// 合成信号上（<c>UiaProbe --kick-shape-sim</c>，21 段）只有贝斯、男声加贝斯、塞满的十六分贝斯这几段没有底鼓时误报一次没多，
    /// 「反拍合成贝斯比底鼓还响」那段 88% → 91%（15dB 时 92%），其余各段命中与误报逐个不变。
    /// </summary>
    public double EvidenceRiseDb { get; init; } = 12;

    /// <summary>
    /// 送去估拍子的涨幅按「比这么久之前涨了多少」算。试过 6ms（到顶早，拍点准到 7–11ms）：贝斯每个十六分音符的起音也一样尖，
    /// 低频塞满的那种混音里拍子反而锁不住（合成信号「低频塞满」71% → 48%）；20ms（与认底鼓同一把尺子）时拍点偏后二三十毫秒，
    /// 但仍在 ±35ms 的窗里（「响轻交替」20 秒 38 下全中）。前挪补偿（10–25ms）在合成信号上没好处，不加。
    /// </summary>
    public double GridLagSeconds { get; init; } = 0.02;

    /// <summary>估出来的拍点往前挪这么多秒（补「涨幅到顶比起音晚」的那一截）。</summary>
    public double GridLeadSeconds { get; init; } = 0;

    /// <summary>送去估拍子的涨幅先减掉这几个 dB：包络上的小起伏不算起音。</summary>
    public double OnsetFloorDb { get; init; } = 2;

    /// <summary>
    /// 刚开始（或断流重来）的这么久里只听不报，平均电平直接跟着此刻走。
    /// 否则平均电平从「一片死寂」起步，开播那一下贝斯、铺底都比它高出一大截，头一个音必被当成底鼓。
    /// </summary>
    public double WarmupSeconds { get; init; } = 0.25;

    public static KickTuning Default { get; } = new();
}

/// <summary>
/// 从环回样本里认底鼓：只看 35–130Hz 这一段，能量在 20ms 里涨得够多就算一下；拍子锁住之后，拍点附近门槛放低、拍间抬高。
///
/// 环回样本除了算频谱的幅度与和声轮廓，还在这里认底鼓：
/// 原来从频谱柱子的高度里认（<see cref="OnsetTracker"/>），那条路要先过 43–85ms 的 FFT 窗、
/// 每 20ms 一跳、再加平滑与按峰归一，再等歌词条 30ms 一拍的定时器；贝斯音也会顶起那几根柱子。
/// 要的是只跟底鼓、而且准。这里**不存任何样本**：状态只有几个滤波器的记忆、几个电平数，
/// 与估拍子用的最近 6 秒「每 10ms 涨了多少」（<see cref="BeatGrid"/>，600 个数）。
///
/// 做法：
/// <list type="number">
///   <item>一阶低通（约 1kHz）之后按块平均抽到约 3kHz。块平均的频响零点正好落在输出采样率的整数倍上，
///         折回 35–130Hz 的混叠在 −37dB 以下。384kHz 的声卡上每样本只多一次乘加。</item>
///   <item>底鼓段 35Hz 二阶高通 + 130Hz 四阶低通（巴特沃斯）；对照段 250–900Hz（人声、旋律在那里）。</item>
///   <item>能量包络 → 分贝 → 与 <see cref="KickTuning.LagSeconds"/> 之前比涨了多少。过门限、比这一段的平均电平高出一截、
///         离上一下够远，就是一下。门限看拍子（见下）。</item>
///   <item>过门限之后再听 <see cref="KickTuning.ConfirmSeconds"/>，取峰值定强度、判是不是像人声，然后才报出去。
///         报出去的 <see cref="KickHit.Offset"/> 仍是过门限那一刻，用的一方按它算年龄，画面上的起点不会跟着晚。</item>
/// </list>
///
/// **跟着拍子认是真机实测之后加的。** 第一版（只看涨幅）在合成信号上很好，放到一首 130 BPM 的真歌上（2026-09-23，
/// <c>UiaProbe --kick-live</c>，只打印数字）：97 拍里只报了 21 拍，51 次报出里 30 次不在拍上 —— 用户反馈
/// 「四四拍的隔了几排就漏一下，有时还和人声混了」。那首歌的贝斯把这一段塞满，拍上的底鼓只涨 4–9dB，拍间贝斯、人声也常涨 4–6dB，
/// 一个门限分不开（拍上被拦的涨幅中位 5.7、拍间的 4.7）。拍子分得开，于是：拍子锁住（<see cref="BeatGrid"/>）而且最近 3 秒里
/// 有过一下按严格标准也算的拍上底鼓（或拍上一下猛涨 12dB 以上，见 <see cref="KickTuning.EvidenceRiseDb"/>）时，拍点 ±35ms 里门限 4.5dB、不看「高出平均」多少、不看对照段；拍间门限 8dB、对照段猛涨的不算。
/// 第二次实测（同一首歌、换上这一版）：前 14 秒每一拍都认出来了，间隔一排 1.0；之后是没有稳定底鼓的一段（拍子锁不住，退回原来那套）。
///
/// 合成信号上的数（<c>UiaProbe --kick-sim</c>，48kHz，与原来那条路比）：知道这一下的时刻中位晚 23ms、九成 35ms
/// （原来 46 / 61ms 上下，含 10ms 一批的到达）；有底鼓的十段平均命中 94%。「低频塞满、轻底鼓、响男声」那段 71%（原来 38%、
/// 不跟拍子的第一版 51%），误报每分钟 10 次（原来 106）；「底鼓比贝斯轻」88%（第一版 64%）；「只有贝斯」「男声 + 贝斯」没有底鼓时 0 次
/// （原来 228 / 218）。输掉的：切分的底鼓 81%（原来 83%）；硬起音的合成贝斯本身就是一下底鼓的样子，没有底鼓只有它时每分钟当成 128 下。
/// 每秒音频 0.4–2.6ms。**合成信号是自己造的，真实音乐上准不准只能人看。**
///
/// 试过、没用上的：「底鼓段要比 160–450Hz 多涨 6dB」（底鼓起音时音高从 150Hz 往下掉，头几毫秒正好在那一段，真底鼓先被拦掉了）；
/// 「比最近认出的那几下轻 6–9dB 的不报」（误报几乎不变）；拍子没锁住时也拦人声（两种写法都把真底鼓拦了，见 <see cref="KickTuning.VoiceRiseDb"/>）；
/// 估拍子用 6ms 的快涨幅（见 <see cref="KickTuning.GridLagSeconds"/>）；拍子锁住之后几秒内不放手（见 <see cref="BeatGrid"/>）。
/// 也想过「只认出底鼓、不靠特殊频段」，两种按底鼓本身认的原型都在 <c>tools/UiaProbe</c> 里量过、没进程序：
/// 按一份通用的「底鼓样子」比（10 段频谱在起音后 20ms 里怎么变）明显更差；记住这首歌的底鼓波形去对（匹配滤波）单独用不比这里好，
/// 给这里补漏有一点用，但要在内存里留一段底鼓波形。数字在 <c>KickShapeDetector</c> / <c>KickMatchDetector</c> 的注释里。
/// </summary>
public sealed class KickDetector
{
    private const double Floor = -120;

    private readonly KickTuning _tuning;

    private int _rate;
    private int _decimation = 1;
    private double _dt;
    private double _preAlpha;
    private double _envelopeAlpha;
    private double _busyAlpha;
    private double _backgroundAlpha;
    private int _confirmSteps;

    private Biquad _highPass;
    private Biquad _lowPassA;
    private Biquad _lowPassB;
    private Biquad _vetoHighPass;
    private Biquad _vetoLowPass;

    private double _pre;
    private double _sum;
    private int _summed;
    private long _total;

    private double _envelope;
    private double[] _history = [];
    private int _historyAt;
    private double _midEnvelope;
    private double[] _midHistory = [];
    private double _midLevel = Floor;
    private double _midBefore;
    private double _midPeak;
    private double _sinceAtCross;
    private double _riseAtCross;
    private double _thresholdAtCross;
    private double _aboveAtCross;

    // 拍子。
    private readonly BeatGrid _grid = new();
    private int _binSteps = 1;
    private int _fastLag = 1;
    private double _gridLeadBins;
    private int _binStep;
    private double _binMax;
    private bool _onBeatAtCross;
    private bool _lockedAtCross;
    private double _sinceEvidence = double.PositiveInfinity;

    // 这首歌里拍上的底鼓（按严格标准认出的）平时让对照段涨多少：最近 8 下，取中位。
    private readonly double[] _kickMidRises = new double[8];
    private int _kickMidCount;
    private double _strictThresholdAtCross;
    private bool _gridLockedAtCross;
    private bool _onGridAtCross;
    private double _crossPos;
    private double _beatMsAtCross = -1;

    // 诊断：一次「涨起来」的观察窗。
    private int _watchLeft;
    private double _watchRise;
    private KickTrace _watchWorst;
    private double _busy;
    private double _background = Floor;
    private double _peak = Floor;
    private double _since = double.PositiveInfinity;
    private double _warm;
    private bool _armed = true;

    private bool _pending;
    private int _pendingLeft;
    private double _pendingPeak;
    private double _lowBefore;
    private long _crossAt;

    public KickDetector(KickTuning? tuning = null) => _tuning = tuning ?? KickTuning.Default;

    /// <summary>当前的抽取倍数（输入采样率 ÷ 内部采样率）。</summary>
    public int Decimation => _decimation;

    /// <summary>诊断钩子，见 <see cref="KickTrace"/>。上线时为 null（那时对照段也不算）。</summary>
    public Action<KickTrace>? Trace { get; set; }

    private bool UsesVetoBand => Trace is not null || double.IsFinite(_tuning.VetoDb) || _tuning.FollowBeat;

    /// <summary>拍子估到哪了。诊断与测试用。</summary>
    public BeatGrid Grid => _grid;

    /// <summary>
    /// 喂一批样本（单声道，任意采样率）。**跑在捕获线程上**，不分配（<paramref name="output"/> 由调用方复用）。
    /// </summary>
    /// <returns>这一批报出了几下。</returns>
    public int Process(ReadOnlySpan<float> mono, int sampleRate, List<KickHit> output)
    {
        if (sampleRate <= 0 || mono.IsEmpty) return 0;
        if (sampleRate != _rate) Configure(sampleRate);

        var start = _total;
        var found = 0;
        foreach (var raw in mono)
        {
            _total++;
            _pre += ((float.IsFinite(raw) ? raw : 0f) - _pre) * _preAlpha;
            _sum += _pre;
            if (++_summed < _decimation) continue;

            var x = _sum / _decimation;
            _sum = 0;
            _summed = 0;
            if (Step(x, out var strength))
            {
                output.Add(new KickHit(_crossAt - start, strength));
                found++;
            }
        }

        return found;
    }

    /// <summary>样本流断过（刚起线程、丢包、换设备）：从头来，不拿断之前的电平去比断之后的。</summary>
    public void Reset()
    {
        _highPass.Clear();
        _lowPassA.Clear();
        _lowPassB.Clear();
        _vetoHighPass.Clear();
        _vetoLowPass.Clear();
        _midEnvelope = 0;
        _midLevel = Floor;
        Array.Fill(_midHistory, Floor);
        _watchLeft = 0;
        _grid.Reset();
        _sinceEvidence = double.PositiveInfinity;
        _kickMidCount = 0;
        _binStep = 0;
        _binMax = 0;
        _pre = 0;
        _sum = 0;
        _summed = 0;
        _envelope = 0;
        Array.Fill(_history, Floor);
        _historyAt = 0;
        _busy = 0;
        _background = Floor;
        _peak = Floor;
        _since = double.PositiveInfinity;
        _warm = 0;
        _armed = true;
        _pending = false;
    }

    private void Configure(int sampleRate)
    {
        var t = _tuning;
        _rate = sampleRate;
        _decimation = Math.Max(1, (int)Math.Round(sampleRate / t.TargetRate));
        var fs = sampleRate / (double)_decimation;
        _dt = 1 / fs;

        // 抽取之前那道一阶低通：截止取内部采样率的三分之一。抽取倍数为 1 时（输入本来就很低）不用它。
        _preAlpha = _decimation == 1 ? 1 : 1 - Math.Exp(-2 * Math.PI * (fs / 3) / sampleRate);
        _envelopeAlpha = 1 - Math.Exp(-_dt / t.EnvelopeSeconds);
        _busyAlpha = 1 - Math.Exp(-_dt / t.BusySeconds);
        _backgroundAlpha = 1 - Math.Exp(-_dt / t.BackgroundSeconds);
        _confirmSteps = Math.Max(1, (int)Math.Round(t.ConfirmSeconds * fs));
        _history = new double[Math.Max(1, (int)Math.Round(t.LagSeconds * fs))];
        _midHistory = new double[_history.Length];
        _binSteps = Math.Max(1, (int)Math.Round(BeatGrid.BinSeconds * fs));
        _fastLag = Math.Clamp((int)Math.Round(t.GridLagSeconds * fs), 1, _history.Length);
        _gridLeadBins = t.GridLeadSeconds / BeatGrid.BinSeconds;
        _vetoHighPass = Biquad.HighPass(fs, t.VetoLowHz, Math.Sqrt(0.5));
        _vetoLowPass = Biquad.LowPass(fs, Math.Min(t.VetoHighHz, fs * 0.45), Math.Sqrt(0.5));

        // 四阶巴特沃斯 = 两节二阶，Q 分别是 1/(2cos(π/8)) 与 1/(2cos(3π/8))。
        _highPass = Biquad.HighPass(fs, t.LowCutHz, Math.Sqrt(0.5));
        _lowPassA = Biquad.LowPass(fs, t.HighCutHz, 0.5411961);
        _lowPassB = Biquad.LowPass(fs, t.HighCutHz, 1.3065630);
        Reset();
    }

    private bool Step(double x, out double strength)
    {
        var t = _tuning;
        strength = 0;

        var y = _lowPassB.Run(_lowPassA.Run(_highPass.Run(x)));
        _envelope += ((y * y) - _envelope) * _envelopeAlpha;
        var level = Math.Max(Floor, 10 * Math.Log10(_envelope + 1e-12));
        var past = _history[_historyAt];
        _history[_historyAt] = level;
        var fastRise = _fastLag >= _history.Length ? level - past
            : level - _history[(_historyAt - _fastLag + _history.Length) % _history.Length];
        _historyAt = (_historyAt + 1) % _history.Length;
        var rise = level - past;

        var midPast = Floor;
        if (UsesVetoBand)
        {
            var m = _vetoLowPass.Run(_vetoHighPass.Run(x));
            _midEnvelope += ((m * m) - _midEnvelope) * _envelopeAlpha;
            _midLevel = Math.Max(Floor, 10 * Math.Log10(_midEnvelope + 1e-12));
            midPast = _midHistory[_historyAt == 0 ? _midHistory.Length - 1 : _historyAt - 1];
            _midHistory[_historyAt == 0 ? _midHistory.Length - 1 : _historyAt - 1] = _midLevel;
        }

        _busy += (Math.Max(0, rise) - _busy) * _busyAlpha;
        _peak = Math.Max(Floor, _peak - (t.PeakDecayDbPerSecond * _dt));
        _since += _dt;
        _sinceEvidence += _dt;

        // 拍子：每 10ms 一格，交这一格里涨得最多的那一下。
        var position = _grid.Bins + (_binStep / (double)_binSteps) + _gridLeadBins;
        if (t.FollowBeat)
        {
            // 送去估拍子的涨幅见 GridLagSeconds。
            _binMax = Math.Max(_binMax, fastRise - t.OnsetFloorDb);
            if (++_binStep >= _binSteps)
            {
                _grid.Push(_binMax);
                _binStep = 0;
                _binMax = 0;
            }
        }

        if (_warm < t.WarmupSeconds)
        {
            _warm += _dt;
            _background = level;
            return false;
        }

        _background += (level - _background) * _backgroundAlpha;

        if (_pending)
        {
            _pendingPeak = Math.Max(_pendingPeak, level);
            _midPeak = Math.Max(_midPeak, _midLevel);
            if (--_pendingLeft > 0) return false;

            _pending = false;
            var midRise = _midPeak - _midBefore;
            var veto = !_lockedAtCross ? t.VetoDb : _onBeatAtCross ? double.NegativeInfinity : t.OffBeatVetoDb;
            if ((_pendingPeak - _lowBefore) - midRise < veto)
            {
                Trace?.Invoke(new KickTrace(_crossAt, false, "对照段涨得更多", _riseAtCross, _thresholdAtCross, _aboveAtCross, midRise, _sinceAtCross, 0, _beatMsAtCross));
                return false;
            }

            if (_lockedAtCross && !_onBeatAtCross && _kickMidCount >= 3
                && midRise >= Math.Max(t.VoiceRiseDb, TypicalKickMidRise() + t.VoiceMarginDb))
            {
                Trace?.Invoke(new KickTrace(_crossAt, false, "对照段猛涨像人声", _riseAtCross, _thresholdAtCross, _aboveAtCross, midRise, _sinceAtCross, 0, _beatMsAtCross));
                return false;
            }

            _since = 0;
            if (_onBeatAtCross) _grid.Nudge(_crossPos);
            // 这一下按不看拍子的那一套也过得去吗（证据只认这种，免得拍上放低门槛之后拍上的贝斯自己给自己续命）：
            // 过门限那一刻的涨幅够严格门限，**听完 8ms 的峰值**比平均高出一截（过门限那一刻底鼓还没响到头，
            // 当场量「高出平均」的话响的底鼓在拍上反而不算数 —— 合成信号上证据每 3 秒断一次，断的那一下底鼓就漏了）；
            // 拍子锁住了（哪怕还没证据）就只认拍上的。
            var strict = (_riseAtCross >= _strictThresholdAtCross
                    && _pendingPeak >= _background + t.AboveBackgroundDb
                    && (!_gridLockedAtCross || _onGridAtCross))
                || (_gridLockedAtCross && _onGridAtCross && _riseAtCross >= t.EvidenceRiseDb);
            if (strict)
            {
                _sinceEvidence = 0;
                if (_gridLockedAtCross)
                {
                    _kickMidRises[_kickMidCount % _kickMidRises.Length] = midRise;
                    _kickMidCount++;
                }
            }
            _peak = Math.Max(_peak, _pendingPeak);
            strength = Math.Clamp(1 - ((_peak - _pendingPeak) / t.StrengthSpanDb), t.MinStrength, 1);
            Trace?.Invoke(new KickTrace(_crossAt, true, "报出", _riseAtCross, _thresholdAtCross, _aboveAtCross, midRise, _sinceAtCross, strength, _beatMsAtCross));
            return true;
        }

        // 门限：拍子锁住、而且最近真有底鼓，才看离拍点多远；否则照不看拍子的那一套。
        var busyThreshold = t.BusyOffsetDb + (t.BusyFactor * _busy);
        var strictThreshold = Math.Max(t.RiseDb, busyThreshold);
        var locked = t.FollowBeat && _grid.Locked && _sinceEvidence <= t.KickEvidenceSeconds;
        var beatDistance = t.FollowBeat && _grid.Locked ? _grid.DistanceSeconds(position) : double.PositiveInfinity;
        var onBeat = beatDistance <= t.BeatWindowSeconds;
        var threshold = !locked ? strictThreshold
            : onBeat ? t.RiseOnBeatDb
            : Math.Max(t.RiseOffBeatDb, busyThreshold);
        var above = locked && onBeat ? t.AboveBackgroundOnBeatDb : t.AboveBackgroundDb;
        if (Trace is not null) Watch(rise, threshold, level, midPast, above, locked ? beatDistance * 1000 : -1);

        if (!_armed)
        {
            if (rise < t.RiseDb / 2) _armed = true;
            return false;
        }

        if (rise < threshold || _since < t.MinGapSeconds) return false;
        if (level < t.SilenceDb || level < _background + above) return false;

        _armed = false;
        _sinceAtCross = _since;
        _riseAtCross = rise;
        _thresholdAtCross = threshold;
        _aboveAtCross = level - _background;
        _lockedAtCross = locked;
        _onBeatAtCross = locked && onBeat;

        _strictThresholdAtCross = strictThreshold;
        _gridLockedAtCross = t.FollowBeat && _grid.Locked;
        _onGridAtCross = onBeat;
        _crossPos = position;
        _beatMsAtCross = locked ? beatDistance * 1000 : -1;
        _pending = true;
        _pendingLeft = _confirmSteps;
        _pendingPeak = level;
        _lowBefore = past;
        _midBefore = midPast;
        _midPeak = _midLevel;
        _crossAt = _total;
        _watchLeft = 0;
        return false;
    }

    private double TypicalKickMidRise()
    {
        var n = Math.Min(_kickMidCount, _kickMidRises.Length);
        Span<double> sorted = stackalloc double[n];
        _kickMidRises.AsSpan(0, n).CopyTo(sorted);
        sorted.Sort();
        return sorted[n / 2];
    }

    /// <summary>
    /// 诊断：底鼓段涨过门限的一半就开一个 25ms 的观察窗，记下窗里涨得最多的那一刻、当时是哪一道拦着；
    /// 窗里真的报了就不记（报出那条由上面记），没报就在窗关上时记一条「没报」。
    /// </summary>
    private void Watch(double rise, double threshold, double level, double midPast, double above, double beatMs)
    {
        var t = _tuning;
        if (_watchLeft == 0)
        {
            // 刚报过的那一下还在往上走（没重新上膛）：同一下，不另记。
            if (rise < t.RiseDb / 2 || !_armed) return;
            _watchLeft = Math.Max(1, (int)Math.Round(0.025 / _dt));
            _watchRise = double.NegativeInfinity;
        }

        if (rise > _watchRise)
        {
            _watchRise = rise;
            var reason = !_armed ? "上一下还没落" :
                rise < threshold ? "涨得不够" :
                _since < t.MinGapSeconds ? "离上一下太近" :
                level < t.SilenceDb ? "太静" :
                level < _background + above ? "没高出平均" : "";
            _watchWorst = new KickTrace(_total, false, reason, rise, threshold, level - _background, _midLevel - midPast, _since, 0, beatMs);
        }

        if (--_watchLeft == 0 && _watchWorst.Reason.Length > 0) Trace?.Invoke(_watchWorst);
    }

    /// <summary>RBJ 的二阶节（直接 II 型转置）。</summary>
    private struct Biquad
    {
        private double _b0, _b1, _b2, _a1, _a2, _z1, _z2;

        public static Biquad LowPass(double fs, double f, double q)
        {
            var w = 2 * Math.PI * f / fs;
            var alpha = Math.Sin(w) / (2 * q);
            var cos = Math.Cos(w);
            var a0 = 1 + alpha;
            return new Biquad
            {
                _b0 = (1 - cos) / 2 / a0,
                _b1 = (1 - cos) / a0,
                _b2 = (1 - cos) / 2 / a0,
                _a1 = -2 * cos / a0,
                _a2 = (1 - alpha) / a0,
            };
        }

        public static Biquad HighPass(double fs, double f, double q)
        {
            var w = 2 * Math.PI * f / fs;
            var alpha = Math.Sin(w) / (2 * q);
            var cos = Math.Cos(w);
            var a0 = 1 + alpha;
            return new Biquad
            {
                _b0 = (1 + cos) / 2 / a0,
                _b1 = -(1 + cos) / a0,
                _b2 = (1 + cos) / 2 / a0,
                _a1 = -2 * cos / a0,
                _a2 = (1 - alpha) / a0,
            };
        }

        public double Run(double x)
        {
            var y = (_b0 * x) + _z1;
            _z1 = (_b1 * x) - (_a1 * y) + _z2;
            _z2 = (_b2 * x) - (_a2 * y);
            return y;
        }

        public void Clear()
        {
            _z1 = 0;
            _z2 = 0;
        }
    }
}
