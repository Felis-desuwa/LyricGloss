namespace LyricGloss.Core.Interop;

/// <summary>
/// 读曲目属性、读封面都是异步的，连着换歌时好几次读取同时在路上，**先发起的可能后回来**。
/// 每次发起前领一个号，回来时按号判还算不算数：比它晚发起的已经用上了，它就作废。
/// </summary>
internal sealed class MediaReadOrder
{
    private readonly object _gate = new();
    private long _issued;
    private long _track;
    private long _artwork;

    /// <summary>发起一次读取之前调。</summary>
    public long Begin() => Interlocked.Increment(ref _issued);

    /// <summary>曲目属性读回来了，能不能用。</summary>
    public bool AcceptTrack(long read)
    {
        lock (_gate)
        {
            if (read < _track) return false;
            _track = read;
            return true;
        }
    }

    /// <summary>
    /// 封面读回来了，能不能用。除了先后，还要看它是不是此刻这首的：新歌的封面还没读回来时，
    /// 光看号分不出「上一首的晚到了」。
    /// </summary>
    public bool AcceptArtwork(long read, TrackInfo readFor, TrackInfo current)
    {
        lock (_gate)
        {
            if (read < _artwork || !readFor.SameTrackAs(current)) return false;
            _artwork = read;
            return true;
        }
    }
}
