using System.Diagnostics;
using LyricGloss.Core.Audio;

namespace UiaProbe;

/// <summary>
/// <c>--kick-sim</c>：合成几段「底鼓 + 贝斯 + 军鼓 + 镲 + 铺底」，比两条认底鼓的路谁更准、更快。
///
/// <list type="bullet">
///   <item><b>现在的路</b>：环回样本 → <see cref="SpectrumMonitor"/>（43–85ms 的窗、20ms 一跳、平滑、按峰归一）→
///         歌词条每 30ms 读一次柱子高度 → <see cref="OnsetTracker"/> 的低频段。知道的那一刻 = 那一拍定时器。</item>
///   <item><b>新的路</b>：环回样本 → <see cref="KickDetector"/>（只看 35–130Hz）。样本按 10ms 一批交过来（WASAPI 环回的包大约这么大），
///         知道的那一刻 = 报出那一下的那一批到达的时刻。</item>
/// </list>
///
/// 对上：每一下真的底鼓，找第一个落在「起音前 10ms – 起音后 120ms」里的检出；落不进任何一下的检出都算误报。
/// 「晚」 = 知道的那一刻 − 真的起音。这里只量到「程序知道了」，画面出来还要再加一帧，
/// 而扬声器出声也比环回拿到样本晚十几到几十毫秒 —— 两边都没算。
/// 合成信号是自己造的，**不能代替真实音乐**：它只能说明哪条路在哪类情形下会错，错多少。
/// </summary>
internal static class KickProbe
{
    private const double Bpm = 120;
    private const double BatchSeconds = 0.01;
    private const double TickSeconds = 0.03;

    private sealed record Scene(string Name, double Seconds, Func<int, (float[] Samples, List<double> Kicks)> Build);

    private static Scene[] Scenes() =>
    [
        new Scene("底鼓 + 军鼓 + 镲，没有贝斯", 30, rate => Build(rate, 30, kick: 0.8, bass: BassKind.None)),
        new Scene("贝斯跟着拨（一半和底鼓同时起）", 30, rate => Build(rate, 30, kick: 0.8, bass: BassKind.Plucked)),
        new Scene("只有贝斯，没有底鼓（全是误报）", 30, rate => Build(rate, 30, kick: 0, bass: BassKind.Plucked)),
        new Scene("合成贝斯硬起音，反拍", 30, rate => Build(rate, 30, kick: 0.8, bass: BassKind.Staccato)),
        new Scene("合成贝斯硬起音，没有底鼓（全是误报）", 30, rate => Build(rate, 30, kick: 0, bass: BassKind.Staccato)),
        new Scene("底鼓比贝斯轻（压在很满的混音里）", 30, rate => Build(rate, 30, kick: 0.3, bass: BassKind.Plucked)),
        new Scene("切分的底鼓，128 BPM", 30, rate => Build(rate, 30, kick: 0.8, bass: BassKind.Plucked, syncopated: true)),
        new Scene("安静前奏 10 秒再进鼓", 30, rate => Build(rate, 30, kick: 0.8, bass: BassKind.Plucked, introSeconds: 10)),
        new Scene("男声抢拍起句 + 贝斯 + 四拍底鼓", 30, rate => Build(rate, 30, kick: 0.8, bass: BassKind.Plucked, voice: VoiceKind.Male)),
        new Scene("男声 + 贝斯，没有底鼓（全是误报）", 30, rate => Build(rate, 30, kick: 0, bass: BassKind.Plucked, voice: VoiceKind.Male)),
        new Scene("女声抢拍起句 + 贝斯 + 四拍底鼓", 30, rate => Build(rate, 30, kick: 0.8, bass: BassKind.Plucked, voice: VoiceKind.Female)),
        new Scene("底鼓落在贝斯长音上", 30, rate => Build(rate, 30, kick: 0.8, bass: BassKind.Sustained)),
        new Scene("低频塞满：130BPM、十六分贝斯、轻底鼓、响男声", 30, rate => Build(rate, 30, kick: 0.4, bass: BassKind.Sixteenth, voice: VoiceKind.LoudMale, bpm: 130)),
        new Scene("同上，没有底鼓（全是误报）", 30, rate => Build(rate, 30, kick: 0, bass: BassKind.Sixteenth, voice: VoiceKind.LoudMale, bpm: 130)),
        new Scene("真鼓：每下力度音高都不一样 + 贝斯 + 男声", 30, rate => Build(rate, 30, kick: 0.7, bass: BassKind.Plucked, voice: VoiceKind.Male, kind: KickKind.Varied)),
        new Scene("808 长底鼓（没有嗒）+ 响男声", 30, rate => Build(rate, 30, kick: 0.7, bass: BassKind.None, voice: VoiceKind.LoudMale, kind: KickKind.Eight08)),
        new Scene("原声鼓（嗒重、身子短、每下不一样）+ 贝斯", 30, rate => Build(rate, 30, kick: 0.7, bass: BassKind.Plucked, kind: KickKind.Acoustic)),
        new Scene("第四拍反拍补一下底鼓 + 贝斯 + 男声", 30, rate => Build(rate, 30, kick: 0.7, bass: BassKind.Plucked, voice: VoiceKind.Male, pickup: true)),
        new Scene("真鼓 + 低频塞满（十六分贝斯、响男声）", 30, rate => Build(rate, 30, kick: 0.5, bass: BassKind.Sixteenth, voice: VoiceKind.LoudMale, bpm: 130, kind: KickKind.Varied)),
        new Scene("house：反拍合成贝斯比底鼓还响 + 男声", 60, rate => Build(rate, 60, kick: 0.5, bass: BassKind.Staccato, voice: VoiceKind.Male, bpm: 126, kind: KickKind.Varied, bassLevel: 0.9)),
        new Scene("128BPM 加花与八分双踩 + 十六分贝斯 + 响男声", 60, rate => Build(rate, 60, kick: 0.5, bass: BassKind.Sixteenth, voice: VoiceKind.LoudMale, bpm: 128, kind: KickKind.Varied, fills: true)),
    ];

