using System.Globalization;
using System.Text;

namespace LyricGloss.Core.Lyrics;

/// <summary>一个词（文节）：原文里的那一段，和它头上标的罗马音（不需要标的 —— 标点、英文 —— 是空串）。</summary>
public sealed record RubyChunk(string Base, string Reading);

/// <summary>
/// 一句原文按词切开、每个词带着罗马音 —— 歌词条「逐词对齐」（设计稿「歌词条 · 罗马音」C，选定的）要画的东西。
///
/// **不变式：所有 <see cref="RubyChunk.Base"/> 拼起来逐字等于原文。** 显示的字永远是 Apple Music 的那一句，
/// 罗马音只是加在头上的；拼不回原文的切法一律不要（<see cref="RubyBuilder.Build"/> 返回 null）。
///
/// 值相等（逐段比，连 <see cref="IsWhole"/> 一起），所以可以挂在 <see cref="LyricFrame"/> 上：同一句每一拍重算出来的是不同实例，
/// 记录相等仍然成立，<c>BarFrameGate</c> 不会把每一拍都当成变了。
///
/// 另一种是 <see cref="IsWhole"/>：Apple 给了这一句的罗马音、但分不到每个词上（<see cref="AppleRomajiAligner"/>），
/// 整条放在原文上方、两行都左对齐。定的：拆不开时宁可整句放 Apple 的，也不显示词典猜的读音。
/// 高度与逐词那种完全一样（头上一条 + 原文一行），<c>BarLayout</c> 的预算不用分两种。
/// </summary>
public sealed class RubyLine : IEquatable<RubyLine>
{
    public RubyLine(IReadOnlyList<RubyChunk> chunks)
        : this(chunks, whole: false)
    {
    }

    private RubyLine(IReadOnlyList<RubyChunk> chunks, bool whole)
    {
        Chunks = chunks;
        IsWhole = whole;
        HasReading = chunks.Any(chunk => chunk.Reading.Length > 0);
    }

    public IReadOnlyList<RubyChunk> Chunks { get; }

    /// <summary>整句那种：只有一段，<see cref="RubyChunk.Base"/> 是整句原文、<see cref="RubyChunk.Reading"/> 是 Apple 的整句罗马音。</summary>
    public bool IsWhole { get; }

    /// <summary>至少有一个词标了罗马音（整句英文、纯标点的行是 false）。</summary>
    public bool HasReading { get; }

    public string Text => string.Concat(Chunks.Select(chunk => chunk.Base));

    /// <summary>整句只当一个词、不标音 —— 日文歌里那几句英文、或者读音出不来的行。</summary>
    public static RubyLine Plain(string text) => new([new RubyChunk(text, string.Empty)]);

    /// <summary>整句那种：Apple 的罗马音整条放在原文上方（见 <see cref="IsWhole"/>）。</summary>
    public static RubyLine Whole(string text, string reading) => new([new RubyChunk(text, reading)], whole: true);

    public bool Equals(RubyLine? other) =>
        other is not null && (ReferenceEquals(this, other) || (IsWhole == other.IsWhole && Chunks.SequenceEqual(other.Chunks)));

    public override bool Equals(object? obj) => Equals(obj as RubyLine);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(IsWhole);
        foreach (var chunk in Chunks) hash.Add(chunk);
        return hash.ToHashCode();
    }
}

/// <summary>
/// 整首歌的罗马音：要么整首标、要么整首不标。纯函数（分词器作为参数传进来）。
///
/// **只标日文歌**：含假名的行至少占非空行的一成（而且至少一行）。分词器会把纯汉字当日文读 ——
/// 中文歌里的「爱你」照样给你标 ai ni 之类的东西，所以判据必须按整首、按假名，与 <c>LanguageDetect</c> 同一个思路。
/// 标的那首里，英文行、读音出不来的行给一个不带读音的 <see cref="RubyLine"/>（不是 null）：
/// 歌词条看见 null 才收起头上那一条，这样一首歌唱下来那一条不会忽有忽无。
///
/// **读音先用 Apple 的**（<paramref name="apple"/>，见 <see cref="AppleRomaji"/>）：这一句 Apple 给了罗马音就按 <see cref="AppleRomajiAligner"/>
/// 分到词典切出的每个词上，分不开就整句放；Apple 没给的句子（整首没给、或这一句没给）才用词典的读音。
/// 「是不是日文歌」的判据不变（按假名），Apple 给没给罗马音不影响它。
/// </summary>
/// <param name="FromApple">读音来自 Apple 的行数（含整句的）。</param>
/// <param name="WholeLine">其中分不到词上、整句放的行数。</param>
public sealed record RubySong(RubyLine?[] Lines, bool IsJapanese, int WithReading, int Failed, int FromApple = 0, int WholeLine = 0)
{
    public static RubySong None(int count) => new(new RubyLine?[count], false, 0, 0);

