using LyricGloss.Core.Diagnostics;
using LyricGloss.Core.Discord;
using LyricGloss.Core.Interop;

namespace LyricGloss.Overlay;

/// <summary>
/// Discord 状态（「正在听」）这一路的接线：从 SMTC 拿曲目、进度、在不在放，从显示链路拿「此刻显示的那一句原文」，
/// 拼好交给 <see cref="DiscordPresenceClient"/>（它自己的后台循环去连、去发、去节流）。
///
/// 挂在看门狗上（500ms，两种显示形态都跑、不依赖采集链路）。这里只在 UI 线程上算一份记录、交出去，不做任何 IO；
/// 封面查询（Apple 公开搜索）在线程池上，结果回 UI 线程再用。
/// </summary>
public sealed partial class LyricsOverlayController
{
    /// <summary>封面这一次没问成（网络、限流），多久后再问。</summary>
    private const long DiscordCatalogRetryMs = 60_000;

    private readonly DiscordPresenceClient _discord = new();
    private readonly AppleCatalogLookup _catalog = new();
    private readonly string _catalogCountry = AppleCatalogLookup.LocalCountry();
    private readonly DiscordLineMemory _discordLine = new();
    private readonly DiscordPauseTimer _discordPause = new();

    private TrackInfo _discordTrack = TrackInfo.Unknown;
    private long _discordTrackSeenAt;
    private AppleCatalogMatch? _discordCatalog;
    private AppleCatalogStatus? _discordCatalogStatus;
    private bool _discordCatalogPending;
    private long _discordCatalogRetryAt;
    private int _discordCatalogGeneration;

    /// <summary>此刻和 Discord 的连接状况（设置页那一行说明用）。规则见 <see cref="DiscordPresenceTiming.Reported"/>。</summary>
    public DiscordLinkState DiscordState =>
        DiscordPresenceTiming.Reported(
            _discord.State, _settings.DiscordPresence, _settings.DiscordActive, !_smtc.CurrentTrack.IsEmpty, _discordPause.Hidden);

    /// <summary>设置改了（开关、应用 ID）：立刻生效，不等下一拍。</summary>
    private void ApplyDiscordSettings()
    {
        if (!_settings.DiscordActive)
        {
            _discord.Offer(null);
            _discord.Configure(null);

            // 再打开时按那一刻的曲目从头来（重新等封面、重新查；暂停也重新计时，好看得出开没开成）。
            _discordTrack = TrackInfo.Unknown;
            _discordPause.Reset();
            return;
        }

        _discord.Configure(_settings.DiscordClientId);
    }

    /// <summary>
    /// 显示链路报「此刻显示的那一句原文」：歌词条模式是画上去的那一帧（含推算的「≈」那句、句间停住的那句），
    /// 叠加层模式是判出来的高亮行（含 1.2 秒宽限）。规矩见 <see cref="DiscordLineMemory"/>。
    /// </summary>
    private void NoteDiscordLine(TrackInfo track, string? original) =>
        _discordLine.Note(track, original, Environment.TickCount64);

    /// <summary>
    /// 换歌、跳转（SMTC 报的）：手上那一句作废，接下来一小会儿报上来的也不信。
    /// 跳转也要清（往回拖、按「上一首」从头重放、单曲循环回到开头时曲目没变；代码审查查出来的）。
    /// 歌词面板上的点击不在这里清：点到别的句子时那是一次 1 秒以上的跳变、SMTC 会报；点正在唱的那句，句子本来就没变。
    /// </summary>
    private void ForgetDiscordLine() => _discordLine.Forget(Environment.TickCount64);

    /// <summary>看门狗每 500ms 一次。</summary>
    private void TickDiscord()
    {
        if (!_settings.DiscordActive) return;

        var now = Environment.TickCount64;
        var playing = _smtc.IsPlaying;
        var wasHidden = _discordPause.Hidden;
        var hidden = _discordPause.Update(playing, now);
        if (hidden != wasHidden) Log.Write(hidden ? "[Discord] 暂停满一分钟，撤掉状态" : "[Discord] 又在放了，状态挂回去");

        var track = _smtc.CurrentTrack;
        if (track.IsEmpty)
        {
            _discordTrack = TrackInfo.Unknown;
            _discord.Offer(null);
            return;
        }

        // 封面查询也一起停：不显示的歌没必要发给 Apple。
        if (hidden)
        {
            _discord.Offer(null);
            return;
        }

        if (!track.SameTrackAs(_discordTrack))
        {
            _discordTrack = track;
            _discordTrackSeenAt = now;
            _discordCatalog = null;
            _discordCatalogStatus = null;
            _discordCatalogPending = false;
            _discordCatalogRetryAt = 0;
            _discordCatalogGeneration++;
        }

        var duration = _smtc.Duration;
        var sinceTrack = now - _discordTrackSeenAt;

        // 封面只在连上 Discord 之后才去 Apple 查，并且等时长定下来再查（见 DiscordPresenceTiming）。
        var wantsCover = DiscordPresenceTiming.WantsCover(_settings.DiscordShowCover, _discord.State);
        if (DiscordPresenceTiming.ShouldLookUpCover(
                wantsCover, _discordCatalogPending, now, _discordCatalogRetryAt, _discordCatalogStatus, duration, sinceTrack))
        {
            StartCatalogLookup(track, duration);
        }

        if (DiscordPresenceTiming.IsSettling(sinceTrack, wantsCover, _discordCatalogPending, _discordCatalogStatus, playing, duration))
        {
            return;
        }

        // 「显示译文」关着时两种形态都不出帧：关之前记下的那一句也不要了（不然暂停着关掉，那句会一直挂着）。
        if (!_settings.Enabled) _discordLine.Clear();
        var lyric = _settings.DiscordShowLyric ? _discordLine.Current(track, playing, now) : null;

        var activity = DiscordPresenceComposer.Compose(
            track,
            playing,
            _smtc.EstimatePosition(DateTimeOffset.UtcNow),
            duration,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            lyric,
            // 查到的封面只看开关、不看此刻连没连着：查询本来只在连着时发起，重连的那几秒里不该把封面摘下来又挂回去（多发一次）。
            _settings.DiscordShowCover ? _discordCatalog : null);

        _discord.Offer(activity);
    }

    private void StartCatalogLookup(TrackInfo track, TimeSpan duration)
    {
        _discordCatalogPending = true;
        var generation = _discordCatalogGeneration;
        var lookup = _catalog;
        var country = _catalogCountry;

        _ = Task.Run(async () =>
        {
            AppleCatalogResult result;
            try
            {
                result = await lookup.FindAsync(track, duration, country, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.WriteDeduped("[Discord]", $"封面查询出错：{ex.GetType().Name}");
                result = new AppleCatalogResult(AppleCatalogStatus.Unavailable, null);
            }

            _ = _dispatcher.BeginInvoke(() =>
            {
                if (_disposed || generation != _discordCatalogGeneration) return;
                _discordCatalogPending = false;
                _discordCatalogStatus = result.Status;
                _discordCatalog = result.Match;
                if (result.Status == AppleCatalogStatus.Unavailable)
                {
                    _discordCatalogRetryAt = Environment.TickCount64 + DiscordCatalogRetryMs;
                }
            });
        });
    }

    private void DisposeDiscord()
    {
        // 关管道就够了：Discord 看见连接没了会自己把我们的状态撤掉。
        _discord.Dispose();
        _catalog.Dispose();
    }
}