    /// <summary>
    /// <c>--kick-shape-sim</c>：原型 <see cref="KickShapeDetector"/>（按底鼓的样子认）与上线的 <see cref="KickDetector"/>（按低频涨了多少、跟着拍子）比。
    /// </summary>
    public static void ShapeSim()
    {
        Console.WriteLine("=== 认底鼓：按样子认（原型）vs 上线的（--kick-shape-sim）===");
        var scenes = Scenes();
        const int rate = 48_000;
        var built = scenes.Select(sc => sc.Build(rate)).ToArray();
        Console.WriteLine("  48kHz                                         真底鼓 │ 上线：命中  误报/分  晚(中位/九成/最多)ms       │ 波形匹配：命中  误报/分  晚(中位/九成/最多)ms     学到 重学");
        for (var i = 0; i < scenes.Length; i++)
        {
            var (samples, kicks) = built[i];
            var now = Score(RunKickPath(samples, rate), kicks, scenes[i].Seconds);
            var match = new KickMatchDetector(new KickMatchOptions { Hybrid = true });
            var neu = Score(RunDetector(samples, rate, match.Process), kicks, scenes[i].Seconds);
            Console.WriteLine($"  {i + 1,2} {Pad(scenes[i].Name, 44)} {kicks.Count,4}  │ {now} │ {neu}  {match.Learned,3} {match.Relearns,3}  补 拍上{match.OnBeatRescues,3} 拍间{match.OffBeatRescues,3}");
        }

        Console.WriteLine();
        Console.WriteLine("  按样子认换参数（每格 = 命中 / 误报每分钟）：");
        var sweeps = new (string Name, Func<List<(double, double)>[]> Run)[]
        {
            ("上线的（对照）", () => built.Select(b => RunKickPath(b.Samples, rate)).ToArray()),
            ("证据只按严格的", () => built.Select(b => RunKickPath(b.Samples, rate, KickTuning.Default with { EvidenceRiseDb = double.PositiveInfinity })).ToArray()),
            ("证据：拍上涨≥10", () => built.Select(b => RunKickPath(b.Samples, rate, KickTuning.Default with { EvidenceRiseDb = 10 })).ToArray()),
            ("证据：拍上涨≥15", () => built.Select(b => RunKickPath(b.Samples, rate, KickTuning.Default with { EvidenceRiseDb = 15 })).ToArray()),
            ("证据留 6 秒", () => built.Select(b => RunKickPath(b.Samples, rate, KickTuning.Default with { KickEvidenceSeconds = 6 })).ToArray()),
            ("证据≥12 且留 5 秒", () => built.Select(b => RunKickPath(b.Samples, rate, KickTuning.Default with { EvidenceRiseDb = 12, KickEvidenceSeconds = 5 })).ToArray()),
            ("按样子（第一版）", () => built.Select(b => RunDetector(b.Samples, rate, new KickShapeDetector().Process)).ToArray()),
            ("波形匹配", () => Match(new KickMatchOptions())),
            ("混合", () => Match(new KickMatchOptions { Hybrid = true })),
            ("混合 拍间不补", () => Match(new KickMatchOptions { Hybrid = true, OffBeatNcc = 2 })),
            ("混合 拍上相关0.6", () => Match(new KickMatchOptions { Hybrid = true, MinNcc = 0.6 })),
            ("混合 拍上幅度0.45", () => Match(new KickMatchOptions { Hybrid = true, MinAmpRatio = 0.45 })),
            ("混合 拍间相关0.85", () => Match(new KickMatchOptions { Hybrid = true, OffBeatNcc = 0.85 })),
            ("混合 模板20ms", () => Match(new KickMatchOptions { Hybrid = true, TemplateSeconds = 0.02 })),
            ("匹配 模板20ms", () => Match(new KickMatchOptions { TemplateSeconds = 0.02 })),
            ("匹配 模板45ms", () => Match(new KickMatchOptions { TemplateSeconds = 0.045 })),
            ("匹配 相关0.6", () => Match(new KickMatchOptions { MinNcc = 0.6 })),
            ("匹配 幅度0.45", () => Match(new KickMatchOptions { MinAmpRatio = 0.45 })),
            ("匹配 宽带16k", () => Match(new KickMatchOptions { InternalRate = 16000, HighCutHz = 6000 })),
        };

        List<(double, double)>[] Match(KickMatchOptions options) =>
            built.Select(b => RunDetector(b.Samples, rate, new KickMatchDetector(options).Process)).ToArray();

        Console.Write("  " + Pad("", 16));
        for (var i = 0; i < scenes.Length; i++) Console.Write($"  场景{i + 1,-6}");
        Console.WriteLine();
        foreach (var (name, make) in sweeps)
        {
            Console.Write("  " + Pad(name, 16));
            var hitSum = 0.0;
            var hitScenes = 0;
            var falseSum = 0.0;
            var lates = new List<double>();
            var runs = make();
            for (var i = 0; i < scenes.Length; i++)
            {
                var run = runs[i];
                var (hit, perMinute) = Brief(run, built[i].Kicks, scenes[i].Seconds);
                Collect(run, built[i].Kicks, lates);
                Console.Write($"  {hit,4}/{perMinute,4:0}");
                falseSum += perMinute;
                if (hit != "—")
                {
                    hitSum += double.Parse(hit.TrimEnd('%'));
                    hitScenes++;
                }
            }

            lates.Sort();
            Console.WriteLine($"  │ 平均命中 {hitSum / hitScenes,3:0}%  误报合计 {falseSum,4:0}/分  晚 {Pct(lates, 0.5),3:0}/{Pct(lates, 0.9),3:0}ms");
        }

        Console.WriteLine();
        Console.WriteLine("  最后一段按小节里的位置拆开（16 分格：0/4/8/12 在拍上，14 是八分双踩的第二下）：命中 / 总数");
        {
            var last = built[^1];
            var sixteenth = 60.0 / 128 / 4;
            foreach (var (name, run) in new (string, List<(double Known, double Onset)>)[]
            {
                ("上线", RunKickPath(last.Samples, rate)),
                ("混合 拍间相关0.85", RunDetector(last.Samples, rate, new KickMatchDetector(new KickMatchOptions { Hybrid = true, OffBeatNcc = 0.85 }).Process)),
                ("波形匹配（单独）", RunDetector(last.Samples, rate, new KickMatchDetector().Process)),
            })
            {
                var byCell = new SortedDictionary<int, (int Hit, int All)>();
                var bySecond = new int[7];
                var bySecondAll = new int[7];
                foreach (var kick in last.Kicks)
                {
                    var cell = (int)Math.Round((kick % (16 * sixteenth)) / sixteenth) % 16;
                    var hit = run.Any(f => f.Onset >= kick - 0.01 && f.Onset <= kick + 0.12);
                    var (h, a) = byCell.GetValueOrDefault(cell);
                    byCell[cell] = (h + (hit ? 1 : 0), a + 1);
                    var k = Math.Min(6, (int)(kick / 10));
                    bySecondAll[k]++;
                    if (hit) bySecond[k]++;
                }

                Console.WriteLine($"    {Pad(name, 20)} " + string.Join("  ", byCell.Select(kv => $"格{kv.Key}: {kv.Value.Hit}/{kv.Value.All}"))
                    + "   每 10 秒: " + string.Join(" ", Enumerable.Range(0, 6).Select(k => $"{bySecond[k]}/{bySecondAll[k]}")));
            }
        }

        Console.WriteLine();
        Console.WriteLine("  拍子第一次锁住之后，有多少时间是锁着的（每 10ms 看一次）：");
        Console.Write("  " + Pad("", 16));
        for (var i = 0; i < scenes.Length; i++) Console.Write($"  场景{i + 1,-6}");
        Console.WriteLine();
        {
            Console.Write("  " + Pad("上线的", 16));
            for (var i = 0; i < scenes.Length; i++)
            {
                var detector = new KickDetector();
                var batch = rate / 100;
                var ever = false;
                var locked = 0;
                var total = 0;
                var sink = new List<KickHit>();
                for (var start = 0; start < built[i].Samples.Length; start += batch)
                {
                    detector.Process(built[i].Samples.AsSpan(start, Math.Min(batch, built[i].Samples.Length - start)), rate, sink);
                    ever |= detector.Grid.Locked;
                    if (!ever) continue;
                    total++;
                    if (detector.Grid.Locked) locked++;
                }

                Console.Write(total == 0 ? "        —  " : $"   {100.0 * locked / total,5:0}%  ");
            }

            Console.WriteLine();
        }

        Console.WriteLine();
        Console.WriteLine("  每秒音频花多少 CPU（波形匹配，含老师，第二段）：");
        foreach (var r in new[] { 44_100, 48_000, 96_000, 384_000 })
        {
            var (samples, _) = scenes[1].Build(r);
            var watch = Stopwatch.StartNew();
            RunDetector(samples, r, new KickMatchDetector().Process);
            watch.Stop();
            Console.WriteLine($"  {r,7}  {watch.Elapsed.TotalMilliseconds / scenes[1].Seconds,6:0.00} ms/秒");
        }
    }

