namespace LyricGloss.Core.Diagnostics;

/// <summary>
/// 收尾用：一步出错只记一行，后面的照做。
///
/// 退出时要做的事里最要紧的是把藏在屏幕外的 Apple Music 拿回来，原来它前面任何一步抛了，后面的就全没了。
/// </summary>
public static class Guarded
{
    /// <returns>这一步做完了没有。</returns>
    public static bool Run(string step, Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception ex)
        {
            Log.Write($"[异常] {step} 时出错，接着做下一步：{ExceptionDigest.Describe(ex)}");
            return false;
        }
    }

    /// <summary>
    /// 在另一条线程上做，最多等 <paramref name="timeoutMs"/>。进程马上要没了的时候用：
    /// 出事的那条线程可能正攥着这一步要用的锁，直接做就是一起卡死。
    /// </summary>
    public static bool RunWithin(string step, int timeoutMs, Action action)
    {
        var done = false;
        var thread = new Thread(() => done = Run(step, action)) { IsBackground = true, Name = "LyricGloss.Guarded" };
        thread.Start();
        return thread.Join(timeoutMs) && done;
    }
}
