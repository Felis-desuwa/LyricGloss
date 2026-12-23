using LyricGloss.Core.Interop;

namespace LyricGloss.Bar;

/// <summary>
/// 「喜爱」星此刻长什么样：透明度、实心还是描边、能不能点。纯函数，可测。
///
/// 跟在曲名后面、白色、点亮时散一圈细光。平时都藏着，悬停或切歌时才露一下
/// （原来已喜爱是一直显示实心星，真机上用了一阵嫌它一直挂着）：
/// <list type="bullet">
///   <item>已喜爱：控制条浮出来的时候（悬停，或者用户关了「悬停才显示按钮」）、以及切歌后 1 秒（<see cref="FavoritePeekDuration"/>），
///         出现实心星；其余时候藏着。</item>
///   <item>没喜爱：同样的时机出现一颗**淡的**空心星（<see cref="NotFavoriteOpacity"/>），切歌后露 3 秒（<see cref="PeekDuration"/>）。</item>
///   <item>读不到：一律不出现（原来是悬停时一颗压暗到 0.38、点不动的灰星）。
///         不知道这一下是喜爱还是取消，本来就不能让人按。切歌后头一秒多半是这一档（还没读到），
///         读到之后窗口按新状态重新计时、再露那一下。</item>
///   <item>没在放歌（曲名那里是「未在播放」）：不出现。</item>
/// </list>
/// 「切歌后露一下」叫 peek，多久由读到的状态定（<see cref="PeekFor"/>，窗口那边在读到状态时按它重新计时）。
/// 锁定（整条点击穿透）时悬停不算，peek 照样露 —— 只是让人看一眼这首喜没喜爱，点是点不到的。
/// </summary>
internal readonly record struct FavoriteLook(double Opacity, bool Filled, bool Clickable)
{
    /// <summary>
    /// 没喜爱时那颗空心星的透明度。用户要的是「淡空心」：描边本来就是次要色，再压一层，
    /// 一眼看得出「这首没喜爱、点这里可以喜爱」，又不跟正文抢。
    /// </summary>
    public const double NotFavoriteOpacity = 0.6;

    /// <summary>切歌后没喜爱 / 读不到那颗星露多久。</summary>
    public static readonly TimeSpan PeekDuration = TimeSpan.FromSeconds(3);

    /// <summary>切歌后已喜爱那颗星露多久。已喜爱只是确认一下，不用多留。</summary>
    public static readonly TimeSpan FavoritePeekDuration = TimeSpan.FromSeconds(1);

    public static TimeSpan PeekFor(FavoriteState state) =>
        state == FavoriteState.Yes ? FavoritePeekDuration : PeekDuration;

    public static FavoriteLook For(
        FavoriteState state, bool hasTrack, bool hovering, bool hoverControls, bool locked, bool peeking = false)
    {
        if (!hasTrack) return new(0, false, false);

        var visible = peeking || (!locked && (hovering || !hoverControls));
        var clickable = visible && !locked;
        return state switch
        {
            FavoriteState.Yes => new(visible ? 1 : 0, true, clickable),
            FavoriteState.No => new(visible ? NotFavoriteOpacity : 0, false, clickable),
            _ => new(0, false, false),
        };
    }
}
