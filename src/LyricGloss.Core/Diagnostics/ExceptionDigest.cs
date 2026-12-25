using System.Diagnostics;
using System.Reflection;
using System.Text;

namespace LyricGloss.Core.Diagnostics;

/// <summary>
/// 一个异常写进日志时的样子：类型、错误码、出事的地方。
///
/// **从不写 <see cref="Exception.Message"/>。** 消息是抛的那一方拼的，里面可能是任何东西：
/// JSON 解析失败带着出错处的内容（可能就是一句歌词），HTTP 失败带着地址，文件失败带着用户名，
/// 服务商的报错会把请求抄回来。日志里不许有这些，而逐种去判断哪条能写，迟早漏一种。
/// 定位问题靠类型加堆栈就够了：方法名是我们自己写的，不含用户的任何东西。
/// </summary>
public static class ExceptionDigest
{
    private const int MaxTypes = 4;
    private const int MaxFrames = 8;

    /// <summary>自己不会抛（给兜底用的，兜底再抛就没人接了）。</summary>
    public static string Describe(Exception? ex)
    {
        if (ex is null) return "未知";

        try
        {
            var chain = Chain(ex);
            var text = new StringBuilder();
            foreach (var link in chain)
            {
                if (text.Length > 0) text.Append(" ← ");
                text.Append(link.GetType().Name).Append(" 0x").Append(link.HResult.ToString("X8"));
            }

            text.Append(" @ ").Append(Where(chain));
            return text.ToString();
        }
        catch (Exception inner) when (inner is not OutOfMemoryException)
        {
            return ex.GetType().Name;
        }
    }

    /// <summary>从外到里。外面那层常常只是包装（AggregateException、TargetInvocationException），真正的原因在里面。</summary>
    private static List<Exception> Chain(Exception ex)
    {
        var chain = new List<Exception>();
        for (var at = ex; at is not null && chain.Count < MaxTypes; at = at.InnerException) chain.Add(at);
        return chain;
    }

    /// <summary>
    /// 最里层往外找第一个带着我们自己代码的堆栈，只列我们自己的方法（从出事处往外）。
    /// 一个都没有（异常整个发生在 WPF / WinRT 里）就列最里层的头三帧 —— 那同样只是方法名。
    /// </summary>
    private static string Where(List<Exception> chain)
    {
        for (var i = chain.Count - 1; i >= 0; i--)
        {
            var own = Frames(chain[i]).Where(IsOwn).Take(MaxFrames).Select(NameOf).ToList();
            if (own.Count > 0) return string.Join(" < ", own);
        }

        for (var i = chain.Count - 1; i >= 0; i--)
        {
            var any = Frames(chain[i]).Take(3).Select(NameOf).ToList();
            if (any.Count > 0) return "（没有我们自己的帧）" + string.Join(" < ", any);
        }

        return "（没有堆栈）";
    }

    private static IEnumerable<MethodBase> Frames(Exception ex) =>
        new StackTrace(ex, fNeedFileInfo: false).GetFrames().Select(f => f.GetMethod()).OfType<MethodBase>();

    private static bool IsOwn(MethodBase method) =>
        method.DeclaringType?.Namespace is { } ns && (ns == "LyricGloss" || ns.StartsWith("LyricGloss.", StringComparison.Ordinal));

    /// <summary>
    /// 「类.方法」。编译器给异步方法、lambda 生成的类型名（<c>&lt;StartAsync&gt;d__9.MoveNext</c>、
    /// <c>&lt;&gt;c__DisplayClass3_0.&lt;Render&gt;b__1</c>）还原成写它的那个方法。
    /// </summary>
    private static string NameOf(MethodBase method)
    {
        var type = method.DeclaringType;
        var source = Between(method.Name);
        while (type is not null && type.Name.StartsWith('<'))
        {
            source ??= Between(type.Name);
            type = type.DeclaringType;
        }

        return $"{type?.Name ?? "?"}.{source ?? method.Name}";
    }

    private static string? Between(string name)
    {
        var end = name.IndexOf('>');
        return name.StartsWith('<') && end > 1 ? name[1..end] : null;
    }
}
