using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ohanami.Core.Indexing;
using Ohanami.Core.Tests.Scanning;
using Xunit;

namespace Ohanami.Core.Tests.Indexing;

/// <summary>
/// 子プロセスの異常の扱い(<see cref="EmbedRunner"/> の「異常の数え方」。ADR 0056)。偽の埋め込み器に <see cref="EmbedAnomalyException"/> を投げさせて確かめる。
/// 偽の子そのもの(死ぬ・固まる・でたらめを返す)は、子プロセスの実物でのテスト(Embedding/Child)が確かめる。
/// </summary>
public sealed class EmbedChildFailureTests
{
    private static readonly JobKind[] Embed = [JobKind.Embed];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EmbedAnomalyException Anomaly() => new("子が応答しない(テスト)");

    [Fact]
    public async Task The_first_anomaly_stops_the_child_waits_restarts_it_and_retries_the_same_image()
    {
        using var fx = new IndexingFixture(new EmbedBackoff(TimeSpan.FromMilliseconds(300), TimeSpan.Zero, 3));
        await fx.AddImagesAsync(3);
        var states = new List<IndexState>();
        fx.Indexer.StateChanged += s => { lock (states) states.Add(s); };
        fx.Factory.EmbedBehavior = (index, tensor) => index == 2 ? throw Anomaly() : OneHot(tensor);
        // やり直し(3 回目の Embed)は、Recovering の通知が出たあとにする。状態の通知は間引かれ(間引きの待ちは実時間のタイマー)、
        // やり直しが先に Ready を報告すると Recovering は 1 度も通知されない。負荷でタイマーが遅れても、通知を待ってから進める
        fx.Factory.OnEmbed = index =>
        {
            if (index != 3) return;
            Assert.True(SpinWait.SpinUntil(() => { lock (states) return states.Any(s => s.Engine.Phase == EnginePhase.Recovering); }, 30_000), "Recovering の通知が出なかった");
        };

        await fx.Indexer.StartAsync(Embed, Ct);

        Assert.Equal(IndexRunState.Waiting, fx.Indexer.State.Run);
        Assert.Equal(new StageSummary(Stage.Embed, 0, 3, 0, 0), fx.Summary());
        Assert.Equal(4, fx.Factory.EmbedCount);           // 2 枚目を 2 回
        Assert.Equal(2, fx.Factory.Last!.StopCount);      // 異常のときと、実行の終わりの資源の解放
        Assert.Equal(1, fx.Factory.Last.RestartCount);
        Assert.Contains(fx.Log.Messages, m => m.StartsWith("WARN ", StringComparison.Ordinal) && m.Contains("異常(1 回目)", StringComparison.Ordinal) && m.Contains("子が応答しない", StringComparison.Ordinal));
        lock (states)
        {
            // やり直しの前に、Recovering の通知が出ている。理由が付く
            Assert.Contains(states, s => s.Engine.Phase == EnginePhase.Recovering && s.Engine.Message!.Contains("子が応答しない", StringComparison.Ordinal));
            Assert.Equal(EnginePhase.NotCreated, fx.Indexer.State.Engine.Phase);   // 空けたので
        }
    }

    [Fact]
    public async Task The_second_anomaly_on_the_same_image_marks_it_failed_and_the_next_image_starts_over()
    {
        using var fx = new IndexingFixture();
        await fx.AddImagesAsync(3);
        fx.Factory.EmbedBehavior = (index, tensor) => index is 1 or 2 ? throw Anomaly() : OneHot(tensor);

        await fx.Indexer.StartAsync(Embed, Ct);

        Assert.Equal(IndexRunState.Waiting, fx.Indexer.State.Run);
        Assert.Equal(new StageSummary(Stage.Embed, 0, 2, 1, 0), fx.Summary());
        Assert.Equal(2, fx.Count("SELECT count(*) FROM image_vectors"));
        Assert.Contains("子プロセスの異常で埋め込めなかった", fx.Scan.Text("SELECT error FROM stage_status WHERE status = 'failed'")!, StringComparison.Ordinal);
        Assert.Equal(3, fx.Factory.Last!.StopCount);      // 異常 2 回と、実行の終わりの資源の解放
        Assert.Equal(2, fx.Factory.Last.RestartCount);    // 異常のあとの次の画像の前に、起こし直す
    }

