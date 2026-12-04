using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Ohanami.Core.Embedding.Child;
using Ohanami.Core.Gpu;
using Xunit;

namespace Ohanami.Core.Tests.Embedding.Child;

/// <summary>親と子の間の枠(<see cref="EmbedProtocol"/>)・あいさつ(<see cref="EmbedHello"/>)・GPU の一覧(<see cref="GpuListJson"/>)。メモリのストリームで確かめる。</summary>
public sealed class ProtocolTests
{
    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private static byte[] Header(uint magic, byte kind, uint length)
    {
        var h = new byte[EmbedProtocol.HeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(h, magic);
        h[4] = kind;
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(8), length);
        return h;
    }

    private static async Task<EmbedMessage?> ReadAsync(byte[] bytes) =>
        await EmbedProtocol.ReadMessageAsync(new MemoryStream(bytes), null, Ct);

    private static float[] Tensor(float first)
    {
        var t = new float[EmbedProtocol.TensorLength];
        t[0] = first;
        t[^1] = first + 1;
        return t;
    }

    [Fact]
    public async Task A_request_round_trips_with_its_sequence_number_and_tensor()
    {
        var ms = new MemoryStream();
        await EmbedProtocol.WriteRequestAsync(ms, 41, Tensor(7f), Ct);
        ms.Position = 0;

        EmbedMessage? m = await EmbedProtocol.ReadMessageAsync(ms, null, Ct);

        Assert.Equal(EmbedMessageKind.Request, m!.Value.Kind);
        var tensor = new float[EmbedProtocol.TensorLength];
        Assert.Equal(41u, EmbedProtocol.DecodeRequest(m.Value, tensor));
        Assert.Equal(7f, tensor[0]);
        Assert.Equal(8f, tensor[^1]);
        Assert.Equal(ms.Length, ms.Position);   // 余りを読まない・残さない
    }

    [Fact]
    public async Task A_response_and_a_failure_round_trip()
    {
        var vector = new float[EmbedProtocol.VectorLength];
        for (int i = 0; i < vector.Length; i++) vector[i] = i * 0.5f;
        var ms = new MemoryStream();
        await EmbedProtocol.WriteResponseAsync(ms, 9, vector, Ct);
        await EmbedProtocol.WriteFailureAsync(ms, 10, EmbedFailureKind.RunFailed, "Run の失敗(テスト)", Ct);
        ms.Position = 0;

        (uint seq, float[] got) = EmbedProtocol.DecodeResponse((await EmbedProtocol.ReadMessageAsync(ms, null, Ct))!.Value);
        Assert.Equal(9u, seq);
        Assert.Equal(vector, got);
        (uint fseq, EmbedFailureKind kind, string message) = EmbedProtocol.DecodeFailure((await EmbedProtocol.ReadMessageAsync(ms, null, Ct))!.Value);
        Assert.Equal(10u, fseq);
        Assert.Equal(EmbedFailureKind.RunFailed, kind);
        Assert.Equal("Run の失敗(テスト)", message);
        Assert.Null(await EmbedProtocol.ReadMessageAsync(ms, null, Ct));   // きれいな EOF は null
    }