    private delegate int KickProcess(ReadOnlySpan<float> mono, int rate, List<KickHit> output);

    /// <summary>任意一个检测器：10ms 一批（第一批 3.7ms），报出的那一批到达时知道。</summary>
    private static List<(double Known, double Onset)> RunDetector(float[] samples, int rate, KickProcess process)
    {
        var found = new List<KickHit>();
        var result = new List<(double, double)>();
        var batch = (int)(rate * BatchSeconds);
        var first = (int)(rate * 0.0037);
        for (var start = 0; start < samples.Length; start += start == 0 ? first : batch)
        {
            var n = Math.Min(start == 0 ? first : batch, samples.Length - start);
            found.Clear();
            process(samples.AsSpan(start, n), rate, found);
            var known = (start + n) / (double)rate;
            foreach (var hit in found) result.Add((known, (start + hit.Offset) / (double)rate));
        }

        return result;
    }

    public static void Sim()
    {
        Console.WriteLine("=== 认底鼓（--kick-sim）===");
        Console.WriteLine("  「晚」= 程序知道这一下的时刻 − 真的起音（中位 / 九成 / 最多），不含画面那一帧与扬声器延迟");
        Console.WriteLine();

        var scenes = Scenes();

        const int rate48 = 48_000;
        Console.WriteLine("  48kHz                                   真底鼓  │ 现在：命中  误报/分  晚(中位/九成/最多)ms │ 新的：命中  误报/分  晚(中位/九成/最多)ms");
        foreach (var scene in scenes)
        {
            var (samples, kicks) = scene.Build(rate48);
            var old = Score(RunSpectrumPath(samples, rate48), kicks, scene.Seconds);
            var neu = Score(RunKickPath(samples, rate48), kicks, scene.Seconds);
            Console.WriteLine($"  {Pad(scene.Name, 38)} {kicks.Count,5}  │ {old} │ {neu}");
        }

        Console.WriteLine();
        Console.WriteLine("  新的路换参数（48kHz；每格 = 命中 / 误报每分钟；包 = 包络 ms，滞 = 与多久之前比 ms，门 = 至少涨多少 dB）：");
        var sweeps = new (string Name, KickTuning Tuning)[]
        {
            ("上线的参数", KickTuning.Default),
            ("不跟拍子", KickTuning.Default with { FollowBeat = false }),
            ("拍滞6（到顶早）", KickTuning.Default with { GridLagSeconds = 0.006 }),
            ("拍点前挪20", KickTuning.Default with { GridLeadSeconds = 0.02 }),
            ("窗45ms", KickTuning.Default with { BeatWindowSeconds = 0.045 }),
            ("拍上5.5", KickTuning.Default with { RiseOnBeatDb = 5.5 }),
            ("拍间10 间110", KickTuning.Default with { RiseOffBeatDb = 10, MinGapSeconds = 0.11 }),
            ("证据2秒", KickTuning.Default with { KickEvidenceSeconds = 2 }),
        };
        Console.Write("  " + Pad("", 16));
        for (var i = 0; i < scenes.Length; i++) Console.Write($"  场景{i + 1,-7}");
        Console.WriteLine();
        var built = scenes.Select(sc => sc.Build(rate48)).ToArray();
        foreach (var (name, tuning) in sweeps)
        {
            Console.Write("  " + Pad(name, 16));
            var hitSum = 0.0;
            var hitScenes = 0;
            var falseSum = 0.0;
            var lates = new List<double>();
            for (var i = 0; i < scenes.Length; i++)
            {
                var run = RunKickPath(built[i].Samples, rate48, tuning);
                var (hit, perMinute) = Brief(run, built[i].Kicks, scenes[i].Seconds);
                Collect(run, built[i].Kicks, lates);
                Console.Write($"  {hit,4}/{perMinute,5:0}");
                falseSum += perMinute;
                if (hit != "—")
                {
                    hitSum += double.Parse(hit.TrimEnd('%'));
                    hitScenes++;
                }
            }

            lates.Sort();
            Console.WriteLine($"   │ 平均命中 {hitSum / hitScenes,3:0}%  误报合计 {falseSum,4:0}/分  晚 {Pct(lates, 0.5),3:0}/{Pct(lates, 0.9),3:0}ms");
        }

        Console.WriteLine();
        Console.WriteLine("  强度分不分得开（响的 0.8、轻的 0.3 交替，低 8.5dB；四拍 + 镲，有 / 没有贝斯）：");
        foreach (var confirm in new[] { 0.004, 0.006, 0.008, 0.012, 0.016 })
        {
            foreach (var withBass in new[] { false, true })
            {
                var (mixed, accents) = BuildAccents(rate48, 20, withBass);
                var hits = RunKickStrengths(mixed, rate48, KickTuning.Default with { ConfirmSeconds = confirm });
                var loud = new List<double>();
                var soft = new List<double>();
                var matched = 0;
                for (var k = 0; k < accents.Count; k++)
                {
                    var hit = hits.FirstOrDefault(h => h.Onset >= accents[k] - 0.01 && h.Onset <= accents[k] + 0.03);
                    if (hit.Onset == 0) continue;
                    matched++;
                    if (k < 2) continue;
                    (k % 2 == 0 ? loud : soft).Add(hit.Strength);
                }

                Console.WriteLine(
                    $"  确认 {confirm * 1000,2:0}ms {(withBass ? "有贝斯" : "没贝斯")}：{accents.Count} 下里对上 {matched,2}、多报 {hits.Count - matched,2}  响的强度中位 {Median(loud):0.00}（{loud.Count}）  轻的 {Median(soft):0.00}（{soft.Count}）");
            }
        }

        Console.WriteLine();
        Console.WriteLine("  新的路在别的采样率上（第二段「贝斯跟着拨」），以及每秒音频花多少 CPU：");
        Console.WriteLine("  采样率    抽取   命中  误报/分  晚(中位/九成/最多)ms   CPU(ms/秒音频)");
        foreach (var rate in new[] { 44_100, 48_000, 96_000, 192_000, 384_000 })
        {
            var (samples, kicks) = scenes[1].Build(rate);
            var watch = Stopwatch.StartNew();
            var hits = RunKickPath(samples, rate);
            watch.Stop();
            var detector = new KickDetector();
            detector.Process(new float[1], rate, []);
            Console.WriteLine(
                $"  {rate,7}  {detector.Decimation,5}  {Score(hits, kicks, scenes[1].Seconds)}   {watch.Elapsed.TotalMilliseconds / scenes[1].Seconds,6:0.00}");
        }
    }

