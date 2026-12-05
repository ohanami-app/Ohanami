using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ohanami.Core.Embedding;
using Ohanami.Core.Embedding.Child;
using Ohanami.Core.Indexing;
using Ohanami.Core.Models;
using Ohanami.Core.Native;
using Ohanami.Core.Tests.Data;
using Ohanami.Core.Tests.Indexing;
using Ohanami.Core.Tests.Scanning;
using Xunit;

namespace Ohanami.Core.Tests.Embedding.Child;

/// <summary>
/// 画像の埋め込みの子プロセス(親の側の <see cref="ChildEmbedder"/>)を、偽の子(tests/Ohanami.FakeEmbedder)で確かめる。実際に別のプロセスを起こす
/// (GPU もモデルも要らない)。偽の子の動きは環境変数 OHANAMI_FAKE_EMBEDDER で指定する。
/// </summary>
public sealed class FakeChildTests : IDisposable
{
    private readonly TempDirectory _tmp = new();
    private readonly TestLog _log = new();

    public void Dispose() => _tmp.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string FakeExe => Path.Combine(AppContext.BaseDirectory, "Ohanami.FakeEmbedder.exe");

    private static float[] Tensor(float first = 0f)
    {
        var t = new float[EmbedProtocol.TensorLength];
        t[0] = first;
        return t;
    }

    /// <summary>偽の子の起こし方。待ちの上限は短くして、固まる子のテストを速くする。</summary>
    private EmbedChildLaunch Launch(string spec, bool marker = false, int helloMs = 20000, int requestMs = 20000)
    {
        var env = new Dictionary<string, string> { ["OHANAMI_FAKE_EMBEDDER"] = spec };
        if (marker) env["OHANAMI_FAKE_EMBEDDER_MARKER"] = _tmp.File("marker");
        return new EmbedChildLaunch(FakeExe, _tmp.File("visual.onnx"), TimeSpan.FromMilliseconds(helloMs), TimeSpan.FromMilliseconds(requestMs), env)
        {
            KillWait = TimeSpan.FromSeconds(10),
        };
    }

    /// <summary>偽の子が答えるベクトル(1 + i + テンソルの先頭)を、親の側で正規化したもの。</summary>
    private static float[] Expected(float first)
    {
        var v = new float[EmbedProtocol.VectorLength];
        for (int i = 0; i < v.Length; i++) v[i] = 1f + i + first;
        return Embeddings.L2Normalize(v);
    }

    // ---- 起動とあいさつ

