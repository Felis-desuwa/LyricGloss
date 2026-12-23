using System.Collections.Concurrent;
using LyricGloss.Core.Lyrics;
using Windows.Globalization;

namespace LyricGloss.Core.Interop;

/// <summary>
/// Windows 自带的日文分词 + 读音（<c>Windows.Globalization.JapanesePhoneticAnalyzer</c>）。罗马音（歌词条「逐词对齐」）只靠它出读音。
///
/// 选它而不是往程序里带一份词典（MeCab + IPADIC 之类）：系统自带、零体积、不联网；
/// 实测 2026-10-15 这台机器（系统区域 zh-CN、界面 en-US，没装日文输入法）照样能用，按文节给开头标记。
///
/// **只能在 STA 线程上调。** 同日实测：MTA 线程（主线程、线程池、自己起的 MTA 线程）上激活一律
/// <c>0x80040111 CLASS_E_CLASSNOTAVAILABLE</c>，换成 STA 线程就好 —— Windows PowerShell 默认是 STA，
/// 所以在那里试的时候看不出来。于是这里自己养一条后台 STA 线程（<see cref="Post"/>），活都排到它上面；
/// 在别的线程上调 <see cref="Analyze"/> 会被转过去、同步等结果。第一次调约 87ms（加载词典），之后一句约 2.7ms。
/// 不能借 UI 线程：整首几十句会让 UI 卡一拍。
///
/// 它的读音是字典读法：歌里的特殊读法（「運命」唱 さだめ、「本気」唱 マジ）会照字典标错；
/// 和一份人工罗马音对过一遍，数字见 docs/DEVELOPMENT.md「歌词条上的罗马音」。
///
/// 失败（系统没有这个组件、COM 出错、等超时）一律返回 null，调用方当「这一句不标」。从不抛。
/// </summary>
public static class JapanesePhonetics
{
    /// <summary>
    /// 一次喂多少字。文档没写上限，旧版 IME 接口是 100；按 100 切，切点落在代理对中间时往前挪一格。
    /// 歌词一行很少超过它 —— 超过时切点那个词会被拆成两个文节，只影响那一处的间距。
    /// </summary>
    public const int MaxInput = 100;

    /// <summary>从别的线程转过来时最多等多久。正常一句几毫秒；卡住了宁可这一句不标。</summary>
    private static readonly TimeSpan MarshalTimeout = TimeSpan.FromSeconds(5);

    private static readonly BlockingCollection<Action> Work = new();
    private static readonly object Gate = new();
    private static Thread? _worker;

    /// <summary>把一件活排到分词用的那条 STA 线程上（没起就起）。活里抛的异常吞掉 —— 这是纯附加功能，那条线程不能死。</summary>
    public static void Post(Action work)
    {
        EnsureWorker();
        Work.Add(work);
    }

    public static IReadOnlyList<PhoneticWord>? Analyze(string text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA) return AnalyzeHere(text);

        IReadOnlyList<PhoneticWord>? result = null;
        using var done = new ManualResetEventSlim();
        Post(() =>
        {
            result = AnalyzeHere(text);
            done.Set();
        });

        return done.Wait(MarshalTimeout) ? result : null;
    }

    private static IReadOnlyList<PhoneticWord>? AnalyzeHere(string text)
    {
        try
        {
            var words = new List<PhoneticWord>();
            var start = 0;
            while (start < text.Length)
            {
                var length = Math.Min(MaxInput, text.Length - start);
                if (length < text.Length - start && char.IsHighSurrogate(text[start + length - 1])) length--;

                foreach (var phoneme in JapanesePhoneticAnalyzer.GetWords(text.Substring(start, length)))
                {
                    words.Add(new PhoneticWord(phoneme.DisplayText ?? string.Empty, phoneme.YomiText ?? string.Empty, phoneme.IsPhraseStart));
                }

                start += length;
            }

            return words;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void EnsureWorker()
    {
        if (_worker is not null) return;

        lock (Gate)
        {
            if (_worker is not null) return;

            var thread = new Thread(Pump) { IsBackground = true, Name = "LyricGloss 日文分词" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            _worker = thread;
        }
    }

    private static void Pump()
    {
        foreach (var work in Work.GetConsumingEnumerable())
        {
            try
            {
                work();
            }
            catch (Exception)
            {
                // 见 Post：吞掉，接着干下一件。
            }
        }
    }
}
