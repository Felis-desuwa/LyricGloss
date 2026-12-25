<div align="center">

# LyricGloss

**给歌词加一行中文注释 —— for Apple Music on Windows**

译文贴在*当前正在唱的那一行*正下方，跟着窗口走，跟着歌词滚。<br>
也可以换成一个**常驻置顶的歌词条**，把 Apple Music 收起来照样有词。<br>
常驻托盘，不改动 Apple Music 本身。

<img src="https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square&logo=dotnet&logoColor=white" alt=".NET 10">
<img src="https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?style=flat-square" alt="Windows 10 / 11">
<img src="https://img.shields.io/badge/翻译-Ollama%20%C2%B7%20在线服务-2C9E5B?style=flat-square" alt="Ollama / 在线服务">
<img src="https://img.shields.io/badge/license-GPL--3.0-blue?style=flat-square" alt="GPL-3.0">

<br>

<img src="docs/settings-look.png" width="760" alt="叠加层设置页，上方预览就是译文实际的呈现方式">

</div>

---

> [!IMPORTANT]
> **非官方项目，与 Apple Inc. 没有任何关系，未经其授权、赞助或认可。**
> 使用前请先读[「使用前请知道」](#使用前请知道)：它可能不符合 Apple 的服务条款，要不要用由你自己决定。

翻译走**本机 Ollama** 或**在线服务**（DeepSeek、Claude、OpenAI、Gemini、OpenRouter，以及任何兼容 OpenAI 接口的地址），整首歌一次送翻以保证上下文连贯，结果按歌词指纹永久缓存。第二次听同一首歌秒出译文，不再消耗 token。

| | |
|---|---|
| **跟随当前行** | 高亮行靠读渲染像素判定；点歌词跳转、拖进度条、切歌都跟得上 |
| **零容错对齐** | 译文与原文严格按行一一对应，对不上一律不显示 —— 宁可无译文，绝不错位 |
| **两种形态** | 贴在歌词行下方，或换成常驻置顶的歌词条：封面 + 曲目 + 原文 + 译文，可拖、可横向缩放、可锁 |
| **收起来也有词** | 歌词页关着时，歌词条按听过时学到的时间轴接着走，界面上用「≈」标明这是推算 |
| **可调** | 字体、字号、描边、配色、圆角、间距全可调，实时预览；歌词条有封面渐变 / 系统亚克力 / 纯色三种背景 |
| **就地控制** | 鼠标移上歌词条浮出上一曲 / 暂停 / 下一曲、喜爱、锁定、设置 |
| **频谱与动效** | 五种频谱样式；封面跟着底鼓往下一踩、鼓点迸出火星。都可关 |
| **副歌红光** | 唱到副歌时当前这一句变成红色霓虹灯管，跟着底鼓涌亮。副歌是从整首原文里「重复最多的那一段」认出来的 |
| **罗马音** | 日文歌每个词头上标一段罗马音，用歌词页上的那一行或 Windows 自带的日文分词，不联网 |
| **模型自己挑** | 填好 Key 就向服务商要此刻的模型列表，新的排在前面，点开后打字可以筛选。译文按模型分开存，换模型后以前译过的歌再放到时会重译 |
| **可改提示词** | 直接编辑送给模型的系统提示词，带还原默认 |
| **可导出** | 译文 LRC（时间轴边听边学）。**只有译文，不含原文歌词** |
| **Discord 状态** | 在你的 Discord 资料上显示「正在听」，暂停满一分钟自动撤掉。默认关，要填你自己的 Discord 应用 ID |

默认关着、要自己打开的两项（设置 → 歌词条 → 效果，各自写明了读什么、存什么）：

- **读取 Apple Music 的段落标注**：只读本机歌词缓存，副歌标得更准，逐字歌词上灯管会跟着唱到的字走，还能补离线时间轴的空缺。
- **边听边记住歌曲结构**：从正在放的声音里记下和声轮廓，用来认换了词的副歌。还在评估期，目前只记录，不改变显示。

## 使用前请知道

这个程序做的是让已经呈现给你的歌词换个样子显示：用 Windows 的无障碍接口（UI Automation，读屏软件用的同一套公开 API）读歌词页、截自己屏幕上的画面判断唱到哪一行、另开一个叠加窗口显示译文，在你点了按钮时替你按 Apple Music 自己的对应按钮（「后台托管」默认关，开了之后它还会自己点开歌词页）。**不注入代码、不改内存、不解密、不绕过任何 DRM，也不下载音乐。**

但有几件事要由你自己判断：

- **可能不符合 Apple 的服务条款。** [Apple 媒体服务条款](https://www.apple.com/legal/internet-services/itunes/us/terms.html)限制用其它软件访问服务，也不允许对内容做抓取、复制、测量或分析。读歌词页、读本机缓存、分析正在放的声音，字面上都可能落在里面。条款允许 Apple 在它认为你违约时不经通知停用账号。
- **歌词有版权。** 原文属于权利人；译文是演绎作品，不因为出自机器翻译就归你。导出的译文请只留给自己用，不要上传到歌词站或再分发。
- **用在线服务时，整首原文会发到你选的那一家。** 用本机 Ollama 则不出机器。

按 GPL-3.0 提供，不附带任何担保。以上不是法律意见。

## 下载与运行

到 [Releases](https://github.com/Felis-desuwa/LyricGloss/releases/latest) 下载 `LyricGloss.exe`，放到你想放的文件夹，双击运行。不用安装，也不用另外装 .NET；它常驻系统托盘。

1. 右键托盘图标打开设置，在「翻译」页选本机 Ollama，或者选一家在线服务并填上自己的 Key。
2. 在 Apple Music 里打开歌词页。

程序没有代码签名，第一次运行时 Windows 可能会提示「已保护你的电脑」。不放心就[自己编译](#构建)。

需要：

- 64 位的 Windows 10 1809 或更高（开发与实测在 Windows 11）
- Apple Music for Windows，并且有可以显示歌词的账号
- 翻译后端二选一：本机 [Ollama](https://ollama.com/)，或一家在线服务的 API Key

## 构建

需要 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)。

```powershell
dotnet build LyricGloss.sln -c Release
dotnet test tests/LyricGloss.Tests/LyricGloss.Tests.csproj

dotnet publish src/LyricGloss/LyricGloss.csproj -c Release -r win-x64 `
  --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true -o publish
```

最后一条打出来的就是 Releases 里那种自带 .NET 的单个 exe，旁边会有三份许可文件；要分发给别人的话请一起带上。

改代码前请读 [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md)。`tools/UiaProbe` 是独立的探测工具，Apple Music 更新后译文不显示时用它定位。

## 它是怎么工作的

**歌词文本**来自 UI Automation，一次 `FindAll` + `CacheRequest` 原子取回全部行的文本与矩形。

**当前唱到哪一行靠读渲染像素判定。** UIA 树上没有可用的「当前行」标记，但屏幕上的差异是明确的：用 `PrintWindow` 抓渲染结果，按每行最深的笔画离背景多远取最突出的一行，要求达到中位数的 1.5 倍才采信。

**跟随窗口移动不重新采集。** `PrintWindow` 要占用 Apple Music 自己的 UI 线程，所以拖动时只把上一份快照的矩形整体平移。

**叠加层不置顶**，而是插到宿主窗口上方一层：别的程序盖住 Apple Music 时译文跟着一起被盖住。点击穿透，点歌词跳转不受影响。

**主窗口与迷你播放器是同一首歌的两份排版**，行数常常对不上。切换时按**原文逐字相同**把已有译文迁过去，多出来的行走补译。

**歌词条是第二条数据链路。** 优先用实时歌词页；看不见时才从本机档案里按播放时间推算，并用时长鉴别版本。推算靠本地外推，不做跨进程调用。

**系统提示词可以改**，但里面「铁律」那三条是逐行对齐的协议基础，不是文风建议：删掉它们模型就会开始合并、拆分、漏行，而这类错误只能检测出来（那几行留空），无法修复。

## 三条硬约束

设计上刻意坚持的三件事，改代码时不要绕过：

**单点显示，先入为主。** 主窗口和迷你播放器只在其中一处显示译文。现任仍合格就不让位；只有它失格（歌词页关闭 / 最小化 / 窗口销毁）才立刻移交。

**零容错行对齐。** 显示的译文必须来自同一次原子快照里被判为当前行的那一行。译文表绑定其来源快照的文档指纹，指纹不匹配一律不显示。**宁可无译文，也绝不错位。**

**禁止预测性切换。** 不根据播放进度推算现在该显示第几行，只在实际观测到高亮行移动之后才更新。

> 歌词条有一处有边界的例外：歌词页一关就再没有歌词行可读，而歌词条的意义就是那时候还能看词。四条同时成立才走推算：限于歌词条、实时链路给不出行、可以整个关掉、界面上带「≈」。而且它只滞后、不抢跑，锚点之间不插值。
>
> 副歌红光不是预测：「这一句是不是副歌」是一个结构标签，只贴在已经选定的当前行上，不决定显示哪一行，也不提前给下一句亮灯。

## 隐私

LyricGloss 自己没有遥测，没有账号，没有服务器。有一点来自它用的 .NET：单文件程序崩溃时，.NET 运行时会在 Windows 错误报告里多附一些信息，发不发给微软由你的 Windows 诊断设置决定。

下面是它会读什么、存什么、发什么。

**存在本机**（`%LOCALAPPDATA%\LyricGloss`）

- `cache.db`：译文；开着离线歌词时还有听过的歌词原文与学到的时间轴。设置 → 诊断与数据里可以清空，清空时会重写整个文件，不留残余。这个文件要是坏了，会改名留在原处（`cache.db.corrupt-日期时间`）再换新的，清空时一起删。
- `settings.json`：各家的 API Key 用 DPAPI 加密后存放。读不懂时改名留底（`settings.json.bad-日期时间`），里面的 Key 同样是密文。
- 诊断日志**从不写入歌词、译文、歌名**，只记行数、指纹、耗时、像素统计。

**会发出去的**

- 用在线服务翻译：整首原文、曲名与艺人发给你选的那一家（自定义服务则是你填的那个地址）。每家第一次选到时会提示。打开设置的「翻译」页会拿你的 Key 向这一家要模型列表，这个请求里没有歌词。
- 从 lrclib.net 补时间戳（默认开）与提前翻译（默认关）：发送曲名、艺人、专辑与时长。
- Discord 状态（默认关）：歌名、艺人、进度与当前这句原文会出现在你的 Discord 资料上。开着封面那一项时，会把曲名和艺人发给 Apple 的公开搜索接口（itunes.apple.com）。

**会读的**

- **正在放的声音**：频谱、动效、副歌红光开着时，通过 WASAPI 环回读取 Apple Music 的声音来算柱高、认底鼓。Windows 11 上只听 Apple Music 自己；较老的系统退回整个系统的混音。声音从不保存，暂停时不读。
- **边听边记住歌曲结构**（默认关）：同一路声音，每 0.1 秒记 12 个音级的强弱与整体音量存进 `cache.db`，还原不出人声或歌词。
- **读取 Apple Music 的段落标注**（默认关）：只读打开名字以 `ttmlLyrics` 或 `syllable-lyrics` 开头的歌词缓存文件，同目录的搜索记录、推荐等一概不碰。只存段落标签与起止时刻，不存歌词；罗马音与逐字时刻只在内存里。
- 全局鼠标钩子只判断点没点在歌词面板上，不记录任何输入，可在设置里关闭。

全局快捷键默认一个都不绑定。

## 已知限制

- 时间轴是边听边学的：完整听过一遍，导出的 LRC 时间戳才全。歌词条的离线歌词也只覆盖开着歌词页放过的歌。
- 整首都是中文的歌不会有译文，也就没有东西可导。
- 纯文本检测认不出第二遍大半换了词的副歌。
- 不带时间轴的纯文本歌词不支持。
- 「后台托管」（实验，默认关）会在 Apple Music 最小化时把它藏到屏幕外并替你开着歌词页；点任务栏图标、关掉这一项或退出本程序都会把窗口拿回来。
- 系统亚克力背景需要 Windows 11 22H2 以上，挂不上会自动降级成纯色。
- Apple Music 更新可能让它整个失灵，这不是稳定接口。

## 界面

<table>
<tr>
<td width="50%"><img src="docs/settings-engine.png" alt="翻译设置"></td>
<td width="50%"><img src="docs/settings-hotkeys.png" alt="快捷键"></td>
</tr>
<tr>
<td align="center"><sub><b>翻译</b>：引擎、模型、译文语言，以及可编辑的系统提示词</sub></td>
<td align="center"><sub><b>快捷键</b>：点一下直接按，默认一个都不绑定</sub></td>
</tr>
</table>

## 目录

```
src/LyricGloss.Core/    采集、仲裁、高亮判定、翻译管线、缓存、音频分析（无 UI 依赖）
src/LyricGloss/         WPF 应用：叠加窗口、歌词条、设置界面、托盘
tools/UiaProbe/         UIA 结构探测与评估工具
tests/                  xunit
docs/                   开发说明
```

## 许可与商标

代码按 [GPL-3.0](LICENSE) 发布，另附一条[附加许可](LICENSE-EXCEPTION.txt)：允许把它和 .NET、Windows SDK 里那几个不开源的微软组件打包在一起分发。Releases 里的 exe 就是这样打包的，这几个组件仍按微软自己的许可走，清单见[第三方声明](THIRD-PARTY-NOTICES.txt)。

许可只覆盖本仓库的代码，不涉及任何歌词、音乐或封面。

Apple Music is a trademark of Apple Inc., registered in the U.S. and other countries and regions. LyricGloss 是独立项目，未经 Apple Inc. 授权、赞助或以其它方式认可。文中提到的其它产品名属于各自的权利人。

权利人如果认为仓库里有不该出现的内容，请开一个 issue，会尽快处理。