    [Fact]
    public async Task An_ok_child_greets_answers_and_stops()
    {
        ChildEmbedder embedder = await ChildEmbedder.CreateAsync(Launch("ok"), _log, Ct);
        try
        {
            Assert.True(embedder.IsAlive);
            Assert.Equal(1, embedder.ChildProtocol);
            Assert.Equal("Fake GPU", embedder.Gpu!.Name);
            Assert.True(embedder.SelfCheck!.Passed);
            Assert.Equal("0", embedder.ExecutionSettings!["dml.device_id"]);

            float[] a = await embedder.EmbedAsync(Tensor(3f), "h1", Ct);
            Assert.Equal(Expected(3f), a);
            float[] b = await embedder.EmbedAsync(Tensor(5f), "h2", Ct);
            Assert.Equal(Expected(5f), b);
            Assert.Contains(_log.Messages, m => m.Contains("画像の埋め込みの子を起動した", StringComparison.Ordinal));
        }
        finally
        {
            await embedder.StopAsync();
            embedder.Dispose();
        }
        Assert.False(embedder.IsAlive);
        // 子の標準エラーは、ログに流れる(流れる速さは決まっていないので、止めて、残りを読み切ったあとに見る)
        Assert.Contains(_log.Messages, m => m.Contains("fake: 要求 2 枚目", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_child_that_dies_before_the_greeting_fails_the_first_start_as_a_fatal_error()
    {
        var e = await Assert.ThrowsAsync<NativeRuntimeException>(() => ChildEmbedder.CreateAsync(Launch("die-before-hello"), _log, Ct));
        Assert.Contains("準備できなかった", e.Message, StringComparison.Ordinal);
        Assert.Contains("7", e.Message, StringComparison.Ordinal);   // 終了コードが理由に入る
    }

    [Fact]
    public async Task A_child_that_never_greets_is_killed_when_the_greeting_deadline_passes()
    {
        var sw = Stopwatch.StartNew();
        var e = await Assert.ThrowsAsync<NativeRuntimeException>(() => ChildEmbedder.CreateAsync(Launch("hang-hello", helloMs: 500), _log, Ct));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"待ちが長すぎる: {sw.Elapsed}");
        Assert.Contains("あいさつ", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("files_missing", NativeFailureKind.FilesMissing)]
    [InlineData("gpu_unavailable", NativeFailureKind.GpuUnavailable)]
    [InlineData("self_check_failed", NativeFailureKind.SelfCheckFailed)]
    [InlineData("model_invalid", NativeFailureKind.Other)]
    public async Task A_child_that_says_it_cannot_be_used_reports_the_reason_and_its_kind(string kind, NativeFailureKind expected)
    {
        var e = await Assert.ThrowsAsync<NativeRuntimeException>(() => ChildEmbedder.CreateAsync(Launch("unusable:" + kind), _log, Ct));
        Assert.Contains("偽の子: 使えない", e.Message, StringComparison.Ordinal);
        Assert.Equal(expected, e.Kind);
    }

    // ---- 子の終わり方の記録(ADR 0053): 使えないというあいさつを送って決めた終わり方(ExitNotUsable)は、異常な終わりとして残さない

    [Theory]
    [InlineData("unusable:gpu_unavailable")]      // 使えない(待っても直らない)というあいさつを送って、終了コード 10 で終わる
    [InlineData("hello-failed-then-ok")]          // 作れなかったというあいさつを送って、終了コード 10 で終わる(最初の子)
    public async Task A_child_that_sent_a_not_usable_greeting_and_exits_with_the_not_usable_code_is_not_logged_as_an_abnormal_exit(string spec)
    {
        await Assert.ThrowsAnyAsync<Exception>(() => ChildEmbedder.CreateAsync(Launch(spec, marker: true), _log, Ct));
        // 始めの失敗では、子を止めてから戻る(止めるのは、終わりの記録を書き終えるまで待つ)。それでも書かれていないことを見るので、少し待って、もう一度見る
        await Task.Delay(500, Ct);
        AssertNoAbnormalExitLogged();
    }

    [Fact]
    public async Task A_child_that_exits_with_the_not_usable_code_before_the_greeting_is_logged_as_an_abnormal_exit_before_the_greeting()
    {
        await Assert.ThrowsAsync<NativeRuntimeException>(() => ChildEmbedder.CreateAsync(Launch("die-before-hello:10"), _log, Ct));
        Assert.True(await IndexingFixture.WaitUntilAsync(() => _log.Messages.Any(m => m.Contains("異常に終了した", StringComparison.Ordinal))));
        string line = Assert.Single(_log.Messages, m => m.Contains("異常に終了した", StringComparison.Ordinal));
        Assert.Contains("終了コード 0x0000000A", line, StringComparison.Ordinal);
        Assert.Contains("段: " + ChildStages.BeforeHello, line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_child_that_dies_before_the_greeting_with_another_code_is_still_logged_as_an_abnormal_exit()
    {
        await Assert.ThrowsAsync<NativeRuntimeException>(() => ChildEmbedder.CreateAsync(Launch("die-before-hello"), _log, Ct));
        Assert.True(await IndexingFixture.WaitUntilAsync(() => _log.Messages.Any(m => m.Contains("異常に終了した", StringComparison.Ordinal))));
        Assert.Contains(_log.Messages, m => m.Contains("終了コード 0x00000007", StringComparison.Ordinal) && m.Contains("段: " + ChildStages.BeforeHello, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cancelling_while_waiting_for_the_greeting_kills_the_child()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task<ChildEmbedder> start = ChildEmbedder.CreateAsync(Launch("hang-hello"), _log, cts.Token);
        Assert.True(await IndexingFixture.WaitUntilAsync(() => _log.Messages.Any(m => m.Contains("画像の埋め込みの子を起動した", StringComparison.Ordinal))));
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(TimeSpan.FromSeconds(10), Ct));
    }

    [Fact]
    public async Task A_missing_executable_is_a_fatal_error_that_names_the_file()
    {
        EmbedChildLaunch launch = Launch("ok") with { ExePath = _tmp.File("Ohanami.Embedder.exe") };
        var e = await Assert.ThrowsAsync<NativeRuntimeException>(() => ChildEmbedder.CreateAsync(launch, _log, Ct));
        Assert.Contains("Ohanami.Embedder.exe", e.Message, StringComparison.Ordinal);
        Assert.Equal(NativeFailureKind.FilesMissing, e.Kind);
    }

    // ---- 要求の異常

    [Fact]
    public async Task A_child_that_dies_in_the_middle_of_a_request_is_an_anomaly_and_is_not_alive_afterwards()
    {
        ChildEmbedder embedder = await ChildEmbedder.CreateAsync(Launch("die-always-mid-request"), _log, Ct);
        try
        {
            var e = await Assert.ThrowsAsync<EmbedAnomalyException>(() => embedder.EmbedAsync(Tensor(), "h", Ct));
            Assert.Contains("9", e.Message, StringComparison.Ordinal);   // 終了コード
            Assert.False(embedder.IsAlive);
        }
        finally { await embedder.StopAsync(); embedder.Dispose(); }
    }

    [Fact]
    public async Task A_child_that_does_not_answer_is_killed_when_the_request_deadline_passes()
    {
        ChildEmbedder embedder = await ChildEmbedder.CreateAsync(Launch("hang", requestMs: 500), _log, Ct);
        try
        {
            var sw = Stopwatch.StartNew();
            var e = await Assert.ThrowsAsync<EmbedAnomalyException>(() => embedder.EmbedAsync(Tensor(), "h", Ct));
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"待ちが長すぎる: {sw.Elapsed}");
            Assert.Contains("返らなかった", e.Message, StringComparison.Ordinal);
            Assert.False(embedder.IsAlive);
        }
        finally { await embedder.StopAsync(); embedder.Dispose(); }
        AssertNoAbnormalExitLogged();   // こちらから kill した終わりは、異常な終わりとして残さない(ADR 0053)
    }

    /// <summary>
    /// 「子プロセスが異常に終了した」の記録(終了コード・段・標準エラーの末尾)が無いこと。こちらから kill した子の終了コード(-1)は、残さない。
    /// 記録は、終わりを見てから非同期で書くので、子を止めて(<c>StopAsync</c> は記録を書き終えるまで待つ)から呼ぶ。
    /// </summary>
    private void AssertNoAbnormalExitLogged() =>
        Assert.DoesNotContain(_log.Messages, m => m.Contains("異常に終了した", StringComparison.Ordinal));

    [Fact]
    public async Task A_slow_child_within_the_deadline_still_succeeds()
    {
        ChildEmbedder embedder = await ChildEmbedder.CreateAsync(Launch("slow:400"), _log, Ct);
        try
        {
            Assert.Equal(Expected(1f), await embedder.EmbedAsync(Tensor(1f), "h", Ct));
            Assert.True(embedder.IsAlive);
        }
        finally { await embedder.StopAsync(); embedder.Dispose(); }
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("wrong-seq")]
    [InlineData("run-failed:1")]
    public async Task An_answer_that_breaks_the_protocol_or_reports_a_failed_run_is_an_anomaly(string spec)
    {
        ChildEmbedder embedder = await ChildEmbedder.CreateAsync(Launch(spec), _log, Ct);
        try
        {
            await Assert.ThrowsAsync<EmbedAnomalyException>(() => embedder.EmbedAsync(Tensor(), "h", Ct));
            Assert.False(embedder.IsAlive);
        }
        finally { await embedder.StopAsync(); embedder.Dispose(); }
    }

    [Fact]
    public async Task Cancelling_a_request_kills_the_child_and_throws_OperationCanceledException()
    {
        ChildEmbedder embedder = await ChildEmbedder.CreateAsync(Launch("hang"), _log, Ct);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            Task<float[]> request = embedder.EmbedAsync(Tensor(), "h", cts.Token);
            await Task.Delay(300, Ct);
            await cts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(TimeSpan.FromSeconds(10), Ct));
            Assert.False(embedder.IsAlive);
        }
        finally { await embedder.StopAsync(); embedder.Dispose(); }
        AssertNoAbnormalExitLogged();
    }

    // ---- 起こし直し

    [Fact]
    public async Task After_an_anomaly_a_restarted_child_in_the_same_environment_succeeds()
    {
        ChildEmbedder embedder = await ChildEmbedder.CreateAsync(Launch("die-once-mid-request", marker: true), _log, Ct);
        try
        {
            await Assert.ThrowsAsync<EmbedAnomalyException>(() => embedder.EmbedAsync(Tensor(), "h", Ct));
            Assert.False(embedder.IsAlive);

            await embedder.RestartAsync(Ct);

            Assert.True(embedder.IsAlive);
            Assert.Equal(Expected(2f), await embedder.EmbedAsync(Tensor(2f), "h", Ct));
            Assert.Contains(_log.Messages, m => m.Contains(ChildEmbedder.RestartedLogMessage, StringComparison.Ordinal));
        }
        finally { await embedder.StopAsync(); embedder.Dispose(); }
    }

    [Fact]
    public async Task A_restarted_child_in_a_different_environment_is_a_fatal_error_and_is_stopped()
    {
        ChildEmbedder embedder = await ChildEmbedder.CreateAsync(Launch("greeting-differs", marker: true), _log, Ct);
        try
        {
            await embedder.EmbedAsync(Tensor(), "h", Ct);

            var e = await Assert.ThrowsAsync<NativeRuntimeException>(() => embedder.RestartAsync(Ct));

            Assert.Contains("最初の子と違う", e.Message, StringComparison.Ordinal);
            Assert.False(embedder.IsAlive);
            // 両方の環境をログに残す
            Assert.Contains(_log.Messages, m => m.Contains("最初:", StringComparison.Ordinal) && m.Contains("00000001", StringComparison.Ordinal));
            Assert.Contains(_log.Messages, m => m.Contains("今回:", StringComparison.Ordinal) && m.Contains("00000002", StringComparison.Ordinal));
        }
        finally { await embedder.StopAsync(); embedder.Dispose(); }
    }

    [Fact]
    public async Task A_failed_first_start_can_be_followed_by_a_successful_one()
    {
        await Assert.ThrowsAsync<NativeRuntimeException>(() => ChildEmbedder.CreateAsync(Launch("hello-failed-then-ok", marker: true), _log, Ct));
        ChildEmbedder embedder = await ChildEmbedder.CreateAsync(Launch("hello-failed-then-ok", marker: true), _log, Ct);
        try { Assert.True(embedder.IsAlive); }
        finally { await embedder.StopAsync(); embedder.Dispose(); }
    }

    [Fact]
    public async Task Stopping_kills_a_child_that_ignores_the_closed_pipe_and_can_be_repeated()
    {
        ChildEmbedder embedder = await ChildEmbedder.CreateAsync(Launch("ignore-eof"), _log, Ct);
        await embedder.EmbedAsync(Tensor(), "h", Ct);
        var sw = Stopwatch.StartNew();
        await embedder.StopAsync();
        await embedder.StopAsync();   // 2 回目は何もしない
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"止めるのが遅い: {sw.Elapsed}");
        Assert.False(embedder.IsAlive);
        embedder.Dispose();
    }

    // ---- 実行の流れ(EmbedRunner + Indexer)の中で

    private async Task<(Indexer Indexer, IndexingFixture Fx)> NewIndexerAsync(string spec, bool marker, int images)
    {
        var fx = new IndexingFixture();
        await fx.AddImagesAsync(images);
        EmbedChildLaunch launch = Launch(spec, marker, requestMs: 5000);
        var factory = new ChildEmbedderFactory(ModelCatalog.Current, ModelCatalog.Name, launch, Task.CompletedTask, fx.Log);
        var runner = new EmbedRunner(fx.Scan.Db, factory, fx.Preprocessor, fx.Scan.Time, fx.Log, null, IndexingFixture.NoWait);
        return (new Indexer(fx.Scan.Db, fx.Scan.Scanner, [runner], fx.Scan.Time, "test-1.0", fx.Log), fx);
    }

    [Fact]
    public async Task A_child_that_dies_once_costs_nothing_the_job_restarts_it_and_finishes_every_image()
    {
        (Indexer indexer, IndexingFixture fx) = await NewIndexerAsync("die-once-mid-request", marker: true, images: 3);
        using (fx)
        {
            await indexer.StartAsync([JobKind.Embed], Ct);
            await indexer.StopAsync();

            Assert.Equal(new StageSummary(Stage.Embed, 0, 3, 0, 0), indexer.State.Stages.Single());
            Assert.Equal(3, fx.Count("SELECT count(*) FROM image_vectors"));
            Assert.Contains(fx.Log.Messages, m => m.Contains("画像の埋め込みの子を起こし直した", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task A_child_that_always_dies_stops_the_job_after_three_failed_images_and_leaves_no_child_behind()
    {
        (Indexer indexer, IndexingFixture fx) = await NewIndexerAsync("die-always-mid-request", marker: false, images: 5);
        using (fx)
        {
            await indexer.StartAsync([JobKind.Embed], Ct);

            IndexState state = indexer.State;
            Assert.Equal(IndexRunState.Failed, state.Run);
            Assert.Contains("3 枚続けて異常", state.LastError, StringComparison.Ordinal);
            Assert.NotEqual(EnginePhase.Failed, state.Engine.Phase);
            Assert.Equal(new StageSummary(Stage.Embed, 2, 0, 3, 0), state.Stages.Single());
            await indexer.StopAsync();
        }
    }
}