    /// <summary>
    /// <c>--kick-live [秒]</c>：放着歌听一段，把认底鼓每一次「底鼓段涨起来」的判断打印出来 ——
    /// 报了没有、没报是哪一道拦下的、对照段（250–900Hz，人声在那里）同时涨了多少。
    /// **只打印数字，不存声音、不写日志**；读的是系统混音，跑之前要问过用户（这是认底鼓那个用途的诊断）。
    /// 末尾按报出的间隔找「隔了两拍」（漏了一下）与「不在拍上」（多报的）。
    /// </summary>
    public static void Live(int seconds)
    {
        Console.WriteLine($"=== 认底鼓 · 真实音乐（--kick-live，{seconds} 秒）===");
        Console.WriteLine("  需要正在放歌。只打印数字，不存声音、不写日志。");

        var gate = new object();
        var traces = new List<KickTrace>();
        var detector = new KickDetector { Trace = t => traces.Add(t) };
        var found = new List<KickHit>();

        // 同一段声音同时喂几种做法（不带诊断），最后按估出来的拍子比：拍上报了几拍、夹在中间漏了几拍、拍间多报了几下。
        // 波形匹配那几种在内存里留一段 30ms 的底鼓平均波形（低通过），跑完即丢，不存、不打印。
        var matchers = new (string Name, KickMatchDetector Detector)[]
        {
            ("波形匹配（单独）", new KickMatchDetector()),
            ("宽带匹配（单独）", new KickMatchDetector(new KickMatchOptions { InternalRate = 16000, HighCutHz = 6000 })),
            ("混合：拍上补", new KickMatchDetector(new KickMatchOptions { Hybrid = true, OffBeatNcc = 2 })),
            ("宽带混合：拍上补+拍间很像", new KickMatchDetector(new KickMatchOptions { InternalRate = 16000, HighCutHz = 6000, Hybrid = true, OffBeatNcc = 0.85 })),
        };
        // 几种参数：各自的拍子锁着的时间（第一次锁住之后，每批看一次）。
        var grids = new (string Name, KickDetector Detector, int[] Stats)[]
        {
            ("证据只按严格的（改之前）", new KickDetector(KickTuning.Default with { EvidenceRiseDb = double.PositiveInfinity }), [0, 0]),
            ("证据：拍上涨≥15", new KickDetector(KickTuning.Default with { EvidenceRiseDb = 15 }), [0, 0]),
        };
        int[] lockStats = [0, 0];
        var variants = new (string Name, KickProcess Process, List<double> Hits, Action Reset, Func<string> Note)[]
        {
            ("不跟拍子（上上版）", new KickDetector(KickTuning.Default with { FollowBeat = false }).Process, [], () => { }, () => ""),
        };
        variants = [.. variants, .. grids.Select(g => (g.Name, (KickProcess)g.Detector.Process, new List<double>(), (Action)g.Detector.Reset,
            (Func<string>)(() => $"锁着 {100.0 * g.Stats[0] / Math.Max(1, g.Stats[1]):0}% 的时间")))];
        variants = [.. variants, .. matchers.Select(m => (m.Name, (KickProcess)m.Detector.Process, new List<double>(), (Action)m.Detector.Reset,
            (Func<string>)(() => $"学到 {m.Detector.Learned} 下、重学 {m.Detector.Relearns} 次、补拍上 {m.Detector.OnBeatRescues} 拍间 {m.Detector.OffBeatRescues}")))];
        var variantFound = new List<KickHit>();
        long seen = 0;
        var rate = 0;
        var breaks = 0;
        using var hub = new LoopbackHub
        {
            Structure = (mono, r, broken) =>
            {
                lock (gate)
                {
                    if (broken)
                    {
                        breaks++;
                        detector.Reset();
                    }

                    rate = r;
                    found.Clear();
                    detector.Process(mono, r, found);
                    for (var v = 0; v < variants.Length; v++)
                    {
                        if (broken) variants[v].Reset();
                        variantFound.Clear();
                        variants[v].Process(mono, r, variantFound);
                        foreach (var hit in variantFound) variants[v].Hits.Add((seen + hit.Offset) / (double)r);
                    }

                    seen += mono.Length;
                    if (detector.Grid.Locked || lockStats[1] > 0)
                    {
                        lockStats[1]++;
                        if (detector.Grid.Locked) lockStats[0]++;
                    }

                    foreach (var g in grids)
                    {
                        if (!g.Detector.Grid.Locked && g.Stats[1] == 0) continue;
                        g.Stats[1]++;
                        if (g.Detector.Grid.Locked) g.Stats[0]++;
                    }
                }
            },
        };

        if (!hub.Ensure(true))
        {
            Console.WriteLine("  环回捕获起不来。");
            return;
        }

        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        hub.Stop();

        List<KickTrace> all;
        lock (gate) all = [.. traces];
        if (rate == 0)
        {
            Console.WriteLine("  一批样本都没收到（没在放歌？静音时 WASAPI 不投递）。");
            return;
        }

        Console.WriteLine($"  采样率 {rate}，断流 {breaks} 次，底鼓段涨起来 {all.Count} 次，报出 {all.Count(t => t.Reported)} 次");
        Console.WriteLine();
        Console.WriteLine("    时刻s    判断              强度   涨dB  门限   高出平均  对照段涨  离上一下s  离拍点ms");
        foreach (var t in all)
        {
            Console.WriteLine(
                $"  {t.Sample / (double)rate,8:0.000}  {Pad(t.Reported ? "报出" : "没报：" + t.Reason, 16)}  {(t.Reported ? t.Strength.ToString("0.00") : "  —"),4}  {t.Rise,5:0.0}  {t.Threshold,4:0.0}  {t.AboveBackground,8:0.0}  {t.MidRise,8:0.0}  {Math.Min(99, t.SinceLast),8:0.000}  {(t.BeatMs < 0 ? "  —" : t.BeatMs.ToString("0")),6}");
        }

        var hits = all.Where(t => t.Reported).Select(t => t.Sample / (double)rate).ToList();
        if (hits.Count < 4) return;
        var gaps = hits.Zip(hits.Skip(1), (a, b) => b - a).ToList();
        var beat = gaps.OrderBy(g => g).ElementAt(gaps.Count / 2);
        Console.WriteLine();
        Console.WriteLine($"  报出的间隔中位 {beat:0.000}s（约 {60 / beat:0} BPM，如果是四拍底鼓）。按它的倍数写出每个间隔：");
        Console.WriteLine("  " + string.Join(" ", gaps.Select(g => (g / beat).ToString("0.0"))));
        Console.WriteLine($"  约两倍的（中间漏了一下）{gaps.Count(g => g / beat is > 1.7 and < 2.3)} 个；"
            + $"不到 0.8 倍的（多报、不在拍上）{gaps.Count(g => g / beat < 0.8)} 个");

        // 参照拍子：把底鼓段所有「涨起来」按涨幅加权折叠，找最尖的拍长与相位（事后、看完整段，不是检测器自己估的那个）。
        var events = all.Select(t => (Time: t.Sample / (double)rate, Weight: Math.Max(0, t.Rise - 3))).ToList();
        var (period, phase) = ReferenceGrid(events);
        var t0 = events.Min(e => e.Time);
        var t1 = events.Max(e => e.Time);
        var grid = new List<double>();
        for (var g = phase + (Math.Ceiling((t0 - phase) / period) * period); g <= t1; g += period) grid.Add(g);
        var active = grid.Where(g => events.Any(e => Math.Abs(e.Time - g) < 0.04)).ToList();
        Console.WriteLine();
        Console.WriteLine($"  参照拍子 {period:0.0000}s（{60 / period:0.0} BPM），{grid.Count} 拍里 {active.Count} 拍低频有动静。各做法：");
        Console.WriteLine("  「夹着漏」= 前后两拍都报了、这一拍没报（四拍底鼓里「隔几下漏一下」就是这个）");
        Console.WriteLine("    做法                         报出  拍上报了/有动静的拍      拍上报了/全部拍  夹着漏  拍间多报/分");
        var rows = variants.Select(v => (v.Name, v.Hits, v.Note)).Prepend(("上线（拍上涨≥12 也算证据）", all.Where(t => t.Reported).Select(t => t.Sample / (double)rate).ToList(),
            () => $"锁着 {100.0 * lockStats[0] / Math.Max(1, lockStats[1]):0}% 的时间"));
        foreach (var (name, variantHits, note) in rows)
        {
            var onBeat = active.Count(g => variantHits.Any(h => Math.Abs(h - g) < 0.04));
            var hitBeats = grid.Select(g => variantHits.Any(h => Math.Abs(h - g) < 0.04)).ToArray();
            var sandwiched = 0;
            for (var i = 1; i + 1 < hitBeats.Length; i++) if (!hitBeats[i] && hitBeats[i - 1] && hitBeats[i + 1]) sandwiched++;
            var off = variantHits.Count(h => grid.All(g => Math.Abs(h - g) >= 0.04));
            Console.WriteLine($"    {Pad(name, 28)} {variantHits.Count,4}  {onBeat,4} / {active.Count,-4} {100.0 * onBeat / Math.Max(1, active.Count),4:0}%   {hitBeats.Count(b => b),4} / {grid.Count,-4}  {sandwiched,5}   {off * 60 / (t1 - t0),6:0.0}  {note()}");
        }
    }