    public static RubySong For(
        IReadOnlyList<string> lines, Func<string, IReadOnlyList<PhoneticWord>?> analyze, AppleRomaji? apple = null)
    {
        // 行数对不上的罗马音不是这一份歌词的：当没有（调用方本来就按指纹 + 行数取，这里再挡一次）。
        if (apple is not null && apple.Count != lines.Count) apple = null;

        var nonEmpty = 0;
        var kana = 0;
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            nonEmpty++;
            if (line.Any(Romaji.IsKana)) kana++;
        }

        if (kana == 0 || kana * 10 < nonEmpty) return None(lines.Count);

        var result = new RubyLine?[lines.Count];
        var withReading = 0;
        var failed = 0;
        var fromApple = 0;
        var whole = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line)) continue;

            RubyLine? ruby = null;

            // 英文句不标，Apple 给了也不标（它给的就是原文本身）。
            if (line.Any(RubyBuilder.IsJapanese))
            {
                var words = analyze(line);
                var dictionary = words is null ? null : RubyBuilder.Build(line, words);

                // 词典的切法当锚点，读音换成 Apple 的。分不开时是整句那种；Apple 这一句不是罗马字时是 null、退回词典。
                var aligned = AppleRomajiAligner.Align(line, dictionary, apple?[i]);
                if (aligned is not null)
                {
                    fromApple++;
                    if (aligned.IsWhole) whole++;
                    ruby = aligned;
                }
                else
                {
                    ruby = dictionary;
                    if (ruby is null) failed++;
                }
            }

            ruby ??= RubyLine.Plain(line);
            if (ruby.HasReading) withReading++;
            result[i] = ruby;
        }

        // 分词器整个不可用（每一句都出不来）、Apple 也没给：这首不标，别留一条空的头。
        return withReading == 0
            ? None(lines.Count) with { Failed = failed }
            : new RubySong(result, true, withReading, failed, fromApple, whole);
    }
}

/// <summary>分词器给的一个词：原样的字、读音（平假名）、是不是一个文节的开头。</summary>
public readonly record struct PhoneticWord(string Display, string Yomi, bool PhraseStart);

/// <summary>
/// 把分词结果（Windows 自带的 <c>JapanesePhoneticAnalyzer</c>，见 <c>Interop/JapanesePhonetics</c>）拼成 <see cref="RubyLine"/>。纯函数。
///
/// 实测 2026-10-15（这台机器，系统区域 zh-CN、界面 en-US，没装日文输入法也能用）：
/// <list type="bullet">
///   <item>它按文节给开头标记：「夜明け｜前の｜街を｜歩いて」—— 正好是设计稿上 C 的切法，所以一个文节就是一个词。</item>
///   <item>拉丁字母、数字、空格、标点在 <c>DisplayText</c> 里被换成了全角（"I love" → "Ｉ　ｌｏｖｅ"），
///         所以对回原文要按 NFKC 逐字比，不能直接拼。</item>
///   <item>读音会错：「２人」读成 にん、「運命」照字典读 うんめい（歌里常唱 さだめ）。这一层不纠正，见调用方。</item>
/// </list>
/// </summary>
public static class RubyBuilder
{
    /// <summary>
    /// 单独成词时按助词读、并且和前面隔一个空格的那些（「前の」→ mae no、「君が」→ kimi ga）。
    /// 只影响罗马音里的空格与 は/へ 的读法，不影响切词。动词词尾（いて、って）不在里面：「歩いて」要连着写 aruite。
    /// 「って」尤其别加：分词器把「笑ってよ」切成 笑｜って｜よ，加了就成了 wara tte yo（离屏目检时看到过）。
    /// </summary>
    private static readonly HashSet<string> Particles = new(StringComparer.Ordinal)
    {
        "の", "が", "を", "は", "に", "へ", "と", "で", "も", "や", "か", "よ", "ね", "な", "さ", "わ", "ぞ", "ぜ",
        "から", "まで", "より", "だけ", "しか", "ほど", "けど", "のに", "ので",
    };

