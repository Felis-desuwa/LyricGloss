using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using LyricGloss.Core.Audio;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Lyrics;

namespace LyricGloss.Core.Translation;

/// <summary>某个引擎+模型组合的累计用量。</summary>
public sealed record UsageEntry(
    string Engine,
    string Model,
    long PromptTokens,
    long CompletionTokens,
    long Songs)
{
    public long TotalTokens => PromptTokens + CompletionTokens;
}

/// <summary>
/// 全部累计用量。
///
/// 这一层**只存 token 数，不折算金额**：单价会变、促销时段会变、Ollama 本地跑根本没有费用，
/// 把汇率写死在缓存库里迟早会给出错误的数字。换算放到界面层。
/// </summary>
public sealed record UsageTotals(IReadOnlyList<UsageEntry> Entries)
{
    public static readonly UsageTotals Empty = new([]);

    public long PromptTokens => Entries.Sum(e => e.PromptTokens);

    public long CompletionTokens => Entries.Sum(e => e.CompletionTokens);

    public long TotalTokens => PromptTokens + CompletionTokens;

    public long Songs => Entries.Sum(e => e.Songs);

    /// <summary>把同一引擎的不同模型合并成一行，Model 置空。界面上只想看引擎级汇总时用。</summary>
    public IReadOnlyList<UsageEntry> ByEngine() =>
    [
        .. Entries
            .GroupBy(e => e.Engine, StringComparer.Ordinal)
            .Select(g => new UsageEntry(
                g.Key,
                string.Empty,
                g.Sum(e => e.PromptTokens),
                g.Sum(e => e.CompletionTokens),
                g.Sum(e => e.Songs)))
            .OrderByDescending(e => e.TotalTokens)
    ];
}

/// <summary>
/// 译文与学习到的时间轴的本地持久缓存。
///
/// 缓存键刻意用**文档指纹**而不是"歌名+艺人"：
/// 同一首歌在不同专辑、不同区域的曲库里歌名可能不同，但歌词文本一致；
/// 反过来歌词一旦变了（换了版本、加了 live 报幕），旧译文就必须失效。
/// 指纹天然满足这两点。
///
/// 线程模型：全库共用一个 <see cref="SqliteConnection"/>，而 SqliteConnection 不是线程安全的。
/// 译文写入在后台任务里、用量写入在整首译完时、读取在切歌时，三者会撞上，
/// 因此所有命令统一在 <see cref="_gate"/> 下串行执行。
/// 缓存操作都是毫秒级的小事务，串行不会成为瓶颈。
/// </summary>
public sealed class TranslationCache : IDisposable
{
    private readonly Lock _gate = new();

    /// <summary>档案与时间轴的写入计数。见 <see cref="ArchiveRevision"/>。</summary>
    private long _archiveRevision;

    /// <summary>和声轮廓的写入 / 清空计数。见 <see cref="AudioFeaturesRevision"/>。</summary>
    private long _audioFeaturesRevision;
    private readonly SqliteConnection _connection;

    public TranslationCache(string databasePath)
    {
        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        _connection = new SqliteConnection(ConnectionStringFor(databasePath));

        _connection.Open();
        Initialize();
    }

