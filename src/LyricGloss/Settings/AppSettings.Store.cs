using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Translation;

namespace LyricGloss.Settings;

/// <summary>
/// settings.json 的读与写。
///
/// 规矩只有一条：**盘上那份用户的配置，只有在读懂了它（或者已经给它留了底）之后才许被盖掉。**
/// 原来读不出来就静默换成默认配置，下一次存盘（歌词条挪一下、关一次设置）就把默认值写回去，
/// 引擎、API Key、快捷键、外观一起没掉，而且一声不吭。
/// </summary>
public sealed partial class AppSettings
{
    /// <summary>
    /// 盘上那份还没读进来，不许往上写。这期间的改动记在 <see cref="_touched"/> 里，等它能读了再并进去。
    /// </summary>
    private bool _diskProtected;

    /// <summary>上一次记账时每个字段的样子，用来看出这次改了哪几个。只在 <see cref="_diskProtected"/> 时用。</summary>
    private Dictionary<string, string> _lastSeen = [];

    /// <summary>保护期间改过的字段。按「变过」记，不按「和默认值不一样」记：开了又关回默认值，也是用户要的样子。</summary>
    private readonly HashSet<string> _touched = new(StringComparer.Ordinal);

    /// <summary>上一次重读时读不懂的那份内容。连着两次一样才认定它真坏了：第一次可能正赶上别人写到一半。</summary>
    private byte[]? _suspect;

    /// <summary>
    /// 从什么时候起一直看不到文件（<see cref="Clock"/>）；看得到时是 null。隔离软件、同步软件会把它挪走再放回来，
    /// 所以隔够 <see cref="GoneAfterMs"/> 还不在才认。只数「看了两眼」不够：切一次显示形态就会连着存两次盘，中间几十毫秒。
    /// </summary>
    private long? _missingSince;

    /// <summary>比 App 那边 5 秒一次的重试短一点：正好第二次重试时认。</summary>
    internal const long GoneAfterMs = 4_000;

    /// <summary>
    /// 这次运行里认定过文件没了，盘上现在这份（如果有）是我们新写的。之后它若变成别的内容，那才是用户原来的配置
    /// （从隔离区还原、同步软件放回来），不能拿手上的默认值盖过去。见 <see cref="NoticeReturned"/>。
    /// </summary>
    private bool _replacesMissing;

    /// <summary>认定没了之后我们自己写出去的那份内容；还没写过是 null。</summary>
    private byte[]? _wroteAfterGone;

    /// <summary>单调的毫秒时钟。测试里换掉。</summary>
    [JsonIgnore]
    internal Func<long> Clock { get; set; } = () => Environment.TickCount64;

    /// <summary>上一次存盘没成功，改动还只在内存里。退出前要再试一次。</summary>
    [JsonIgnore]
    internal bool HasUnsaved { get; private set; }

    /// <summary>
    /// 合并时一律听盘上的：这几样是程序自己记的，拿默认配置跑的这一段里它们的值没有意义。
    /// 尤其是藏 Apple Music 那三个 —— 盘上写着「藏着、原位在哪」，盖掉就再也拿不回那个窗口。
    /// </summary>
    private static readonly HashSet<string> DiskWins = new(StringComparer.Ordinal)
    {
        JsonNameOf(nameof(AppleMusicHidden)), JsonNameOf(nameof(AppleMusicRect)), JsonNameOf(nameof(AppleMusicRestorePending)),
        JsonNameOf(nameof(BarLeft)), JsonNameOf(nameof(BarTop)), JsonNameOf(nameof(BarScale)), JsonNameOf(nameof(BarWidth)), JsonNameOf(nameof(BarHeight)),
    };

    private static readonly HashSet<string> WindowFields = new(StringComparer.Ordinal)
    {
        JsonNameOf(nameof(AppleMusicHidden)), JsonNameOf(nameof(AppleMusicRect)), JsonNameOf(nameof(AppleMusicRestorePending)),
    };