    private static (double Period, double Phase) ReferenceGrid(List<(double Time, double Weight)> events)
    {
        var best = (Score: -1.0, Period: 0.5, Phase: 0.0);
        for (var period = 0.33; period <= 0.86; period += 0.0005)
        {
            for (var phase = 0.0; phase < period; phase += 0.005)
            {
                var score = 0.0;
                foreach (var (time, weight) in events)
                {
                    var d = (time - phase) % period;
                    if (Math.Min(d, period - d) < 0.03) score += weight;
                }

                // 与检测器同一个以 120 BPM 为中心的宽先验，免得挑到半拍或两拍。
                var octaves = Math.Log2(period / 0.5);
                score *= Math.Exp(-0.5 * (octaves / 0.9) * (octaves / 0.9));
                if (score > best.Score) best = (score, period, phase);
            }
        }

        return (best.Period, best.Phase);
    }

    /// <summary><c>--kick-sim-trace</c>：把「响轻交替」那段合成信号逐条打印诊断（调参时用）。</summary>
    public static void TraceAccents()
    {
        var (samples, kicks) = BuildAccents(48_000, 20, bass: false);
        var detector = new KickDetector();
        var traces = new List<KickTrace>();
        detector.Trace = traces.Add;
        RunKickStrengths(samples, 48_000, KickTuning.Default);
        var found = new List<KickHit>();
        for (var start = 0; start < samples.Length; start += 480)
        {
            found.Clear();
            detector.Process(samples.AsSpan(start, Math.Min(480, samples.Length - start)), 48_000, found);
        }

        foreach (var t in traces)
        {
            var time = t.Sample / 48_000.0;
            var nearest = kicks.OrderBy(k => Math.Abs(k - time)).First();
            Console.WriteLine($"  {time,7:0.000} 离真底鼓 {(time - nearest) * 1000,6:0}ms  {Pad(t.Reported ? "报出" : "没报：" + t.Reason, 18)} 涨 {t.Rise,5:0.0} 门 {t.Threshold,4:0.0} 高出 {t.AboveBackground,5:0.0} 对照 {t.MidRise,5:0.0} 拍 {t.BeatMs,5:0}");
        }
    }

    private static string Pad(string s, int width)
    {
        // 中文按两格算，表格才对得齐。
        var w = s.Sum(c => c > 0x2E80 ? 2 : 1);
        return s + new string(' ', Math.Max(0, width - w));
    }

    // ───────────────────────── 两条路 ─────────────────────────

    /// <summary>新的路：10ms 一批，报出的那一批到达时知道。返回 (知道的时刻, 报的起音时刻)。</summary>
    private static List<(double Known, double Onset)> RunKickPath(float[] samples, int rate, KickTuning? tuning = null)
    {
        var detector = new KickDetector(tuning);
        var found = new List<KickHit>();
        var result = new List<(double, double)>();
        var batch = (int)(rate * BatchSeconds);

        // 批的边界与鼓点无关：第一批只有 3.7ms。否则起音全落在批的开头，量出来的「晚」全是整数个批长。
        var first = (int)(rate * 0.0037);
        for (var start = 0; start < samples.Length; start += start == 0 ? first : batch)
        {
            var n = Math.Min(start == 0 ? first : batch, samples.Length - start);
            found.Clear();
            detector.Process(samples.AsSpan(start, n), rate, found);
            var known = (start + n) / (double)rate;
            foreach (var hit in found) result.Add((known, (start + hit.Offset) / (double)rate));
        }

        return result;
    }