    /// <summary>
    /// 开这个库用的连接串。连接池是按连接串逐字分的，测试删临时库之前要清的正是这一个池
    /// （而不是全进程的 <c>ClearAllPools</c>，见测试里的 <c>SqlitePools</c>），所以两边必须共用这一处。
    /// </summary>
    internal static string ConnectionStringFor(string databasePath) => new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
    }.ToString();

    private static string? _pathForTests;

    /// <summary>默认库位置：%LOCALAPPDATA%\LyricGloss\cache.db（测试里被 <see cref="UsePathForTests"/> 指到临时目录）。</summary>
    public static string DefaultPath => _pathForTests ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LyricGloss", "cache.db");

    /// <summary>
    /// 测试专用：把 <see cref="DefaultPath"/> 指到临时目录。
    ///
    /// **打开一次库就是一次写**：构造时跑 <see cref="Initialize"/>，建表、加列、必要时整张表重建（迁移）。
    /// 设置窗口一构造就按 <see cref="DefaultPath"/> 开库读用量，原来测试里没有重定向 —— 实测 2026-09-22：
    /// 跑一遍测试，用户真实的 cache.db 里就多出了 song_structure / audio_features 两张空表。
    /// 以后每一次改 schema，都会先由 <c>dotnet test</c> 在用户的真实数据上跑一遍迁移。
    /// </summary>
    internal static void UsePathForTests(string path) => _pathForTests = path;

    private void Initialize()
    {
        using (var command = _connection.CreateCommand())
        {
            // 新库直接建成四列主键（含 model）。老库走下面的迁移路径补齐。
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS translations (
                    fingerprint  TEXT NOT NULL,
                    engine       TEXT NOT NULL,
                    language     TEXT NOT NULL,
                    model        TEXT NOT NULL DEFAULT '',
                    title        TEXT NOT NULL DEFAULT '',
                    artist       TEXT NOT NULL DEFAULT '',
                    lines_json   TEXT NOT NULL,
                    missing_json TEXT NOT NULL DEFAULT '',
                    updated_at   INTEGER NOT NULL,
                    PRIMARY KEY (fingerprint, engine, language, model)
                );

                -- pending_json：每行一个「候补」观测（与旧值差 2 秒以上、等另一遍来印证），见 TimelineOffsets.MergeObservation。
                -- 只有毫秒与观测编号。老库由下面的 AddColumnIfMissing 补上（默认空串 = 没有候补）。
                CREATE TABLE IF NOT EXISTS timelines (
                    fingerprint  TEXT NOT NULL PRIMARY KEY,
                    offsets_json TEXT NOT NULL,
                    updated_at   INTEGER NOT NULL,
                    pending_json TEXT NOT NULL DEFAULT ''
                );

                CREATE TABLE IF NOT EXISTS usage_stats (
                    engine            TEXT NOT NULL,
                    model             TEXT NOT NULL,
                    prompt_tokens     INTEGER NOT NULL DEFAULT 0,
                    completion_tokens INTEGER NOT NULL DEFAULT 0,
                    songs             INTEGER NOT NULL DEFAULT 0,
                    updated_at        INTEGER NOT NULL,
                    PRIMARY KEY (engine, model)
                );

                -- 离线歌词档案：歌词页关着时唯一的原文来源。
                --
                -- 主键是 (track_key, fingerprint) 而不是单独的 fingerprint：
                -- 离线时手上只有 SMTC 给的曲名与艺人，**没有指纹**（指纹是从歌词文本算出来的），
                -- 所以曲目键必须是入口，指纹只能是它下面的一个维度
                -- —— 同一首歌在主窗口与迷你播放器下有两份指纹（实测 58 行 vs 57 行）。
                CREATE TABLE IF NOT EXISTS archives (
                    track_key    TEXT    NOT NULL,
                    fingerprint  TEXT    NOT NULL,
                    title        TEXT    NOT NULL DEFAULT '',
                    artist       TEXT    NOT NULL DEFAULT '',
                    album        TEXT    NOT NULL DEFAULT '',
                    line_count   INTEGER NOT NULL,
                    duration_ms  INTEGER NOT NULL DEFAULT 0,
                    origin       TEXT    NOT NULL DEFAULT 'uia',
                    source_json  TEXT    NOT NULL,
                    -- 毫秒。秒级分辨不出主窗口与迷你播放器在同一秒里先后归档的两条，
                    -- 而最近一次被实时确认过正是离线挑档案时唯一基于观测的判据。
                    last_live_at INTEGER NOT NULL DEFAULT 0,
                    updated_at   INTEGER NOT NULL,
                    PRIMARY KEY (track_key, fingerprint)
                );

                CREATE INDEX IF NOT EXISTS idx_archives_fingerprint ON archives(fingerprint);

                -- 歌曲段落结构：从 Apple Music 本机歌词缓存（ttmlLyrics*.json 里的 TTML）派生，用来认副歌。
                --
                -- **只有派生数据，没有一个字的歌词、也不存 TTML 原文**：每行的段落枚举码、段落下标、
                -- 起止毫秒，全是 JSON 数组，长度 = line_count。按指纹对应到歌词 —— 原文在档案里本来就有。
                -- 看到一次就存一次：Apple 的缓存会被清掉（实测 09-12 与 09-17 听过的 18 首已经找不到了）。
                -- 它是从用户听过的歌词派生出来的，所以「清除译文缓存」与「清空歌词档案」都连它一起删。
                CREATE TABLE IF NOT EXISTS song_structure (
                    fingerprint TEXT    NOT NULL PRIMARY KEY,
                    line_count  INTEGER NOT NULL,
                    parts       TEXT    NOT NULL,
                    sections    TEXT    NOT NULL,
                    begins      TEXT    NOT NULL,
                    ends        TEXT    NOT NULL,
                    timing      TEXT    NOT NULL DEFAULT '',
                    source      TEXT    NOT NULL DEFAULT '',
                    updated_at  INTEGER NOT NULL
                );

                -- 和声轮廓：「边听边记住歌曲结构」从环回音频里算出来的 10 Hz、12 维音级特征（ChromaFeatures 的二进制块）。
                --
                -- **只有派生特征，从不存声音**：每 100 ms 12 个字节的音级能量 + 1 字节电平 + 1 位覆盖标记，
                -- 没有八度、音色、相位，恢复不出人声或歌词（237 s 一首约 31 KB）。
                -- 键是 (曲目键, 时长)：和声轮廓是按曲目位置排的，同名的现场版与录音室版混在一起就全乱了；
                -- 查的时候时长差 AudioFeatureDurationToleranceMs 以内算同一份。
                -- consistency 是每次合并时量的「两遍对不对得上」（只有数字，见 ListenCheck）。
                -- 它是从用户听过的歌派生出来的，所以「清除译文缓存」与「清空歌词档案」都连它一起删。
                -- 加这张表之前库已备份到 %LOCALAPPDATA%\LyricGloss\cache.db.bak-20260922-110129。
                CREATE TABLE IF NOT EXISTS audio_features (
                    track_key   TEXT    NOT NULL,
                    duration_ms INTEGER NOT NULL,
                    version     INTEGER NOT NULL,
                    features    BLOB    NOT NULL,
                    listens     INTEGER NOT NULL DEFAULT 1,
                    coverage    REAL    NOT NULL DEFAULT 0,
                    consistency TEXT    NOT NULL DEFAULT '',
                    updated_at  INTEGER NOT NULL,
                    PRIMARY KEY (track_key, duration_ms)
                );
                """;
            command.ExecuteNonQuery();
        }

        // SQLite 的 ADD COLUMN 必须给 DEFAULT（否则已有行没法填），且不能是无默认的 NOT NULL。
        AddColumnIfMissing("translations", "model", "TEXT NOT NULL DEFAULT ''");
        AddColumnIfMissing("translations", "missing_json", "TEXT NOT NULL DEFAULT ''");

        // 时间轴纠错的候补（2026-10-31 加）。加之前 cache.db 已备份到
        // %LOCALAPPDATA%\LyricGloss\cache.db.bak-20261031-130746；ADD COLUMN 不动已有的行，老表里每一份都按「没有候补」读。
        AddColumnIfMissing("timelines", "pending_json", "TEXT NOT NULL DEFAULT ''");

        // 迁移失败**绝不能**让构造函数抛出去。调用它的 App.OnStartup 一路上去就是未处理异常，
        // 用户看到的是"双击了没反应" —— 连托盘图标都没有，也就没有任何地方能告诉他发生了什么。
        // 重建本身包在事务里，失败即回滚、旧表原样保留，
        // 最坏的后果只是退回"两个模型的译文互相覆盖"这个老行为，比起不开机好得多。
        try
        {
            UpgradePrimaryKeyIfNeeded();
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            Log.Write($"[缓存] 主键迁移失败，按旧结构继续：{ex.GetType().Name} {ex.Message}");
        }
    }

    private void AddColumnIfMissing(string table, string column, string definition)
    {
        if (GetColumns(table).Any(c => string.Equals(c.Name, column, StringComparison.OrdinalIgnoreCase))) return;

        using var command = _connection.CreateCommand();
        command.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition}";
        command.ExecuteNonQuery();
    }

    private List<(string Name, int PrimaryKeyOrdinal)> GetColumns(string table)
    {
        var columns = new List<(string Name, int PrimaryKeyOrdinal)>();
        using var command = _connection.CreateCommand();
        // table_info 的 pk 列是主键内的序号，0 表示不在主键里。
        command.CommandText = $"PRAGMA table_info({table})";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            columns.Add((reader.GetString(1), reader.GetInt32(5)));
        }

        return columns;
    }

    /// <summary>
    /// 老库的主键是 (fingerprint, engine, language)，没有 model。
    /// ADD COLUMN 改不了主键，所以只能整表重建一次 ——
    /// 不重建的话两个模型的译文会在主键上撞车，后译的直接顶掉先译的，
    /// 用户来回切模型就要反复重译。
    /// 重建放在事务里，中途失败则回滚，旧表原样保留（此时最坏情况只是退回"互相覆盖"的老行为）。
    /// </summary>
    private void UpgradePrimaryKeyIfNeeded()
    {
        var columns = GetColumns("translations");
        var modelInKey = columns.Any(c =>
            string.Equals(c.Name, "model", StringComparison.OrdinalIgnoreCase) && c.PrimaryKeyOrdinal > 0);
        if (modelInKey) return;

        using var transaction = _connection.BeginTransaction();
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE translations_rebuilt (
                fingerprint  TEXT NOT NULL,
                engine       TEXT NOT NULL,
                language     TEXT NOT NULL,
                model        TEXT NOT NULL DEFAULT '',
                title        TEXT NOT NULL DEFAULT '',
                artist       TEXT NOT NULL DEFAULT '',
                lines_json   TEXT NOT NULL,
                missing_json TEXT NOT NULL DEFAULT '',
                updated_at   INTEGER NOT NULL,
                PRIMARY KEY (fingerprint, engine, language, model)
            );

            INSERT INTO translations_rebuilt
                (fingerprint, engine, language, model, title, artist, lines_json, missing_json, updated_at)
            SELECT fingerprint, engine, language, model, title, artist, lines_json, missing_json, updated_at
            FROM translations;

            DROP TABLE translations;
            ALTER TABLE translations_rebuilt RENAME TO translations;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    /// <summary>
    /// 取缓存译文。
    ///
    /// 两段式查询：先按 (指纹, 引擎, 语言, 模型) 精确命中；
    /// 落空时再按 model = '' 兜底找一次**加 model 列之前写下的老记录** ——
    /// 用户机器上已经攒了几十首，不能因为加了一个维度就全部作废。
    /// 兜底还额外接受 engine = "引擎/模型" 的写法，因为老版本把模型名拼进了引擎名里。
    ///
    /// <paramref name="sourceLines"/> 给了的话，老记录（没有 missing_json）会拿原文重算一遍缺失行；
    /// 否则老记录一律按"完整"对待 —— 与其让所有历史缓存突然全被判为残缺、触发全库重译，
    /// 不如保持原状，等有原文时再顺手修。
    /// </summary>
    public TranslationResult? Get(
        string fingerprint,
        string engine,
        string language,
        string model = "",
        IReadOnlyList<string>? sourceLines = null)
    {
        if (string.IsNullOrEmpty(fingerprint)) return null;

        lock (_gate)
        {
            var row = ReadRow(fingerprint, engine, language, model, exact: true)
                      ?? ReadRow(fingerprint, engine, language, model, exact: false);
            if (row is null) return null;

            var (linesJson, missingJson) = row.Value;

            string[]? lines;
            try
            {
                lines = JsonSerializer.Deserialize<string[]>(linesJson);
            }
            catch (JsonException)
            {
                return null;
            }

            if (lines is null) return null;

            var missing = ParseMissing(missingJson) ?? RecomputeMissing(lines, sourceLines);
            return new TranslationResult(fingerprint, lines, engine, missing);
        }
    }

    private (string LinesJson, string MissingJson)? ReadRow(
        string fingerprint, string engine, string language, string model, bool exact)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = exact
            ? """
              SELECT lines_json, missing_json FROM translations
              WHERE fingerprint = $f AND engine = $e AND language = $l AND model = $m
              """
            : """
              SELECT lines_json, missing_json FROM translations
              WHERE fingerprint = $f AND language = $l AND model = ''
                AND (engine = $e OR ($m <> '' AND engine = $e || '/' || $m))
              ORDER BY updated_at DESC LIMIT 1
              """;
        command.Parameters.AddWithValue("$f", fingerprint);
        command.Parameters.AddWithValue("$e", engine);
        command.Parameters.AddWithValue("$l", language);
        command.Parameters.AddWithValue("$m", model);

        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;

        var linesJson = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
        if (linesJson.Length == 0) return null;
        var missingJson = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
        return (linesJson, missingJson);
    }

    /// <summary>missing_json 为空串表示"这条记录写在加列之前，缺失情况未知"，用 null 表达。</summary>
    private static int[]? ParseMissing(string json)
    {
        if (json.Length == 0) return null;

        try
        {
            return JsonSerializer.Deserialize<int[]>(json) ?? [];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 老记录没记缺失行，但只要拿得到原文就能还原：
    /// 判定为需译（<see cref="LineDisposition.Translate"/>）却没有译文的行就是当年漏掉的。
    /// 这与 <see cref="TranslationPipeline"/> 里的定义完全一致。
    /// </summary>
    private static int[] RecomputeMissing(string[] lines, IReadOnlyList<string>? sourceLines)
    {
        if (sourceLines is null || sourceLines.Count != lines.Length) return [];

        var dispositions = LanguageDetect.Analyze(sourceLines);
        var missing = new List<int>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (dispositions[i] == LineDisposition.Translate && lines[i].Length == 0) missing.Add(i);
        }

        return [.. missing];
    }

    public void Put(TranslationResult result, string language, string title, string artist, string model = "")
    {
        if (string.IsNullOrEmpty(result.DocFingerprint) || result.Lines.Count == 0) return;

        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = """
                INSERT INTO translations
                    (fingerprint, engine, language, model, title, artist, lines_json, missing_json, updated_at)
                VALUES ($f, $e, $l, $m, $t, $a, $j, $x, $u)
                ON CONFLICT (fingerprint, engine, language, model) DO UPDATE SET
                    lines_json   = excluded.lines_json,
                    missing_json = excluded.missing_json,
                    title        = excluded.title,
                    artist       = excluded.artist,
                    updated_at   = excluded.updated_at
                """;
            command.Parameters.AddWithValue("$f", result.DocFingerprint);
            command.Parameters.AddWithValue("$e", result.Engine);
            command.Parameters.AddWithValue("$l", language);
            command.Parameters.AddWithValue("$m", model);
            command.Parameters.AddWithValue("$t", title);
            command.Parameters.AddWithValue("$a", artist);
            command.Parameters.AddWithValue("$j", JsonSerializer.Serialize(result.Lines));
            // 完整的结果写 "[]" 而不是空串：空串是"未知"，"[]" 是"确认无缺失"，两者不能混。
            command.Parameters.AddWithValue("$x", JsonSerializer.Serialize(result.MissingIndices));
            command.Parameters.AddWithValue("$u", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            command.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// 贡献一批学习到的行首时间戳（毫秒）。
    ///
    /// **默认是合并而不是覆盖**，这一条是在修一个真实存在过的缺陷：
    /// <c>TimelineLearner</c> 每次运行都从全 -1 开始学，而这里原本是整行覆盖。
    /// 于是"昨天完整听完一首、库里 58 个锚点；今天听了 20 秒就切走"，
    /// 会让 3 个锚点把 58 个盖掉 —— 表只会越用越稀，而且没有任何症状提示。
    /// </summary>
    /// <param name="replace">
    /// 传 true 表示这批是**精确值**（比如从 lrclib 的 LRC 直接读出来的时间戳），
    /// 应当整份顶掉学出来的那份，而不是与它合并。学习路径永远传 false。
    /// </param>
    /// <param name="session">
    /// 本机学习的那一轮观测编号（<see cref="TimelineLearner.Session"/>）。非 0 时走带纠错的合并
    /// （<see cref="TimelineOffsets.MergeObservation"/>）：两遍独立观测都与旧值差 2 秒以上、彼此又一致，旧值才换掉。
    /// 0（默认）= 只填空洞，lrclib 种子走这条 —— 第三方的数据不许推翻本机观测。
    /// </param>
    /// <returns>合并之后表里有多少个锚点。没写入时返回 0。</returns>
    public int PutTimeline(string fingerprint, IReadOnlyList<long> offsetsMs, bool replace = false, long session = 0)
    {
        if (string.IsNullOrEmpty(fingerprint) || offsetsMs.Count == 0) return 0;

        IReadOnlyList<int> corrected = [];
        long[] merged;
        lock (_gate)
        {
            TimelinePending pending;
            if (replace)
            {
                merged = [.. offsetsMs];
                pending = TimelinePending.Empty(merged.Length);
            }
            else
            {
                var (existing, stored) = ReadTimelineRow(fingerprint);
                var result = TimelineOffsets.MergeObservation(existing, stored, offsetsMs, session);
                merged = result.Merged;
                pending = result.Pending;
                corrected = result.Corrected;
            }

            using var command = _connection.CreateCommand();
            command.CommandText = """
                INSERT INTO timelines (fingerprint, offsets_json, updated_at, pending_json)
                VALUES ($f, $j, $u, $p)
                ON CONFLICT (fingerprint) DO UPDATE SET
                    offsets_json = excluded.offsets_json,
                    updated_at   = excluded.updated_at,
                    pending_json = excluded.pending_json
                """;
            command.Parameters.AddWithValue("$f", fingerprint);
            command.Parameters.AddWithValue("$j", JsonSerializer.Serialize(merged));
            command.Parameters.AddWithValue("$u", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            command.Parameters.AddWithValue("$p", pending.ToJson());
            command.ExecuteNonQuery();

            _archiveRevision++;
        }

        // 只有行号，没有时刻以外的任何东西，更没有歌词。
        if (corrected.Count > 0)
        {
            Log.Write($"[时间轴] 纠正 指纹={(fingerprint.Length <= 8 ? fingerprint : fingerprint[..8])} {corrected.Count} 行" +
                      $"（两遍独立观测一致、与旧值差 >{TimelineOffsets.AgreeToleranceMs / 1000}s）行={string.Join(",", corrected.Take(12))}");
        }

        var anchors = 0;
        foreach (var value in merged)
        {
            if (value >= 0) anchors++;
        }

        return anchors;
    }

    /// <summary>
    /// 删掉这几份指纹的时间轴（连同纠错候补）。托盘「忘掉这首的时间轴」用：
    /// **只删 <c>timelines</c> 的这几行**，译文、档案原文、段落结构一律不碰。
    /// </summary>
    /// <returns>真删掉了几行。</returns>
    public int DeleteTimelines(IReadOnlyCollection<string> fingerprints)
    {
        ArgumentNullException.ThrowIfNull(fingerprints);
        if (fingerprints.Count == 0) return 0;

        lock (_gate)
        {
            var removed = 0;
            using var command = _connection.CreateCommand();
            command.CommandText = "DELETE FROM timelines WHERE fingerprint = $f";
            var parameter = command.Parameters.Add("$f", SqliteType.Text);
            foreach (var fingerprint in fingerprints.Distinct(StringComparer.Ordinal))
            {
                if (string.IsNullOrEmpty(fingerprint)) continue;
                parameter.Value = fingerprint;
                removed += command.ExecuteNonQuery();
            }

            // 删也是一次写：离线来源靠它知道「上次那个结论不算数了」（同 ClearArchives 里那段注释）。
            _archiveRevision++;
            return removed;
        }
    }

    /// <summary>
    /// 学到的时间轴与 Apple TTML 逐行起点**都有**、行数相等、TTML 逐行计时的那些歌：(学到的, TTML 起点) 成对交出。
    /// 只有毫秒。给 <see cref="TimelineSynthesis.Calibrate"/> 标定两者之间那个常量用。
    /// </summary>
    public IReadOnlyList<(IReadOnlyList<long> Learned, IReadOnlyList<long> Begins)> ListTimelineCalibration()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = """
                SELECT t.offsets_json, s.begins, s.line_count, s.timing
                FROM timelines t
                JOIN song_structure s ON s.fingerprint = t.fingerprint
                """;

            var result = new List<(IReadOnlyList<long>, IReadOnlyList<long>)>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (!string.Equals(reader.GetString(3), nameof(TtmlTiming.Line), StringComparison.Ordinal)) continue;

                var learned = FromJson<long[]>(reader.GetString(0));
                var begins = FromJson<long[]>(reader.GetString(1));
                var count = reader.GetInt32(2);
                if (learned is null || begins is null || learned.Length != count || begins.Length != count) continue;

                result.Add((learned, begins));
            }

            return result;
        }
    }

    public IReadOnlyList<long>? GetTimeline(string fingerprint)
    {
        lock (_gate) return ReadTimeline(fingerprint);
    }

    /// <summary>偏移表与纠错候补一起读。调用方必须已经持有 <c>_gate</c>。</summary>
    private (IReadOnlyList<long>? Offsets, TimelinePending? Pending) ReadTimelineRow(string fingerprint)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT offsets_json, pending_json FROM timelines WHERE fingerprint = $f";
        command.Parameters.AddWithValue("$f", fingerprint);

        using var reader = command.ExecuteReader();
        if (!reader.Read()) return (null, null);

        var offsets = FromJson<long[]>(reader.GetString(0));
        if (offsets is null) return (null, null);

        return (offsets, TimelinePending.Parse(reader.GetString(1), offsets.Length));
    }

    /// <summary>纠错候补（测试与诊断用）。没有、或者坏了时返回 null。</summary>
    internal TimelinePending? GetTimelinePending(string fingerprint)
    {
        lock (_gate) return ReadTimelineRow(fingerprint).Pending;
    }

    /// <summary>调用方必须已经持有 <c>_gate</c>。</summary>
    private IReadOnlyList<long>? ReadTimeline(string fingerprint)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT offsets_json FROM timelines WHERE fingerprint = $f";
        command.Parameters.AddWithValue("$f", fingerprint);

        var json = command.ExecuteScalar() as string;
        if (string.IsNullOrEmpty(json)) return null;

        try
        {
            return JsonSerializer.Deserialize<long[]>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ==================== 离线歌词档案 ====================

    /// <summary>
    /// 归档一份原文歌词。
    ///
    /// **不写时间轴。** <see cref="LyricArchive.Offsets"/> 在这里被忽略：时间轴存在
    /// <c>timelines</c> 表里，由 <see cref="PutTimeline"/> 单独贡献。这两件事发生在
    /// 不同的时刻（采到快照 vs 切歌落库），合到一处会让"归档一次就把学了一半的时间轴写进去"
    /// 变成常态。<see cref="FindArchives"/> 读的时候再 join 回来。
    ///
    /// **只接受 <see cref="LyricOrigin.Observed"/>。** 来自 lrclib 的歌词永远不落盘 ——
    /// 理由见 <see cref="LyricArchive"/> 的类文档。这道闸刻意放在存储层而不是调用方：
    /// 它是一条不能靠"记得别那么调"来维持的约束，写错一次就会在库里永久留下
    /// 一份无法证伪、也无法被后续实时观测纠正的错误歌词。
    /// </summary>
    public void PutArchive(LyricArchive archive)
    {
        ArgumentNullException.ThrowIfNull(archive);

        if (archive.Origin != LyricOrigin.Observed) return;
        if (archive.TrackKey.Length == 0 || archive.DocFingerprint.Length == 0) return;
        if (archive.Lines.Count == 0) return;

        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = """
                INSERT INTO archives
                    (track_key, fingerprint, title, artist, album,
                     line_count, duration_ms, origin, source_json, last_live_at, updated_at)
                VALUES ($k, $f, $t, $a, $b, $n, $d, 'uia', $s, $l, $u)
                ON CONFLICT (track_key, fingerprint) DO UPDATE SET
                    title        = excluded.title,
                    artist       = excluded.artist,
                    album        = excluded.album,
                    line_count   = excluded.line_count,
                    duration_ms  = excluded.duration_ms,
                    source_json  = excluded.source_json,
                    last_live_at = MAX(archives.last_live_at, excluded.last_live_at),
                    updated_at   = excluded.updated_at
                """;

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            command.Parameters.AddWithValue("$k", archive.TrackKey);
            command.Parameters.AddWithValue("$f", archive.DocFingerprint);
            command.Parameters.AddWithValue("$t", archive.Title);
            command.Parameters.AddWithValue("$a", archive.Artist);
            command.Parameters.AddWithValue("$b", archive.Album);
            command.Parameters.AddWithValue("$n", archive.Lines.Count);
            command.Parameters.AddWithValue("$d", archive.DurationMs);
            command.Parameters.AddWithValue("$s", JsonSerializer.Serialize(archive.Lines));
            command.Parameters.AddWithValue("$l", archive.LastLiveAt.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$u", now);
            command.ExecuteNonQuery();
            _archiveRevision++;
        }
    }

    /// <summary>
    /// 按曲目找出全部候选档案，**按可信度降序**。
    ///
    /// 时间轴一并 join 出来：<c>Offsets</c> 为空表示这份档案还没学到时间轴，
    /// 调用方据此判断它离线时能不能用（<see cref="LyricArchive.IsUsable"/>）。
    /// </summary>
    public IReadOnlyList<LyricArchive> FindArchives(string title, string artist)
    {
        var key = TrackIdentity.KeyFor(title, artist);
        if (key.Length == 0) return [];

        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            // 先按"最近一次被实时确认过"排 —— 那是唯一基于观测的判据，
            // 其余的（锚点多、更新晚）都只是启发式，留给调用方在等价时再比。
            command.CommandText = """
                SELECT a.fingerprint, a.title, a.artist, a.album, a.duration_ms,
                       a.source_json, a.last_live_at, t.offsets_json
                FROM archives a
                LEFT JOIN timelines t ON t.fingerprint = a.fingerprint
                WHERE a.track_key = $k
                ORDER BY a.last_live_at DESC, a.updated_at DESC
                """;
            command.Parameters.AddWithValue("$k", key);

            var results = new List<LyricArchive>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var lines = FromJson<string[]>(reader.GetString(5));
                if (lines is null || lines.Length == 0) continue;

                var offsets = reader.IsDBNull(7) ? null : FromJson<long[]>(reader.GetString(7));

                results.Add(new LyricArchive(
                    key,
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    lines,
                    offsets ?? [],
                    reader.GetInt64(4),
                    LyricOrigin.Observed,
                    DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6))));
            }

            return results;
        }
    }

    /// <summary>
    /// 实时链路确认了这份指纹此刻正属于当前这首歌。只更新时间戳，不动正文。
    ///
    /// 离线时要在同一首歌的多份指纹之间挑一份，
    /// **"最近一次被实时确认过"是其中唯一基于观测的判据** —— 挑错了整首歌会稳定差一行，
    /// 而用户能给出的描述只会是"有时候差一行"，根本无从定位。
    /// </summary>
    public void TouchArchive(string fingerprint)
    {
        if (string.IsNullOrEmpty(fingerprint)) return;

        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText =
                "UPDATE archives SET last_live_at = $l WHERE fingerprint = $f";
            command.Parameters.AddWithValue("$f", fingerprint);
            command.Parameters.AddWithValue("$l", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            command.ExecuteNonQuery();
            _archiveRevision++;
        }
    }

    public int CountArchives()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM archives";
            return Convert.ToInt32(command.ExecuteScalar());
        }
    }

    /// <summary>
    /// 只清歌词原文档案，留着译文缓存。段落结构（<c>song_structure</c>）与和声轮廓（<c>audio_features</c>）一起清：
    /// 它们是从这些听过的歌派生出来的，用户说了「删掉档案」，派生物留在盘上同样是「以为清掉了、其实没有」。
    /// </summary>
    public void ClearArchives()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "DELETE FROM archives; DELETE FROM song_structure; DELETE FROM audio_features;";
            command.ExecuteNonQuery();
            _audioFeaturesRevision++;

            // **删也是一次写。** 其余四条写路径都自增了，唯独这里原本漏掉，
            // 于是 OfflineLyricSource 的三元组判重（曲目 + 时长 + revision）看不出库变过，
            // 继续复用上一次那个"成功"的结论、抱着内存里那份已经被删掉的档案接着出词 ——
            // 用户清空之后歌词条照旧显示他以为已经删干净的歌词，而且没有任何症状提示。
            _archiveRevision++;
        }
    }

    // ==================== 段落结构（Apple TTML 派生） ====================

    /// <summary>
    /// 存一份段落结构。同一个指纹后来者覆盖（Apple 可能改过标注；指纹相同意味着文本一字不差）。
    ///
    /// **自增 <see cref="ArchiveRevision"/>**（2026-10-31 起）：离线来源现在要读这张表里的逐行起点去补时间轴的空洞
    /// （<see cref="TimelineSynthesis"/>）。原来写的是「离线来源不读这张表、不自增」—— 照那样的话，
    /// 结构晚到（Apple 写缓存比我们挑档案晚、后台补录）时离线来源的判重看不出库变过，
    /// 一份本来马上就能用的档案会一直报「时间轴 0/N」，直到换歌。一次写入只让它多跑一次挑档案，不是每拍。
    /// </summary>
    public void PutStructure(SongStructure structure)
    {
        ArgumentNullException.ThrowIfNull(structure);
        if (structure.Fingerprint.Length == 0 || structure.LineCount == 0) return;

        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = """
                INSERT INTO song_structure
                    (fingerprint, line_count, parts, sections, begins, ends, timing, source, updated_at)
                VALUES ($f, $n, $p, $s, $b, $e, $t, $o, $u)
                ON CONFLICT (fingerprint) DO UPDATE SET
                    line_count = excluded.line_count,
                    parts      = excluded.parts,
                    sections   = excluded.sections,
                    begins     = excluded.begins,
                    ends       = excluded.ends,
                    timing     = excluded.timing,
                    source     = excluded.source,
                    updated_at = excluded.updated_at
                """;
            command.Parameters.AddWithValue("$f", structure.Fingerprint);
            command.Parameters.AddWithValue("$n", structure.LineCount);
            command.Parameters.AddWithValue("$p", JsonSerializer.Serialize(structure.Parts.Select(p => (int)p)));
            command.Parameters.AddWithValue("$s", JsonSerializer.Serialize(structure.Sections));
            command.Parameters.AddWithValue("$b", JsonSerializer.Serialize(structure.Begins));
            command.Parameters.AddWithValue("$e", JsonSerializer.Serialize(structure.Ends));
            command.Parameters.AddWithValue("$t", structure.Timing.ToString());
            command.Parameters.AddWithValue("$o", structure.Source);
            command.Parameters.AddWithValue("$u", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            command.ExecuteNonQuery();
            _archiveRevision++;
        }
    }

    /// <summary>
    /// 按指纹取段落结构。行坏了（JSON 解不开、四列长度与 line_count 不一致、段落码越界）一律当没有 ——
    /// 库被手改过的时候，宁可退回纯文本检测，也不按一张对不上的表亮错行。
    /// </summary>
    public SongStructure? GetStructure(string fingerprint)
    {
        if (string.IsNullOrEmpty(fingerprint)) return null;

        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = """
                SELECT line_count, parts, sections, begins, ends, timing, source
                FROM song_structure WHERE fingerprint = $f
                """;
            command.Parameters.AddWithValue("$f", fingerprint);

            using var reader = command.ExecuteReader();
            if (!reader.Read()) return null;

            var count = reader.GetInt32(0);
            var parts = FromJson<int[]>(reader.GetString(1));
            var sections = FromJson<int[]>(reader.GetString(2));
            var begins = FromJson<long[]>(reader.GetString(3));
            var ends = FromJson<long[]>(reader.GetString(4));
            if (parts is null || sections is null || begins is null || ends is null) return null;
            if (count <= 0 || parts.Length != count || sections.Length != count
                || begins.Length != count || ends.Length != count)
            {
                return null;
            }

            var decoded = new SongPart[count];
            for (var i = 0; i < count; i++)
            {
                if (parts[i] < 0 || parts[i] > (int)SongPart.Other) return null;
                decoded[i] = (SongPart)parts[i];
            }

            var timing = Enum.TryParse<TtmlTiming>(reader.GetString(5), out var t) && Enum.IsDefined(t)
                ? t
                : TtmlTiming.Unknown;

            return new SongStructure(fingerprint, decoded, sections, begins, ends, timing, reader.GetString(6));
        }
    }

    public int CountStructures()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM song_structure";
            return Convert.ToInt32(command.ExecuteScalar());
        }
    }

    /// <summary>
    /// 档案里所有的 (指纹, 行数)，去重。段落结构的补录用：这些歌本程序已经亲眼见过，
    /// 趁 Apple 的缓存还没清掉把派生结构存下来。
    /// </summary>
    public IReadOnlyList<(string Fingerprint, int LineCount)> ListArchiveFingerprints()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT DISTINCT fingerprint, line_count FROM archives";

            var result = new List<(string, int)>();
            using var reader = command.ExecuteReader();
            while (reader.Read()) result.Add((reader.GetString(0), reader.GetInt32(1)));
            return result;
        }
    }

    // ==================== 和声轮廓（环回音频派生） ====================

    /// <summary>
    /// 和声轮廓按 (曲目键, 时长) 认版本时的时长容差。
    ///
    /// **比档案的 <see cref="LyricArchive.DurationTolerance"/>（3 秒）严**，这是刻意的：档案挑错了版本，
    /// 离线时最多显示另一版的词（还有别的判据兜着）；和声轮廓并错了版本，两份按帧平均之后整份都糊了，
    /// 而且看不出来。调研里定的就是 2 秒（loopback-hybrid §4「同一 track_key 的不同版本」）。
    /// </summary>
    public const long AudioFeatureDurationToleranceMs = 2000;

    /// <summary>写入或清空一次就 +1。音频补认按它判「特征变没变、要不要重算」。</summary>
    public long AudioFeaturesRevision
    {
        get
        {
            lock (_gate) return _audioFeaturesRevision;
        }
    }

    /// <summary>
    /// 取这首歌（曲目键 + 时长差 <see cref="AudioFeatureDurationToleranceMs"/> 以内、取最近的一份）的和声轮廓。
    /// 时长不知道（≤ 0）时不猜，返回 null —— 同名多版本时猜错的代价见上。
    /// 块坏了照样返回这一行（<see cref="AudioFeatureRow.Status"/> 不是 Ok、Features 为 null），调用方据此决定覆盖还是留着。
    /// </summary>
    public AudioFeatureRow? GetAudioFeatures(string trackKey, long durationMs)
    {
        if (string.IsNullOrEmpty(trackKey) || durationMs <= 0) return null;

        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = """
                SELECT duration_ms, features, listens, coverage, consistency, updated_at
                FROM audio_features WHERE track_key = $k
                """;
            command.Parameters.AddWithValue("$k", trackKey);

            AudioFeatureRow? best = null;
            var bestDelta = long.MaxValue;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var stored = reader.GetInt64(0);
                var delta = Math.Abs(stored - durationMs);
                if (delta > AudioFeatureDurationToleranceMs || delta >= bestDelta) continue;

                var blob = (byte[])reader.GetValue(1);
                var status = ChromaFeatures.TryDeserialize(blob, out var features);
                best = new AudioFeatureRow(
                    trackKey, stored, status, features, reader.GetInt32(2), reader.GetDouble(3),
                    ListenCheck.Parse(reader.GetString(4)), reader.GetInt64(5));
                bestDelta = delta;
            }

            return best;
        }
    }

    /// <summary>
    /// 存一份和声轮廓（整行覆盖；合并由调用方先做，见 <see cref="ChromaListenMerge"/>）。
    /// <paramref name="durationMs"/> 要传库里那一行原来的时长（合并时）或这一遍的时长（第一次），键才不会漂。
    /// </summary>
    public void PutAudioFeatures(
        string trackKey, long durationMs, ChromaFeatures features, double coverage, IReadOnlyList<ListenCheck> checks)
    {
        ArgumentNullException.ThrowIfNull(features);
        ArgumentNullException.ThrowIfNull(checks);
        if (string.IsNullOrEmpty(trackKey) || durationMs <= 0) return;

        var blob = features.Serialize();
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = """
                INSERT INTO audio_features
                    (track_key, duration_ms, version, features, listens, coverage, consistency, updated_at)
                VALUES ($k, $d, $v, $f, $l, $c, $j, $u)
                ON CONFLICT (track_key, duration_ms) DO UPDATE SET
                    version     = excluded.version,
                    features    = excluded.features,
                    listens     = excluded.listens,
                    coverage    = excluded.coverage,
                    consistency = excluded.consistency,
                    updated_at  = excluded.updated_at
                """;
            command.Parameters.AddWithValue("$k", trackKey);
            command.Parameters.AddWithValue("$d", durationMs);
            command.Parameters.AddWithValue("$v", (int)ChromaFeatures.FormatVersion);
            command.Parameters.AddWithValue("$f", blob);
            command.Parameters.AddWithValue("$l", Math.Max(1, features.Listens));
            command.Parameters.AddWithValue("$c", double.IsFinite(coverage) ? coverage : 0);
            command.Parameters.AddWithValue("$j", ListenCheck.Serialize(checks));

            // 毫秒而不是秒：同一秒里连写两次（测试里、或者两遍都很短）时，「特征版本号」也要变。
            command.Parameters.AddWithValue("$u", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            command.ExecuteNonQuery();
            _audioFeaturesRevision++;
        }
    }

    public int CountAudioFeatures()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM audio_features";
            return Convert.ToInt32(command.ExecuteScalar());
        }
    }

    /// <summary>
    /// 这份指纹在档案里挂在哪些曲目下（曲目键 + 归档时的时长）。音频补认靠它把「一份歌词」认到「一首歌的和声轮廓」上：
    /// 手上只有指纹，而和声轮廓是按曲目存的。不用「此刻 SMTC 报的是哪首」—— 换歌那一瞬
    /// 快照可能还是上一首的，拿新歌的和声轮廓去配旧歌的歌词，补出来的全是错的。
    /// </summary>
    public IReadOnlyList<(string TrackKey, long DurationMs)> FindArchiveTracks(string fingerprint)
    {
        if (string.IsNullOrEmpty(fingerprint)) return [];

        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText =
                "SELECT track_key, duration_ms FROM archives WHERE fingerprint = $f ORDER BY last_live_at DESC";
            command.Parameters.AddWithValue("$f", fingerprint);

            var result = new List<(string, long)>();
            using var reader = command.ExecuteReader();
            while (reader.Read()) result.Add((reader.GetString(0), reader.GetInt64(1)));
            return result;
        }
    }

    private static T? FromJson<T>(string json) where T : class
    {
        if (string.IsNullOrEmpty(json)) return null;

        try
        {
            return JsonSerializer.Deserialize<T>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 累加一次翻译的用量。按整首歌调用一次，不是按批次也不是按帧，
    /// 所以直接 upsert 就够，不必攒批。
    /// </summary>
    public void AddUsage(string engine, string model, long promptTokens, long completionTokens, int songs)
    {
        if (string.IsNullOrEmpty(engine)) return;
        if (promptTokens <= 0 && completionTokens <= 0 && songs <= 0) return;

        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = """
                INSERT INTO usage_stats
                    (engine, model, prompt_tokens, completion_tokens, songs, updated_at)
                VALUES ($e, $m, $p, $c, $s, $u)
                ON CONFLICT (engine, model) DO UPDATE SET
                    prompt_tokens     = prompt_tokens + excluded.prompt_tokens,
                    completion_tokens = completion_tokens + excluded.completion_tokens,
                    songs             = songs + excluded.songs,
                    updated_at        = excluded.updated_at
                """;
            command.Parameters.AddWithValue("$e", engine);
            command.Parameters.AddWithValue("$m", model);
            command.Parameters.AddWithValue("$p", Math.Max(0, promptTokens));
            command.Parameters.AddWithValue("$c", Math.Max(0, completionTokens));
            command.Parameters.AddWithValue("$s", Math.Max(0, songs));
            command.Parameters.AddWithValue("$u", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            command.ExecuteNonQuery();
        }
    }

    public UsageTotals GetUsage()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = """
                SELECT engine, model, prompt_tokens, completion_tokens, songs
                FROM usage_stats
                ORDER BY prompt_tokens + completion_tokens DESC
                """;

            var entries = new List<UsageEntry>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                entries.Add(new UsageEntry(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetInt64(2),
                    reader.GetInt64(3),
                    reader.GetInt64(4)));
            }

            return entries.Count == 0 ? UsageTotals.Empty : new UsageTotals(entries);
        }
    }

    public void ClearUsage()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "DELETE FROM usage_stats";
            command.ExecuteNonQuery();
        }
    }

    public int Count()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM translations";
            return Convert.ToInt32(command.ExecuteScalar());
        }
    }

    /// <summary>译文不完整（有需译但没译出来的行）的条目数，供设置界面提示用户重译。</summary>
    public int CountIncomplete()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            // 空串是"未知"，不算残缺；"[]" 是确认完整。
            command.CommandText =
                "SELECT COUNT(*) FROM translations WHERE missing_json <> '' AND missing_json <> '[]'";
            return Convert.ToInt32(command.ExecuteScalar());
        }
    }

    /// <summary>
    /// 档案 / 时间轴每被写一次就 +1。
    ///
    /// 离线来源要靠它决定"上次那个失败结论还算不算数"。没有它只有两种选择，
    /// 而两种都是错的：把失败记下来不再重查 —— 那么"边听边学"学到的新锚点
    /// 永远不会被看见，用户会一直盯着一句过时的提示（实测就是这么卡住的）；
    /// 每一拍都重查 —— 那是每秒好几次 SQLite JOIN，只为确认什么都没变。
    /// </summary>
    public long ArchiveRevision
    {
        get
        {
            lock (_gate) return _archiveRevision;
        }
    }

    /// <summary>清空译文、时间轴、档案、段落结构与和声轮廓。用量统计不在此列，另有 <see cref="ClearUsage"/>。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            // 档案里存的是**歌词原文**。用户点了"清空缓存"却把原文留在盘上，
            // 是这一整套里最不能接受的失败：他以为清掉了，实际没有，而且不会有任何症状提示他。
            command.CommandText =
                "DELETE FROM translations; DELETE FROM timelines; DELETE FROM archives; DELETE FROM song_structure; " +
                "DELETE FROM audio_features;";
            command.ExecuteNonQuery();
            _archiveRevision++;
            _audioFeaturesRevision++;
        }
    }

    public void Dispose() => _connection.Dispose();
}