    /// <summary>启动时（或者后来重读时）读配置的结果。</summary>
    [JsonIgnore]
    internal SettingsReport Report { get; private set; } = SettingsReport.Fine;

    /// <summary>盘上那份还没读进来，现在用的是默认值，存盘不会生效。</summary>
    [JsonIgnore]
    internal bool IsDiskProtected => _diskProtected;

    /// <summary>这份配置存在哪。</summary>
    [JsonIgnore]
    internal string StoredAt => StorePath ?? FilePath;

    /// <summary><see cref="Save"/> 返回 false 之后跟用户说什么。</summary>
    [JsonIgnore]
    internal string SaveFailureNotice => _diskProtected
        ? "设置文件还读不出来，刚才的改动先记着，等它能读了一起存进去。这之前退出的话改动会丢。"
        : $"刚才的改动没能存进设置文件，只在这次运行里有效。看看 {SettingsReport.Display(StoredAt)} 是不是只读、被别的程序占着，或者磁盘满了。";

    /// <summary>
    /// 先别重读。设置窗口开着时要设：它每改一处就把**所有**控件的值写回来，
    /// 半路换成盘上那份的话，用户原来的设置马上又被界面上的默认值盖掉。
    /// </summary>
    [JsonIgnore]
    internal bool HoldRecovery { get; set; }

    /// <summary>
    /// 后来读到了盘上那份，这个对象的内容已经换过来了（<see cref="Report"/> 说明读到的是什么）。
    /// 在调 <see cref="Save"/> / <see cref="TryRecover"/> 的那条线程上发。
    /// </summary>
    internal event Action? Recovered;

    public static AppSettings Load() => Load(FilePath);

    /// <summary>从指定文件读。测试用它模拟「重启之后」：读回来的那份之后也存回同一个文件。</summary>
    /// <param name="pause">重读之前等多少毫秒。测试拿它演「对方正好在这时写完」。</param>
    internal static AppSettings Load(string path, Action<int>? pause = null)
    {
        lock (SettingsFile.Gate)
        {
            AtomicFile.CleanLeftovers(path);
            var settings = LoadLocked(path, pause ?? Thread.Sleep);
            settings.StorePath = path == FilePath ? null : path;

            // 修好的那份当场写回去：不写的话每次启动都要再修一遍、再提示一遍。写不进去就算了，提示照样会说。
            if (settings.Report.Problem == SettingsProblem.FieldsDropped && !settings._diskProtected) settings.WriteLocked();
            if (settings._diskProtected) settings._lastSeen = settings.Flatten();
            return settings;
        }
    }

    private static AppSettings LoadLocked(string path, Action<int> pause)
    {
        var state = SettingsFile.TryRead(path, retry: true, out var bytes, out var error, pause);
        if (state == SettingsReadState.Missing) return new AppSettings();
        if (state == SettingsReadState.Unreadable) return Protected(error);

        var loaded = SettingsFile.Parse(bytes, out var dropped);
        if (loaded is null || dropped.Count > 0)
        {
            // 可能正赶上同步软件写到一半（它写完一段、关一下、再写一段）。隔一会儿再读一次，内容变了就按新的算。
            pause(150);
            state = SettingsFile.TryRead(path, retry: true, out var again, out error, pause);
            if (state != SettingsReadState.Ok) return Protected(error);
            if (!again.AsSpan().SequenceEqual(bytes))
            {
                bytes = again;
                loaded = SettingsFile.Parse(bytes, out dropped);
            }
        }

        return Accept(path, bytes, loaded, dropped);
    }

    /// <summary>读不出来：默认值跑，盘上那份不许动。</summary>
    private static AppSettings Protected(Exception? error)
    {
        Log.Write($"[配置] 设置文件读不出来（{AtomicFile.Describe(error)}），先用默认值，不往里写");
        return new AppSettings
        {
            _diskProtected = true,
            Report = new SettingsReport(SettingsProblem.Unreadable, null, []),
        };
    }

