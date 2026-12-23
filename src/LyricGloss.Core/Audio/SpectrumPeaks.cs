namespace LyricGloss.Core.Audio;

/// <summary>
/// 每根柱子顶上那个峰值点：柱子冲上去时跟着顶上去，柱子落下后它**先停一会儿再加速往下掉**。
///
/// 这是收音机频谱「有东西在动」的一半来源 —— 光有柱子的话，落下去就什么都没留下，
/// 看起来只是在抖；峰值点把刚才那一下的高度多挂 0.3 秒，节奏感才出来。
///
/// 按真实时间走而不是按帧数走：刷新定时器是 30ms 一跳，但 UI 线程忙的时候会晚到，
/// 按帧数的话峰值点的停留时间会跟着 UI 负载忽长忽短。
/// </summary>
public sealed class SpectrumPeaks
{
    /// <summary>冲到新高之后停多久才开始掉。</summary>
    public const double HoldMs = 320;

    /// <summary>
    /// 下落的加速度：每经过一个 30ms 帧，下落速度增加这么多（以满高为 1）。
    /// 匀速落看起来像滑下去，加速落才像「掉下来」。
    /// </summary>
    public const double GravityPerFrame = 0.012;

    private const double FrameMs = 30;

    /// <summary>两次更新之间最多按这么久算。暂停、拖窗口之后第一帧不该一下子掉到底。</summary>
    private const double MaxStepMs = 200;

    private float[] _peaks = [];
    private double[] _holdUntil = [];
    private double[] _velocity = [];
    private double _lastMs = double.NaN;

    public IReadOnlyList<float> Values => _peaks;

    public void Update(IReadOnlyList<float> values, double nowMs)
    {
        if (_peaks.Length != values.Count)
        {
            _peaks = new float[values.Count];
            _holdUntil = new double[values.Count];
            _velocity = new double[values.Count];
            _lastMs = double.NaN;
        }

        var step = double.IsNaN(_lastMs) ? FrameMs : Math.Clamp(nowMs - _lastMs, 0, MaxStepMs);
        var frames = step / FrameMs;
        _lastMs = nowMs;

        for (var i = 0; i < _peaks.Length; i++)
        {
            var value = values[i];
            if (!float.IsFinite(value)) value = 0;
            value = Math.Clamp(value, 0f, 1f);

            if (value >= _peaks[i])
            {
                _peaks[i] = value;
                _holdUntil[i] = nowMs + HoldMs;
                _velocity[i] = 0;
                continue;
            }

            if (nowMs < _holdUntil[i]) continue;

            // 匀加速：这一步落下的距离是 v·n + ½·g·n²。直接用 v·n 的话，隔得久的一帧会多落一倍 ——
            // 暂停之后恢复的第一帧，峰值点会一下子砸到底。
            var fall = (_velocity[i] * frames) + (0.5 * GravityPerFrame * frames * frames);
            _velocity[i] += GravityPerFrame * frames;
            _peaks[i] = (float)Math.Max(value, _peaks[i] - fall);
        }
    }

    public void Reset()
    {
        Array.Clear(_peaks);
        Array.Clear(_holdUntil);
        Array.Clear(_velocity);
        _lastMs = double.NaN;
    }
}
