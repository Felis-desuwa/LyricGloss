using System.IO;
using System.Net;
using System.Net.Http;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Translation;
using LyricGloss.Overlay;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 「空译文」有三种，混在一起两头都错：
/// 模型按提示词要求主动留空（语气词）是结论；模型漏了这一行要补；服务回了 200 却什么都没给是失败。
///
/// 原来前两种都记成缺失，于是一首夹着几句「Oh yeah」的日文歌每次播放都要补译一次、永远补不完；
/// 第三种又记成「完成，0 行」存进缓存，用户看到的是没有译文、也没有任何提示。
/// 歌词全部是自造的短句。
/// </summary>
public class BlankTranslationTests
{
    /// <summary>本地认不出是语气词、要靠模型判断的一行。</summary>
    private const string OddCry = "ぴぎゃぽん";

    // ==================== 本地就能判定的语气词 ====================

    [Theory]
    [InlineData("Oh yeah")]
    [InlineData("Yeah! (Oh, oh)")]
    [InlineData("Oh… yeah！（wow）")]
    [InlineData("La la la、la la la")]
    [InlineData("♪ na na na ♪")]
    public void 日韩歌里整行语气词不送去翻译(string line)
    {
        foreach (var neighbour in new[] { "きみのこえ", "너의 목소리" })
        {
            Assert.Equal(LineDisposition.NoContent, LanguageDetect.Analyze([neighbour, line])[1]);
        }
    }

    [Theory]
    [InlineData("Oh my love")]
    [InlineData("Baby I need you")]
    [InlineData("Yeah, tonight")]
    [InlineData("I say yeah")]
    [InlineData("oh 永遠")]
    public void 日韩歌里带实词的行照样翻译(string line)
    {
        foreach (var neighbour in new[] { "きみのこえ", "너의 목소리" })
        {
            Assert.Equal(LineDisposition.Translate, LanguageDetect.Analyze([neighbour, line])[1]);
        }
    }

    [Fact]
    public async Task 老缓存里缺着语气词的_下次播放不发请求就补全()
    {
        // 这就是用户库里已经有的那种：第 1 行「Oh yeah」当年被判成要翻译，模型每次都给空串，每次播放都补一遍。
        string[] song = ["きみのこえ", "Oh yeah", "そらのいろ"];
        var cached = new TranslationResult("FP", ["你的声音", "", "天空的颜色"], "Fake/test", [1]);
        var backend = new FakeModel((_, _) => throw new InvalidOperationException("不该发请求"));
        var job = new JobProbe();

        await job.RunAsync(backend, song, cached);

        Assert.Equal(0, backend.Calls);
        Assert.Empty(job.Failures);
        Assert.True(job.Result!.IsComplete);
        Assert.Equal(["你的声音", "", "天空的颜色"], job.Result.Lines);
    }

    [Theory]
    [InlineData("はる")]
    [InlineData("あおいそら")]
    [InlineData("はな、はな")]
    [InlineData("나라")]
    [InlineData("하루 하루")]
    [InlineData("la vida")]
    [InlineData("Baby love")]
    [InlineData("感傷")]
    [InlineData("♪")]
    public void 有实词的行不当成拟声词(string line) => Assert.False(LanguageDetect.LooksLikeVocables(line));

    [Fact]
    public void 很长的拟声词不会让判断卡住()
    {
        // 「hoohoo…」有不止一种切法，结尾再跟一个认不出的字母：会回溯的正则要把所有切法试一遍，几分钟都出不来。
        var clock = System.Diagnostics.Stopwatch.StartNew();
        foreach (var unit in new[] { "hoo", "woo", "oh", "yeah", "イェー", "ヘーイ", "シャララ", "ア", "샤라라" })
        {
            Assert.True(LanguageDetect.LooksLikeVocables(string.Concat(Enumerable.Repeat(unit, 60))));
            Assert.False(LanguageDetect.LooksLikeVocables(string.Concat(Enumerable.Repeat(unit, 60)) + "ж"));
        }

        Assert.True(clock.ElapsedMilliseconds < 2000, $"用了 {clock.ElapsedMilliseconds}ms");
    }

    // ==================== 模型明确留空 ====================

    [Fact]
    public async Task 模型两次都明确留空才算结论()
    {
        var song = JapaneseSong(12, OddCry);
        var backend = new FakeModel((index, _) => index == 5 ? "" : "译" + index);

        var result = await Translate(backend, song);

        Assert.Equal(2, backend.Calls);   // 第一次留空还要再问一次，不能一次就信
        Assert.True(result.IsComplete);
        Assert.Equal(11, result.TranslatedCount);
    }