    /// <summary>读到了字节：读懂了就用；读不懂或者丢了字段，先留底。留不成底的话照样不许盖。</summary>
    private static AppSettings Accept(string path, byte[] bytes, AppSettings? loaded, IReadOnlyList<string> dropped)
    {
        var settings = loaded ?? new AppSettings();
        settings.Normalize();
        if (loaded is not null && dropped.Count == 0) return settings;

        var kept = SettingsFile.Keep(path, bytes, move: loaded is null);
        settings._diskProtected = kept is null;
        settings.Report = new SettingsReport(
            loaded is null ? SettingsProblem.Corrupt : SettingsProblem.FieldsDropped, kept, dropped);

        // 去重：留不成底时每次重读都会走到这里。
        Log.WriteDeduped("[配置]",
            (loaded is null
                ? $"设置文件整份读不懂（{bytes.Length} 字节），换成默认值"
                : $"设置文件里 {dropped.Count} 项读不懂，换回默认值：{string.Join("、", dropped)}")
            + (kept is null ? "；旧文件没能留底，不往里写" : $"；旧文件留成 {Path.GetFileName(kept)}"));
        return settings;
    }

    /// <summary>
    /// 存盘。返回 false = 没写进去（原文件原样还在），改动只在内存里。
    ///
    /// 任何线程都能调。整份替换，不在原文件上改（见 <see cref="AtomicFile"/>）。
    /// 藏 Apple Music 的那条路靠这个返回值决定挪不挪窗口。
    /// </summary>
    public bool Save()
    {
        bool saved;
        var recovered = false;
        lock (SettingsFile.Gate)
        {
            NoticeReturned();
            if (_diskProtected && !RecoverLocked(out recovered))
            {
                Log.WriteDeduped("[配置]", "设置文件还读不出来，这次的改动先记在内存里");
                saved = false;
            }
            else
            {
                saved = WriteLocked();
            }

            HasUnsaved = !saved;
        }

        if (recovered) Recovered?.Invoke();
        return saved;
    }

    /// <summary>
    /// 盘上那份还没读进来的话，现在再试一次。返回「现在可以往盘上写了」；本来就没事也是 true。
    /// </summary>
    internal bool TryRecover()
    {
        bool writable, recovered;
        lock (SettingsFile.Gate)
        {
            NoticeReturned();
            writable = RecoverLocked(out recovered);

            // 保护期间用户改过的东西、修好的字段跟着落盘，不等下一次存盘。什么都没改过就一个字节都不写。
            // 不是刚换过来的（本来就没事、或者盘上还是自己那份）：上一次没存进去的，这时补上。
            var write = recovered ? _touched.Count > 0 || Report.Problem == SettingsProblem.FieldsDropped : writable && HasUnsaved;
            if (write) HasUnsaved = !WriteLocked();
            else if (recovered) HasUnsaved = false;
        }

        if (recovered) Recovered?.Invoke();
        return writable;
    }

    /// <summary>
    /// 以为没了的那份又回来了：接着当「还没读进来」处理，期间改过的照样并进去。
    /// 存盘之前、开设置窗之前都要看，后者不看的话用户对着的是一屏默认值，关窗还会照着它写开机自启。
    /// </summary>
    private void NoticeReturned()
    {
        if (!_replacesMissing || _diskProtected) return;

        // 读不出来时也当成变了：分不清是谁的就不许盖。等读得出来、发现还是自己那份，RecoverLocked 会悄悄放行。
        var state = SettingsFile.TryRead(StoredAt, retry: true, out var bytes, out _);
        if (state == SettingsReadState.Missing || (state == SettingsReadState.Ok && IsOurs(bytes))) return;

        _diskProtected = true;
        Log.Write("[配置] 设置文件不是我们写的那份了，先读它再存");
    }

    private bool IsOurs(byte[] bytes) => _wroteAfterGone is { } ours && ours.AsSpan().SequenceEqual(bytes);

