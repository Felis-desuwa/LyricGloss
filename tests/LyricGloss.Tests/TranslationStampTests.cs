using System.IO;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Translation;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 译文按**起翻译那一刻**的引擎、模型、语言存，不按存的那一刻设置里写着什么。
///
/// 存错语言的译文看不出来是错的：缓存照常命中、秒出，只是每次放这首都是另一种语言，得手动重译才好。
/// </summary>
public sealed class TranslationStampTests : IDisposable
{
    private const string Simplified = "简体中文";
    private const string Traditional = "繁體中文";

    private static readonly TrackInfo Track = new("Song", "Artist", "Album");
    private static readonly string[] Main = ["one", "two", "three", "four", "five"];
    private static readonly string[] Mini = ["one", "two", "three", "four"];

    private static readonly TranslationStamp Old = new("Fake/test", "test", Simplified);
    private static readonly TranslationStamp Wanted = Old with { Language = Traditional };

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"lyricgloss-stamp-{Guid.NewGuid():N}.db");
    private readonly TranslationCache _cache;
    private readonly CacheGuard _store;

    public TranslationStampTests()
    {
        _cache = new TranslationCache(_path);
        _store = new CacheGuard(_cache, () => 0, (_, _) => { });
    }

    public void Dispose()
    {
        _cache.Dispose();
        SqlitePools.ReleaseCache(_path);
        try
        {
            File.Delete(_path);
        }
        catch (IOException)
        {
            // 临时库删不掉不该让测试失败。
        }
    }

    private static TranslationResult Translated(string fingerprint, string[] source) =>
        new(fingerprint, [.. source.Select(s => "译" + s)], "Fake/test");

    // ==================== 迁移 ====================

    [Fact]
    public void 语言换过之后切到迷你播放器不沿用旧译文()
    {
        // 已有简体译文、设置切到繁體，再在主窗口与迷你播放器之间切一次。
        var held = Translated("FP-MAIN", Main);

        Assert.Null(TranslationInheritance.Inherit(held, Main, Old, "FP-MINI", Mini, Wanted));
        Assert.NotNull(TranslationInheritance.Inherit(held, Main, Old, "FP-MINI", Mini, Old));
    }

    [Fact]
    public void 只换了模型时照样沿用_仍存在原来的模型下()
    {
        var held = Translated("FP-MAIN", Main);
        var newModel = Old with { Engine = "Fake/new", Model = "new" };

        var inherited = TranslationInheritance.Inherit(held, Main, Old, "FP-MINI", Mini, newModel);
        Assert.NotNull(inherited);

        Old.Save(_cache, inherited!, Track);
        Assert.NotNull(Old.Load(_cache, "FP-MINI"));
        Assert.Null(newModel.Load(_cache, "FP-MINI"));
    }

    [Fact]
    public void 存在哪种语言下只看起翻译那一刻()
    {
        Old.Save(_cache, Translated("FP", Main), Track);

        Assert.NotNull(Old.Load(_cache, "FP"));
        Assert.Null(Wanted.Load(_cache, "FP"));
    }

    // ==================== 预热 ====================

    private static readonly LrcLyrics Lyrics = new(Main, [], Synced: false);

    private Task<PrewarmedTranslation?> Prewarm(ITranslator translator, TranslationStamp stamp) =>
        PrewarmedTranslation.RunAsync(Lyrics, Track, translator, stamp, _store, CancellationToken.None);

    [Fact]
    public async Task 预热的译文按提示词与语言分开存_采纳时也都要对得上()
    {
        var stamp = Old with { Model = "test+p1234" };   // 自定义提示词的短哈希在模型名里
        var warm = await Prewarm(new Fake(), stamp);
        Assert.NotNull(warm);

        // 原来漏了提示词哈希：换了提示词之后，预热存下的旧译文会被当成新提示词的。
        Assert.NotNull(stamp.Load(_cache, Lyrics.ComputeFingerprint()));
        Assert.Null(Old.Load(_cache, Lyrics.ComputeFingerprint()));

        var adopted = warm!.AdoptFor("FP-REAL", Main, stamp);
        Assert.Equal("FP-REAL", adopted?.DocFingerprint);
        Assert.Equal("译one", adopted!.Lines[0]);

        Assert.Null(warm.AdoptFor("FP-REAL", Main, stamp with { Language = Traditional }));
        Assert.Null(warm.AdoptFor("FP-REAL", Main, Old));
        Assert.Null(warm.AdoptFor("FP-REAL", Main, stamp with { Engine = "Other/test" }));
        Assert.Null(warm.AdoptFor("FP-REAL", Mini, stamp));
    }

    [Fact]
    public async Task 预热时后端坏了什么都不留()
    {
        var warm = await Prewarm(new Fake { Failure = new System.Net.Http.HttpRequestException("503") }, Old);

        Assert.Null(warm);
        Assert.Equal(0, _cache.Count());
        Assert.Empty(_cache.GetUsage().Entries);
    }

    [Fact]
    public async Task 预热时一行都没翻出来也不留()
    {
        // 后端没报错，只是回来的东西对不上行号。
        Assert.Null(await Prewarm(new Fake { Mute = true }, Old));
        Assert.Equal(0, _cache.Count());
    }

    [Fact]
    public async Task 整首都不用翻的歌照常算翻好了()
    {
        var chinese = new LrcLyrics(["你好世界", "再见世界"], [], Synced: false);
        var warm = await PrewarmedTranslation.RunAsync(
            chinese, Track, new Fake { Failure = new InvalidOperationException("不该来问") }, Old, _store, CancellationToken.None);

        Assert.NotNull(warm);
        Assert.Equal(1, _cache.Count());
    }

    [Fact]
    public async Task 预热命中缓存时不再问后端()
    {
        Old.Save(_cache, Translated(Lyrics.ComputeFingerprint(), Main), Track);
        var translator = new Fake();

        Assert.NotNull(await Prewarm(translator, Old));
        Assert.Equal(0, translator.Calls);
    }

    [Fact]
    public async Task 用量记在引擎族名下()
    {
        await Prewarm(new Fake(), Old);
        Assert.Equal("Fake", Assert.Single(_cache.GetUsage().Entries).Engine);
    }

    // ==================== 接线 ====================

    [Fact]
    public void 控制器里语言与提示词只在造后端那一处读()
    {
        // 起不了控制器，按源码守：别处再读一次设置，就又回到「按这个翻、按那个存」。
        var directory = Path.Combine(Path.GetDirectoryName(Here())!, "..", "..", "src", "LyricGloss", "Overlay");
        var source = string.Concat(Directory.GetFiles(directory, "LyricsOverlayController*.cs").Select(File.ReadAllText));

        Assert.Equal(1, Count(source, "_settings.TargetLanguage"));
        Assert.Equal(1, Count(source, "_settings.SystemPrompt"));

        // 译文与「它是按什么翻的」只许一起换：一处换译文（HoldTranslations），一处清空（重译）。
        Assert.Equal(1, Count(source, "_translationsStamp = stamp;"));
        Assert.Equal(1, Count(source, "_translations = result;"));
        Assert.Equal(3, Count(source, " _translations = "));
    }

    private static int Count(string source, string text) => source.Split(text).Length - 1;

    private static string Here([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    private sealed class Fake : ITranslator
    {
        public int Calls { get; private set; }
        public Exception? Failure { get; init; }
        public bool Mute { get; init; }

        public string Name => "Fake/test";
        public string Model => "test";

        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<TranslationBatchResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            if (Failure is not null) throw Failure;
            return Task.FromResult(Mute
                ? new TranslationBatchResult(new Dictionary<int, string>(), TokenUsage.None)
                : new TranslationBatchResult(
                    request.Lines.ToDictionary(l => l.Key, l => "译" + l.Value), new TokenUsage(10, 5)));
        }

        public void Dispose() { }
    }
}