    [Fact]
    public async Task A_failure_message_longer_than_the_limit_is_cut_not_rejected_by_the_writer()
    {
        var ms = new MemoryStream();
        await EmbedProtocol.WriteFailureAsync(ms, 1, EmbedFailureKind.Internal, new string('あ', 10000), Ct);
        ms.Position = 0;
        (_, _, string message) = EmbedProtocol.DecodeFailure((await EmbedProtocol.ReadMessageAsync(ms, null, Ct))!.Value);
        Assert.True(Encoding.UTF8.GetByteCount(message) <= EmbedProtocol.MaxFailureMessageBytes);
        Assert.StartsWith("あああ", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_empty_stream_is_a_clean_end_but_a_cut_header_or_body_is_a_violation()
    {
        Assert.Null(await ReadAsync([]));
        await Assert.ThrowsAsync<EmbedProtocolException>(() => ReadAsync(Header(EmbedProtocol.Magic, 3, EmbedProtocol.ResponseBodyLength)[..5]));

        // 頭だけで、本体が無い
        await Assert.ThrowsAsync<EmbedProtocolException>(() => ReadAsync(Header(EmbedProtocol.Magic, 3, EmbedProtocol.ResponseBodyLength)));

        // 本体の途中で切れた
        byte[] full = Header(EmbedProtocol.Magic, 3, EmbedProtocol.ResponseBodyLength);
        byte[] cut = new byte[full.Length + 100];
        full.CopyTo(cut, 0);
        await Assert.ThrowsAsync<EmbedProtocolException>(() => ReadAsync(cut));
    }

    [Theory]
    [InlineData(0u, (byte)3, 4612u)]                  // magic が違う
    [InlineData(EmbedProtocol.Magic, (byte)0, 10u)]   // 知らない種類
    [InlineData(EmbedProtocol.Magic, (byte)99, 10u)]
    [InlineData(EmbedProtocol.Magic, (byte)3, 4611u)] // Response の長さが合わない
    [InlineData(EmbedProtocol.Magic, (byte)2, 8u)]    // Request の長さが合わない
    [InlineData(EmbedProtocol.Magic, (byte)1, 1u)]    // Hello が短すぎる
    [InlineData(EmbedProtocol.Magic, (byte)1, 65537u)]// Hello が上限を超える
    [InlineData(EmbedProtocol.Magic, (byte)4, 3u)]    // Failure が短すぎる
    [InlineData(EmbedProtocol.Magic, (byte)4, 100000u)]
    public async Task A_header_that_breaks_the_agreement_is_rejected_before_any_body_is_read(uint magic, byte kind, uint length)
    {
        await Assert.ThrowsAsync<EmbedProtocolException>(() => ReadAsync(Header(magic, kind, length)));
    }

    [Fact]
    public async Task A_scratch_buffer_is_reused_when_it_is_large_enough_and_replaced_when_it_is_not()
    {
        var ms = new MemoryStream();
        await EmbedProtocol.WriteResponseAsync(ms, 1, new float[EmbedProtocol.VectorLength], Ct);
        byte[] big = new byte[EmbedProtocol.ResponseBodyLength + 10];
        ms.Position = 0;
        Assert.Same(big, (await EmbedProtocol.ReadMessageAsync(ms, big, Ct))!.Value.Buffer);
        ms.Position = 0;
        Assert.NotSame(big[..10], (await EmbedProtocol.ReadMessageAsync(ms, big[..10], Ct))!.Value.Buffer);
    }

    [Fact]
    public void A_body_of_the_wrong_length_or_a_bad_failure_is_rejected_when_decoding()
    {
        var wrongKind = new EmbedMessage(EmbedMessageKind.Hello, new byte[10], 10);
        Assert.Throws<EmbedProtocolException>(() => EmbedProtocol.DecodeRequest(wrongKind, new float[EmbedProtocol.TensorLength]));
        Assert.Throws<EmbedProtocolException>(() => EmbedProtocol.DecodeResponse(wrongKind));
        Assert.Throws<EmbedProtocolException>(() => EmbedProtocol.DecodeFailure(wrongKind));
    }

    // ---- あいさつ

    private static SelectedGpu Gpu() => new("Fake GPU", 0x1234L, 1, 8UL * 1024 * 1048576UL, "32.0.1");

    private static EmbedHello OkHello() => EmbedHello.Ok(
        new SelfCheckReport(true, "1.24.4", [new LoadedModule("DirectML.dll", @"C:\app\DirectML.dll", "1.15.4")], []),
        Gpu(),
        new Dictionary<string, string> { ["dml.device_id"] = "1" });

    [Fact]
    public void An_ok_hello_round_trips_with_the_self_check_gpu_and_settings()
    {
        EmbedHello back = EmbedHello.Parse(OkHello().ToJson());

        Assert.Equal(EmbedHelloResult.Ok, back.Result);
        Assert.Equal(1, back.Protocol);
        Assert.True(back.SelfCheck!.Passed);
        Assert.Equal("1.24.4", back.SelfCheck.OrtVersion);
        Assert.Equal("DirectML.dll", back.SelfCheck.Modules[0].Name);
        Assert.Equal("Fake GPU", back.Gpu!.Name);
        Assert.Equal(0x1234L, back.Gpu.Luid);
        Assert.Equal(8UL * 1024 * 1048576UL, back.Gpu.DedicatedBytes);
        Assert.Equal("1", back.Settings!["dml.device_id"]);
        Assert.Equal(OkHello().Identity(), back.Identity());
    }

    [Fact]
    public void The_identity_changes_with_the_gpu_the_ort_version_and_the_directml_module()
    {
        string baseline = OkHello().Identity();
        EmbedHello otherGpu = EmbedHello.Ok(OkHello().SelfCheck!, Gpu() with { Luid = 0x9999L }, OkHello().Settings!);
        EmbedHello otherOrt = EmbedHello.Ok(OkHello().SelfCheck! with { OrtVersion = "1.25.0" }, Gpu(), OkHello().Settings!);
        EmbedHello otherDml = EmbedHello.Ok(OkHello().SelfCheck! with { Modules = [new LoadedModule("DirectML.dll", @"C:\app\DirectML.dll", "1.15.5")] }, Gpu(), OkHello().Settings!);
        Assert.NotEqual(baseline, otherGpu.Identity());
        Assert.NotEqual(baseline, otherOrt.Identity());
        Assert.NotEqual(baseline, otherDml.Identity());
    }

    [Fact]
    public void An_unusable_and_a_failed_hello_round_trip_with_their_kind_and_message()
    {
        EmbedHello u = EmbedHello.Parse(EmbedHello.Unusable(EmbedFailureKinds.GpuUnavailable, "GPU が無い(テスト)").ToJson());
        Assert.Equal(EmbedHelloResult.Unusable, u.Result);
        Assert.Equal(EmbedFailureKinds.GpuUnavailable, u.FailureKind);
        Assert.Equal("GPU が無い(テスト)", u.Message);

        EmbedHello f = EmbedHello.Parse(EmbedHello.Failed("作れなかった(テスト)").ToJson());
        Assert.Equal(EmbedHelloResult.Failed, f.Result);
        Assert.Equal(EmbedFailureKinds.CreateFailed, f.FailureKind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"protocol":1,"result":"maybe"}""")]
    [InlineData("""{"protocol":1,"result":"unusable","message":"x","failure_kind":"unknown_kind"}""")]
    [InlineData("""{"protocol":1,"result":"unusable"}""")]
    [InlineData("""{"protocol":1,"result":"ok"}""")]
    public void A_hello_that_breaks_the_agreement_is_rejected(string json)
    {
        Assert.Throws<EmbedProtocolException>(() => EmbedHello.Parse(Encoding.UTF8.GetBytes(json)));
    }

    // ---- GPU の一覧(--list-gpu)

    [Fact]
    public void A_gpu_inspection_round_trips_and_the_dxgi_index_is_not_carried()
    {
        var inspection = new GpuInspection(new GpuSelection(Gpu(), GpuSelectionFailure.None, "選んだ(テスト)"), ["#0 Fake GPU", "#1 Another"]);

        GpuInspection back = GpuListJson.Read(GpuListJson.Write(inspection));

        Assert.True(back.Selection.Succeeded);
        Assert.Equal("Fake GPU", back.Selection.Gpu!.Name);
        Assert.Equal(0x1234L, back.Selection.Gpu.Luid);
        Assert.Equal(GpuJson.NoDxgiIndex, back.Selection.Gpu.DxgiIndex);
        Assert.Equal(inspection.AdapterLines, back.AdapterLines);
        Assert.Null(back.Selection.Error);
    }

    [Fact]
    public void A_gpu_without_a_dxgi_index_is_described_without_a_dxgi_number()
    {
        // --list-gpu で読み戻した GPU には、DXGI の番号が無い(-1 の番兵)。文に「DXGI #-1」と出さない
        SelectedGpu without = Gpu() with { DxgiIndex = GpuJson.NoDxgiIndex };
        Assert.DoesNotContain("DXGI", without.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("-1", without.ToString(), StringComparison.Ordinal);
        Assert.Contains("LUID", without.ToString(), StringComparison.Ordinal);
        Assert.Contains("DXGI #0", (without with { DxgiIndex = 0 }).ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_failed_selection_round_trips_with_its_reason()
    {
        var inspection = new GpuInspection(new GpuSelection(null, GpuSelectionFailure.OnlyIntegratedGpu, "GPU が見つからない(テスト)"), []);
        GpuInspection back = GpuListJson.Read(GpuListJson.Write(inspection));
        Assert.False(back.Selection.Succeeded);
        Assert.Equal(GpuSelectionFailure.OnlyIntegratedGpu, back.Selection.Failure);
        Assert.Equal("GPU が見つからない(テスト)", back.Selection.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("""{"protocol":2,"failure":"None","message":"","selected":null,"adapter_lines":[]}""")]
    [InlineData("""{"protocol":1,"failure":"Nope","message":"","selected":null,"adapter_lines":[]}""")]
    [InlineData("""{"protocol":1,"failure":"None","message":"","selected":null,"adapter_lines":[]}""")]
    public void A_gpu_list_that_breaks_the_agreement_is_rejected(string json)
    {
        Assert.Throws<EmbedProtocolException>(() => GpuListJson.Read(json));
    }
}
