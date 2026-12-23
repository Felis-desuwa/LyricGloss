using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using LyricGloss.Core.Interop;
using LyricGloss.Core.Translation;
using LyricGloss.Overlay;
using Xunit;

namespace LyricGloss.Tests;

/// <summary>
/// 后端「接受了请求却不干活」时的行为。
///
/// 2026-10-01 真机上踩到的：DeepSeek 服务端出状况，照样 0.5 秒回 200，然后只每 12 秒发一条 SSE 心跳、
/// 一个字都不生成。原来的实现是非流式请求 + 5 分钟超时，而那个超时（TaskCanceledException）
/// 又被当成「切歌取消」静默吞掉 —— 用户重译了三遍、等了几分钟，屏幕上没有译文、日志里一行都没有。
/// 这批测试钉住四件事：按「有没有在生成」判超时、心跳不算进展、调用方的取消与超时分得开、
/// 后端坏了就不再接着发剩下的批次和重试。
/// </summary>
public class TranslationFailureTests
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(300);

    [Fact]
    public async Task 流式返回拼出整段内容并带回用量()
    {
        var handler = new SseHandler(
            Data("{\"choices\":[{\"delta\":{\"role\":\"assistant\",\"content\":\"\"}}]}"),
            Data("{\"choices\":[{\"delta\":{\"content\":\"{\\\"0\\\": \\\"译\"}}]}"),
            ": keep-alive\n\n",
            Data("{\"choices\":[{\"delta\":{\"content\":\"文\\\"}\"},\"finish_reason\":\"stop\"}]}"),
            Data("{\"choices\":[],\"usage\":{\"prompt_tokens\":120,\"completion_tokens\":7}}"),
            "data: [DONE]\n\n");
        using var translator = Translator(handler);

        var result = await translator.TranslateAsync(Request(1), CancellationToken.None);

        Assert.Equal("译文", result.Lines[0]);
        Assert.Equal(120, result.Usage.PromptTokens);
        Assert.Equal(7, result.Usage.CompletionTokens);
        Assert.Contains("\"stream\":true", handler.LastBody);
        Assert.Contains("\"include_usage\":true", handler.LastBody);
    }

    [Fact]
    public async Task 只有心跳一个字不生成时按首字时限失败而不是等满总时限()
    {
        // 心跳每 50ms 一条，比首字时限密得多 —— 心跳要是算进展，这里会一直等到总时限。
        var handler = new SseHandler { KeepAliveForeverMs = 50 };
        using var translator = Translator(handler);
        translator.FirstTokenTimeout = Short;
        translator.TotalTimeout = TimeSpan.FromSeconds(20);

        var clock = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<BackendStalledException>(
            () => translator.TranslateAsync(Request(1), CancellationToken.None));

        Assert.Contains("没有开始生成", error.Message);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"等了 {clock.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task 生成到一半停住时按停顿时限失败()
    {
        var handler = new SseHandler(Data("{\"choices\":[{\"delta\":{\"content\":\"{\"}}]}")) { KeepAliveForeverMs = 50 };
        using var translator = Translator(handler);
        translator.StallTimeout = Short;
        translator.FirstTokenTimeout = TimeSpan.FromSeconds(20);

        var error = await Assert.ThrowsAsync<BackendStalledException>(
            () => translator.TranslateAsync(Request(1), CancellationToken.None));

        Assert.Contains("停了", error.Message);
    }

    [Fact]
    public async Task 调用方取消抛取消而不是超时()
    {
        // 上层把 OperationCanceledException 当「切歌了」静默放过、把超时当失败记下来 ——
        // 两者混了，要么切歌也弹失败提示，要么超时又一声不吭。
        var handler = new SseHandler { KeepAliveForeverMs = 50 };
        using var translator = Translator(handler);
        translator.FirstTokenTimeout = TimeSpan.FromSeconds(20);
        using var cts = new CancellationTokenSource(Short);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => translator.TranslateAsync(Request(1), cts.Token));

        Assert.IsNotType<BackendStalledException>(error);
    }

    [Fact]
    public async Task HTTP错误照常抛出()
    {
        var handler = new SseHandler { Status = HttpStatusCode.PaymentRequired };
        using var translator = Translator(handler);

        var error = await Assert.ThrowsAsync<BackendRejectedException>(
            () => translator.TranslateAsync(Request(1), CancellationToken.None));

        Assert.Equal(HttpStatusCode.PaymentRequired, error.StatusCode);
        Assert.Contains("余额不足", error.Message);   // 这句会原样出现在托盘气泡里
    }

    [Fact]
    public async Task 测试连接分得清生成了没生成与被拒绝()
    {
        using (var ok = Translator(new SseHandler(Data("{\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}"))))
        {
            var probe = await ok.ProbeGenerationAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.Equal(GenerationProbeOutcome.Generated, probe.Outcome);
        }

        using (var silent = Translator(new SseHandler { KeepAliveForeverMs = 50 }))
        {
            var probe = await silent.ProbeGenerationAsync(Short, CancellationToken.None);
            Assert.Equal(GenerationProbeOutcome.NoGeneration, probe.Outcome);
        }

        using (var rejected = Translator(new SseHandler { Status = HttpStatusCode.Unauthorized }))
        {
            var probe = await rejected.ProbeGenerationAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.Equal(GenerationProbeOutcome.Rejected, probe.Outcome);
            Assert.Equal(401, probe.StatusCode);
        }
    }

    [Fact]
    public async Task 测试连接只要一个字()
    {
        var handler = new SseHandler(Data("{\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}"));
        using var translator = Translator(handler);

        await translator.ProbeGenerationAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

        // 每点一次测试都要花用户的钱，只许个位数 token。
        Assert.Contains("\"max_tokens\":1", handler.LastBody);
        Assert.DoesNotContain("response_format", handler.LastBody);
    }

    [Fact]
    public async Task 后端坏了就不再发剩下的批次也不重试()
    {
        // 100 行 → 两批（单批上限 80）。原来第一批失败后照样发第二批、再把缺的行分两半各重试一遍：
        // DeepSeek 不生成时一首歌等于连着干等好几次超时。
        var backend = new ScriptedTranslator(_ => throw new BackendStalledException("不生成"));
        var pipeline = new TranslationPipeline(backend);

        var result = await pipeline.TranslateAsync(Lines(100), "FP", TrackInfo.Unknown, CancellationToken.None);

        Assert.Equal(1, backend.Calls);
        Assert.IsType<BackendStalledException>(pipeline.BackendFailure);
        Assert.Equal(0, result.TranslatedCount);
        Assert.Equal(100, result.MissingIndices.Count);
    }

    [Fact]
    public async Task HttpClient自己的超时算后端失败不算切歌()
    {
        // HttpClient.Timeout 到了抛的是 TaskCanceledException —— OperationCanceledException 的子类。
        // 原来管线里那句不带条件的 catch (OperationCanceledException) 把它当「切歌了」原样上抛，上层静默放过。
        var backend = new ScriptedTranslator(_ => throw new TaskCanceledException("HttpClient 超时"));
        var pipeline = new TranslationPipeline(backend);

        var result = await pipeline.TranslateAsync(Lines(3), "FP", TrackInfo.Unknown, CancellationToken.None);

        Assert.IsType<TaskCanceledException>(pipeline.BackendFailure);
        Assert.Equal(3, result.MissingIndices.Count);
    }

    [Fact]
    public async Task 调用方取消照样往上抛()
    {
        var backend = new ScriptedTranslator(_ => throw new InvalidOperationException("不该走到"))
        {
            Wait = true,
        };
        var pipeline = new TranslationPipeline(backend);
        using var cts = new CancellationTokenSource(Short);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => pipeline.TranslateAsync(Lines(3), "FP", TrackInfo.Unknown, cts.Token));
        Assert.Null(pipeline.BackendFailure);
    }

    [Fact]
    public async Task 模型漏了行仍然重试那几行()
    {
        // 「回了、只是漏了行」不是后端坏了，原来的重试照旧 —— 别把这条一起砍掉。
        var backend = new ScriptedTranslator(request =>
        {
            var lines = new Dictionary<int, string>();
            foreach (var (index, _) in request.Lines)
            {
                if (index != 1) lines[index] = "译" + index;
            }

            return new TranslationBatchResult(lines, TokenUsage.None);
        });
        var pipeline = new TranslationPipeline(backend);

        var result = await pipeline.TranslateAsync(Lines(3), "FP", TrackInfo.Unknown, CancellationToken.None);

        Assert.Equal(2, backend.Calls);
        Assert.Null(pipeline.BackendFailure);
        Assert.Equal([1], result.MissingIndices);
    }

    [Fact]
    public async Task 流读到一半连接断了算后端失败不往上抛也不再发()
    {
        // 流式请求的正文是边读边收的：连接被重置、服务端提前关了 SSE，.NET 抛的是 HttpIOException
        // （IOException 的子类），不会包成 HttpRequestException。原来管线不认它，它一路冒到控制器的兜底 catch，
        // 那里清了指纹 —— 一首只有一批的歌断一次就紧接着整首重发一次，直到网络恢复，用户什么都看不见。
        // 100 行两批：第一批断了，第二批与重试都不该再发。
        var handler = new SseHandler(Data("{\"choices\":[{\"delta\":{\"content\":\"{\\\"0\\\": \\\"译\"}}]}"))
        {
            BreakWith = () => new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely."),
        };
        using var translator = Translator(handler);
        var pipeline = new TranslationPipeline(translator);

        var result = await pipeline.TranslateAsync(Lines(100), "FP", TrackInfo.Unknown, CancellationToken.None);

        Assert.Equal(1, handler.Calls);
        var failure = Assert.IsType<BackendDisconnectedException>(pipeline.BackendFailure);
        Assert.IsType<HttpIOException>(failure.InnerException);
        Assert.Equal(0, result.TranslatedCount);
        Assert.Equal(100, result.MissingIndices.Count);
    }

    [Fact]
    public async Task 断线分得清开始生成前与生成到一半且测试连接不把它报成拒绝()
    {
        // 连接被对方重置：IOException 包着 SocketException（10054）。
        static Exception Reset() => new IOException("connection reset", new SocketException(10054));

        using (var before = Translator(new SseHandler(": keep-alive\n\n") { BreakWith = Reset }))
        {
            var error = await Assert.ThrowsAsync<BackendDisconnectedException>(
                () => before.TranslateAsync(Request(1), CancellationToken.None));
            Assert.Contains("还没开始生成", error.Message);
            Assert.Null(error.StatusCode);
        }

        using (var midway = Translator(
                   new SseHandler(Data("{\"choices\":[{\"delta\":{\"content\":\"{\"}}]}")) { BreakWith = Reset }))
        {
            var error = await Assert.ThrowsAsync<BackendDisconnectedException>(
                () => midway.TranslateAsync(Request(1), CancellationToken.None));
            Assert.Contains("生成到一半", error.Message);
        }

        // 「测试连接」：断线不是「拒绝了请求（HTTP ?），检查余额与 Key」—— 往上抛，设置页写「测试失败：…连接就断了」。
        using (var probe = Translator(new SseHandler { BreakWith = Reset }))
        {
            await Assert.ThrowsAsync<BackendDisconnectedException>(
                () => probe.ProbeGenerationAsync(TimeSpan.FromSeconds(5), CancellationToken.None));
        }
    }

    [Fact]
    public async Task 流读到一半断线时这一趟从失败出口出去()
    {
        // 控制器那一层（TranslationJob）：断线要走 onFailed —— 控制器在那里不清指纹、弹托盘气泡。
        // 走成 onCompleted 的话会把一份 0 行的结果写进缓存、记一笔用量。
        var handler = new SseHandler(Data("{\"choices\":[{\"delta\":{\"content\":\"{\"}}]}"))
        {
            BreakWith = () => new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely."),
        };
        using var translator = Translator(handler);
        var job = new JobProbe();

        await job.RunAsync(translator, Lines(3));

        Assert.Equal(1, handler.Calls);
        Assert.False(job.Completed);
        var reason = Assert.Single(job.Failures);
        Assert.Contains("连接断了", reason);
    }

    [Fact]
    public async Task 管线没认出来的异常也从失败出口出去而不是悄悄吞掉()
    {
        // 原来这类异常落进控制器的兜底 catch：清掉 _translatingFingerprint（下一拍整首重发）、只改托盘悬停文字（用户看不到）。
        // 现在和「一行都没译出来」是同一个出口。
        var backend = new ScriptedTranslator(_ => throw new NotSupportedException("意外"));
        var job = new JobProbe();

        await job.RunAsync(backend, Lines(3));

        Assert.False(job.Completed);
        Assert.Equal(["意外"], job.Failures);
    }

    [Fact]
    public async Task 写缓存出错也从失败出口出去()
    {
        // onCompleted 里是写缓存、记用量。库被锁、磁盘满时原来同样落进兜底 catch、清指纹、下一拍整首重译 ——
        // 译文明明拿到了，钱却一遍遍地花。
        var backend = new ScriptedTranslator(request =>
            new TranslationBatchResult(request.Lines.ToDictionary(p => p.Key, p => "译" + p.Key), TokenUsage.None));
        var job = new JobProbe { CompleteThrows = new InvalidOperationException("database is locked") };

        await job.RunAsync(backend, Lines(3));

        Assert.Equal(["database is locked"], job.Failures);
    }

    [Fact]
    public async Task 调用方取消时这一趟不报失败()
    {
        // 切歌、重译是正常路径。走成 onFailed 的话每切一首歌都弹一次「这首没拿到译文」。
        var backend = new ScriptedTranslator(_ => throw new InvalidOperationException("不该走到")) { Wait = true };
        var job = new JobProbe();
        using var cts = new CancellationTokenSource(Short);

        await job.RunAsync(backend, Lines(3), cts.Token);

        Assert.False(job.Completed);
        Assert.Empty(job.Failures);
    }

    [Fact]
    public async Task 译出一部分之后后端坏了照常完成那一部分()
    {
        // 100 行两批，第一批成了、第二批不生成：缓存那 80 行，缺的 20 行留给下次补 —— 不走失败出口
        // （那样 80 行好译文不进缓存，下次播放整首重译）。
        var calls = 0;
        var backend = new ScriptedTranslator(request =>
        {
            if (++calls > 1) throw new BackendStalledException("不生成");
            return new TranslationBatchResult(request.Lines.ToDictionary(p => p.Key, p => "译" + p.Key), TokenUsage.None);
        });
        var job = new JobProbe();

        await job.RunAsync(backend, Lines(100));

        Assert.Empty(job.Failures);
        Assert.True(job.Completed);
        Assert.Equal(80, job.Result!.TranslatedCount);
        Assert.Equal(20, job.Result.MissingIndices.Count);
    }

    private static StreamingTranslator Translator(HttpMessageHandler handler) =>
        OnlineServiceCatalog.DeepSeek.CreateTranslator("test-key", "deepseek-chat", http: new HttpClient(handler));

    private static TranslationRequest Request(int count)
    {
        var lines = new Dictionary<int, string>();
        for (var i = 0; i < count; i++) lines[i] = $"walking down the road number {i}";
        return new TranslationRequest("t", "a", lines, [], []);
    }

    private static string[] Lines(int count) =>
        Enumerable.Range(0, count).Select(i => $"walking down the road number {i}").ToArray();

    private static string Data(string json) => "data: " + json + "\n\n";

    /// <summary>按脚本吐 SSE 行；脚本完了可以选择一直发心跳（模拟「接受了但不生成」）或者断线。</summary>
    private sealed class SseHandler(params string[] script) : HttpMessageHandler
    {
        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;

        /// <summary>大于 0 时，脚本吐完之后每隔这么多毫秒发一条心跳，永不结束。</summary>
        public int KeepAliveForeverMs { get; init; }

        /// <summary>非 null 时，脚本吐完之后再读就抛它 —— 模拟连接被重置、服务端提前关了 SSE。</summary>
        public Func<Exception>? BreakWith { get; init; }

        public string LastBody { get; private set; } = string.Empty;

        /// <summary>一共发了几次请求。</summary>
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastBody = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            if (Status != HttpStatusCode.OK) return new HttpResponseMessage(Status);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new ScriptStream(script, KeepAliveForeverMs, BreakWith)),
            };
        }
    }

    private sealed class ScriptStream(string[] script, int keepAliveMs, Func<Exception>? breakWith = null) : Stream
    {
        private int _next;
        private byte[] _pending = [];
        private int _offset;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_offset >= _pending.Length)
            {
                if (_next < script.Length)
                {
                    _pending = Encoding.UTF8.GetBytes(script[_next++]);
                }
                else if (breakWith is not null)
                {
                    throw breakWith();
                }
                else if (keepAliveMs > 0)
                {
                    await Task.Delay(keepAliveMs, cancellationToken);
                    _pending = Encoding.UTF8.GetBytes(": keep-alive\n\n");
                }
                else
                {
                    return 0;
                }

                _offset = 0;
            }

            var count = Math.Min(buffer.Length, _pending.Length - _offset);
            _pending.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>替控制器接 <see cref="TranslationJob"/> 的三个出口，记下走了哪个。</summary>
    private sealed class JobProbe
    {
        public List<string> Failures { get; } = [];

        public bool Completed { get; private set; }

        public TranslationResult? Result { get; private set; }

        /// <summary>非 null 时 onCompleted 抛它 —— 模拟写缓存出错。</summary>
        public Exception? CompleteThrows { get; init; }

        public Task RunAsync(ITranslator translator, string[] lines, CancellationToken token = default) =>
            TranslationJob.RunAsync(
                translator, lines, "FP", TrackInfo.Unknown, baseResult: null,
                onPartial: null,
                onCompleted: (result, _) =>
                {
                    if (CompleteThrows is not null) throw CompleteThrows;
                    Completed = true;
                    Result = result;
                },
                onFailed: Failures.Add,
                token);
    }

    private sealed class ScriptedTranslator(Func<TranslationRequest, TranslationBatchResult> answer) : ITranslator
    {
        public int Calls { get; private set; }

        /// <summary>true 时一直等到调用方取消。</summary>
        public bool Wait { get; init; }

        public string Name => "Fake/test";

        public string Model => "test";

        public Task<bool> IsAvailableAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public async Task<TranslationBatchResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            if (Wait) await Task.Delay(Timeout.Infinite, cancellationToken);
            return answer(request);
        }

        public void Dispose() { }
    }
}