    [Fact]
    public async Task 第一次留空第二次给了译文就用译文()
    {
        var song = JapaneseSong(12, OddCry);
        var result = await Translate(new FakeModel((index, call) => index == 5 && call == 1 ? "" : "译" + index), song);

        Assert.Equal("译5", result.Lines[5]);
        Assert.True(result.IsComplete);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task 有一次根本没给这个行号就仍算缺(int omittedCall)
    {
        var song = JapaneseSong(12, OddCry);
        var result = await Translate(
            new FakeModel((index, call) => index != 5 ? "译" + index : call == omittedCall ? null : ""), song);

        Assert.Equal([5], result.MissingIndices);
    }

    [Fact]
    public async Task 大半都留空时不信_除非那几行看着就是拟声词()
    {
        // 模型偷懒：十二行里只译了两行，其余全填空串，问两遍都一样。照单全收的话这十行以后再也不补。
        var song = JapaneseSong(12, "ララララ");
        var result = await Translate(new FakeModel((index, _) => index < 2 ? "译" + index : ""), song);

        Assert.Equal([2, 3, 4, 6, 7, 8, 9, 10, 11], result.MissingIndices);   // 5 是「ララララ」，两边都认
    }

    [Fact]
    public async Task 长歌里只有一批偷懒也不信()
    {
        // 按整首算比例的话，200 行里这一批只占四成，会被当成「少数几行留空」收下。
        var song = JapaneseSong(200, "ひとり");
        var result = await Translate(new FakeModel((index, _) => index is >= 80 and < 160 ? "" : "译" + index), song);

        Assert.Equal(Enumerable.Range(80, 80), result.MissingIndices);
    }

    [Fact]
    public async Task 补译时只剩几行全留空也能收敛()
    {
        // 补译那一批里只有缺的几行，全留空是常态。还按「这一批大半留空」算，就永远收敛不了。
        var song = JapaneseSong(30, OddCry);
        song[9] = OddCry;
        song[20] = OddCry;
        var lines = song.Select((_, i) => i is 5 or 9 or 20 ? "" : "译" + i).ToArray();
        var backend = new FakeModel((_, _) => "");
        var job = new JobProbe();

        await job.RunAsync(backend, song, new TranslationResult("FP", lines, "Fake/test", [5, 9, 20]));

        Assert.Empty(job.Failures);
        Assert.True(job.Result!.IsComplete);
        Assert.Equal(27, job.Result.TranslatedCount);

        // 存进去再读出来仍然是完整的 —— 控制器据此决定下次播放要不要再发请求。
        var path = Path.Combine(Path.GetTempPath(), $"lyricgloss-blank-{Guid.NewGuid():N}.db");
        try
        {
            using (var cache = new TranslationCache(path))
            {
                cache.Put(job.Result, "zh", "t", "a");
                Assert.True(cache.Get("FP", "Fake/test", "zh", sourceLines: song)!.IsComplete);
            }
        }
        finally
        {
            SqlitePools.ReleaseCache(path);
            File.Delete(path);
        }
    }

    [Fact]
    public async Task 中文歌里的几句拟声词也能收敛()
    {
        // 该译的只有这两句，全留空也不是偷懒：整段里别的行都已经是中文。
        string[] song = ["今天天气很好", "Shubidubap", "我们一起走吧", "Shubidubap ey", "慢慢走", "走到天亮"];
        var result = await Translate(new FakeModel((_, _) => ""), song);
        Assert.True(result.IsComplete);
    }

    [Fact]
    public void 补译没碰过的缺失行仍然算缺()
    {
        var merged = TranslationResult.Merge(
            new TranslationResult("FP", ["甲", "", "", ""], "Fake/test", [1, 2, 3]),
            new TranslationResult("FP", ["", "乙", "", ""], "Fake/test", [], resolvedBlanks: [2]));

        Assert.Equal([3], merged.MissingIndices);
    }

    // ==================== 回了 200 却没有译文 ====================

    [Fact]
    public async Task 一行译文都读不出来时走失败出口()
    {
        // 原来这里记「完成，0/3 行」、写进缓存、算翻译了一首，用户一句提示都看不到。
        var backend = new FakeModel((_, _) => null);
        var job = new JobProbe();

        await job.RunAsync(backend, EnglishSong(3));

        Assert.Null(job.Result);
        Assert.Contains("没有能用的译文", Assert.Single(job.Failures));
    }

    [Fact]
    public async Task 真歌词全填空串也是失败()
    {
        var job = new JobProbe();
        await job.RunAsync(new FakeModel((_, _) => ""), EnglishSong(10));

        Assert.Null(job.Result);
        Assert.Single(job.Failures);
    }

    [Fact]
    public async Task 缓存着的空结果补译时还是什么都没有_照样报失败()
    {
        // 改之前存进去的「完成，0 行」。还当补译成功的话，用户永远不知道为什么没有译文。
        var song = EnglishSong(4);
        var job = new JobProbe();
        await job.RunAsync(new FakeModel((_, _) => null), song, new TranslationResult("FP", ["", "", "", ""], "Fake/test", [0, 1, 2, 3]));

        Assert.Null(job.Result);
        Assert.Single(job.Failures);
    }

    [Fact]
    public async Task 已经有译文的歌补不出最后一行不算失败()
    {
        var job = new JobProbe();
        await job.RunAsync(new FakeModel((_, _) => null), EnglishSong(3), new TranslationResult("FP", ["甲", "", "丙"], "Fake/test", [1]));

        Assert.Empty(job.Failures);
        Assert.Equal([1], job.Result!.MissingIndices);
    }

    [Theory]
    [InlineData("ラララ", "ルルル ルルル", "ああ、ああ", "ウォーウォー", "ヘイ！ヘイ！")]
    [InlineData("라라라", "나나나 나나나", "오오오", "아 아 아", "헤이 헤이")]
    [InlineData("Sha la la", "Doo wop, doo wop", "Shalalala", "Oh oh", "Bop bop ba")]
    public async Task 整首都是拟声词_模型全留空不是失败(params string[] song)
    {
        var job = new JobProbe();
        var backend = new FakeModel((_, _) => "");

        await job.RunAsync(backend, song);

        Assert.Empty(job.Failures);
        Assert.True(job.Result!.IsComplete);
        Assert.Equal(1, backend.Calls);   // 两边都认是拟声词，不必再问一遍
    }

    [Fact]
    public async Task 不支持流式的服务_说清楚而且不重试()
    {
        // 自建服务不认 stream 参数，照样把整段 JSON 一次性回来：我们只读 data: 行，一个字都读不到。
        var handler = new WholeReply(
            """{"choices":[{"message":{"role":"assistant","content":"{\"0\":\"译\"}"},"finish_reason":"stop"}]}""");
        using var translator = OnlineServiceCatalog.Custom.CreateTranslator(
            "", "m", "http://localhost:1/v1", http: new HttpClient(handler));
        var job = new JobProbe();

        await job.RunAsync(translator, EnglishSong(3));

        Assert.Null(job.Result);
        Assert.Contains("流式", Assert.Single(job.Failures));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task 不支持流式的服务_测试连接不报正常()
    {
        using var translator = OnlineServiceCatalog.Custom.CreateTranslator(
            "", "m", "http://localhost:1/v1", http: new HttpClient(new WholeReply("""{"choices":[]}""")));

        var probe = await translator.ProbeGenerationAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.NotEqual(GenerationProbeOutcome.Generated, probe.Outcome);
        Assert.Contains("流式", probe.Reason);
    }

    // ==================== 工具 ====================

    private static string[] EnglishSong(int count) =>
        Enumerable.Range(0, count).Select(i => $"walking down the road number {i}").ToArray();

    /// <summary>一首自造的日文歌，第 5 行换成 <paramref name="fifth"/>。</summary>
    private static string[] JapaneseSong(int count, string fifth)
    {
        var song = Enumerable.Range(0, count).Select(i => $"{i}ばんめのみちをあるく").ToArray();
        song[5] = fifth;
        return song;
    }

    private static Task<TranslationResult> Translate(ITranslator translator, string[] song) =>
        new TranslationPipeline(translator).TranslateAsync(song, "FP", TrackInfo.Unknown, CancellationToken.None);

    /// <summary>逐行作答：(行号, 第几次问到这一行) → 译文；null 表示不给这个行号。</summary>
    private sealed class FakeModel(Func<int, int, string?> answer) : ITranslator
    {
        private readonly Dictionary<int, int> _asked = [];

        public int Calls { get; private set; }

        public string Name => "Fake/test";

        public string Model => "test";

        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<TranslationBatchResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            var lines = new Dictionary<int, string>();
            foreach (var index in request.Lines.Keys)
            {
                _asked[index] = _asked.GetValueOrDefault(index) + 1;
                if (answer(index, _asked[index]) is { } text) lines[index] = text;
            }

            return Task.FromResult(new TranslationBatchResult(lines, new TokenUsage(10, 5)));
        }

        public void Dispose() { }
    }

    private sealed class JobProbe
    {
        public List<string> Failures { get; } = [];

        public TranslationResult? Result { get; private set; }

        public Task RunAsync(ITranslator translator, string[] lines, TranslationResult? cached = null) =>
            TranslationJob.RunAsync(
                translator, lines, "FP", TrackInfo.Unknown, cached, onPartial: null,
                onCompleted: (result, _) => Result = result, onFailed: Failures.Add, CancellationToken.None);
    }

    /// <summary>回 200，正文一次性给完，不是 SSE。</summary>
    private sealed class WholeReply(string body) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
