using System.IO;
using System.Text;
using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Interop;
using LyricGloss.Settings;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// settings.json 不能丢。
///
/// 原来存盘是原地覆写（先清空再写），读不出来就静默换成一份默认配置、下一次存盘再把它写回去：
/// 断电、被强杀、同步软件占着文件，任何一样都会让用户的引擎、API Key、快捷键、外观一起没掉，而且一声不吭。
/// </summary>
public class SettingsStoreTests
{
    /// <summary>每条测试一个自己的目录：要数里面留了几份旧文件。</summary>
    private sealed class Folder : IDisposable
    {
        public Folder()
        {
            Root = Path.Combine(Path.GetTempPath(), "lyricgloss-tests-" + Environment.ProcessId, "store-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            File = Path.Combine(Root, "settings.json");
        }

        public string Root { get; }

        public string File { get; }

        public string[] Kept => [.. Directory.GetFiles(Root, "settings.json.bad-*").Order(StringComparer.Ordinal)];

        public string[] Everything => [.. Directory.GetFileSystemEntries(Root).Select(p => Path.GetFileName(p)!).Order(StringComparer.Ordinal)];

        public void Dispose()
        {
            try
            {
                foreach (var file in Directory.GetFiles(Root)) System.IO.File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(Root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 临时目录删不掉不该让测试失败。
            }
        }
    }

    /// <summary>一份「用户设过东西」的配置文件。</summary>
    private const string UserFile = """
        {
          "engine": "Claude",
          "hotkeyToggleOverlay": "Ctrl+Alt+L",
          "fontSize": 21,
          "displayMode": "Bar",
          "onlineServices": { "Claude": { "model": "model-a", "apiKeyProtected": "Q0lQSEVS", "noticeAcknowledged": true } }
        }
        """;

    // ==================== 写 ====================

    [Fact]
    public void 存盘是整份替换_不在原文件上改()
    {
        // 原地覆写的话，打开着旧文件的句柄会看见它被清空、再一段段写进新内容 —— 断电、被强杀停在中间，盘上就是半份。
        // 整份替换时，旧文件从头到尾是完整的那一份，新文件一出现就是完整的。
        using var folder = new Folder();
        File.WriteAllText(folder.File, UserFile);
        var settings = AppSettings.Load(folder.File);

        using var before = new FileStream(folder.File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        settings.FontSize = 30;
        settings.Save();

        using var reader = new StreamReader(before);
        Assert.Equal(UserFile, reader.ReadToEnd());
        Assert.Equal(30, AppSettings.Load(folder.File).FontSize);
        Assert.Equal(["settings.json"], folder.Everything);
    }

    [Fact]
    public void 目标被占着_等它松手再写()
    {
        using var folder = new Folder();
        File.WriteAllText(folder.File, UserFile);
        var settings = AppSettings.Load(folder.File);
        settings.FontSize = 30;

        // 不允许删除地开着：改名盖不过去，只能等。
        var holder = new FileStream(folder.File, FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = new Thread(() =>
        {
            Thread.Sleep(30);
            holder.Dispose();
        });
        release.Start();

        Assert.True(settings.Save());
        release.Join();
        Assert.Equal(30, AppSettings.Load(folder.File).FontSize);
    }

    [Fact]
    public void 一直写不进去_说一声没存上_原文件不动_也不留垃圾()
    {
        using var folder = new Folder();
        File.WriteAllText(folder.File, UserFile);
        var settings = AppSettings.Load(folder.File);
        settings.FontSize = 30;

        using (new FileStream(folder.File, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Assert.False(settings.Save());

            // 界面线程上会调。重试本身一共 120ms，这里放宽到 1 秒只是挡住「一直等下去」。
            Assert.InRange(clock.ElapsedMilliseconds, 0, 1000);
        }

        Assert.Equal(UserFile, File.ReadAllText(folder.File));
        Assert.Equal(["settings.json"], folder.Everything);

        // 松手之后下一次存盘照常成功。
        Assert.True(settings.Save());
        Assert.Equal(30, AppSettings.Load(folder.File).FontSize);
    }

    [Fact]
    public void 只读的配置文件不去动它()
    {
        using var folder = new Folder();
        File.WriteAllText(folder.File, UserFile);
        var settings = AppSettings.Load(folder.File);
        File.SetAttributes(folder.File, FileAttributes.ReadOnly);

        Assert.False(settings.Save());
        Assert.Equal(UserFile, File.ReadAllText(folder.File));
        Assert.True(File.GetAttributes(folder.File).HasFlag(FileAttributes.ReadOnly));
        Assert.Equal(["settings.json"], folder.Everything);
    }

    [Fact]
    public void 目录都还没有时也存得进去()
    {
        using var folder = new Folder();
        var path = Path.Combine(folder.Root, "还没建的目录", "settings.json");
        var settings = AppSettings.Load(path);
        settings.FontSize = 30;

        Assert.True(settings.Save());
        Assert.Equal(30, AppSettings.Load(path).FontSize);
        Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
    }

    [Fact]
    public void 配置是个符号链接_写到它指着的地方_链接还是链接()
    {
        using var folder = new Folder();
        using var elsewhere = new Folder();
        File.WriteAllText(elsewhere.File, UserFile);
        try
        {
            File.CreateSymbolicLink(folder.File, elsewhere.File);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;   // 没开开发者模式的机器建不了符号链接，没有可测的东西。
        }

        var settings = AppSettings.Load(folder.File);
        settings.FontSize = 30;
        Assert.True(settings.Save());

        Assert.NotNull(new FileInfo(folder.File).LinkTarget);
        Assert.Equal(30, AppSettings.Load(elsewhere.File).FontSize);
        Assert.Equal(["settings.json"], elsewhere.Everything);
    }

    [Fact]
    public void 多个线程同时存盘_盘上始终是完整的一份_最后是最新的()
    {
        using var folder = new Folder();
        var settings = AppSettings.Load(folder.File);
        settings.Save();

        var failures = 0;
        Parallel.For(0, 40, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            settings.HotkeyOpenSettings = "Ctrl+" + i;
            if (!settings.Save()) Interlocked.Increment(ref failures);
            if (SettingsFile.Parse(ReadShared(folder.File), out var dropped) is null || dropped.Count > 0) Interlocked.Increment(ref failures);
        });

        Assert.Equal(0, failures);
        Assert.Equal(settings.HotkeyOpenSettings, AppSettings.Load(folder.File).HotkeyOpenSettings);
        Assert.Equal(["settings.json"], folder.Everything);
    }

    [Fact]
    public void 别的线程正在存盘时要等它_而且存的是轮到自己时的样子()
    {
        // 拼内容也要在锁里：在外面拼好再排队的话，先点的那份可能后写进去，盖掉后点的。
        using var folder = new Folder();
        var settings = AppSettings.Load(folder.File);
        settings.HotkeyOpenSettings = "Ctrl+1";

        Task<bool> saving;
        lock (SettingsFile.Gate)
        {
            saving = Task.Run(settings.Save);
            Assert.False(saving.Wait(300));
            Assert.Empty(folder.Everything);
            settings.HotkeyOpenSettings = "Ctrl+2";
        }

        Assert.True(saving.Wait(5000) && saving.Result);
        Assert.Equal("Ctrl+2", AppSettings.Load(folder.File).HotkeyOpenSettings);
    }

    private static byte[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    [Fact]
    public void 以前写到一半留下的临时文件_启动时清掉()
    {
        using var folder = new Folder();
        var old = folder.File + ".0123.tmp";
        var fresh = folder.File + ".4567.tmp";   // 可能是另一个登录会话正在写
        File.WriteAllText(old, "半份");
        File.WriteAllText(fresh, "半份");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-1));

        AppSettings.Load(folder.File);

        Assert.Equal([Path.GetFileName(fresh)], folder.Everything);
    }

    // ==================== 读 ====================

    [Fact]
    public void 暂时读不出来时_不许拿默认值盖掉盘上那份()
    {
        using var folder = new Folder();
        File.WriteAllText(folder.File, UserFile);

        AppSettings settings;
        using (new FileStream(folder.File, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            settings = AppSettings.Load(folder.File);
        }

        // 程序自己的一次存盘（歌词条挪了个位置、一次性提示看过了……），用户什么都没改。
        settings.Save();

        var reloaded = AppSettings.Load(folder.File);
        Assert.Equal(TranslationEngine.Claude, reloaded.Engine);
        Assert.Equal("Ctrl+Alt+L", reloaded.HotkeyToggleOverlay);
        Assert.Equal("Q0lQSEVS", reloaded.OnlineServices["Claude"].ApiKeyProtected);
    }

    [Fact]
    public void 内容坏了_原文件改名留底_一个字节都不差()
    {
        using var folder = new Folder();
        var broken = Encoding.UTF8.GetBytes(UserFile[..(UserFile.Length / 2)]);   // 写到一半断的电
        File.WriteAllBytes(folder.File, broken);

        var settings = AppSettings.Load(folder.File);
        settings.Save();

        Assert.Equal(TranslationEngine.Ollama, settings.Engine);
        var kept = Assert.Single(folder.Kept);
        Assert.Equal(broken, File.ReadAllBytes(kept));
    }

    [Theory]
    [InlineData("\"fontSize\": 21", "\"fontSize\": \"大\"")]
    [InlineData("\"fontSize\": 21", "\"fontSize\": null")]
    [InlineData("\"fontSize\": 21", "\"fontSize\": { \"a\": [1, 2] }")]
    [InlineData("\"fontSize\": 21", "\"enabled\": \"yes\"")]
    [InlineData("\"fontSize\": 21", "\"systemPrompt\": 5")]
    [InlineData("\"fontSize\": 21", "\"appleMusicRect\": [1, \"x\", 3, 4]")]
    [InlineData("\"noticeAcknowledged\": true", "\"noticeAcknowledged\": \"true\"")]
    public void 一个字段的类型不对_只丢那一个字段(string original, string replacement)
    {
        using var folder = new Folder();
        File.WriteAllText(folder.File, UserFile.Replace(original, replacement));

        var settings = AppSettings.Load(folder.File);

        Assert.Equal(TranslationEngine.Claude, settings.Engine);
        Assert.Equal("Ctrl+Alt+L", settings.HotkeyToggleOverlay);
        Assert.Equal(DisplayMode.Bar, settings.DisplayMode);
        Assert.Equal("model-a", settings.OnlineServices["Claude"].Model);
        Assert.Equal("Q0lQSEVS", settings.OnlineServices["Claude"].ApiKeyProtected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\0\0\0\0\0\0")]
    [InlineData("null")]
    [InlineData("[1, 2]")]
    [InlineData("这不是配置")]
    public void 整份读不懂_说清楚旧文件在哪_要重填什么(string content)
    {
        using var folder = new Folder();
        File.WriteAllText(folder.File, content);

        var settings = AppSettings.Load(folder.File);

        Assert.Equal(SettingsProblem.Corrupt, settings.Report.Problem);
        Assert.Equal(Assert.Single(folder.Kept), settings.Report.KeptPath);
        Assert.False(File.Exists(folder.File));   // 改名，不是另存：盘上不留两份

        var notice = settings.Report.Notice(folder.File)!;
        Assert.Contains(Path.GetFileName(settings.Report.KeptPath)!, notice);
        Assert.Contains("API Key", notice);

        // 之后照常存盘，下一次启动不再提。
        Assert.True(settings.Save());
        Assert.Equal(SettingsProblem.None, AppSettings.Load(folder.File).Report.Problem);
    }

    [Fact]
    public void 坏了又留不成底_不许往原文件上写()
    {
        // 名字已经 250 个字：后面再接上「.bad-日期」就超过文件名的上限，留底必然失败。
        using var folder = new Folder();
        var path = Path.Combine(folder.Root, new string('a', 245) + ".json");
        File.WriteAllText(path, "坏的");

        var settings = AppSettings.Load(path);

        Assert.Equal(SettingsProblem.Corrupt, settings.Report.Problem);
        Assert.Null(settings.Report.KeptPath);
        Assert.True(settings.IsDiskProtected);
        Assert.Contains("没能另存", settings.Report.Notice(path));
        Assert.False(settings.Save());
        Assert.Equal("坏的", File.ReadAllText(path));
    }

    [Fact]
    public void 没有文件是第一次启动_不提示()
    {
        using var folder = new Folder();
        var settings = AppSettings.Load(folder.File);

        Assert.Equal(SettingsProblem.None, settings.Report.Problem);
        Assert.Null(settings.Report.Notice(folder.File));
        Assert.Empty(folder.Everything);
    }

    [Fact]
    public void 丢了哪几个字段说得出来_原文件另存一份_修好的当场写回()
    {
        using var folder = new Folder();
        var text = UserFile.Replace("\"fontSize\": 21", "\"fontSize\": \"大\"")
            .Replace("\"noticeAcknowledged\": true", "\"noticeAcknowledged\": \"true\"");
        File.WriteAllText(folder.File, text);

        var report = AppSettings.Load(folder.File).Report;

        Assert.Equal(SettingsProblem.FieldsDropped, report.Problem);
        Assert.Equal(["fontSize", "onlineServices.Claude.noticeAcknowledged"], report.Dropped);
        Assert.Equal(text, File.ReadAllText(Assert.Single(folder.Kept)));
        Assert.Contains("fontSize", report.Notice(folder.File));

        // 不写回的话每次启动都要再提示一遍、再留一份底。
        var second = AppSettings.Load(folder.File);
        Assert.Equal(SettingsProblem.None, second.Report.Problem);
        Assert.Equal(TranslationEngine.Claude, second.Engine);
        Assert.Single(folder.Kept);
    }

    [Fact]
    public void 留底最多五份_先删最旧的_内容一样的不重复留()
    {
        using var folder = new Folder();
        for (var i = 0; i < 7; i++) File.WriteAllText($"{folder.File}.bad-2026010{i + 1}-000000", "旧的 " + i);

        File.WriteAllText(folder.File, "坏的");
        var newest = AppSettings.Load(folder.File).Report.KeptPath;

        Assert.Equal(SettingsFile.MaxKept, folder.Kept.Length);
        Assert.Equal(newest, folder.Kept[^1]);
        Assert.Equal("旧的 3", File.ReadAllText(folder.Kept[0]));

        File.WriteAllText(folder.File, "坏的");
        Assert.Equal(newest, AppSettings.Load(folder.File).Report.KeptPath);
        Assert.Equal(SettingsFile.MaxKept, folder.Kept.Length);
    }

    [Fact]
    public void 留底里只有密文_没有明文的Key()
    {
        using var folder = new Folder();
        var settings = AppSettings.Load(folder.File);
        settings.SetOnlineApiKey(TranslationEngine.Claude, "plain-key-0123456789");
        settings.SetOnlineApiKey(TranslationEngine.DeepSeek, "plain-key-0123456789");
        settings.Save();
        var good = File.ReadAllText(folder.File);
        Assert.Contains("apiKeyProtected", good);

        // 两种留底都看：整份坏了的、只丢一个字段的。
        File.WriteAllText(folder.File, good[..^5]);
        AppSettings.Load(folder.File);
        File.WriteAllText(folder.File, good.Replace("\"enabled\": true", "\"enabled\": 7"));
        AppSettings.Load(folder.File);

        Assert.Equal(2, folder.Kept.Length);
        foreach (var file in Directory.GetFiles(folder.Root)) Assert.DoesNotContain("plain-key", File.ReadAllText(file));
    }

    [Fact]
    public void 给用户看的话放得进一个气泡()
    {
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LyricGloss", "settings.json");
        var kept = local + ".bad-20261224-120000";
        SettingsReport[] reports =
        [
            new(SettingsProblem.Unreadable, null, []),
            new(SettingsProblem.Corrupt, kept, []),
            new(SettingsProblem.Corrupt, null, []),
            new(SettingsProblem.FieldsDropped, kept, ["deepSeekNoticeAcknowledged", "onlineServices.OpenRouter.apiKeyProtected", "barInstrumentalShow", "x"]),
        ];

        foreach (var report in reports)
        {
            var notice = report.Notice(local)!;
            Assert.InRange(notice.Length, 1, 255);
            Assert.Contains("%LOCALAPPDATA%", notice);   // 不把用户名念出来
        }
    }

    [Fact]
    public void 写成字符串的数字枚举_不存在的落回安全的默认()
    {
        using var folder = new Folder();
        File.WriteAllText(folder.File, UserFile.Replace("\"Claude\",", "\"99\","));

        Assert.Equal(TranslationEngine.Ollama, AppSettings.Load(folder.File).Engine);
    }

    // ==================== 读不出来的那段时间 ====================

    /// <summary>占着文件启动一次，返回读不出来的那份配置与占着文件的句柄。</summary>
    private static (AppSettings Settings, FileStream Holder) StartWhileLocked(Folder folder, string content = UserFile)
    {
        File.WriteAllText(folder.File, content);
        // 共享读：正在写文件的程序多半是这么开的。独占的话我们读的那一方怎么开都打不开，分不出自己有没有挡住「读到半份」。
        var holder = new FileStream(folder.File, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        var settings = AppSettings.Load(folder.File);
        Assert.Equal(SettingsProblem.Unreadable, settings.Report.Problem);
        Assert.NotNull(settings.Report.Notice(folder.File));
        return (settings, holder);
    }

    [Fact]
    public void 读不出来期间存盘报没存上_能读了就整份换回来()
    {
        using var folder = new Folder();
        var (settings, holder) = StartWhileLocked(folder);
        var recovered = 0;
        settings.Recovered += () => recovered++;

        Assert.False(settings.Save());
        Assert.False(settings.TryRecover());
        Assert.Equal(0, recovered);
        Assert.True(settings.IsDiskProtected);

        holder.Dispose();
        Assert.True(settings.TryRecover());

        Assert.Equal(1, recovered);
        Assert.False(settings.IsDiskProtected);
        Assert.Equal(SettingsProblem.None, settings.Report.Problem);
        Assert.Equal(TranslationEngine.Claude, settings.Engine);
        Assert.Equal(21, settings.FontSize);
        Assert.Equal(DisplayMode.Bar, settings.DisplayMode);
        Assert.Equal(UserFile, File.ReadAllText(folder.File));   // 什么都没改过，一个字节都不用写
    }

    [Fact]
    public void 读不出来期间改过的设置_并进盘上那份_没改过的不动()
    {
        using var folder = new Folder();
        var (settings, holder) = StartWhileLocked(folder);

        settings.TargetLanguage = "繁體中文";
        settings.Save();

        // 关了又开回来，和默认值一样了 —— 但这是用户刚点的，盘上那份不能把它顶掉。
        settings.DisplayMode = DisplayMode.Bar;
        settings.Save();
        settings.DisplayMode = DisplayMode.Overlay;
        settings.Save();

        // 给 OpenAI 填了 Key，盘上 Claude 那份不能没掉。
        settings.SetOnlineApiKey(TranslationEngine.OpenAI, "k");
        holder.Dispose();
        Assert.True(settings.Save());

        foreach (var result in new[] { settings, AppSettings.Load(folder.File) })
        {
            Assert.Equal("繁體中文", result.TargetLanguage);
            Assert.Equal(DisplayMode.Overlay, result.DisplayMode);
            Assert.Equal("k", result.GetOnlineApiKey(TranslationEngine.OpenAI));
            Assert.Equal("Q0lQSEVS", result.OnlineServices["Claude"].ApiKeyProtected);
            Assert.Equal(TranslationEngine.Claude, result.Engine);
            Assert.Equal(21, result.FontSize);
        }
    }

    [Fact]
    public void 盘上写着AppleMusic藏在哪_合并时一律听盘上的()
    {
        // 上次被强杀，窗口还在屏幕外；这次启动恰好读不出配置。那份原位丢了就再也拿不回窗口。
        using var folder = new Folder();
        var (settings, holder) = StartWhileLocked(folder, """
            {
              "appleMusicHidden": true, "appleMusicRect": [91, 129, 1129, 671],
              "barLeft": 5, "barTop": 6, "barScale": 1.5, "barWidth": 905, "barHeight": 134
            }
            """);

        settings.AppleMusicRestorePending = true;
        settings.AppleMusicRect = [1, 2, 3, 4];
        settings.BarLeft = 900;
        settings.BarTop = 900;
        settings.BarScale = 1.0;
        settings.BarWidth = 700;    // 宽高不能用默认的 460 / 148：和默认一样等于没改，测不出来
        settings.BarHeight = 150;
        settings.Save();
        holder.Dispose();
        settings.Save();

        Assert.True(settings.AppleMusicHidden);
        Assert.Equal([91, 129, 1129, 671], settings.AppleMusicRect);
        Assert.False(settings.AppleMusicRestorePending);
        foreach (var result in new[] { settings, AppSettings.Load(folder.File) })
        {
            Assert.True(result.AppleMusicHidden);
            Assert.Equal((5, 6, 1.5, 905, 134), (result.BarLeft, result.BarTop, result.BarScale, result.BarWidth, result.BarHeight));
        }
    }

    [Fact]
    public void 设置窗口开着时先不换_关了再换()
    {
        using var folder = new Folder();
        var (settings, holder) = StartWhileLocked(folder);
        holder.Dispose();

        settings.HoldRecovery = true;
        settings.FontSize = 33;
        Assert.False(settings.Save());
        Assert.Equal(UserFile, File.ReadAllText(folder.File));
        Assert.Equal(TranslationEngine.Ollama, settings.Engine);

        settings.HoldRecovery = false;
        Assert.True(settings.Save());
        Assert.Equal(33, settings.FontSize);
        Assert.Equal(TranslationEngine.Claude, AppSettings.Load(folder.File).Engine);
    }

    [Fact]
    public void 后来发现那份文件其实坏了_连着两次都读不懂才认()
    {
        using var folder = new Folder();
        var (settings, holder) = StartWhileLocked(folder, UserFile[..60]);
        settings.FontSize = 33;
        holder.Dispose();

        // 第一次可能正赶上别人写到一半：不留底、不换。
        Assert.False(settings.TryRecover());
        Assert.Empty(folder.Kept);

        Assert.True(settings.TryRecover());
        Assert.Equal(SettingsProblem.Corrupt, settings.Report.Problem);
        Assert.Equal(UserFile[..60], File.ReadAllText(Assert.Single(folder.Kept)));
        Assert.Equal(33, AppSettings.Load(folder.File).FontSize);
    }

    [Fact]
    public void 后来发现文件没了_之后照常存()
    {
        using var folder = new Folder();
        var (settings, holder) = StartWhileLocked(folder);
        holder.Dispose();
        File.Delete(folder.File);

        // 看一眼不在不算数，紧接着再看一眼也不算：可能只是被挪走一下，马上就放回来。
        // App 里切一次显示形态就会连着存两次盘。
        var now = 1_000L;
        settings.Clock = () => now;
        Assert.False(settings.TryRecover());
        now += 50;
        Assert.False(settings.Save());
        Assert.False(File.Exists(folder.File));
        now += 5_000;   // App 那边 5 秒看一次
        Assert.True(settings.TryRecover());
        Assert.Equal(SettingsProblem.Gone, settings.Report.Problem);
        Assert.DoesNotContain("换回你原来的设置", settings.Report.RecoveredNotice(folder.File));
        Assert.True(settings.Save());
        Assert.True(File.Exists(folder.File));
    }

    [Fact]
    public void 文件被挪走又放回来_不拿默认值盖它()
    {
        // 杀毒隔离之后还原、同步软件删掉旧的再把新的改名过来：我们看的那几眼它恰好不在。
        using var folder = new Folder();
        var (settings, holder) = StartWhileLocked(folder);
        holder.Dispose();
        var away = folder.File + ".away";
        var now = 1_000L;
        settings.Clock = () => now;
        File.Move(folder.File, away);
        Assert.False(settings.TryRecover());

        // 中间又看到过它（这里是被占着）：不能和之后的不在连起来算。
        File.Move(away, folder.File);
        now += 5_000;
        using (new FileStream(folder.File, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)) Assert.False(settings.TryRecover());
        File.Move(folder.File, away);
        now += 5_000;
        Assert.False(settings.TryRecover());
        now += 5_000;
        Assert.True(settings.TryRecover());
        Assert.Equal(SettingsProblem.Gone, settings.Report.Problem);

        settings.TargetLanguage = "繁體中文";
        File.Move(away, folder.File);
        var recovered = 0;
        settings.Recovered += () => recovered++;
        Assert.True(settings.Save());

        Assert.Equal(1, recovered);
        foreach (var result in new[] { settings, AppSettings.Load(folder.File) })
        {
            Assert.Equal(TranslationEngine.Claude, result.Engine);
            Assert.Equal("Q0lQSEVS", result.OnlineServices["Claude"].ApiKeyProtected);
            Assert.Equal("繁體中文", result.TargetLanguage);
        }

        // 存过一次之后文件本来就在，不再当「又出现了」。
        settings.FontSize = 33;
        Assert.True(settings.Save());
        Assert.Equal(1, recovered);
        Assert.Equal(33, AppSettings.Load(folder.File).FontSize);
    }

    [Fact]
    public void 认定没了之后写过盘_就照常存()
    {
        using var folder = new Folder();
        var (settings, holder) = StartWhileLocked(folder);
        holder.Dispose();
        File.Delete(folder.File);
        DeclareGone(settings);
        settings.FontSize = 33;
        Assert.True(settings.Save());

        var recovered = 0;
        settings.Recovered += () => recovered++;
        settings.FontSize = 34;
        Assert.True(settings.Save());
        Assert.Equal(0, recovered);
        Assert.Equal(34, AppSettings.Load(folder.File).FontSize);
    }

    /// <summary>隔够时间看两眼，认定文件没了。</summary>
    private static void DeclareGone(AppSettings settings)
    {
        var now = 1_000L;
        settings.Clock = () => now;
        settings.TryRecover();
        now += 5_000;
        Assert.True(settings.TryRecover());
        Assert.Equal(SettingsProblem.Gone, settings.Report.Problem);
    }

    /// <summary>
    /// 认定没了的那一下，期间改过的东西会当场写盘，于是盘上有了一份我们自己的。之后原来那份被还原、把它盖掉，
    /// 不能当成「文件本来就在」照常往上写。
    /// </summary>
    [Fact]
    public void 已经写过一份新的_原来那份又被放回来_还是不许盖()
    {
        using var folder = new Folder();
        var (settings, holder) = StartWhileLocked(folder);
        holder.Dispose();
        var away = folder.File + ".away";
        File.Move(folder.File, away);
        settings.TargetLanguage = "繁體中文";
        DeclareGone(settings);
        Assert.True(File.Exists(folder.File));   // 前提：改过的已经写进一份新的了
        settings.FontSize = 40;
        Assert.True(settings.Save());

        File.Move(away, folder.File, overwrite: true);
        settings.BarLocked = true;
        Assert.True(settings.Save());

        foreach (var result in new[] { settings, AppSettings.Load(folder.File) })
        {
            Assert.Equal(TranslationEngine.Claude, result.Engine);
            Assert.Equal("Q0lQSEVS", result.OnlineServices["Claude"].ApiKeyProtected);
            Assert.Equal(("繁體中文", 40, true), (result.TargetLanguage, result.FontSize, result.BarLocked));
        }
    }

    /// <summary>
    /// 放回来的那份正被人开着：读不了，却允许改名覆盖（只共享删除）。读不了就分不清是谁的，不许盖。
    /// </summary>
    [Fact]
    public void 放回来的那份暂时读不了_也不许盖()
    {
        using var folder = new Folder();
        var (settings, holder) = StartWhileLocked(folder);
        holder.Dispose();
        var away = folder.File + ".away";
        File.Move(folder.File, away);
        DeclareGone(settings);
        Assert.True(settings.Save());
        File.Move(away, folder.File, overwrite: true);

        settings.FontSize = 40;
        using (new FileStream(folder.File, FileMode.Open, FileAccess.Read, FileShare.Delete)) Assert.False(settings.Save());
        Assert.Equal(UserFile, File.ReadAllText(folder.File));

        Assert.True(settings.Save());
        Assert.Equal((TranslationEngine.Claude, 40), (settings.Engine, (int)settings.FontSize));
    }

    /// <summary>开设置窗之前也要认得出来：不认的话用户对着一屏默认值，关窗还会照着它删掉开机自启。</summary>
    [Fact]
    public void 原来那份放回来之后_开设置窗之前就换回来()
    {
        using var folder = new Folder();
        var (settings, holder) = StartWhileLocked(folder);
        holder.Dispose();
        var away = folder.File + ".away";
        File.Move(folder.File, away);
        DeclareGone(settings);
        File.Move(away, folder.File);

        Assert.True(settings.TryRecover());
        Assert.False(settings.IsDiskProtected);
        Assert.Equal(TranslationEngine.Claude, settings.Engine);
        Assert.Equal(UserFile, File.ReadAllText(folder.File));
    }

    /// <summary>我们自己新写的那份一时读不出来（杀毒在扫）：先不盖；读得出来之后接着存，不说「换回了原来的设置」。</summary>
    [Fact]
    public void 自己写的那份一时被占着_松手之后悄悄接着存()
    {
        using var folder = new Folder();
        var (settings, holder) = StartWhileLocked(folder);
        holder.Dispose();
        File.Delete(folder.File);
        DeclareGone(settings);
        Assert.True(settings.Save());
        var recovered = 0;
        settings.Recovered += () => recovered++;

        settings.FontSize = 40;
        using (new FileStream(folder.File, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)) Assert.False(settings.Save());
        Assert.True(settings.HasUnsaved);

        Assert.True(settings.TryRecover());   // 5 秒一次的重试
        Assert.False(settings.HasUnsaved);
        Assert.Equal(0, recovered);
        Assert.Equal(40, AppSettings.Load(folder.File).FontSize);
    }

    /// <summary>
    /// 认定没了之后藏得了 Apple Music（存得进盘）。这时原来那份回来、写着「没藏」：听它的就把屏幕外的窗口忘了。
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void 这段时间里藏起来的窗口_不因为换回盘上那份就忘掉(bool hidden, bool pending)
    {
        using var folder = new Folder();
        var (settings, holder) = StartWhileLocked(folder);
        holder.Dispose();
        var away = folder.File + ".away";
        File.Move(folder.File, away);
        DeclareGone(settings);

        settings.AppleMusicHidden = hidden;
        settings.AppleMusicRestorePending = pending;
        settings.AppleMusicRect = [91, 129, 1129, 671];
        Assert.True(settings.Save());
        File.Move(away, folder.File, overwrite: true);
        settings.FontSize = 40;
        Assert.True(settings.Save());

        foreach (var result in new[] { settings, AppSettings.Load(folder.File) })
        {
            Assert.Equal((hidden, pending), (result.AppleMusicHidden, result.AppleMusicRestorePending));
            Assert.Equal([91, 129, 1129, 671], result.AppleMusicRect);
            Assert.Equal(TranslationEngine.Claude, result.Engine);
        }
    }

    [Fact]
    public void 没存进去的改动记着_退出前补得上()
    {
        using var folder = new Folder();
        File.WriteAllText(folder.File, UserFile);
        var settings = AppSettings.Load(folder.File);
        Assert.False(settings.HasUnsaved);

        settings.FontSize = 40;
        using (new FileStream(folder.File, FileMode.Open, FileAccess.Read, FileShare.Read)) Assert.False(settings.Save());
        Assert.True(settings.HasUnsaved);
        Assert.True(settings.Save());
        Assert.False(settings.HasUnsaved);
        Assert.Equal(40, AppSettings.Load(folder.File).FontSize);
    }

    [Fact]
    public void 启动时对方正写到一半_隔一会儿再读()
    {
        // 写一段、关一下、再写一段：读得出来，但只有半份。只读一次就判坏的话，整份设置换成默认值。
        using var folder = new Folder();
        File.WriteAllText(folder.File, UserFile[..(UserFile.Length / 2)]);
        var pauses = 0;
        var settings = AppSettings.Load(folder.File, _ =>
        {
            pauses++;
            File.WriteAllText(folder.File, UserFile);
        });

        Assert.Equal(1, pauses);
        Assert.Equal(SettingsProblem.None, settings.Report.Problem);
        Assert.Equal(TranslationEngine.Claude, settings.Engine);
        Assert.Empty(folder.Kept);
    }

    /// <summary>
    /// 保护期间动了某一家在线服务的一项，那家没动过的几项要留着盘上的。
    /// 手上那条记录是刚新建的、别的全是空的，原来合并时空的 Key、空的模型把盘上的盖掉，Key 找不回来。
    /// </summary>
    [Theory]
    [InlineData("只看一眼", "model-a", "old", true)]
    [InlineData("知道了", "model-a", "old", true)]
    [InlineData("模型", "model-b", "old", true)]
    [InlineData("Key", "model-a", "new", true)]
    [InlineData("模型填了又清空", "", "old", true)]
    public void 读不出来期间动了同一家服务的一项_别的几项不丢(string change, string model, string key, bool acknowledged)
    {
        using var folder = new Folder();
        var before = AppSettings.Load(folder.File);
        before.Engine = TranslationEngine.Claude;
        before.SetOnlineModel(TranslationEngine.Claude, "model-a");
        before.SetOnlineApiKey(TranslationEngine.Claude, "old");
        before.AcknowledgeOnlineNotice(TranslationEngine.Claude);
        before.Save();

        var (settings, holder) = StartWhileLocked(folder, File.ReadAllText(folder.File));
        settings.Engine = TranslationEngine.Claude;
        switch (change)
        {
            case "知道了":
                settings.AcknowledgeOnlineNotice(TranslationEngine.Claude);
                break;
            case "模型":
                settings.SetOnlineModel(TranslationEngine.Claude, "model-b");
                break;
            case "Key":
                settings.SetOnlineApiKey(TranslationEngine.Claude, "new");
                break;
            case "模型填了又清空":
                settings.SetOnlineModel(TranslationEngine.Claude, "model-b");
                settings.Save();
                settings.SetOnlineModel(TranslationEngine.Claude, "");
                break;
        }

        holder.Dispose();
        Assert.True(settings.Save());

        foreach (var result in new[] { settings, AppSettings.Load(folder.File) })
        {
            Assert.Equal(model, result.GetOnlineModel(TranslationEngine.Claude));
            Assert.Equal(key, result.GetOnlineApiKey(TranslationEngine.Claude));
            Assert.Equal(acknowledged, result.IsOnlineNoticeAcknowledged(TranslationEngine.Claude));
        }
    }

    /// <summary>
    /// 「自定义」那家的地址与 Key 是一对。读不出来期间只填了新地址：盘上那个 Key 是给另一台主机的，
    /// 用户在界面上根本没看到有它，不能悄悄配到新地址上。
    /// </summary>
    [Theory]
    [InlineData("https://new.example/v1", null, "https://old.example/v1", "old")]      // 只换了主机：留着盘上那一对
    [InlineData("https://old.example/v2", null, "https://old.example/v2", "old")]      // 主机没变：照用户填的
    [InlineData("https://new.example/v1", "new", "https://new.example/v1", "new")]     // 两样都填了：照用户填的
    [InlineData(null, "new", "https://old.example/v1", "new")]
    public void 自定义服务的地址与Key成对合并(string? address, string? key, string expectedAddress, string expectedKey)
    {
        using var folder = new Folder();
        var before = AppSettings.Load(folder.File);
        before.SetOnlineAddress(TranslationEngine.Custom, "https://old.example/v1");
        before.SetOnlineApiKey(TranslationEngine.Custom, "old");
        before.Save();

        var (settings, holder) = StartWhileLocked(folder, File.ReadAllText(folder.File));
        if (address is not null) settings.SetOnlineAddress(TranslationEngine.Custom, address);
        if (key is not null) settings.SetOnlineApiKey(TranslationEngine.Custom, key);
        holder.Dispose();
        Assert.True(settings.Save());

        foreach (var result in new[] { settings, AppSettings.Load(folder.File) })
        {
            Assert.Equal(expectedAddress, result.GetOnlineBaseUrl(TranslationEngine.Custom));
            Assert.Equal(expectedKey, result.GetOnlineApiKey(TranslationEngine.Custom));
        }
    }

    [Fact]
    public void 读不出来期间开过设置窗_什么都没改_盘上那份一样都不变()
    {
        // 设置窗口每改一处（关窗也算）就把**所有**控件的值写回配置。写回来的若和默认值有一点出入，
        // 就会被当成「用户改过」、顶掉盘上那一项。
        using var folder = new Folder();
        var (settings, holder) = StartWhileLocked(folder);
        Assert.Null(StaThread.Run(() =>
        {
            settings.HoldRecovery = true;
            var window = new SettingsWindow(settings);
            window.Close();
            settings.HoldRecovery = false;
        }));

        holder.Dispose();
        Assert.True(settings.Save());

        var plain = Path.Combine(folder.Root, "plain.json");
        File.WriteAllText(plain, UserFile);
        var expected = AppSettings.Load(plain);
        expected.Save();
        Assert.Equal(File.ReadAllText(plain), File.ReadAllText(folder.File));
    }

    [Fact]
    public void 没存上时跟用户说的话分两种()
    {
        using var folder = new Folder();
        var (settings, holder) = StartWhileLocked(folder);
        Assert.Contains("先记着", settings.SaveFailureNotice);
        holder.Dispose();
        settings.TryRecover();
        Assert.Contains("只在这次运行里有效", settings.SaveFailureNotice);
        Assert.Equal("设置文件又能读了，已经换回你原来的设置。", settings.Report.RecoveredNotice(folder.File));
    }

    // ==================== 藏 Apple Music：先落盘再动窗口 ====================

    [Fact]
    public void 进程要没了时只挪回窗口_盘上和标志都不动()
    {
        using var folder = new Folder();
        var settings = AppSettings.Load(folder.File);
        var original = new ParkedRect(91, 129, 1129, 671);
        var desktop = new FakeAppleMusicDesktop(original);
        var parker = new AppleMusicParker(settings, desktop);
        parker.Rescue();   // 没藏着：什么都不做
        Assert.Equal(original, desktop.Rect);

        Assert.Equal(ParkOutcome.Parked, parker.Park());
        var before = File.ReadAllText(folder.File);
        Assert.NotEqual(original, desktop.Rect);

        // 另一条线程正攥着存盘那把锁（就是它出的事）：照样挪得回来。
        lock (SettingsFile.Gate) Assert.True(Guarded.RunWithin("测试", 5_000, parker.Rescue));

        Assert.Equal(original, desktop.Rect);
        Assert.True(settings.AppleMusicHidden);
        Assert.Equal(before, File.ReadAllText(folder.File));
    }

    [Fact]
    public void 原位没落盘就不许挪窗口()
    {
        using var folder = new Folder();
        File.WriteAllText(folder.File, UserFile);
        File.SetAttributes(folder.File, FileAttributes.ReadOnly);

        var settings = AppSettings.Load(folder.File);
        var original = new ParkedRect(91, 129, 1129, 671);
        var desktop = new FakeAppleMusicDesktop(original);
        var parker = new AppleMusicParker(settings, desktop);
        Assert.Equal(ParkOutcome.NotPersisted, parker.Park());

        Assert.Equal(original, desktop.Rect);
        Assert.False(settings.AppleMusicHidden);
        Assert.Null(settings.AppleMusicRect);

        // 能写了就照常藏。
        File.SetAttributes(folder.File, FileAttributes.Normal);
        Assert.Equal(ParkOutcome.Parked, parker.Park());
        Assert.NotEqual(original, desktop.Rect);
        Assert.True(AppSettings.Load(folder.File).AppleMusicHidden);
    }

    [Fact]
    public void 配置读不出来期间不许藏()
    {
        using var folder = new Folder();
        var (settings, holder) = StartWhileLocked(folder);
        var original = new ParkedRect(91, 129, 1129, 671);
        var desktop = new FakeAppleMusicDesktop(original);
        var parker = new AppleMusicParker(settings, desktop);

        Assert.Equal(ParkOutcome.NotPersisted, parker.Park());
        Assert.Equal(original, desktop.Rect);

        holder.Dispose();
        Assert.Equal(ParkOutcome.Parked, parker.Park());
        Assert.Equal(TranslationEngine.Claude, AppSettings.Load(folder.File).Engine);
    }

    [Fact]
    public void 藏之前先把盘上那份读回来_上面写着藏着就不再藏一遍()
    {
        // 上次被强杀、窗口还在屏幕外，这次启动又没读出配置。原位以盘上的为准，交给「读回来之后先还原」那一步。
        using var folder = new Folder();
        var (settings, holder) = StartWhileLocked(folder, """
            { "appleMusicHidden": true, "appleMusicRect": [91, 129, 1129, 671] }
            """);
        holder.Dispose();
        var now = new ParkedRect(300, 200, 900, 600);
        var desktop = new FakeAppleMusicDesktop(now);

        Assert.Equal(ParkOutcome.AlreadyHidden, new AppleMusicParker(settings, desktop).Park());

        Assert.Equal(now, desktop.Rect);
        Assert.Equal([91, 129, 1129, 671], AppSettings.Load(folder.File).AppleMusicRect);
    }

    [Fact]
    public void 托管接管时原位没落盘_窗口留在最小化_并且说一声()
    {
        using var folder = new Folder();
        File.WriteAllText(folder.File, UserFile);
        var settings = AppSettings.Load(folder.File);
        File.SetAttributes(folder.File, FileAttributes.ReadOnly);

        var normal = new ParkedRect(91, 129, 1129, 671);
        var desktop = new FakeAppleMusicDesktop(normal) { Iconic = true };
        var parker = new AppleMusicParker(settings, desktop);
        var told = 0;
        parker.TakeOverNotPersisted += () => told++;

        Assert.False(parker.ParkFromMinimize(desktop.FindMainWindow(), 1000, 640));

        Assert.Equal(1, told);
        Assert.True(desktop.Iconic);
        Assert.Equal(normal, desktop.Normal);
        Assert.False(settings.AppleMusicHidden);
    }

    [Fact]
    public void 没藏成时_待还原的那份原位还留着()
    {
        // 待还原 = 上次退出时 Apple Music 已经关了，它下次可能落在屏幕外，原位只有这一份。
        using var folder = new Folder();
        var settings = AppSettings.Load(folder.File);
        settings.AppleMusicRestorePending = true;
        settings.AppleMusicRect = [91, 129, 1129, 671];
        Assert.True(settings.Save());
        File.SetAttributes(folder.File, FileAttributes.ReadOnly);

        var desktop = new FakeAppleMusicDesktop(new ParkedRect(10, 20, 800, 600));
        Assert.Equal(ParkOutcome.NotPersisted, new AppleMusicParker(settings, desktop).Park());

        Assert.True(settings.AppleMusicRestorePending);
        Assert.Equal([91, 129, 1129, 671], settings.AppleMusicRect);
    }
}
