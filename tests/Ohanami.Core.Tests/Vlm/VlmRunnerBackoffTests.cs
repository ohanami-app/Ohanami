using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Ohanami.Core.Embedding.Child;
using Ohanami.Core.Gpu;
using Ohanami.Core.Indexing;
using Ohanami.Core.Native;
using Ohanami.Core.Tests.Data;
using Ohanami.Core.Vlm;
using Xunit;

namespace Ohanami.Core.Tests.Vlm;

/// <summary>
/// VlmRunner の、サーバの異常のあとの待ちとやり直し(1 つ目: 長く待って同じ画像をやり直す / 2 つ目: 短く待って failed / 3 枚続いたら止める。
/// <see cref="EmbedBackoff"/>)、起動の失敗の数え方(許可の種類だけ数える。実行の頭の最初の起動は数えない)、GPU の選択と <c>--list-devices</c> との結びつき、
/// <c>runs.runtime_json</c> の方式・GPU・デバイスの指定。待ちは実際の時計で測る(短い値で、下限だけを確かめる)。
/// </summary>
public sealed class VlmRunnerBackoffTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int Started(VlmFixture fx) => fx.Log.Messages.Count(m => m.Contains("llama-server を起動した", StringComparison.Ordinal));

    private static int Kills(VlmFixture fx) => fx.Log.Messages.Count(m => m.Contains("llama-server を kill して起動し直す", StringComparison.Ordinal));

    private const string Rtx = "Vulkan0: NVIDIA GeForce RTX 3070 (8017 MiB, 7240 MiB free)";

    // ------------------------------------------------------------------ 待ち

    [Fact]
    public async Task The_first_abnormality_waits_long_and_the_second_waits_short_before_the_image_is_failed()
    {
        using var fx = new VlmFixture("crash", backoff: new EmbedBackoff(TimeSpan.FromMilliseconds(700), TimeSpan.FromMilliseconds(300), 3));
        await fx.AddImagesAsync(1);
        var engines = new List<EngineStatus>();
        var sw = Stopwatch.StartNew();

        RunEnd end = await fx.Runner.RunAsync(fx.NewRecorder(onEngine: engines.Add), () => false, Ct);

        Assert.Equal(RunEnd.Drained, end);
        Assert.True(sw.ElapsedMilliseconds >= 950, $"長い待ち 700 ms と短い待ち 300 ms が、両方とも入る(実際 {sw.ElapsedMilliseconds} ms)");
        Assert.Equal(1, fx.StageCount("caption", "failed"));
        Assert.Equal(2, Kills(fx));
        Assert.Contains(fx.Log.Messages, m => m.Contains("異常 1 回目。起動し直す前に 0.7 秒待つ", StringComparison.Ordinal));
        Assert.Contains(fx.Log.Messages, m => m.Contains("異常 2 回目。起動し直す前に 0.3 秒待つ", StringComparison.Ordinal));
        // 待っている間は Recovering(異常のたびに 1 回)。failed にしたあと、待ちは終わって Ready に戻る
        Assert.Equal(2, engines.Count(e => e.Phase == EnginePhase.Recovering));
        Assert.All(engines.Where(e => e.Phase == EnginePhase.Recovering), e => Assert.False(string.IsNullOrEmpty(e.Message)));
        int lastRecovering = engines.FindLastIndex(e => e.Phase == EnginePhase.Recovering);
        Assert.Contains(engines.Skip(lastRecovering + 1), e => e.Phase == EnginePhase.Ready);
    }

    [Fact]
    public async Task A_wait_is_cut_short_by_cancellation_and_the_image_is_left_unprocessed()
    {
        using var fx = new VlmFixture("crash", backoff: new EmbedBackoff(TimeSpan.FromHours(1), TimeSpan.FromHours(1), 3));
        await fx.AddImagesAsync(1);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var engines = new List<EngineStatus>();
        RunRecorder run = fx.NewRecorder(onEngine: e =>
        {
            engines.Add(e);
            if (e.Phase == EnginePhase.Recovering) cts.Cancel();   // 待ちに入った所で、止める
        });
        var sw = Stopwatch.StartNew();

        RunEnd end = await fx.Runner.RunAsync(run, () => false, cts.Token);

        Assert.Equal(RunEnd.Cancelled, end);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30), "1 時間の待ちが、取り消しで切れる");
        Assert.Equal(0, fx.Count("SELECT count(*) FROM stage_status"));   // その 1 枚は未処理のまま(次の実行でやり直せる)
        Assert.Contains(engines, e => e.Phase == EnginePhase.Recovering);
        Assert.False(File.Exists(fx.Guard.PidFilePath));                  // サーバは、待ちに入る前に捨ててある
    }

    [Fact]
    public async Task A_server_that_recovers_after_the_first_wait_redoes_the_same_image_and_is_not_failed()
    {
        using var fx = new VlmFixture("crashonce", backoff: new EmbedBackoff(TimeSpan.FromMilliseconds(400), TimeSpan.FromHours(1), 3));
        await fx.AddImagesAsync(2);
        var sw = Stopwatch.StartNew();

        RunEnd end = await fx.Runner.RunAsync(fx.NewRecorder(), () => false, Ct);

        Assert.Equal(RunEnd.Drained, end);
        Assert.True(sw.ElapsedMilliseconds >= 380);
        Assert.Equal(2, fx.StageCount("caption", "done"));
        Assert.Equal(0, fx.StageCount("caption", "failed"));
        Assert.Equal(1, Kills(fx));   // 起こし直しが成功したので、2 つ目の異常は無い(短い待ちの 1 時間は、使われない)
    }

    // ------------------------------------------------------------------ 起動の失敗の数え方

    [Fact]
    public async Task A_start_failure_after_an_abnormality_is_the_second_abnormality_and_the_next_image_starts_again()
    {
        string counter = Path.Combine(Path.GetTempPath(), "ohanami-fake-" + Guid.NewGuid().ToString("N") + ".count");
        try
        {
            // 1 回目の起動(実行の頭)は成功 → 最初の要求で落ちる(crashonce)→ 長い待ち → 起こし直しの起動は 3 回のポートの再試行すべてが失敗(= 1 回の起動の失敗)
            // → 2 つ目の異常 → 1 枚目は failed → 2 枚目は、次の起動(成功)で処理される
            using var fx = new VlmFixture("crashonce", extraEnv: FakeLlama.Env(
                ("FAKE_LLAMA_FAIL_COUNT_MARKER", counter), ("FAKE_LLAMA_FAIL_SKIP", "1"), ("FAKE_LLAMA_FAIL_COUNT", "3")));
            await fx.AddImagesAsync(2);

            RunEnd end = await fx.Runner.RunAsync(fx.NewRecorder(), () => false, Ct);

            Assert.Equal(RunEnd.Drained, end);
            Assert.Equal(1, fx.StageCount("caption", "failed"));
            Assert.Equal(1, fx.StageCount("caption", "done"));
            Assert.Contains("llama-server が異常終了した(同じ画像で 2 回続けた)", fx.Text("SELECT error FROM stage_status WHERE stage = 'caption' AND status = 'failed'"), StringComparison.Ordinal);
            Assert.Equal(1, fx.Count("SELECT count(*) FROM runs"));   // runs の行は 1 つのまま
            Assert.Equal(2, Kills(fx));
        }
        finally
        {
            File.Delete(counter);
        }
    }

    [Fact]
    public async Task The_first_start_of_a_run_is_outside_the_count_a_failure_stops_at_once_without_waiting()
    {
        // 待ちは 1 時間にしてある。数えて待つなら、このテストは終わらない
        using var fx = new VlmFixture("ok", extraEnv: FakeLlama.Env(("FAKE_LLAMA_FAIL_ALWAYS", "1")),
            backoff: new EmbedBackoff(TimeSpan.FromHours(1), TimeSpan.FromHours(1), 3));
        await fx.AddImagesAsync(1);

        LlamaServerException e = await Assert.ThrowsAsync<LlamaServerException>(() => fx.Runner.RunAsync(fx.NewRecorder(), () => false, Ct));

        Assert.Equal(LlamaServerFailureKind.ExitedAtStart, e.Kind);
        Assert.Equal(0, Kills(fx));
        Assert.Equal(0, fx.Count("SELECT count(*) FROM runs"));
    }

    [Fact]
    public async Task A_failure_that_waiting_cannot_fix_stops_the_job_at_once_even_after_an_abnormality()
    {
        using var marker = new TempDirectory();
        // 頭の一覧は Vulkan だけ。起こし直しのときの一覧に、古い版のファイルが読む CUDA が混ざる = 待っても直らない(数えない)
        using var fx = new VlmFixture("crashonce", extraEnv: FakeLlama.Env(
            ("FAKE_LLAMA_DEVICES", Rtx), ("FAKE_LLAMA_DEVICES_LATER", "CUDA0: NVIDIA GeForce RTX 3070 (8191 MiB, 7104 MiB free);" + Rtx),
            ("FAKE_LLAMA_DEVICES_MARKER", marker.File("devices.marker"))),
            backoff: new EmbedBackoff(TimeSpan.Zero, TimeSpan.FromHours(1), 3));
        await fx.AddImagesAsync(2);
        EngineStatus? engine = null;

        LlamaServerException e = await Assert.ThrowsAsync<LlamaServerException>(() => fx.Runner.RunAsync(fx.NewRecorder(onEngine: s => engine = s), () => false, Ct));

        Assert.Equal(LlamaServerFailureKind.StaleBackendFiles, e.Kind);
        Assert.Equal(1, Kills(fx));                        // 異常は 1 回目だけ。2 回目の待ち(1 時間)には入らない
        Assert.Equal(0, fx.StageCount("caption", "failed"));
        Assert.Equal(EnginePhase.Failed, engine!.Phase);   // 準備の失敗として、画面に理由が出る
        Assert.Contains("古い版", engine.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_gpu_name_that_is_gone_at_a_restart_counts_and_three_failed_images_stop_the_job()
    {
        using var marker = new TempDirectory();
        // 頭では「NVIDIA GeForce RTX 3070」が一意に決まる。起こし直しの一覧には、その名前が無い(数える種類)
        using var fx = new VlmFixture("crashonce", extraEnv: FakeLlama.Env(
            ("FAKE_LLAMA_DEVICES", Rtx), ("FAKE_LLAMA_DEVICES_LATER", "Vulkan0: Another GPU (8000 MiB, 7000 MiB free)"),
            ("FAKE_LLAMA_DEVICES_MARKER", marker.File("devices.marker"))));
        await fx.AddImagesAsync(4);
        EngineStatus? engine = null;

        LlamaServerException e = await Assert.ThrowsAsync<LlamaServerException>(() => fx.Runner.RunAsync(fx.NewRecorder(onEngine: s => engine = s), () => false, Ct));

        Assert.Contains("3 枚続けて異常", e.Message, StringComparison.Ordinal);
        Assert.Equal(3, fx.StageCount("caption", "failed"));
        Assert.Equal(3, fx.Count("SELECT count(*) FROM stage_status WHERE stage = 'caption'"));   // 4 枚目は手を付けない
        Assert.Contains("GPU の一覧に見つかりません", fx.Text("SELECT error FROM stage_status WHERE stage = 'caption' LIMIT 1"), StringComparison.Ordinal);
        Assert.Equal(EngineStatus.NotCreated.Phase, engine!.Phase);
    }

    // ------------------------------------------------------------------ GPU の選択と runtime_json

    [Fact]
    public async Task The_selected_gpu_is_matched_by_name_passed_with_dev_and_recorded_in_runs()
    {
        using var fx = new VlmFixture("ok", extraEnv: FakeLlama.Env(
            ("FAKE_LLAMA_DEVICES", "Vulkan0: AMD Radeon(TM) Graphics (48261 MiB, 45848 MiB free);Vulkan1: NVIDIA GeForce RTX 3070 (8017 MiB, 7240 MiB free)")));
        await fx.AddImagesAsync(1);
        RunRecorder run = fx.NewRecorder();

        await fx.Runner.RunAsync(run, () => false, Ct);

        JsonNode runtime = JsonNode.Parse(fx.Text($"SELECT runtime_json FROM runs WHERE id = {run.RunId}"))!;
        Assert.Equal(1, (int)runtime["format"]!);
        Assert.Equal("llama-server", (string)runtime["execution_provider"]!);
        Assert.Equal("Vulkan", (string)runtime["method"]!);
        JsonNode gpu = runtime["gpu"]!;
        Assert.Equal(VlmFixture.DefaultGpu.Name, (string)gpu["name"]!);
        Assert.Equal(GpuIdentity.FormatLuid(VlmFixture.DefaultGpu.Luid), (string)gpu["luid"]!);
        Assert.Equal("32.0.16.1", (string)gpu["driver_version"]!);
        Assert.Equal(8017, (long)gpu["dedicated_mib"]!);
        JsonNode server = runtime["llama_server"]!;
        Assert.Equal("Vulkan1", (string)server["device_arg"]!);   // 番号ではなく名前で結びつける
        Assert.Equal("exact", (string)server["device_match"]!);
        Assert.Equal(2, server["devices"]!.AsArray().Count);
        string[] args = [.. server["arguments"]!.AsArray().Select(a => (string)a!)];
        Assert.Equal(["-sm", "none", "-dev", "Vulkan1"], args.SkipWhile(a => a != "-sm").Take(4));
    }

    [Fact]
    public async Task A_name_that_matches_nothing_starts_without_dev_with_one_warning_and_is_recorded_as_none()
    {
        using var fx = new VlmFixture("ok", extraEnv: FakeLlama.Env(("FAKE_LLAMA_DEVICES", "Vulkan0: Some Other GPU (8000 MiB, 7000 MiB free)")));
        await fx.AddImagesAsync(2);
        RunRecorder run = fx.NewRecorder();

        RunEnd end = await fx.Runner.RunAsync(run, () => false, Ct);

        Assert.Equal(RunEnd.Drained, end);
        JsonNode server = JsonNode.Parse(fx.Text($"SELECT runtime_json FROM runs WHERE id = {run.RunId}"))!["llama_server"]!;
        Assert.Null(server["device_arg"]);
        Assert.Equal("none", (string)server["device_match"]!);
        string[] args = [.. server["arguments"]!.AsArray().Select(a => (string)a!)];
        Assert.DoesNotContain("-dev", args);
        Assert.Contains("-sm", args);
        Assert.Single(fx.Log.Messages, m => m.StartsWith("WARN", StringComparison.Ordinal) && m.Contains("-dev なしで起動する", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_gpu_is_selected_once_at_the_head_and_not_again_at_a_restart()
    {
        using var fx = new VlmFixture("crashonce", backoff: VlmFixture.NoWait);
        await fx.AddImagesAsync(2);

        await fx.Runner.RunAsync(fx.NewRecorder(), () => false, Ct);

        Assert.Equal(1, fx.InspectCalls);
        Assert.Equal(2, Started(fx));   // 起こし直した
        Assert.Contains(fx.Log.Messages, m => m.Contains("VLM に使う GPU: ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_gpu_that_cannot_be_selected_stops_before_any_server_or_runs_row_with_the_selection_message()
    {
        var inspection = new GpuInspection(new GpuSelection(null, GpuSelectionFailure.BelowMinimumVram, "専用メモリが足りません(テスト)"), ["#0 テストの GPU"]);
        using var fx = new VlmFixture("ok", inspectGpu: _ => Task.FromResult(inspection));
        await fx.AddImagesAsync(1);

        NativeRuntimeException e = await Assert.ThrowsAsync<NativeRuntimeException>(() => fx.Runner.RunAsync(fx.NewRecorder(), () => false, Ct));

        Assert.Equal("専用メモリが足りません(テスト)", e.Message);   // GpuSelectionMessages の文を、そのまま使う
        Assert.Equal(NativeFailureKind.GpuUnavailable, e.Kind);
        Assert.Equal(0, Started(fx));
        Assert.Equal(0, fx.Count("SELECT count(*) FROM runs"));
        Assert.Contains(fx.Log.Messages, m => m.Contains("#0 テストの GPU", StringComparison.Ordinal));   // アダプターの行はログに残る
    }

    [Fact]
    public async Task A_child_that_cannot_list_the_gpus_is_a_gpu_failure_not_a_counted_abnormality()
    {
        using var fx = new VlmFixture("ok", inspectGpu: _ => throw new EmbedAnomalyException("子が答えなかった(テスト)"),
            backoff: new EmbedBackoff(TimeSpan.FromHours(1), TimeSpan.FromHours(1), 3));
        await fx.AddImagesAsync(1);

        NativeRuntimeException e = await Assert.ThrowsAsync<NativeRuntimeException>(() => fx.Runner.RunAsync(fx.NewRecorder(), () => false, Ct));

        Assert.Equal(NativeFailureKind.GpuUnavailable, e.Kind);
        Assert.Equal(0, Started(fx));
    }

    [Fact]
    public async Task Old_backend_files_at_the_head_stop_the_job_and_start_no_server()
    {
        using var fx = new VlmFixture("ok", extraEnv: FakeLlama.Env(("FAKE_LLAMA_DEVICES", "CUDA0: NVIDIA GeForce RTX 3070 (8191 MiB, 7104 MiB free);" + Rtx)));
        await fx.AddImagesAsync(1);

        LlamaServerException e = await Assert.ThrowsAsync<LlamaServerException>(() => fx.Runner.RunAsync(fx.NewRecorder(), () => false, Ct));

        Assert.Equal(LlamaServerFailureKind.StaleBackendFiles, e.Kind);
        Assert.Equal(0, Started(fx));
        Assert.Equal(0, fx.Count("SELECT count(*) FROM runs"));
    }
}