    /// <summary>
    /// 拼不回原文（分词器多吐、少吐、改了字）返回 null —— 宁可这一句不标，也不显示一句跟 Apple Music 不一样的字。
    /// </summary>
    public static RubyLine? Build(string line, IReadOnlyList<PhoneticWord> words)
    {
        if (string.IsNullOrEmpty(line) || words.Count == 0) return null;

        // 1. 把每个词对回原文里的那一段。
        var spans = new List<(string Base, PhoneticWord Word)>(words.Count);
        var position = 0;
        foreach (var word in words)
        {
            var target = Fold(word.Display);
            if (target.Length == 0) continue;

            var start = position;
            var folded = new StringBuilder();
            while (position < line.Length && folded.Length < target.Length)
            {
                var step = char.IsSurrogatePair(line, position) ? 2 : 1;
                folded.Append(Fold(line.Substring(position, step)));
                position += step;
            }

            if (!string.Equals(folded.ToString(), target, StringComparison.Ordinal)) return null;
            spans.Add((line[start..position], word));
        }

        if (position != line.Length)
        {
            // 末尾剩下的只能是分词器不吐的空白（实测它连空格都吐，这里只是兜底）。
            if (!string.IsNullOrWhiteSpace(line[position..])) return null;
            if (spans.Count == 0) return null;
            var last = spans[^1];
            spans[^1] = (last.Base + line[position..], last.Word);
        }

        // 2. 按文节开头并成词。标点、空白不单独占一个位置（那样前后各多一段词间距）：
        //    开括号（「『（）挂到下一个词前面，别的（、。！？」和空白）并进前一个词。
        var chunks = new List<(StringBuilder Base, StringBuilder Reading)>();
        var prefix = new StringBuilder();
        for (var i = 0; i < spans.Count; i++)
        {
            var (text, word) = spans[i];
            var isJapanese = text.Any(IsJapanese);
            var isFiller = !text.Any(char.IsLetterOrDigit) && !isJapanese;

            if (isFiller && (chunks.Count == 0 || IsOpening(text)))
            {
                prefix.Append(text);
                continue;
            }

            if (chunks.Count > 0 && prefix.Length == 0 && (isFiller || !word.PhraseStart))
            {
                var current = chunks[^1];
                current.Base.Append(text);
                if (isJapanese) AppendReading(current.Reading, word, joined: !IsParticle(word, i == 0));
                continue;
            }

            var reading = new StringBuilder();
            if (isJapanese) AppendReading(reading, word, joined: true);
            chunks.Add((new StringBuilder(prefix.ToString()).Append(text), reading));
            prefix.Clear();
        }

        if (prefix.Length > 0)
        {
            // 整句只有标点、或者末尾挂着一个开括号：并进最后一个词，没有词就整句当一个。
            if (chunks.Count == 0) chunks.Add((new StringBuilder(), new StringBuilder()));
            chunks[^1].Base.Append(prefix);
        }

        var result = chunks.Select(chunk => new RubyChunk(chunk.Base.ToString(), chunk.Reading.ToString().Trim())).ToList();
        return string.Equals(string.Concat(result.Select(chunk => chunk.Base)), line, StringComparison.Ordinal)
            ? new RubyLine(result)
            : null;
    }

    private static bool IsOpening(string text) =>
        text.Trim().Length > 0
        && text.Trim().All(c => CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.OpenPunctuation
            or UnicodeCategory.InitialQuotePunctuation);

    private static bool IsParticle(PhoneticWord word, bool first) =>
        !first && !word.PhraseStart && Particles.Contains(Romaji.ToHiragana(word.Display));

    private static void AppendReading(StringBuilder reading, PhoneticWord word, bool joined)
    {
        var kana = Romaji.ToHiragana(word.Display);
        string romaji;
        if (!joined && kana == "は") romaji = "wa";
        else if (!joined && kana == "へ") romaji = "e";
        else romaji = Romaji.FromKana(word.Yomi.Length > 0 ? word.Yomi : word.Display);

        if (romaji.Length == 0) return;
        if (!joined && reading.Length > 0) reading.Append(' ');
        reading.Append(romaji);
    }

    /// <summary>假名、汉字（含 々 〆 ヶ）—— 要标读音的字。</summary>
    public static bool IsJapanese(char c) =>
        Romaji.IsKana(c)
        || c is >= '一' and <= '鿿' or >= '㐀' and <= '䶿' or >= '豈' and <= '﫿'
        || c is '々' or '〆' or 'ヶ';

    /// <summary>NFKC + 去掉空白差异（分词器把半角空格吐成全角空格）。</summary>
    private static string Fold(string text) =>
        text.Normalize(NormalizationForm.FormKC).ToLower(CultureInfo.InvariantCulture);
}