    /// <summary>现在的路：10ms 一批喂频谱，歌词条每 30ms 读一次柱子，OnsetTracker 的低频段。</summary>
    private static List<(double Known, double Onset)> RunSpectrumPath(float[] samples, int rate)
    {
        using var monitor = new SpectrumMonitor { Profile = SpectrumProfile.Focused, Bands = 68 };
        var tracker = new OnsetTracker();
        var onsets = new List<Onset>();
        var result = new List<(double, double)>();
        var batch = (int)(rate * BatchSeconds);
        var first = (int)(rate * 0.0037);
        var nextTick = TickSeconds * 0.37;  // 定时器的相位与鼓点无关
        for (var start = 0; start < samples.Length; start += start == 0 ? first : batch)
        {
            var n = Math.Min(start == 0 ? first : batch, samples.Length - start);
            monitor.OnSamples(samples.AsSpan(start, n), rate);
            var now = (start + n) / (double)rate;
            while (nextTick <= now)
            {
                onsets.Clear();
                tracker.Update(monitor.Values, TickSeconds, onsets);
                if (onsets.Any(o => o.Band == OnsetBand.Low)) result.Add((nextTick, nextTick));
                nextTick += TickSeconds;
            }
        }

        return result;
    }

    private static string Score(List<(double Known, double Onset)> found, List<double> kicks, double seconds)
    {
        var used = new bool[found.Count];
        var late = new List<double>();
        foreach (var kick in kicks)
        {
            for (var i = 0; i < found.Count; i++)
            {
                if (used[i]) continue;
                if (found[i].Onset < kick - 0.01 || found[i].Onset > kick + 0.12) continue;
                used[i] = true;
                late.Add((found[i].Known - kick) * 1000);
                break;
            }
        }

        var falses = used.Count(u => !u);
        var stolen = 0;
        foreach (var kick in kicks)
        {
            var got = found.Where((f, i) => used[i] && f.Onset >= kick - 0.01 && f.Onset <= kick + 0.12).Any();
            if (!got && found.Where((f, i) => !used[i] && f.Onset < kick && f.Onset > kick - 0.11).Any()) stolen++;
        }

        var hit = kicks.Count == 0 ? "   —" : $"{100.0 * late.Count / kicks.Count,4:0}%";
        var perMinute = falses * 60 / seconds;
        late.Sort();
        var lateText = late.Count == 0
            ? "        —        "
            : $"{Pct(late, 0.5),4:0} /{Pct(late, 0.9),4:0} /{late[^1],4:0}";
        return $"{hit}  {perMinute,6:0.0}   {lateText,17}  抢{stolen,2}";
    }

    private static (string Hit, double PerMinute) Brief(List<(double Known, double Onset)> found, List<double> kicks, double seconds)
    {
        var used = new bool[found.Count];
        var matched = 0;
        foreach (var kick in kicks)
        {
            for (var i = 0; i < found.Count; i++)
            {
                if (used[i] || found[i].Onset < kick - 0.01 || found[i].Onset > kick + 0.12) continue;
                used[i] = true;
                matched++;
                break;
            }
        }

        var hit = kicks.Count == 0 ? "—" : $"{100.0 * matched / kicks.Count:0}%";
        return (hit, used.Count(u => !u) * 60 / seconds);
    }

    private static void Collect(List<(double Known, double Onset)> found, List<double> kicks, List<double> lates)
    {
        var used = new bool[found.Count];
        foreach (var kick in kicks)
        {
            for (var i = 0; i < found.Count; i++)
            {
                if (used[i] || found[i].Onset < kick - 0.01 || found[i].Onset > kick + 0.12) continue;
                used[i] = true;
                lates.Add((found[i].Known - kick) * 1000);
                break;
            }
        }
    }

    private static double Median(List<double> xs)
    {
        if (xs.Count == 0) return double.NaN;
        var sorted = xs.OrderBy(x => x).ToList();
        return sorted[sorted.Count / 2];
    }

    private static List<(double Onset, double Strength)> RunKickStrengths(float[] samples, int rate, KickTuning tuning)
    {
        var detector = new KickDetector(tuning);
        var found = new List<KickHit>();
        var result = new List<(double, double)>();
        var batch = (int)(rate * BatchSeconds);
        for (var start = 0; start < samples.Length; start += batch)
        {
            found.Clear();
            detector.Process(samples.AsSpan(start, Math.Min(batch, samples.Length - start)), rate, found);
            result.AddRange(found.Select(h => ((start + h.Offset) / (double)rate, h.Strength)));
        }

        return result;
    }

    /// <summary>响轻交替的四拍底鼓（0.8 / 0.3），加镲，可选拨弦贝斯。</summary>
    private static (float[] Samples, List<double> Kicks) BuildAccents(int rate, double seconds, bool bass)
    {
        var rng = new Lcg(7);
        var buffer = new double[(int)(seconds * rate)];
        var kicks = new List<double>();
        var i = 0;
        for (var t = 0.5; t < seconds - 0.5; t += 0.5, i++)
        {
            AddKick(buffer, rate, t, i % 2 == 0 ? 0.8 : 0.3, rng);
            AddHat(buffer, rate, t + 0.25, rng);
            kicks.Add(t);
        }

        double[] notes = [41.2, 55.0, 61.7, 49.0];
        if (bass)
        {
            for (var k = 0; k * 0.25 < seconds - 0.5; k++) AddPluck(buffer, rate, k * 0.25, 0.25, notes[(k / 2) % notes.Length], 0.2);
        }

        var samples = new float[buffer.Length];
        for (var k = 0; k < buffer.Length; k++) samples[k] = (float)Math.Clamp(buffer[k] + (0.01 * rng.Pink()), -1, 1);
        return (samples, kicks);
    }

    private static double Pct(List<double> sorted, double p) => sorted[Math.Min(sorted.Count - 1, (int)(p * sorted.Count))];

    // ───────────────────────── 合成 ─────────────────────────

    private enum BassKind { None, Plucked, Staccato, Sustained, Sixteenth }

    /// <summary>底鼓的音色：原来那一种 / 每下不一样的真鼓 / 808（又低又长、没有嗒）/ 原声鼓（嗒更重、身子短）。</summary>
    private enum KickKind { Standard, Varied, Eight08, Acoustic }

    private enum VoiceKind { None, Male, Female, LoudMale }

