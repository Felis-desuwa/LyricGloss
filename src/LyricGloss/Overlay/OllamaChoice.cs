namespace LyricGloss.Overlay;

/// <summary>按哪份设置（地址 + 填的模型）解析出了哪个 Ollama 模型。</summary>
internal sealed record OllamaChoice(string BaseUrl, string Configured, string Picked)
{
    public static readonly OllamaChoice None = new(string.Empty, string.Empty, string.Empty);

    /// <summary>
    /// 此刻该用哪个模型。设置没变过就用解析结果（填的那个没装时已经换成装了的）；
    /// 设置变了，解析结果就是旧账，直接用用户刚选的 —— 空串表示要重新挑。
    /// </summary>
    public string For(string baseUrl, string configured) =>
        baseUrl == BaseUrl && configured == Configured && Picked.Length > 0 ? Picked : configured;
}
