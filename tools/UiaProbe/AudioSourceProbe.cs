using System.Diagnostics;
using LyricGloss.Core.Audio;

namespace UiaProbe;

/// <summary>
/// <c>--audio-sources</c>：频谱 / 认底鼓 / 和声轮廓到底在听谁。
///
/// 列出默认输出设备上的音频会话（进程、在不在出声、峰值），说出 <see cref="AppleMusicAudio.Find"/> 挑中了谁，
/// 再按程序里一模一样的那条路（<see cref="LoopbackCapture"/>）开 5 秒捕获，打印对准了谁、电平与丢样本。
/// 要正在放歌。只打印数字与进程名，不存声音。只碰音频服务与进程信息，不碰 Apple Music 的窗口与 UIA。
///
/// 什么时候跑：Apple Music 更新之后频谱柱子不动了、或者别的程序出声柱子又跟着跳 ——
/// 多半是 Apple 换了出声的进程（2026-11-21 是 AMPLibraryAgent.exe，见 <see cref="AppleMusicAudio"/>）。
/// </summary>
internal static class AudioSourceProbe
{
    public static void Run(int seconds = 5)
    {
        // Log 默认开着、写的是正在跑的 LyricGloss 那份日志：探针的「环回捕获已启动」混进去，
        // 之后读日志的人分不清那是谁开的捕获。这个探针要说的都打印在控制台上。
        LyricGloss.Core.Diagnostics.Log.SetEnabled(false);

        Console.WriteLine("=== 环回捕获在听谁（--audio-sources）===");
        Console.WriteLine($"  系统 {Environment.OSVersion.Version}（按进程捕获要 build 20348 及以上）");
        Console.WriteLine("  需要正在放歌。");
        Console.WriteLine();

        var sessions = AppleMusicAudio.ReadSessions();
        Console.WriteLine($"  默认输出设备上的会话（{sessions.Count} 个进程）：");
        foreach (var session in sessions.OrderByDescending(s => s.Peak))
        {
            Console.WriteLine($"    {(session.InAppleMusicPackage ? "★" : " ")} {session.Name,-24} pid={session.Pid,-6} "
                              + $"{(session.Active ? "在出声" : "没出声")}  峰值 {session.Peak:F3}");
        }

        Console.WriteLine("    （★ = Apple Music 包里的进程；只有它们会被选中）");
        Console.WriteLine($"  挑中：{AppleMusicAudio.Find()}");
        Console.WriteLine();

        long frames = 0, loud = 0;
        double sumSquares = 0;
        float peak = 0;
        var rate = 0;
        using var capture = new LoopbackCapture((mono, sampleRate) =>
        {
            rate = sampleRate;
            frames += mono.Length;
            foreach (var sample in mono)
            {
                sumSquares += sample * sample;
                var magnitude = Math.Abs(sample);
                if (magnitude > peak) peak = magnitude;
                if (magnitude > 1e-4f) loud++;
            }
        });

        capture.Start();
        var clock = Stopwatch.StartNew();
        while (!capture.IsRunning && !capture.Failed && clock.ElapsedMilliseconds < 3000) Thread.Sleep(20);
        if (!capture.IsRunning)
        {
            Console.WriteLine("  捕获起不来（没有输出设备、被独占模式占着、或者混音格式不是浮点）。");
            return;
        }

        var startDiscontinuities = capture.Discontinuities;
        clock.Restart();
        Thread.Sleep(seconds * 1000);
        var elapsed = clock.Elapsed.TotalSeconds;
        capture.Stop();

        var rms = frames > 0 ? Math.Sqrt(sumSquares / frames) : 0;
        var dbfs = rms > 0 ? $"{20 * Math.Log10(rms):F1} dBFS" : "−∞（全是 0）";
        Console.WriteLine($"  实际对准：{capture.Target}");
        Console.WriteLine($"  {elapsed:F1} 秒：{rate} Hz，{frames / elapsed:F0} 帧/秒，RMS {dbfs}，峰值 {peak:F3}，"
                          + $"非静音样本 {(frames > 0 ? 100.0 * loud / frames : 0):F0}%，断流 {capture.Discontinuities - startDiscontinuities} 次");
        if (capture.Target.IsProcess && frames > 0 && loud == 0)
        {
            Console.WriteLine("  对准的进程一直是 0：要么没在放歌，要么 Apple Music 换了出声的进程（看上面哪个 ★ 在出声）。");
        }

        Console.WriteLine();
    }
}