    private static (float[] Samples, List<double> Kicks) Build(
        int rate, double seconds, double kick, BassKind bass, bool syncopated = false, double introSeconds = 0,
        VoiceKind voice = VoiceKind.None, double bpm = 0, KickKind kind = KickKind.Standard, bool pickup = false, bool fills = false, double bassLevel = 0.6)
    {
        var rng = new Lcg(20260923);
        var n = (int)(seconds * rate);
        var buffer = new double[n];
        if (bpm <= 0) bpm = syncopated ? 128 : Bpm;
        var beat = 60 / bpm;
        var sixteenth = beat / 4;
        var kicks = new List<double>();

        // 底鼓：四拍，或者切分（每小节 16 格里的 0 3 6 10 11 14）。
        var pattern = syncopated ? new[] { 0, 3, 6, 10, 11, 14 } : pickup ? new[] { 0, 4, 8, 12, 14 } : new[] { 0, 4, 8, 12 };
        var bars = (int)(seconds / (beat * 4)) + 1;
        for (var bar = 0; bar < bars; bar++)
        {
            // 加花：每四小节最后一小节后两拍不踩底鼓、军鼓打十六分；每两小节末尾补一下八分双踩（第四拍反拍）。
            var cells = !fills ? pattern
                : bar % 4 == 3 ? [0, 4]
                : bar % 2 == 1 ? [0, 4, 8, 12, 14]
                : pattern;
            if (fills && bar % 4 == 3)
            {
                for (var k = 8; k < 16; k++)
                {
                    var ft = (bar * beat * 4) + (k * sixteenth);
                    if (ft < introSeconds || ft > seconds - 0.5) continue;
                    AddSnare(buffer, rate, ft, rng);
                }
            }

            foreach (var cell in cells)
            {
                var t = (bar * beat * 4) + (cell * sixteenth) + (0.012 * rng.White());
                if (t < introSeconds || t > seconds - 0.5) continue;
                if (kick > 0)
                {
                    if (kind == KickKind.Standard) AddKick(buffer, rate, t, kick, rng);
                    else AddKickOf(buffer, rate, t, kick, rng, kind);
                    kicks.Add(t);
                }

                // 军鼓在 2、4 拍，镲每个八分音符（只在进鼓之后）。
            }

            for (var eighth = 0; eighth < 8; eighth++)
            {
                var t = (bar * beat * 4) + (eighth * beat / 2);
                if (t < introSeconds || t > seconds - 0.5) continue;
                AddHat(buffer, rate, t, rng);
                if (eighth is 2 or 6) AddSnare(buffer, rate, t, rng);
            }
        }

        // 贝斯。
        double[] notes = [41.2, 55.0, 61.7, 49.0, 73.4, 55.0, 46.2, 65.4];
        if (bass == BassKind.Plucked)
        {
            // 八分音符，连着拨（上一个音结束下一个音才起），整首都有，前奏里轻一点。
            for (var i = 0; ; i++)
            {
                var t = i * beat / 2;
                if (t > seconds - 0.5) break;
                var level = t < introSeconds ? 0.18 : 0.35;
                AddPluck(buffer, rate, t, beat / 2, notes[(i / 2) % notes.Length], level);
            }
        }
        else if (bass == BassKind.Sixteenth)
        {
            // 十六分音符的拨弦贝斯，一直在走、每一下都重新起音，和底鼓差不多响 —— 真机上那首歌的低频就是这样塞满的。
            for (var i = 0; ; i++)
            {
                var t = i * beat / 4;
                if (t > seconds - 0.5) break;
                AddPluck(buffer, rate, t, beat / 4, notes[(i / 4) % notes.Length], i % 4 == 0 ? 0.4 : 0.32, decay: 0.3);
            }
        }
        else if (bass == BassKind.Sustained)
        {
            // 一小节一个长音（合成贝斯铺底，3 秒衰减），和底鼓差不多响 —— 底鼓落在一个一直响着的低音上。
            for (var i = 0; ; i++)
            {
                var t = i * beat * 4;
                if (t > seconds - 0.5) break;
                AddPluck(buffer, rate, t, beat * 4, notes[i % notes.Length], 0.45, decay: 3);
            }
        }
        else if (bass == BassKind.Staccato)
        {
            // 反拍的合成贝斯：锯齿、1ms 起音、140ms 一下就断，和底鼓一样响。
            for (var i = 0; ; i++)
            {
                var t = (i * beat) + (beat / 2);
                if (t > seconds - 0.5) break;
                if (t < introSeconds) continue;
                AddSynthBass(buffer, rate, t, notes[i % notes.Length], bassLevel);
            }
        }

        // 人声：两小节一句，一句 12 个字、一字一个八分音符；**每个字都比拍子早 60ms**（唱的人往前赶，
        // 句首更是常见地抢在强拍前），句首带一个爆破音（p / b）。
        if (voice != VoiceKind.None)
        {
            double[] male = [110, 123.5, 130.8, 146.8, 130.8, 110, 98, 110, 130.8, 164.8, 146.8, 123.5];
            var melody = voice == VoiceKind.Female ? male.Select(f => f * 2).ToArray() : male;
            var voiceLevel = voice == VoiceKind.LoudMale ? 0.7 : 0.35;
            for (var phrase = 0; ; phrase++)
            {
                var start = (phrase * beat * 8) + (beat * 4);
                if (start > seconds - 4) break;
                if (start < introSeconds) continue;
                for (var k = 0; k < melody.Length; k++)
                {
                    // 响男声：字头不全在八分音符上，有一半落在十六分音符的反拍（真歌里人声的节奏比鼓碎）。
                    var at = voice == VoiceKind.LoudMale && k % 2 == 1 ? start + (k * beat / 2) + (beat / 4) : start + (k * beat / 2) - 0.06;
                    AddSyllable(buffer, rate, at, beat / 2, melody[k], voiceLevel, plosive: k == 0 || (voice == VoiceKind.LoudMale && k % 3 == 0));
                }
            }
        }

        // 铺底：几个中频的长音 + 一点粉红噪声。
        for (var i = 0; i < n; i++)
        {
            var t = i / (double)rate;
            buffer[i] += 0.04 * (Math.Sin(2 * Math.PI * 220 * t) + Math.Sin(2 * Math.PI * 277.2 * t)
                + Math.Sin(2 * Math.PI * 329.6 * t) + Math.Sin(2 * Math.PI * 440 * t));
            buffer[i] += 0.02 * rng.Pink();
        }

        var samples = new float[n];
        for (var i = 0; i < n; i++) samples[i] = (float)Math.Clamp(buffer[i], -1, 1);
        return (samples, kicks);
    }

    /// <summary>底鼓：148Hz 往 48Hz 掉（25ms），160ms 衰减，开头 4ms 一下宽带的「嗒」。</summary>
    private static void AddKick(double[] buffer, int rate, double at, double level, Lcg rng)
    {
        var start = (int)(at * rate);
        var length = (int)(0.5 * rate);
        for (var i = 0; i < length && start + i < buffer.Length; i++)
        {
            var t = i / (double)rate;
            var phase = 2 * Math.PI * ((48 * t) + (100 * 0.025 * (1 - Math.Exp(-t / 0.025))));
            var env = Math.Exp(-t / 0.16) * Math.Min(1, t / 0.0015);
            var click = 0.25 * rng.White() * Math.Exp(-t / 0.004);
            buffer[start + i] += level * ((env * Math.Sin(phase)) + click);
        }
    }

