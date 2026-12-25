# 开发说明

写给改代码的人。README 面向使用者。**改之前先读 README 的「三条硬约束」** —— 那三条不是风格偏好，是这个程序正确性的定义。

代码注释里大量记录了踩过的坑与实测数据（毫秒数、版本号、行数），那些是最详细的一手资料；这里只收跨文件的、以及「看起来可以删 / 可以优化，其实不行」的部分。注释里提到的「设计稿」「设计画布」「调研报告」不在仓库里。

- [命令](#命令) · [排障先读日志](#排障先读日志) · [架构](#架构)
- [和 Apple Music 打交道](#和-apple-music-打交道) · [SMTC](#smtc) · [时间轴](#时间轴) · [翻译](#翻译)
- [歌词条](#歌词条) · [音频](#音频) · [Discord 状态](#discord-状态) · [设置窗口](#设置窗口) · [测试](#测试)

## 命令

```powershell
dotnet build LyricGloss.sln -c Debug
dotnet test tests/LyricGloss.Tests/LyricGloss.Tests.csproj

# 单个测试类 / 单个用例（测试方法名是中文，照抄即可）
dotnet test tests/LyricGloss.Tests/LyricGloss.Tests.csproj --filter "FullyQualifiedName~TranslationInheritanceTests"
```

`tools/UiaProbe` 是独立的探测工具，Apple Music 更新后译文不显示时用它定位（`dotnet run --project tools/UiaProbe -- <子命令>`，可叠加；默认不打印歌词文本）：

| 子命令 | 用途 |
|---|---|
| `--panelpath` | 从歌词面板往上到窗口的路径（歌词页必须开着） |
| `--custody --custody-lyrics` | 沿固定路径进歌词面板往下看几层（类型 / id / 名字长度与哈希）。日志里「行数=0」时先跑这个 |
| `--custody --custody-transport` | 顶栏传输控制带的结构与「喜爱」那颗星的属性 |
| `--highlight` / `--highlight-ab` | 实时看高亮判定 / 同一张截图上比两种判据 |
| `--dump` / `--props` / `--attrs` / `--timing` | 树结构 / 属性矩阵 / TextPattern / 行上有没有时刻 |
| `--audio-sources` | 环回捕获在听谁 |
| `--spectrum-sim` / `--kick-sim` | 合成信号上量频谱与认底鼓的参数，不碰声卡 |
| `--apple-cache` / `--chorus-eval` | 只扫本机歌词缓存 / 再对上 `cache.db` 的只读副本做评估，只打印数字 |

会动窗口或改资料库的几个，跑之前看清楚：`--fakeclose`、`--custody-min` 会挪 Apple Music 的窗口（跑完放回）；`--custody-favtoggle` 会替你点一下「喜爱」再点回来。

## 排障先读日志

`%LOCALAPPDATA%\LyricGloss\lyricgloss.log`；启动时上一次会话的那份挪到 `lyricgloss.prev.log`，崩溃之后重开要看的是它。

**`Log` 从不写入任何歌词、译文、歌名**，只记行数、指纹前 8 位、下标、耗时、像素统计。加日志时保持这条。

- `[采集] 慢拍 Nms（宿主）：仲裁 A 订阅投递 B 合格性 C UIA D 像素 E` —— 分段计时，一眼看出是谁在阻塞
- `[仲裁] 无宿主：<每个窗口的状态>｜面板搜索 Nms` —— 移交为什么快不起来
- `Log.Write` / `Log.WriteDeduped` 会去重并附「共重复 N 次」：两行之间的时间空档可能是去重，不是停顿

不要靠读代码猜根因，先看这些数。

## 架构

- `src/LyricGloss.Core/` —— 采集、仲裁、高亮判定、翻译管线、缓存、DSP。无 WPF 依赖，测试主要打这一层。
- `src/LyricGloss/` —— WPF 应用：叠加窗口、歌词条、设置界面、托盘、全局热键。
- `LyricsOverlayController` 是接线板，把所有东西串在一起。改行为八成要动它，它也是最容易把约束改坏的地方。

```
UiaCaptureScheduler（专用 MTA 线程）
  → HostArbiter.Tick()          决定译文显示在哪个窗口
  → LyricHost.Capture()         UIA 原子快照 + HighlightDetector 像素判高亮
  → CaptureResult               → marshal 回 UI 线程
  → LyricsOverlayController     译文查表 + 逐行校验
  → OverlayWindow.Render() 或 LyricBarWindow.Render(LyricFrame)
```

歌词条在没有实时来源时走第二条链路：`SmtcWatcher.EstimatePosition()`（本地外推，零跨进程调用）→ `OfflineLyricSource`（按曲目挑档案）→ `TimelineIndex.Locate()`（时间 → 行号）→ `LyricFrame(Source = Archive)`，界面带「≈」。

采集三档节奏：空闲 1s / 常态 200ms / 急速 50ms。急速档由面板内点击、SMTC 位置跳变、换歌唤醒。

**先入为主仲裁。** 主窗口与迷你播放器只在其中一处显示。`HostArbiter` 里所有改写 `ActiveHost` 的路径都必须走 `SetActiveHost` 这个唯一出口。

**译文按指纹绑定，跨宿主迁移按原文逐字相同**（`TranslationInheritance`）。这是唯一允许把译文用到别的指纹上的地方，不要开第二个口子。

`cache.db`（SQLite）的表：译文（键 `(fingerprint, engine, language, model)`，`MissingIndices` 区分「不用译」与「没译出来」）、`timelines`（学到的时间轴，`pending_json` 是纠错候补）、`archives`（离线原文，键 `(track_key, fingerprint)`，只收本机实际观测到的）、`song_structure`（段落标签与时刻，不含歌词）、`audio_features`（和声轮廓，不含声音）。`Clear()` 删全部；`ClearArchives()` 不删 `timelines`。改表结构前先备份库。

## 和 Apple Music 打交道

### 每一次跨进程调用都要先问「这会不会占用它的 UI 线程」

- **绝不能在 Apple Music 主窗口上做整棵树的 UIA 遍历。** 歌词面板不在时，`FindFirst(Descendants)` 会走完整个曲库，实测把它的界面线程拖进死循环，满核空转、再也不恢复，只能结束重开。运行时一律走 `PanelLocator.Find`：沿固定路径一层一层只看直接子节点；只差最后一层时才做有界搜索，而且不往列表类控件里走。路径失效时用 `UiaProbe --panelpath` 重新量，**不要加回整窗搜索**。
- `panel-paths.json` 只存这台机器学到的路径，内置的从不写进去。学到的那条记着当时的内置路径指纹：内置更新过就先走新内置。每次找只走一条，断了下次换另一条；换着看时不在父节点下补找。走通过的那条只是没有面板时不换（多半是歌词页关着），但 Apple Music 换了进程之后要重新算：它可能刚更新过。
- 子树级的 UIA 属性事件订阅，加一次、撤一次各要稳定的 6 秒。已经整个删掉，别加回来。
- `PrintWindow(PW_RENDERFULLCONTENT)` 是让对方在它自己的 UI 线程上渲染一遍。拖动窗口时走 `LyricSnapshot.Translate` 的纯算术平移，不重采；窗口缩放过就不能平移（矩形是推算的）。
- 对它的窗口的 Win32 调用都在我们的 UI 线程上，必须不等对方回话：挪窗口带 `SWP_ASYNCWINDOWPOS`，之前先问 `IsHungAppWindow`。
- WinEvent 钩子是全系统的，回调里先按进程筛（`WindowEventFilter`），只登记、不直接多跑一拍（`DiscoveryGate`），也绝不在回调里调 UIA。

### 行的结构（Apple Music 1.1792）

- 逐行歌词：面板下每行是一个没有 id 的 `Button`，文本在它的孩子 `TextBlock id=LineContainer` 上；旧版是 `TextBlock id=Line`。原文底下那行罗马音是 `LinePronunciationTextBlock`，**不算行、不进指纹、不送去翻译**。
- 逐字歌词：按钮底下没有 `LineContainer`，名字就是原文；`TranslationContainer` 装的是 Apple 的翻译。`LyricLineAssembler` 分辨两种；悬停时冒出来的滚动条按钮也是 `Button`，要按 id / 类名挡掉。
- **UIA 树上没有任何时刻信息**，也没有可用的「当前行」标记（`CurrentLine` 只在窗口激活时设一次）。都实测过，别再试。

### 当前行靠读渲染像素判定

每行的墨色深度（最深 2% 的笔画离这一行亮度中位数多远，两个方向取大的）取最深者，要求达到中位数的 1.5 倍（`HighlightDetector`）。用标准差不行：它跟字数成正比，短句判不出来。鼠标指针底下那一行要排除，它被改了样式。

**歌词面板右下角浮着一个「歌词选项」按钮，和当前行一样黑**（实测 208 对 210），压着的那一行于是每一拍都够格当「当前行」—— 当前行固定停在第二行、按钮固定在右下角，错出来的总是「正在唱的 + 8」左右。它不在歌词面板里，是面板的同级，只读面板的话看不见。`LyricOverlays` 每拍读一次面板同级的按钮，量深浅时抠掉。按位置认、不按 id 认：Apple Music 更新时改过 id，认不出来不会报错。迷你播放器里有没有这个按钮没量过。查法：`UiaProbe --highlight-ab` 末尾会报读没读到、不抠的话错多少次。

剩下的错判（滚动浏览、动画途中）按行号的连续性挑（`HighlightContinuity`）：是上一行或下一行就照收，跳到远处要站稳 1.5 秒才认，有跳转信号时直接认。手上那一行、下一行还够格时先不跳，但同样最多 1.5 秒：没有这个上限时，参照一旦错了会一路错下去（实测 25 秒）。长间奏一开始会把下一句认早一拍（歌词正往上滚，位置是新的、画面是旧的），一秒内最深的又回到上一行就退回去，`TimelineLearner` 也把那个时刻抹掉；那一拍（约 0.24 秒）的闪动还在，要消掉得让每次换句都晚一拍。**这不是「只能前进」的棘轮** —— 那种棘轮会让单曲循环第二遍卡在最后一行。

### 本机歌词缓存（默认关）

`Core/Interop/AppleLyricsCache` + `Core/Lyrics/AppleTtml` + `Overlay/AppleStructureSource`，设置「读取 Apple Music 的段落标注」。

- **只打开名字以 `ttmlLyrics` 或 `syllable-lyrics` 开头的文件**，同目录的搜索记录、推荐等一概不碰，枚举、核名、读取三层各核一次。只读、共享打开、单文件 1 MB 上限、禁 DTD、最多套 64 层（`AppleTtml.MaxDepth`，建树之前就查：解析里有递归，栈溢出接不住，而坏文件会一直留在缓存里）。
- 采信闸：指纹逐字节相等 + 行数相等，全有或全无。提取时**不 trim**，trim 了指纹就对不上。
- 只落派生数据（段落标签与时刻）；罗马音与逐字时刻只在内存里。
- 格式没有公开文档，哪次更新可能就没了，那时静默退回纯文本。

### 藏到屏幕外

「藏起 Apple Music」是把窗口挪出虚拟桌面，不是最小化（最小化后歌词面板是空的）。唯一致命的失败是留下一个找不回来的窗口，所以 `AppleMusicParker` 里每一条垫子都不能省：先落盘原位再动窗口、退出时还原、启动时若标志仍在就还原、被激活就还原、对方没在运行时记成待还原。最小化着的窗口一律读写它的常规位置。认窗口按标题，不用 `Process.MainWindowHandle`（迷你播放器模式下它返回迷你播放器）。

UIA 的 Toggle / Invoke 会顺带把前台让给对方，点完要还回来（`ForegroundReturn`，必须在 UI 线程上做）。

## SMTC

- `Artist` 字段里是「艺人 — 专辑」（空格 + U+2014 + 空格），`AlbumTitle` 是空的，`TrackInfo.FromSmtc` 负责拆。
- **SMTC 的 PlaybackInfoChanged 靠不住**，`MediaPropertiesChanged` 同样会不来，所以每秒主动读一次播放状态与曲目。从外面发的播放 / 暂停，Apple Music 当场执行，SMTC 却晚约 10 秒才报：我们自己发出且被接受的命令先翻状态（`PlaybackExpectation`），别处的切换不猜。
- 曲目、时长、位置是各自到达的：换歌那一瞬时长与位置还是上一首的。`SmtcTimelineState` 存疑期间位置当「不知道」、不判跳转；离线来源的失败结论要连时长与档案版本一起判重，不许永久记住（一份好档案曾因此被判成「另一个版本」）。
- **它不接受定位请求**：`TryChangePlaybackPositionAsync` 返回 true，位置纹丝不动。所以没法靠驱动播放位置来扫时间轴。
- 启动失败会一直重试（`StartupRetry`，1/2/5/10/30/60 秒）。`_session` 会被别的线程换掉，用之前先抄到局部变量。读曲目、读封面前先在 `MediaReadOrder` 领号，晚到的作废。

## 时间轴

- `TimelineLearner` 是只写旁路，没有、也不该有按时间反查行号的方法。反查在 `TimelineIndex`，`Build` 是 `internal`，渲染层构造不出来。
- **归档、问 lrclib 之前要等歌名与歌词站稳**（`TrackLyricPairing`）：两边换歌有先后，只换了一边时等 12 秒；连着切两首、中间隔着一首没有歌词的，同样按只换了一边算（比两边各换了几次、最后一次隔了多久）。相关去重表的键是（曲目, 指纹），不能只用指纹。以前存错的由 `MisfiledArchives` 在挑选时避开，不删。
- `Locate` 只滞后不抢跑：第一个锚点之前返回「不知道」，锚点之间有没观测的行就停在锚点上，**不插值**。
- 学错的锚点要两遍独立观测一致才替换（`TimelineOffsets.MergeObservation`），取较晚的那个。认错行的那几遍会连着记错一串，所以有 TTML 时离线合成先否决早 3 秒以上的，**再**留不倒挂的；这首自己的常量最多只信到比全局早 1.5 秒（错的占多数时中位数就是错的）。
- **lrclib 只借时间戳**：逐行 trim 后完全相等才采纳，差一个字整份作废；还要时长相差 ≤ 2 秒、不是退化的表，当前时长不知道时不问、不占次数；只填空洞，永远不推翻本机观测。它回 429 / 503 是「没问成」，不是「没有」，按 1、5、15 分钟退避，429 开全局冷却。
- 打开读取本机缓存后，没学到的行可以用 TTML 的逐行起点补（`TimelineSynthesis`）：只在内存里合成、不落库；学到的优先；偏移取较晚的常量再加 400 ms。留一法回放里比真实早的行 5.5%。它不许推翻歌词页开着时的实时停留。再调余量之前先跑 `UiaProbe --chorus-eval`。
- **时基不一致**：学到的时刻比 TTML begin 系统性早约 1.2–1.3 秒，原因没查清。所以不要把两边的时刻逐行混着写进 `timelines`，也不要拿 SMTC 位置直接去对逐字时刻。

## 翻译

**在线服务。** 加一家 = `OnlineServiceCatalog` 里加一条 + `TranslationEngine` 里加一个同名的值，不用写翻译器。

- `OnlineService.Key` 进缓存键、用量分组与 settings.json，**不许改**。`Ollama` 必须是 0 值：旧版本读到不认识的引擎名会落到 0，它是唯一不把歌词发出去的。
- 关思考、JSON 输出这类参数一律先带上，服务商回 400 / 422 再去掉重发（`OptionalParameter`）。报错里点了名的只去那一个，没点名就全去掉再试一次；**去掉之后发成了才记住** —— 400 也可能是没有这个模型、余额不足。
- DeepSeek 的新模型默认开着思考，要显式关；Claude 的新模型关不掉，用 `output_config.effort = low` 压低，而且这一版接口上不能送 temperature。
- 服务商的报错原话（`BackendRejectedException.ServerMessage`）只给设置页看：有的服务会把请求内容抄进报错，而日志里不许出现歌词。
- 模型是缓存键的一部分。不要替用户悄悄换掉已经存着的模型名，那等于把译过的歌全部重译一遍。
- 测试里 `SettingsWindow.FetchModels` 由 `TestSetup` 换成固定失败，不联网。
- **没验证过的**：各家的模型列表只有 OpenRouter 拿真实返回核过；除 DeepSeek 的旧模型之外，翻译请求都没有拿真 Key 跑过。设置里的「测试连接」会带着同样的参数真发一次。

- 整首一次送翻，按行号严格对齐；对不上的行留空，绝不错位。
- **「空」有三种，别混。** 模型给了行号、值是空串，是它说「这行不用译」：两次都这样才采信（看着就是拟声词的一次就够），而且同一段（80 行）里留空超过一半就一行都不信。没给行号是漏了，进 `MissingIndices`，下次补译。一行可用的都没有是失败，走 `onFailed`。实现 `ITranslator` 时不许把漏的行补成空串。
- 整首算不算日文歌，看带假名的行占有汉字或假名的行够不够两成（`LanguageDetect.Analyze`），「・」「ー」不算假名：只看「出现过」的话，中文歌里夹一个这样的字符就整首送出去，模型全部留空，最后报成翻译失败。
- `LanguageDetect.LooksLikeVocables` 比语气词表宽，只能在模型也留空时拿来印证，不能单独用它跳过翻译（「はは」可能是笑声，也可能是母亲）。
- 服务返回的字段一律用 `JsonFields` 取，不要直接 `GetInt64` / `GetString`：用量写成 null、字符串、小数都见过，半个 emoji 会让 `GetString` 抛，一抛整批译文就没了。
- **后端「接受了请求」不等于「在生成」**：走流式，45 秒没开始生成或中途停 30 秒就算失败，SSE 心跳不算进展。`catch (OperationCanceledException)` 只认自己 token 的取消（HttpClient 的超时也是它的子类）。
- 失败只有 `onFailed` 一个出口：不缓存、不记用量、**不清 `_translatingFingerprint`**（清了下一拍就整首重发）。
- 自定义提示词的短哈希拼进缓存键，改了提示词才会重译。
- **译文按 `TranslationStamp` 存取**：引擎、模型、提示词哈希、语言在 `BuildTranslator` 里一次定下来，别处不许再读这几项设置。

## 歌词条

排版在 `BarLayout`（纯函数）。

- 行高必须显式写进 `TextBlock.LineHeight`；XAML 里不要给那几个 TextBlock 加固定 `Margin`，行距全由 `layout.RowGap` 给。可用高度要扣掉 `Root` 那圈 6px 投影留白。
- 内边距、列间距、封面上限必须随宽度连续（`Ramp`，先乘后除）。三区分栏要等居中那列追上堆叠档在 1100 宽处给歌词的宽度才分，否则门槛两侧歌词宽度差一倍。
- 每一栏的第一行上面不留行距，与 `BarLayout` 的算法一致；多留一个，矮条上整栏会被布局裁一刀，副歌滚动时辉光还会每帧重算。
- 摆放一律用物理像素（`BarGeometry.Place` 算、`SetWindowPos` 摆），不要靠 `Left / Top`：建句柄前后 WPF 用来解释它的缩放可能不同，150% 的屏上曾因此一打开就在屏幕外。存的仍是逻辑坐标加当时的缩放，哪个缩放都对不上的回主屏右下角。
- `GeometryChanged` 只在用户改完时响一次（松手、缩放结束、摆回默认），途中不响；打断的路径都要走 `FlushGeometry`。
- 只能横向缩放，高度由设置钳制。缩放期间给 HWND 挂圆角区域，挂在 `WM_SIZING` 上（`WM_SIZE` 永远晚一步）。
- 拖动是自己跟着鼠标挪窗口（`OnDragStart` / `DragTo`），**不要换回 `DragMove`**：Windows 贴靠长在系统的移动循环里，拖到屏幕边角会把歌词条撑成四分之一屏，排版却只按最高 200 设计。窗口的 `MaxHeight` 是第二道，挡 Win+方向键与别的窗口管理工具。
- 锁定用逐点的 `HTTRANSPARENT`，不用 `WS_EX_TRANSPARENT`（那是整窗的，锁上就解不开了）。
- 出帧判重要跟窗口上画着的那一帧比，不是上次算出来的那一帧（`BarFrameGate`）。`LyricFrame` 上只加值类型字段；`RubyLine` 与 `LineWordTiming` 自己实现了值相等，是例外。
- 两句之间停在刚唱过的那一句，不设时限（`BarLineHold`），只滞后。
- `CompositionTarget.Rendering` 是静态事件，关窗必须退订。每帧的活都挂在同一条 30ms 定时器上，别再开第二条：分层窗口每次失效都是整面的代价。
- 藏好之后 `Sleep()`：不出帧，也不画流动封面。要帧的新东西从 `StartFrameTimer` 进。
- 从右到左的句子由 `TextDirection` 判方向，整块贴左、块内靠右，从右端句首开始滚。WPF 会把这种元素整个镜像：它自己的坐标从右边量，拍出来的像素从左边量，混用前先过 `LeftBased`。
- 亚克力档是另一套窗口壳（`WindowChrome` + `GlassFrameThickness=-1`），`PrintWindow` 抓不到它，观感只能看真机。
- 渐变的带状条纹是 8 bit 量化，靠 `DitherPattern` 抖动解决；噪点要逐设备像素对齐、种子固定。

### 副歌检测与发光

- `ChorusDetector` 是纯函数，只吃整首原文：规范化后**逐字相同**（`LyricText.Normalize`），不做相似度匹配。别拿它当先例去放宽 lrclib 那道闸，那里错了是整首错位，这里错了只是一圈光。合成集上精确率 / 召回率 93.5 / 77.3，第二遍大半换了词的副歌认不出来。改参数要连参考实现一起对拍（`ChorusDetectorDifferentialTests`）。
- 只标当前行，不看进度、不提前亮下一句，所以不违反硬约束。
- 光（`ChorusGlowLayer` + `TextGlowMath`）拍真的字、CPU 模糊成贴图，不用 Effect。换到一句副歌时生成一次，满宽约 6 ms（Release，2 倍 DPI）。
- 副歌的红 `#F0504F` 与推算标记「≈」的朱红 `#C8402C` 是两个语义，别拿任何一个当按钮状态色。

### 副歌灯管跟着逐字走

- 逐字时刻来自本机缓存里逐词计时的 TTML（要打开读取本机缓存）。一句的起点按 Apple Music 换句的那一刻算：`LineOnsetObserver` 在采集线程上记下换句落在哪个区间，`LineOnsetModel` 按 TTML 起点对齐取交集。**只取上沿，只会晚、不会抢跑**；跳转、暂停、没出声都从头来。
- 每帧约 0.6 ms（Release，80 字一句）。画刷只建一次、每帧改色标；每帧新建画刷会触发重排，画面还慢一拍。

### 歌词条上的罗马音

- 先用 Apple 自己的罗马音，逐词对齐到词典切出的词（`AppleRomajiAligner`）；对不准就整句放，不显示词典猜的读音。1062 句实测里逐词对上 98.6%。
- 没有时用 Windows 自带的 `JapanesePhoneticAnalyzer`：只能在 STA 线程上激活。它是字典读法，与人工标注比，含汉字的行一致约 88%。
- 只标含假名的歌。

## 音频

`LoopbackHub` 一路捕获分给频谱、认底鼓、和声轮廓。**样本不落盘、不出进程、不进日志**；没在放歌就不捕获。

- 按进程捕获（build 20348 以上）只听 Apple Music。出声的是包里的 `AMPLibraryAgent.exe`，不是 `AppleMusic.exe`；按「包目录里此刻在出声的进程」认。它只留四五十毫秒的样本，回调别做重。读不到时退回系统混音，但不从按进程捕获中途退回去。
- 三个消费方各包各的（`LoopbackRoute`）：一直出错的那一路停掉，摘下再接上才重试。停没停记在 hub 里，不能靠置空引用（控制器每拍会重新赋值）。捕获线程连着 5 次一开就出错，这次运行不再开。
- 频谱：根数多了要跟着加长 FFT，加长了就必须重叠，否则帧率掉。想调参数先跑 `UiaProbe --spectrum-sim`，不能猜。
- 认底鼓（`KickDetector` + `BeatGrid`）：只看 35–130 Hz，拍子锁住后拍点上门槛放低。合成信号上的数在类注释里，真实音乐上准不准只能听。
- 和声轮廓（默认关）：每 0.1 秒 12 个音级加整体音量，用来认换了词的副歌。`ChorusFusion.ApplyToDisplay = false`，只记录不生效；要翻成 true 先过 `UiaProbe --chorus-eval` 里的闸。

## Discord 状态

`Core/Discord/*`，默认关，要使用者填自己的应用 ID。连本机命名管道 `\\.\pipe\discord-ipc-N`，没有正式文档。

- 1 个字符的字段要补一个 U+0000，空串一律不写，否则整份状态作废。
- 节流：20 秒最多 5 次，歌词至少隔 5 秒，而且留一次给换歌 / 暂停。
- READY 帧里有用户资料，只取 `evt` 与错误码；被拒时日志只记 code。
- 暂停满一分钟撤掉状态，接着放再挂回去（`DiscordPauseTimer`）。只认在不在放：暂停着切歌、重开 Apple Music 都不重新计时。
- 封面走 `itunes.apple.com` 的公开搜索，只在连着 Discord 时查；对不上就不给，不按子串认艺人。

## 设置窗口

- 外观全在 `Settings/Theme.xaml`，由 `SettingsWindow` 与 `Stepper` 各自合并，不放进 App.xaml（测试里没有 Application 实例）。
- code-behind 按名字取的键，改名要同步改：`Ink / Vermilion / Tertiary / Muted / Green / Amber`、样式 `Keycap`、`DetailsLink`；`Stepper` 里 `Paper / HoverFill / Line / LineStrong / Vermilion`。
- 一行设置是 `SettingRow`，一张卡是 `Border Style=Card` 里套 `RowStack`；分隔线由 `RowStack` 按可见性画。
- 禁用时 `SettingRow` 自己压暗一次，外层只设 `IsEnabled`、别再设 `Opacity`。
- 说明里写清楚会读什么、会发什么出去的那几句，是开关的一部分，别删。
- 在线服务的地址不在每次改动时写回，走 `CommitAddress`：打到一半的地址不能带着 Key 发出去。换了主机而 Key 没换时先等用户确认（刷新、测试、整个换掉 Key、关窗）。只在旧 Key 上删几个字或接着粘贴不算换；清空过地址的，那个 Key 照样算有主人。等确认期间配置里的地址与 Key 都不动，生效时两样一起写。
- `ApplyToSettings` 写的是整页。托盘、快捷键、歌词条也会改的设置项不许直接在里面写，要加进 `CreateSharedSettings`，否则外面刚改的会被开窗时的旧值盖回去。窗口外改了这几项之后调 `SyncFromSettings()`。

## 存盘与出错

- **settings.json 只有读懂了、或者已经留了底，才许被盖掉**（`AppSettings.Store.cs` / `SettingsFile`）。写走 `AtomicFile`：同目录临时文件 → 落盘 → 改名覆盖，不用 `File.Replace`（有一种失败会两份都没）。暂时读不出来时用默认值跑、不许写回去，每 5 秒再看，期间改过的字段并进盘上那份；藏 Apple Music 的三项与歌词条几何一律听盘上的，「自定义」服务的地址与 Key 成对并。隔够几秒还看不到文件才当它没了；之后盘上那份只要不是我们自己写的，就先读再存。没存进去的改动退出前再存一次。整份坏了改名 `settings.json.bad-日期时间`（最多 5 份），单个字段坏了只丢那一个。`Save()` 返回 false 时不许挪 Apple Music 的窗口。
- **缓存库出错按没有缓存继续。** 控制器里读写 `cache.db` 一律走 `CacheGuard`（`_store`），不要直接调 `_cache`：大多在界面线程上。只有 SQLite 错误码 11 / 26 算损坏，那时 `DatabaseQuarantine` 把旧库改名成 `cache.db.corrupt-时间戳`（不删）再建新的；占用、只读、磁盘满一律不许改名，这次运行改用内存库。运行途中读到坏页会留下 `cache.db.suspect`，下次启动检查。
- **清除 = DELETE + VACUUM + `wal_checkpoint(TRUNCATE)`，而且每条连接都开 `secure_delete`。** 少一样都能在文件里搜到原文。`user_version`：0 老版本没记过，1 删了还没重写，2 干净；别拿它当表结构版本号。没有空闲页不等于干净，启动时不替它记成 2；表里已经空了、用户又点清除时走 `EraseLeftovers`。设置页清空档案时两份都要清：控制器手上的可能是内存里那份。
- **没人接的异常走 `ErrorNet`，怎么办由 `UnhandledErrorPolicy` 定。** 四个入口：Dispatcher、WinForms 的 `ThreadException`（托盘菜单的异常不走 Dispatcher，不挂的话弹的是框架自带的对话框）、AppDomain、没人等的 Task。单次放过去，反复抛或救不回来的收尾退出。**一直走着的 `DispatcherTimer` 的 Tick 必须包 `ErrorNet.Steady`**：WPF 在 Tick 返回之后才排下一拍，漏出一次异常那条定时器就再也不响，上面几个入口都救不了它（先 `Stop` 再干活的一次性定时器不用包）。关窗时又抛的话 `OnExit` 会整个被跳过，藏着的 Apple Music 由 `ProcessExit` 那一处挪回来。后台线程上照样要自己兜：`catch (Exception ex) when (!UnhandledErrorPolicy.IsFatal(ex))`。
- 日志里的异常用 `ExceptionDigest.Describe`，不写 `Message`（里面可能是歌词、地址、用户名）。

## 测试

- 方法名用中文，注释说明这条边界为什么重要。
- 测试绝不碰使用者的真实数据：`TestSetup` 把日志、`cache.db`、`settings.json`、开机自启都指到别处。绝不连真的 Discord、lrclib、Apple。
- 测试里不许弹出看得见的窗口：不要让 WinForms 的消息循环真的抛（接不住会在桌面上弹框），要 `Show` 的窗口放到屏幕外很远处。
- WPF 控件一律经 `StaThread.Run` / `StaThread.Call` 建，不要自己开 STA 线程（XAML 解析有进程级共享状态）。
- 不许调 `SqliteConnection.ClearAllPools()`，用 `SqlitePools.ReleaseCache(路径)`。
- XAML 是运行时解析的，打错一个资源键编译照过：加新窗口时照 `SettingsWindowTests` 写一条把它展开的。没 Show 过的窗口要对 `window.Content` 做 Measure / Arrange。
- 要看排版：设 `LYRICGLOSS_SHOT=1` 跑 `*Shot` 测试，离屏渲染成 PNG 写到 `%TEMP%`。
- 「算出来放得下」这类测试不要复用实现的算式，否则公式错了测试照样绿。
- `Math.Clamp` 对 NaN 原样返回，先判 `double.IsFinite`。
- 同时开着 WPF 与 WinForms，`Color`、`Brush`、`Size`、`Path` 等名字二义，写显式别名。
- 不要并行跑多个 `dotnet build`，会污染共享的 obj/。