    /// <param name="recovered">这一次刚刚换过来（不是早就没事）。</param>
    private bool RecoverLocked(out bool recovered)
    {
        recovered = false;
        if (!_diskProtected) return true;

        NoteChanges();
        if (HoldRecovery) return false;

        var path = StorePath ?? FilePath;
        var state = SettingsFile.TryRead(path, retry: false, out var bytes, out _);
        if (state != SettingsReadState.Missing) _missingSince = null;
        switch (state)
        {
            case SettingsReadState.Unreadable:
                return false;

            case SettingsReadState.Missing:
                _missingSince ??= Clock();
                if (Clock() - _missingSince < GoneAfterMs) return false;

                // 被人挪走或删掉了：没有东西可盖。现在用的这份就是新的配置。
                _diskProtected = false;
                _replacesMissing = true;
                _wroteAfterGone = null;
                _missingSince = null;
                recovered = true;
                Report = new SettingsReport(SettingsProblem.Gone, null, []);
                Log.Write("[配置] 设置文件已经不在了，之后照常存盘");
                return true;
        }

        if (_replacesMissing && IsOurs(bytes))
        {
            _diskProtected = false;
            return true;
        }

        var loaded = SettingsFile.Parse(bytes, out var dropped);
        if ((loaded is null || dropped.Count > 0) && _suspect?.AsSpan().SequenceEqual(bytes) != true)
        {
            _suspect = bytes;
            return false;
        }

        var disk = Accept(path, bytes, loaded, dropped);
        if (disk._diskProtected)
        {
            Report = disk.Report;
            return false;
        }

        // 整份坏了的话 disk 就是一份默认配置，把改过的字段放上去同样成立。
        CopyFrom(Merge(disk));
        Report = disk.Report;
        _diskProtected = false;
        _replacesMissing = false;
        recovered = true;
        Log.Write($"[配置] 设置文件能读了，换回盘上那份，并进去 {_touched.Count(name => !DiskWins.Contains(name))} 处改动");
        return true;
    }

    private bool WriteLocked()
    {
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions);
            if (AtomicFile.TryWrite(StorePath ?? FilePath, bytes, out var error))
            {
                if (_replacesMissing) _wroteAfterGone = bytes;
                return true;
            }