    /// <summary>别的音色的底鼓；真鼓与原声鼓每一下力度 ±4dB、音高 ±5%、衰减 ±20%、嗒的轻重各不一样。</summary>
    private static void AddKickOf(double[] buffer, int rate, double at, double level, Lcg rng, KickKind kind)
    {
        double f0 = 148, f1 = 48, glide = 0.025, decay = 0.16, click = 0.25, clickTau = 0.004;
        if (kind == KickKind.Eight08)
        {
            f0 = 110;
            f1 = 45;
            glide = 0.05;
            decay = 0.5;
            click = 0.02;
        }
        else if (kind == KickKind.Acoustic)
        {
            f0 = 120;
            f1 = 62;
            glide = 0.012;
            decay = 0.12;
            click = 0.5;
            clickTau = 0.002;
        }

        if (kind is KickKind.Varied or KickKind.Acoustic)
        {
            level *= Math.Pow(10, rng.White() * 8 / 20);
            var pitch = 1 + (rng.White() * 0.1);
            f0 *= pitch;
            f1 *= pitch;
            decay *= 1 + (rng.White() * 0.4);
            click *= 1 + (rng.White() * 1.2);
        }

        var start = (int)(at * rate);
        var length = (int)(Math.Min(1.2, decay * 5) * rate);
        for (var i = 0; i < length && start + i < buffer.Length; i++)
        {
            var t = i / (double)rate;
            var phase = 2 * Math.PI * ((f1 * t) + ((f0 - f1) * glide * (1 - Math.Exp(-t / glide))));
            var env = Math.Exp(-t / decay) * Math.Min(1, t / 0.0015);
            var c = click * rng.White() * Math.Exp(-t / clickTau);
            buffer[start + i] += level * ((env * Math.Sin(phase)) + c);
        }
    }

    private static void AddSnare(double[] buffer, int rate, double at, Lcg rng)
    {
        var start = (int)(at * rate);
        var length = (int)(0.4 * rate);
        for (var i = 0; i < length && start + i < buffer.Length; i++)
        {
            var t = i / (double)rate;
            buffer[start + i] += (0.3 * rng.White() * Math.Exp(-t / 0.1)) + (0.2 * Math.Sin(2 * Math.PI * 190 * t) * Math.Exp(-t / 0.05));
        }
    }

    private static void AddHat(double[] buffer, int rate, double at, Lcg rng)
    {
        var start = (int)(at * rate);
        var length = (int)(0.15 * rate);
        var previous = 0.0;
        for (var i = 0; i < length && start + i < buffer.Length; i++)
        {
            var t = i / (double)rate;
            var white = rng.White();
            buffer[start + i] += 0.12 * (white - previous) * Math.Exp(-t / 0.03);
            previous = white;
        }
    }

    /// <summary>
    /// 人声的一个字：元音「啊」（共振峰 700 / 1100 / 2500Hz 给谐波加权，谐波按 1/h 往下掉），基频带 5.5Hz 的颤音，
    /// 15ms 起音、下一个字之前 30ms 收掉。<paramref name="plosive"/>：字头一个爆破音 —— 90Hz、12ms 衰减的一下低频冲击
    /// （混音时人声通常过 80–100Hz 高通，按削掉一半算）。
    /// </summary>
    private static void AddSyllable(double[] buffer, int rate, double at, double duration, double f0, double level, bool plosive)
    {
        var start = (int)(at * rate);
        var length = (int)(duration * rate);
        var count = Math.Min(24, (int)(5000 / f0));
        var weights = new double[count + 1];
        var norm = 0.0;
        for (var h = 1; h <= count; h++)
        {
            var f = h * f0;
            var formant = Math.Exp(-Math.Pow((f - 700) / 130, 2)) + (0.7 * Math.Exp(-Math.Pow((f - 1100) / 150, 2)))
                + (0.3 * Math.Exp(-Math.Pow((f - 2500) / 250, 2)));
            weights[h] = (0.3 + formant) / h;
            norm += weights[h];
        }

        for (var i = 0; i < length && start + i < buffer.Length; i++)
        {
            if (start + i < 0) continue;
            var t = i / (double)rate;
            var env = Math.Min(1, t / 0.015) * Math.Min(1, (duration - t) / 0.03);
            var phase = 2 * Math.PI * f0 * (t + (0.006 / (2 * Math.PI * 5.5) * (1 - Math.Cos(2 * Math.PI * 5.5 * t))));
            var v = 0.0;
            for (var h = 1; h <= count; h++) v += weights[h] * Math.Sin(h * phase);
            var pop = plosive && t < 0.06 ? 0.5 * Math.Sin(2 * Math.PI * 90 * t) * Math.Exp(-t / 0.012) : 0;
            buffer[start + i] += level * ((env * v / norm * 2) + pop);
        }
    }

    /// <summary>拨弦贝斯：六个谐波，8ms 起音、默认 0.8s 衰减，到下一个音之前 10ms 收掉。</summary>
    private static void AddPluck(double[] buffer, int rate, double at, double duration, double f0, double level, double decay = 0.8)
    {
        var start = (int)(at * rate);
        var length = (int)(duration * rate);
        for (var i = 0; i < length && start + i < buffer.Length; i++)
        {
            var t = i / (double)rate;
            var env = (1 - Math.Exp(-t / 0.008)) * Math.Exp(-t / decay) * Math.Min(1, (duration - t) / 0.01);
            var v = 0.0;
            for (var h = 1; h <= 6; h++) v += Math.Sin(2 * Math.PI * f0 * h * t) / Math.Pow(h, 1.2);
            buffer[start + i] += level * env * v * 0.6;
        }
    }

    /// <summary>合成贝斯：锯齿（十个谐波），1ms 起音、140ms 就断、15ms 收尾。</summary>
    private static void AddSynthBass(double[] buffer, int rate, double at, double f0, double level)
    {
        var start = (int)(at * rate);
        var length = (int)(0.155 * rate);
        for (var i = 0; i < length && start + i < buffer.Length; i++)
        {
            var t = i / (double)rate;
            var env = Math.Min(1, t / 0.001) * Math.Min(1, (0.155 - t) / 0.015);
            var v = 0.0;
            for (var h = 1; h <= 10; h++) v += Math.Sin(2 * Math.PI * f0 * h * t) / h;
            buffer[start + i] += level * env * v * 0.55;
        }
    }

    /// <summary>固定种子的噪声，可重复。</summary>
    private sealed class Lcg(uint seed)
    {
        private uint _state = seed;
        private double _p0, _p1, _p2;

        public double White()
        {
            _state = (_state * 1664525) + 1013904223;
            return ((_state >> 8) / (double)0x00FFFFFF) - 0.5;
        }

        public double Pink()
        {
            var white = White();
            _p0 = (0.99765 * _p0) + (white * 0.0990460);
            _p1 = (0.96300 * _p1) + (white * 0.2965164);
            _p2 = (0.57000 * _p2) + (white * 1.0526913);
            return (_p0 + _p1 + _p2 + (white * 0.1848)) * 0.35;
        }
    }
}
