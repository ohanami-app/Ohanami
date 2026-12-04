using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Ohanami.Core.Embedding;
using Ohanami.Core.Embedding.Child;
using Ohanami.Core.Gpu;
using Ohanami.Core.Tests.Indexing;
using Xunit;

namespace Ohanami.Core.Tests.Embedding.Child;

/// <summary>
/// 子プロセスの中身(<see cref="EmbedChildHost"/>)。パイプの代わりにメモリのストリームを使い、偽のセッションの工場で確かめる(GPU もモデルも要らない)。
/// </summary>
public sealed class EmbedChildHostTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeSession(Func<float[], float[]> run) : IImageSession
    {
        public bool Disposed { get; private set; }

        public float[] Run(float[] chwTensor) => run(chwTensor);

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeFactory(Func<ImageSessionCreation> create) : IImageSessionFactory
    {
        public ImageSessionCreation Create() => create();
    }

    private static SelectedGpu Gpu() => new("Fake GPU", 7L, 0, 8UL * 1024 * 1048576UL, "1.0");

    private static ImageSessionCreation Creation(FakeSession session) =>
        new(session, new SelfCheckReport(true, "1.24.4", [new LoadedModule("DirectML.dll", @"C:\app\DirectML.dll", "1.15.4")], []), Gpu());

    private static float[] Vector(float v) { var x = new float[EmbedProtocol.VectorLength]; Array.Fill(x, v); return x; }

    private static async Task<MemoryStream> InputAsync(params (uint Seq, float First)[] requests)
    {
        var ms = new MemoryStream();
        foreach ((uint seq, float first) in requests)
        {
            var t = new float[EmbedProtocol.TensorLength];
            t[0] = first;
            await EmbedProtocol.WriteRequestAsync(ms, seq, t, Ct);
        }
        ms.Position = 0;
        return ms;
    }

    private static async Task<(int Exit, MemoryStream Output, string Log)> RunAsync(IImageSessionFactory factory, MemoryStream input)
    {
        var output = new MemoryStream();
        var log = new StringWriter();
        int exit = await EmbedChildHost.RunAsync(input, output, factory, log, Ct);
        output.Position = 0;
        return (exit, output, log.ToString());
    }

    private static async Task<EmbedHello> ReadHelloAsync(Stream output)
    {
        EmbedMessage m = (await EmbedProtocol.ReadMessageAsync(output, null, Ct))!.Value;
        Assert.Equal(EmbedMessageKind.Hello, m.Kind);
        return EmbedHello.Parse(m.Body);
    }

    [Fact]
    public async Task A_good_session_sends_the_hello_answers_each_request_in_order_and_exits_cleanly_when_the_input_closes()
    {
        var session = new FakeSession(t => Vector(t[0] + 1));
        (int exit, MemoryStream output, _) = await RunAsync(new FakeFactory(() => Creation(session)), await InputAsync((1, 10f), (2, 20f)));

        Assert.Equal(EmbedChildHost.ExitOk, exit);
        EmbedHello hello = await ReadHelloAsync(output);
        Assert.Equal(EmbedHelloResult.Ok, hello.Result);
        Assert.Equal("Fake GPU", hello.Gpu!.Name);
        Assert.Equal("0", hello.Settings!["dml.device_id"]);
        (uint s1, float[] v1) = EmbedProtocol.DecodeResponse((await EmbedProtocol.ReadMessageAsync(output, null, Ct))!.Value);
        (uint s2, float[] v2) = EmbedProtocol.DecodeResponse((await EmbedProtocol.ReadMessageAsync(output, null, Ct))!.Value);
        Assert.Equal((1u, 2u), (s1, s2));
        Assert.Equal(11f, v1[0]);     // 正規化しない(親の仕事)
        Assert.Equal(21f, v2[5]);
        Assert.Null(await EmbedProtocol.ReadMessageAsync(output, null, Ct));
        Assert.True(session.Disposed);
    }

    [Theory]
    [InlineData(NativeFailureKind.FilesMissing, EmbedFailureKinds.FilesMissing)]
    [InlineData(NativeFailureKind.GpuUnavailable, EmbedFailureKinds.GpuUnavailable)]
    [InlineData(NativeFailureKind.SelfCheckFailed, EmbedFailureKinds.SelfCheckFailed)]
    public async Task A_creation_that_cannot_work_is_reported_as_unusable_with_its_kind_and_the_child_exits_with_the_not_usable_code(NativeFailureKind kind, string expected)
    {
        var factory = new FakeFactory(() => throw new NativeRuntimeException("使えない(テスト)", kind));
        (int exit, MemoryStream output, string log) = await RunAsync(factory, await InputAsync());

        Assert.Equal(EmbedChildHost.ExitNotUsable, exit);
        EmbedHello hello = await ReadHelloAsync(output);
        Assert.Equal(EmbedHelloResult.Unusable, hello.Result);
        Assert.Equal(expected, hello.FailureKind);
        Assert.Equal("使えない(テスト)", hello.Message);
        Assert.Contains("使えない(テスト)", log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_model_that_does_not_match_the_catalog_is_unusable_as_model_invalid()
    {
        var factory = new FakeFactory(() => throw new ModelMismatchException("サイズが違う(テスト)"));
        (_, MemoryStream output, _) = await RunAsync(factory, await InputAsync());
        EmbedHello hello = await ReadHelloAsync(output);
        Assert.Equal(EmbedFailureKinds.ModelInvalid, hello.FailureKind);
    }

    [Fact]
    public async Task Any_other_creation_error_is_reported_as_failed()
    {
        var factory = new FakeFactory(() => throw new InvalidOperationException("ORT が落ちた(テスト)"));
        (int exit, MemoryStream output, _) = await RunAsync(factory, await InputAsync());
        Assert.Equal(EmbedChildHost.ExitNotUsable, exit);
        EmbedHello hello = await ReadHelloAsync(output);
        Assert.Equal(EmbedHelloResult.Failed, hello.Result);
        Assert.Equal(EmbedFailureKinds.CreateFailed, hello.FailureKind);
        Assert.Contains("ORT が落ちた", hello.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_factory_that_returns_no_self_check_or_gpu_is_a_failed_creation_and_the_session_is_disposed()
    {
        var session = new FakeSession(_ => Vector(1));
        var factory = new FakeFactory(() => new ImageSessionCreation(session, null, null));
        (_, MemoryStream output, _) = await RunAsync(factory, await InputAsync());
        Assert.Equal(EmbedHelloResult.Failed, (await ReadHelloAsync(output)).Result);
        Assert.True(session.Disposed);
    }

    [Fact]
    public async Task A_failed_run_is_reported_for_that_request_and_the_next_request_is_still_answered()
    {
        int n = 0;
        var session = new FakeSession(t => n++ == 0 ? throw new ImageRunException("DirectML の失敗(テスト)", new InvalidOperationException()) : Vector(t[0]));
        (int exit, MemoryStream output, _) = await RunAsync(new FakeFactory(() => Creation(session)), await InputAsync((5, 1f), (6, 2f)));

        Assert.Equal(EmbedChildHost.ExitOk, exit);
        await ReadHelloAsync(output);
        (uint fseq, EmbedFailureKind kind, string message) = EmbedProtocol.DecodeFailure((await EmbedProtocol.ReadMessageAsync(output, null, Ct))!.Value);
        Assert.Equal((5u, EmbedFailureKind.RunFailed), (fseq, kind));
        Assert.Contains("DirectML の失敗", message, StringComparison.Ordinal);
        (uint seq, _) = EmbedProtocol.DecodeResponse((await EmbedProtocol.ReadMessageAsync(output, null, Ct))!.Value);
        Assert.Equal(6u, seq);
    }

    [Fact]
    public async Task An_unexpected_exception_and_a_wrong_output_length_are_reported_as_internal_failures()
    {
        int n = 0;
        var session = new FakeSession(t => n++ == 0 ? throw new InvalidCastException("想定外(テスト)") : new float[10]);
        (_, MemoryStream output, _) = await RunAsync(new FakeFactory(() => Creation(session)), await InputAsync((1, 0f), (2, 0f)));

        await ReadHelloAsync(output);
        (_, EmbedFailureKind k1, string m1) = EmbedProtocol.DecodeFailure((await EmbedProtocol.ReadMessageAsync(output, null, Ct))!.Value);
        (_, EmbedFailureKind k2, string m2) = EmbedProtocol.DecodeFailure((await EmbedProtocol.ReadMessageAsync(output, null, Ct))!.Value);
        Assert.Equal(EmbedFailureKind.Internal, k1);
        Assert.Contains("InvalidCastException", m1, StringComparison.Ordinal);
        Assert.Equal(EmbedFailureKind.Internal, k2);
        Assert.Contains("1152", m2, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_message_that_is_not_a_request_is_answered_with_a_bad_request_and_the_child_exits_with_the_violation_code()
    {
        var input = new MemoryStream();
        await EmbedProtocol.WriteHelloAsync(input, EmbedHello.Failed("x").ToJson(), Ct);   // 親は、あいさつを送らない
        input.Position = 0;
        (int exit, MemoryStream output, _) = await RunAsync(new FakeFactory(() => Creation(new FakeSession(_ => Vector(1)))), input);

        Assert.Equal(EmbedChildHost.ExitProtocolViolation, exit);
        await ReadHelloAsync(output);
        (_, EmbedFailureKind kind, _) = EmbedProtocol.DecodeFailure((await EmbedProtocol.ReadMessageAsync(output, null, Ct))!.Value);
        Assert.Equal(EmbedFailureKind.BadRequest, kind);
    }

    [Fact]
    public async Task A_truncated_request_exits_with_the_violation_code()
    {
        MemoryStream full = await InputAsync((1, 0f));
        var cut = new MemoryStream(full.ToArray()[..1000]);
        (int exit, _, string log) = await RunAsync(new FakeFactory(() => Creation(new FakeSession(_ => Vector(1)))), cut);
        Assert.Equal(EmbedChildHost.ExitProtocolViolation, exit);
        Assert.Contains("取り決め", log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_closed_output_means_the_parent_is_gone_and_the_child_exits_quietly()
    {
        var output = new ClosedOutput();
        int exit = await EmbedChildHost.RunAsync(await InputAsync((1, 0f)), output, new FakeFactory(() => Creation(new FakeSession(_ => Vector(1)))), new StringWriter(), Ct);
        Assert.Equal(EmbedChildHost.ExitOk, exit);
    }

    /// <summary>書こうとすると IOException(相手がパイプを閉じた)になる出力。</summary>
    private sealed class ClosedOutput : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("パイプが閉じられた(テスト)");
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => throw new IOException("パイプが閉じられた(テスト)");
    }
}