            Log.WriteDeduped("[配置]", $"存盘失败：{AtomicFile.Describe(error)}，原文件没动");
            return false;
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or NotSupportedException or InvalidOperationException)
        {
            // 序列化不了（比如某个数算成了 NaN）。写半份不如不写。
            Log.WriteDeduped("[配置]", $"存盘失败：配置序列化不了（{ex.GetType().Name}），原文件没动");
            return false;
        }
    }

    // ==================== 保护期间的改动 ====================

    private const string ServicesPrefix = "onlineServices/";

    /// <summary>
    /// 摊平成「字段 → JSON 文本」。在线服务拆到每家的每一项：只给 Claude 填了 Key，不该把盘上 OpenAI 的那份盖掉。
    /// </summary>
    private Dictionary<string, string> Flatten()
    {
        var flat = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in ToNode(this))
        {
            if (name + "/" != ServicesPrefix || value is not JsonObject services)
            {
                flat[name] = value?.ToJsonString() ?? "null";
                continue;
            }

            foreach (var (service, fields) in services)
            {
                if (fields is not JsonObject items) continue;
                foreach (var (field, content) in items)
                {
                    flat[$"{ServicesPrefix}{service}/{field}"] = content?.ToJsonString() ?? "null";
                }
            }
        }

        return flat;
    }

    /// <summary>
    /// 一家从没配过的在线服务，每一项是什么样（字段 → JSON 文本）。
    ///
    /// 保护期间用户动了某一家的任何一项（哪怕只是点「知道了」），手上就多出整整一条记录。没填的那几项要和它比：
    /// 原来「上次没见过」就算改过，合并时空的 Key、空的模型把盘上存着的盖掉，Key 找不回来。
    /// </summary>
    private static readonly Lazy<Dictionary<string, string>> BlankService = new(() =>
        JsonSerializer.SerializeToNode(new OnlineServiceSettings(), JsonOptions)!.AsObject()
            .ToDictionary(item => item.Key, item => item.Value?.ToJsonString() ?? "null", StringComparer.Ordinal));

    private string? LastSeen(string name) =>
        _lastSeen.TryGetValue(name, out var before) ? before
        : name.StartsWith(ServicesPrefix, StringComparison.Ordinal)
            ? BlankService.Value.GetValueOrDefault(name[(name.LastIndexOf('/') + 1)..])
            : null;

    private void NoteChanges()
    {
        var now = Flatten();
        foreach (var (name, value) in now)
        {
            if (LastSeen(name) != value) _touched.Add(name);
        }

        _lastSeen = now;
    }

    private static readonly string CustomPrefix = $"{ServicesPrefix}{TranslationEngine.Custom}/";
    private static readonly string CustomAddress = CustomPrefix + ServiceField(nameof(OnlineServiceSettings.BaseUrl));
    private static readonly string CustomKey = CustomPrefix + ServiceField(nameof(OnlineServiceSettings.ApiKeyProtected));

    /// <summary>
    /// 「自定义」那家只填了新地址、没填 Key，而盘上存着另一台主机的 Key：地址不能单独放上去，
    /// 否则那个 Key 就配上了新主机，用户在界面上根本没看到过它。留着盘上那一对。
    /// </summary>
    private bool WouldRehomeKey(AppSettings disk) =>
        _touched.Contains(CustomAddress) && !_touched.Contains(CustomKey)
        && disk.GetOnlineApiKey(TranslationEngine.Custom).Length > 0
        && OnlineService.HostOf(GetOnlineAddressText(TranslationEngine.Custom))
            != OnlineService.HostOf(disk.GetOnlineAddressText(TranslationEngine.Custom));

    /// <summary>以盘上那份为底，把保护期间改过的字段放上去。</summary>
    private AppSettings Merge(AppSettings disk)
    {
        if (_touched.Count == 0) return disk;

        var keepAddress = WouldRehomeKey(disk);

        // 读不出来的那段时间里存不进盘，所以窗口不会被藏起来，那三项听盘上的。认定没了之后就藏得了：
        // 这时盘上换回来的那份写的是「没藏」，听它的就把正在屏幕外的窗口忘了。
        var ownsWindow = _replacesMissing && (AppleMusicHidden || AppleMusicRestorePending);
        var merged = ToNode(disk);
        foreach (var (name, value) in _lastSeen)
        {
            var ours = ownsWindow && WindowFields.Contains(name);
            if (!ours && (!_touched.Contains(name) || DiskWins.Contains(name) || (keepAddress && name == CustomAddress))) continue;

            var parts = name.Split('/');
            var at = merged;
            foreach (var part in parts.SkipLast(1))
            {
                if (at[part] is not JsonObject next) at[part] = next = [];
                at = next;
            }

            at[parts[^1]] = JsonNode.Parse(value);
        }

        var result = merged.Deserialize<AppSettings>(JsonOptions) ?? disk;
        result.Normalize();
        return result;
    }

    private static JsonObject ToNode(AppSettings settings) =>
        JsonSerializer.SerializeToNode(settings, JsonOptions)!.AsObject();

    private static readonly PropertyInfo[] StoredProperties =
    [
        .. typeof(AppSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p is { CanRead: true, CanWrite: true } && p.GetCustomAttribute<JsonIgnoreAttribute>() is null),
    ];

    /// <summary>
    /// 就地换内容，不换对象：控制器、parker、托管器、歌词条手上拿的都是这同一个实例。
    /// </summary>
    private void CopyFrom(AppSettings other)
    {
        foreach (var property in StoredProperties) property.SetValue(this, property.GetValue(other));
    }

    private static string JsonNameOf(string property) =>
        typeof(AppSettings).GetProperty(property)!.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? property;

    private static string ServiceField(string property) =>
        typeof(OnlineServiceSettings).GetProperty(property)!.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? property;
}
