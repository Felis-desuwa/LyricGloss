using System.Globalization;
using System.Windows.Markup;
using System.Windows.Media;
// WinForms 的隐式 using 会带进 System.Drawing.FontFamily，这里锁到 WPF 侧。
using FontFamily = System.Windows.Media.FontFamily;
using Fonts = System.Windows.Media.Fonts;

namespace LyricGloss.Settings;

/// <summary>一个可选字体：中文显示名 + 真正的字体族名。</summary>
/// <param name="IsArt">书法 / 艺术字。这类字体笔画细、装饰多，单独标出来提醒用户注意可读性。</param>
public sealed record FontChoice(string Display, string Family, bool IsArt)
{
    /// <summary>
    /// 可编辑 ComboBox 的编辑框直接取 item 的 ToString()。
    /// 这里返回中文显示名，用户在框里看到的就是「楷体」而不是「KaiTi」。
    /// </summary>
    public override string ToString() => Display;
}

/// <summary>
/// 字体候选表：先是一份挑好的常用 / 书法字体，后面接上本机其余所有字体。
///
/// 表里只放**本机真的装了**的 —— 列一个装不上的名字，用户选了之后 WPF 会静默回退到
/// 默认字体，看上去像是设置没生效，比不给这个选项更糟。所以华文 / 方正（随 Office 装）、
/// 思源 / 鸿蒙（用户自己装）全部当作"可能没有"处理。
/// </summary>
public static class FontCatalog
{
    /// <summary>一条候选：同一款字体在不同来源下族名不一样，按顺序取第一个装了的。</summary>
    private sealed record Preset(string Display, bool IsArt, params string[] Candidates);

    private static readonly Preset[] Presets =
    [
        // ---- 正文 ----
        new("微软雅黑 UI", false, "Microsoft YaHei UI"),
        new("微软雅黑", false, "Microsoft YaHei"),
        new("等线", false, "DengXian"),
        new("思源黑体", false, "Noto Sans SC", "Source Han Sans SC", "Source Han Sans CN"),
        new("思源宋体", false, "Noto Serif SC", "Source Han Serif SC", "Source Han Serif CN"),
        new("苹方", false, "PingFang SC"),
        new("鸿蒙黑体", false, "HarmonyOS Sans SC"),
        new("微软正黑体", false, "Microsoft JhengHei UI"),
        new("黑体", false, "SimHei"),
        new("宋体", false, "SimSun"),
        new("新宋体", false, "NSimSun"),
        new("仿宋", false, "FangSong"),

        // ---- 书法 / 艺术字 ----
        new("楷体", true, "KaiTi", "STKaiti"),
        new("隶书", true, "LiSu"),
        new("幼圆", true, "YouYuan"),
        new("华文行楷", true, "STXingkai"),
        new("华文新魏", true, "STXinwei"),
        new("华文隶书", true, "STLiti"),
        new("华文琥珀", true, "STHupo"),
        new("华文彩云", true, "STCaiyun"),
        new("华文中宋", true, "STZhongsong"),
        new("方正舒体", true, "FZShuTi"),
        new("方正姚体", true, "FZYaoti"),
    ];

    /// <summary>
    /// 图标字体：字形是符号不是文字，选中后译文会变成一堆方块。不进列表。
    /// </summary>
    private static readonly string[] SymbolFonts =
    [
        "Marlett", "Symbol", "Webdings", "Wingdings", "Wingdings 2", "Wingdings 3",
        "Segoe MDL2 Assets", "Segoe Fluent Icons", "Segoe UI Emoji", "Segoe UI Symbol",
        "Segoe UI Historic", "Holo MDL2 Assets", "Bookshelf Symbol 7",
    ];

    /// <summary>枚举系统字体要几十毫秒，且结果在进程生命周期内不变，只算一次。</summary>
    private static readonly Lazy<IReadOnlyList<FontChoice>> InstalledLazy = new(BuildCatalog);

    /// <summary>挑好的在前（带「艺术字」标记），本机其余字体按名字排在后面。</summary>
    public static IReadOnlyList<FontChoice> Installed => InstalledLazy.Value;

    private static IReadOnlyList<FontChoice> BuildCatalog()
    {
        var families = SystemFamilies();
        var installed = new HashSet<string>(families.Keys, StringComparer.OrdinalIgnoreCase);
        var list = new List<FontChoice>();
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var preset in Presets)
        {
            var family = preset.Candidates.FirstOrDefault(installed.Contains);
            if (family is null) continue;

            list.Add(new FontChoice(preset.Display, family, preset.IsArt));
            // 预设已经收编的族名不要在"其余字体"里再出现一次。
            foreach (var candidate in preset.Candidates) claimed.Add(candidate);
            claimed.Add(preset.Display);
        }

        var rest = families
            .Where(kv => !claimed.Contains(kv.Key))
            .Where(kv => !SymbolFonts.Contains(kv.Key, StringComparer.OrdinalIgnoreCase))
            .Select(kv => new FontChoice(kv.Value, kv.Key, false))
            .OrderBy(f => f.Display, StringComparer.CurrentCulture);

        list.AddRange(rest);
        return list;
    }

    /// <summary>系统字体族名 → 界面显示名（有中文名就用中文名）。</summary>
    private static Dictionary<string, string> SystemFamilies()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var family in Fonts.SystemFontFamilies)
            {
                var source = family.Source;
                if (string.IsNullOrWhiteSpace(source)) continue;

                result[source] = LocalizedName(family) ?? source;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            // 枚举字体失败就当没有预设可用，手填字体名的路径仍然通。
        }

        return result;
    }

    private static string? LocalizedName(FontFamily family)
    {
        try
        {
            var culture = CultureInfo.CurrentUICulture;
            if (family.FamilyNames.TryGetValue(XmlLanguage.GetLanguage(culture.IetfLanguageTag), out var name))
            {
                return name;
            }

            var parent = culture.TwoLetterISOLanguageName;
            foreach (var pair in family.FamilyNames)
            {
                if (pair.Key.IetfLanguageTag.StartsWith(parent, StringComparison.OrdinalIgnoreCase))
                {
                    return pair.Value;
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            // 取不到本地化名就用族名本身。
        }

        return null;
    }

    /// <summary>界面上的显示名 → 存进配置的字体族名。认不出来的按原样存（用户手填的字体）。</summary>
    public static string ToFamily(string displayOrFamily)
    {
        if (string.IsNullOrWhiteSpace(displayOrFamily)) return string.Empty;

        var text = displayOrFamily.Trim();
        var hit = Installed.FirstOrDefault(f =>
            string.Equals(f.Display, text, StringComparison.OrdinalIgnoreCase));
        return hit?.Family ?? text;
    }

    /// <summary>
    /// 配置里的字体族名 → 界面上的显示名。
    /// 也认预设里那些**本机没装**的族名 —— 配置可能是从别的机器同步过来的，
    /// 让它至少显示成「思源黑体」而不是一串英文。
    /// </summary>
    public static string ToDisplay(string family)
    {
        if (string.IsNullOrWhiteSpace(family)) return string.Empty;

        var text = family.Trim();

        var hit = Installed.FirstOrDefault(f =>
            string.Equals(f.Family, text, StringComparison.OrdinalIgnoreCase));
        if (hit is not null) return hit.Display;

        var preset = Presets.FirstOrDefault(p =>
            p.Candidates.Contains(text, StringComparer.OrdinalIgnoreCase));
        return preset?.Display ?? text;
    }
}