    [Fact]
    public async Task Three_failed_images_in_a_row_stop_the_job_without_failing_the_engine()
    {
        using var fx = new IndexingFixture();
        await fx.AddImagesAsync(5);
        fx.Factory.EmbedBehavior = (_, _) => throw Anomaly();

        await fx.Indexer.StartAsync(Embed, Ct);

        IndexState state = fx.Indexer.State;
        Assert.Equal(IndexRunState.Failed, state.Run);
        Assert.Contains("3 枚続けて異常", state.LastError, StringComparison.Ordinal);
        Assert.NotEqual(EnginePhase.Failed, state.Engine.Phase);       // 準備の失敗ではない。次の Start でやり直せる
        Assert.Equal(new StageSummary(Stage.Embed, 2, 0, 3, 0), fx.Summary());
        Assert.Equal(6, fx.Factory.EmbedCount);                        // 3 枚 × 2 回。4 枚目には進まない
        Assert.Equal(1, fx.Factory.DisposeCount);
        Assert.Contains(fx.Log.Messages, m => m.StartsWith("ERROR ", StringComparison.Ordinal) && m.Contains("3 枚続けて異常", StringComparison.Ordinal));

        // 直ったら、残りの 2 枚だけが処理される(failed の 3 枚は自動では再試行しない)
        fx.Factory.EmbedBehavior = null;
        await fx.Indexer.StartAsync(Embed, Ct);
        Assert.Equal(IndexRunState.Waiting, fx.Indexer.State.Run);
        Assert.Equal(new StageSummary(Stage.Embed, 0, 2, 3, 0), fx.Summary());
    }

    [Fact]
    public async Task A_success_resets_the_count_so_failures_that_are_not_in_a_row_do_not_stop_the_job()
    {
        using var fx = new IndexingFixture();
        await fx.AddImagesAsync(5);
        // 画像 0: 1・2 回目が異常(failed)。画像 1: 3 回目が成功。画像 2: 4・5 回目が異常。画像 3: 6 回目が成功。画像 4: 7・8 回目が異常
        fx.Factory.EmbedBehavior = (index, tensor) => index is 1 or 2 or 4 or 5 or 7 or 8 ? throw Anomaly() : OneHot(tensor);

        await fx.Indexer.StartAsync(Embed, Ct);

        Assert.Equal(IndexRunState.Waiting, fx.Indexer.State.Run);
        Assert.Equal(new StageSummary(Stage.Embed, 0, 2, 3, 0), fx.Summary());
    }

    [Fact]
    public async Task Cancelling_during_the_wait_ends_the_run_as_cancelled_and_leaves_the_image_unprocessed()
    {
        using var fx = new IndexingFixture();
        await fx.AddImagesAsync(3);
        var runner = new EmbedRunner(fx.Scan.Db, fx.Factory, fx.Preprocessor, fx.Scan.Time, fx.Log, null, new EmbedBackoff(TimeSpan.FromHours(1), TimeSpan.Zero, 3));
        fx.Factory.EmbedBehavior = (index, tensor) => index == 2 ? throw Anomaly() : OneHot(tensor);
        var run = new RunRecorder(fx.Scan.Db, JobKind.Embed, "test-1.0", fx.Scan.Time);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        Task<RunEnd> task = runner.RunAsync(run, () => false, cts.Token);
        Assert.True(await IndexingFixture.WaitUntilAsync(() => fx.Factory.Last is { StopCount: >= 1 }));   // 異常で止めて、1 時間の待ちに入った
        await cts.CancelAsync();
        RunEnd end = await task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(RunEnd.Cancelled, end);
        Assert.Equal(new StageSummary(Stage.Embed, 2, 1, 0, 0), fx.Summary());   // 異常になった画像は、未処理のまま
        await runner.ReleaseAsync();
    }

    [Fact]
    public async Task A_child_that_cannot_be_restarted_is_a_fatal_error_and_is_not_counted_as_a_failed_image()
    {
        using var fx = new IndexingFixture();
        await fx.AddImagesAsync(3);
        fx.Factory.EmbedBehavior = (index, tensor) => index == 2 ? throw Anomaly() : OneHot(tensor);
        fx.Factory.RestartFailure = new NativeRuntimeException("起こし直した子の環境が最初と違う(テスト)");

        await fx.Indexer.StartAsync(Embed, Ct);

        IndexState state = fx.Indexer.State;
        Assert.Equal(IndexRunState.Failed, state.Run);
        Assert.Equal(EnginePhase.Failed, state.Engine.Phase);
        Assert.Contains("環境が最初と違う", state.LastError, StringComparison.Ordinal);
        Assert.Equal(new StageSummary(Stage.Embed, 2, 1, 0, 0), fx.Summary());   // failed にしていない
    }

    private static float[] OneHot(float[] tensor)
    {
        var v = new float[1152];
        v[(int)tensor[0]] = 1f;
        return v;
    }
}
