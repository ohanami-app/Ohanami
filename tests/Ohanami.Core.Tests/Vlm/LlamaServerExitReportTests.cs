using System;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ohanami.Core.Tests.Data;
using Ohanami.Core.Tests.Indexing;
using Ohanami.Core.Vlm;
using Xunit;

namespace Ohanami.Core.Tests.Vlm;

/// <summary>
/// llama-server が異常に終わったとき、アプリのログに 1 件残す(ADR 0053)。偽の llama-server で確かめる。
/// 残す物: 終了コード(16 進)・どの段か・処理中の画像のハッシュ・標準エラーの末尾。こちらから止めた終わりと、正常な終わりは残さない。
/// </summary>
public sealed class LlamaServerExitReportTests
{
    private const string Hash = "aabbccddeeff00112233445566778899aabbccddeeff00112233445566778899";
    private const string Mark = "子プロセスが異常に終了した: ";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string[] Reports(TestLog log) =>
        log.Messages.Where(m => m.StartsWith("WARN " + Mark, StringComparison.Ordinal)).ToArray();

    private static async Task PostCompletionAsync(LlamaServer server)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");
        try { using HttpResponseMessage _ = await http.PostAsync(new Uri(server.BaseUri, "/v1/chat/completions"), content, Ct); }
        catch (HttpRequestException) { /* 落ちたので、接続が切れる */ }
    }

    [Fact]
    public async Task A_server_that_dies_while_idle_is_reported_with_the_code_the_stage_and_the_stderr_tail()
    {
        using var dir = new TempDirectory();
        var log = new TestLog();
        using ChildProcessGuard guard = FakeLlama.Guard(dir, log);
        await using LlamaServer server = await LlamaServer.StartAsync(
            FakeLlama.Launch(dir, FakeLlama.Env(("FAKE_LLAMA_EXIT_AFTER_MS", "3000"), ("FAKE_LLAMA_STDERR_LINES", "3"))), guard, log, Ct);

        await server.ExitReported.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        string report = Assert.Single(Reports(log));
        Assert.StartsWith($"WARN {Mark}llama-server(pid {server.ProcessId}) | 終了コード 0x00000003 | 段: 要求の合間 | 処理中の画像: なし\n標準エラーの末尾:\n", report, StringComparison.Ordinal);
        Assert.Contains("fake-stderr-1\nfake-stderr-2\nfake-stderr-3\nfake crash", report, StringComparison.Ordinal);   // 終了の直前の行(落ちた理由)まで入っている
    }

    [Fact]
    public async Task A_server_that_dies_in_a_request_is_reported_with_the_request_number_and_the_image_hash()
    {
        using var dir = new TempDirectory();
        var log = new TestLog();
        using ChildProcessGuard guard = FakeLlama.Guard(dir, log);
        await using LlamaServer server = await LlamaServer.StartAsync(
            FakeLlama.Launch(dir, FakeLlama.Env(("FAKE_LLAMA_COMPLETIONS", "ok,crash"))), guard, log, Ct);

        server.BeginRequest("ffffffff" + Hash[8..]);
        await PostCompletionAsync(server);   // 1 件目は答える
        server.EndRequest();
        server.BeginRequest(Hash);
        await PostCompletionAsync(server);   // 2 件目で落ちる(EndRequest が呼ばれる前)
        await server.ExitReported.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        server.EndRequest();

        string report = Assert.Single(Reports(log));
        Assert.Contains($" | 終了コード 0x00000009 | 段: 2 件目の要求の途中 | 処理中の画像: {Hash}\n", report, StringComparison.Ordinal);
        Assert.Contains("fake crash during request", report, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_start_that_exits_early_is_reported_once_per_attempt_with_the_starting_stage()
    {
        using var dir = new TempDirectory();
        var log = new TestLog();
        using ChildProcessGuard guard = FakeLlama.Guard(dir, log);

        await Assert.ThrowsAsync<LlamaServerException>(() => LlamaServer.StartAsync(
            FakeLlama.Launch(dir, FakeLlama.Env(("FAKE_LLAMA_FAIL_ALWAYS", "1")), attempts: 2), guard, log, Ct));

        string[] reports = Reports(log);
        Assert.Equal(2, reports.Length);
        Assert.All(reports, r =>
        {
            Assert.Contains(" | 終了コード 0x00000001 | 段: 起動中 | 処理中の画像: なし\n", r, StringComparison.Ordinal);
            Assert.Contains("couldn't bind", r, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task A_native_crash_code_is_shown_as_the_exception_code()
    {
        using var dir = new TempDirectory();
        var log = new TestLog();
        using ChildProcessGuard guard = FakeLlama.Guard(dir, log);

        await Assert.ThrowsAsync<LlamaServerException>(() => LlamaServer.StartAsync(
            FakeLlama.Launch(dir, FakeLlama.Env(("FAKE_LLAMA_EXIT_CODE", "-1073741819")), attempts: 1), guard, log, Ct));   // 0xC0000005(アクセス違反)

        Assert.Contains(" | 終了コード 0xC0000005 | 段: 起動中 | ", Assert.Single(Reports(log)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stopping_the_server_ourselves_is_not_reported()
    {
        using var dir = new TempDirectory();
        var log = new TestLog();
        using ChildProcessGuard guard = FakeLlama.Guard(dir, log);
        LlamaServer server = await LlamaServer.StartAsync(FakeLlama.Launch(dir), guard, log, Ct);

        await server.StopAsync();
        await server.ExitReported.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Empty(Reports(log));
    }

    [Fact]
    public async Task A_clean_exit_is_not_reported()
    {
        using var dir = new TempDirectory();
        var log = new TestLog();
        using ChildProcessGuard guard = FakeLlama.Guard(dir, log);

        await Assert.ThrowsAsync<LlamaServerException>(() => LlamaServer.StartAsync(
            FakeLlama.Launch(dir, FakeLlama.Env(("FAKE_LLAMA_EXIT_CODE", "0")), attempts: 1), guard, log, Ct));

        Assert.Empty(Reports(log));
    }

    [Fact]
    public async Task A_record_says_so_when_the_stderr_could_not_be_read_to_the_end_because_a_grandchild_holds_the_pipes()
    {
        using var dir = new TempDirectory();
        var log = new TestLog();
        using ChildProcessGuard guard = FakeLlama.Guard(dir, log);

        // 偽サーバは、出力のパイプを引き継いだ孫(眠る)を作ってから、落ちる。孫が生きているあいだ、読む側は EOF を受け取れない
        await using LlamaServer server = await LlamaServer.StartAsync(
            FakeLlama.Launch(dir, FakeLlama.Env(("FAKE_LLAMA_GRANDCHILD", "1"), ("FAKE_LLAMA_EXIT_AFTER_MS", "1500")), outputDrainTimeout: TimeSpan.FromMilliseconds(700)), guard, log, Ct);
        int grandchildPid = 0;
        try
        {
            await server.ExitReported.WaitAsync(TimeSpan.FromSeconds(30), Ct);

            string report = Assert.Single(Reports(log));
            Assert.EndsWith(LlamaServer.OutputIncompleteNote, report, StringComparison.Ordinal);   // 読み切れなかったことが、末尾に書いてある
            System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(server.LogTail(), @"grandchild pid (\d+)");
            if (m.Success) grandchildPid = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(m.Success && FakeLlama.IsRunning(grandchildPid), "孫が生きていないと、パイプは握られていない");
        }
        finally { KillIfRunning(grandchildPid); }
    }

    [Fact]
    public async Task A_record_has_no_incomplete_note_when_the_stderr_was_read_to_the_end()
    {
        using var dir = new TempDirectory();
        var log = new TestLog();
        using ChildProcessGuard guard = FakeLlama.Guard(dir, log);
        await using LlamaServer server = await LlamaServer.StartAsync(
            FakeLlama.Launch(dir, FakeLlama.Env(("FAKE_LLAMA_EXIT_AFTER_MS", "1500"))), guard, log, Ct);

        await server.ExitReported.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.DoesNotContain(LlamaServer.OutputIncompleteNote, Assert.Single(Reports(log)), StringComparison.Ordinal);
    }

    private static void KillIfRunning(int pid)
    {
        if (pid <= 0) return;
        try
        {
            using System.Diagnostics.Process p = System.Diagnostics.Process.GetProcessById(pid);
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
        catch (ArgumentException) { /* もう無い */ }
        catch (InvalidOperationException) { /* もう終わっている */ }
    }

    [Fact]
    public async Task The_exit_code_stays_readable_after_the_server_is_stopped_so_a_record_racing_with_the_stop_does_not_lose_it()
    {
        using var dir = new TempDirectory();
        var log = new TestLog();
        using ChildProcessGuard guard = FakeLlama.Guard(dir, log);

        // 自分で落ちたあとに止める: 落ちたときの終了コード
        LlamaServer crashed = await LlamaServer.StartAsync(FakeLlama.Launch(dir, FakeLlama.Env(("FAKE_LLAMA_EXIT_AFTER_MS", "1500"))), guard, log, Ct);
        Assert.True(await FakeLlama.UntilAsync(() => crashed.HasExited, 15_000));
        await crashed.StopAsync();
        Assert.Equal(3, crashed.ExitCode);   // Process を破棄したあとも読める

        // こちらから止める: kill の終了コード(-1)
        LlamaServer killed = await LlamaServer.StartAsync(FakeLlama.Launch(dir), guard, log, Ct);
        Assert.Null(killed.ExitCode);        // 生きているあいだは、終了コードは無い
        await killed.StopAsync();
        Assert.Equal(-1, killed.ExitCode);
    }

    [Fact]
    public async Task A_death_that_is_noticed_late_still_leaves_the_record_before_the_log_is_closed()
    {
        using var dir = new TempDirectory();
        var log = new TestLog();
        using ChildProcessGuard guard = FakeLlama.Guard(dir, log);
        LlamaServer server = await LlamaServer.StartAsync(
            FakeLlama.Launch(dir, FakeLlama.Env(("FAKE_LLAMA_EXIT_AFTER_MS", "3000"))), guard, log, Ct);
        Assert.True(await FakeLlama.UntilAsync(() => server.HasExited));

        await server.StopAsync();   // 落ちたあとで止める(起動し直しの前の掃除と同じ)

        Assert.Single(Reports(log));
    }
}
