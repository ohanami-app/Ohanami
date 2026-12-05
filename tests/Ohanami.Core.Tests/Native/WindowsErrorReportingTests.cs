using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Ohanami.Core.Native;
using Ohanami.Core.Tests.Data;
using Ohanami.Core.Tests.Indexing;
using Ohanami.Core.Tests.Vlm;
using Ohanami.Core.Vlm;
using Xunit;

namespace Ohanami.Core.Tests;

/// <summary>
/// Windows のエラー報告を止める部品(<see cref="WindowsErrorReporting"/>。ADR 0053)。落とさずに確かめる: 値を読み、アプリと同じ起こし方
/// (<see cref="ChildProcessLauncher"/>。標準入出力をつなぐ。<see cref="LlamaServer"/> の起動)で起こした子が、エラーモードに旗を持っていること。
/// 子が落ちたときに、Windows のエラー報告が実際に止まるかは、ここでは測れない(落とすと報告が出うる)。
/// プロセス全体のエラーモードを書き換える(子を起こす道は、起こす前に旗を立て直す)ので、1 つのクラスにまとめ、終わったら元の値に戻す。
/// </summary>
[Collection(nameof(ProcessErrorModeCollection))]
public sealed class WindowsErrorReportingTests
{
    private const uint Flag = WindowsErrorReporting.NoGpFaultErrorBox;
    private const uint FailCriticalErrors = 0x0001;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint SetErrorMode(uint mode);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetErrorMode();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>プロセスのエラーモードを <paramref name="mode"/> にして <paramref name="body"/> を実行し、元の値に戻す。</summary>
    private static async Task WithModeAsync(uint mode, Func<Task> body)
    {
        uint original = GetErrorMode();
        SetErrorMode(mode);
        try { await body(); }
        finally { SetErrorMode(original); }
    }

    [Fact]
    public async Task Disable_adds_the_flag_and_keeps_the_other_flags()
    {
        await WithModeAsync(FailCriticalErrors, () =>
        {
            (uint before, uint after) = WindowsErrorReporting.Disable();

            Assert.Equal(FailCriticalErrors, before);
            Assert.Equal(FailCriticalErrors | Flag, after);
            Assert.Equal(after, GetErrorMode());
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task Disable_can_be_called_again_without_changing_the_mode()
    {
        await WithModeAsync(0, () =>
        {
            (_, uint first) = WindowsErrorReporting.Disable();
            (uint before, uint second) = WindowsErrorReporting.Disable();

            Assert.Equal(Flag, first);
            Assert.Equal(first, before);
            Assert.Equal(first, second);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void Text_is_eight_hex_digits()
    {
        Assert.Equal("0x00000002", WindowsErrorReporting.Text(2));
        Assert.Equal("0x00008003", WindowsErrorReporting.Text(0x8003));
    }

    /// <summary>製品の起こし方(<see cref="LlamaServer.StartAsync"/>)で偽の llama-server を起こし、子が起動時に出す「errormode 0x…」を読む。</summary>
    private static async Task<uint> ChildErrorModeAsync()
    {
        using var dir = new TempDirectory();
        var log = new TestLog();
        using ChildProcessGuard guard = FakeLlama.Guard(dir, log);
        await using LlamaServer server = await LlamaServer.StartAsync(
            FakeLlama.Launch(dir, FakeLlama.Env(("FAKE_LLAMA_PRINT_ERRORMODE", "1"))), guard, log, Ct);
        Match? m = null;
        Assert.True(await FakeLlama.UntilAsync(() => (m = Regex.Match(server.LogTail(), @"^errormode 0x([0-9A-F]{8})\s*$", RegexOptions.Multiline)).Success),
            "子の出力に「errormode 0x…」が出ない: " + server.LogTail());
        return uint.Parse(m!.Groups[1].Value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 対照: 生の <c>Process.Start</c>(旗を立て直さない)で偽の llama-server を起こし、子の「errormode 0x…」を読む。子は読んだら止める。
    /// 製品の道(<see cref="ChildProcessLauncher"/>)を通らないので、親の値がそのまま子に渡る。
    /// </summary>
    private static async Task<uint> RawChildErrorModeAsync()
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        var psi = new ProcessStartInfo(FakeLlama.ExePath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.Environment["FAKE_LLAMA_PRINT_ERRORMODE"] = "1";
        psi.ArgumentList.Add("--port");
        psi.ArgumentList.Add(port.ToString(CultureInfo.InvariantCulture));
        using Process child = Process.Start(psi)!;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            while (await child.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                Match m = Regex.Match(line, @"^errormode 0x([0-9A-F]{8})\s*$");
                if (m.Success) return uint.Parse(m.Groups[1].Value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            }
            throw new InvalidOperationException("子の出力に「errormode 0x…」が出ないまま、出力が終わった");
        }
        finally
        {
            try { child.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* もう終わっている */ }
            await child.WaitForExitAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_raw_child_inherits_the_parent_mode_as_it_is()
    {
        // 対照: 生の起こし方は、親の値をそのまま渡す(旗を足さない)。製品の道が旗を足すのは、親が足すからで、この試験が引き継ぎを見分けられることの確かめ
        await WithModeAsync(0, async () => Assert.Equal(0u, await RawChildErrorModeAsync()));
        await WithModeAsync(Flag | FailCriticalErrors, async () => Assert.Equal(Flag | FailCriticalErrors, await RawChildErrorModeAsync()));
    }

    [Fact]
    public async Task A_child_started_the_product_way_has_the_flag_even_when_the_parent_lost_it_and_the_parent_gets_it_back()
    {
        await WithModeAsync(0, async () =>
        {
            uint child = await ChildErrorModeAsync();

            Assert.Equal(Flag, child & Flag);
            Assert.Equal(Flag, GetErrorMode() & Flag);   // 立て直しは、親のプロセスにも効く(子の分だけ立てるのではない)
        });
    }

    [Fact]
    public async Task A_child_started_the_product_way_keeps_the_other_flags_of_the_parent_too()
    {
        await WithModeAsync(FailCriticalErrors, async () =>
        {
            Assert.Equal(FailCriticalErrors | Flag, await ChildErrorModeAsync());
        });
    }

    [Fact]
    public async Task A_child_started_the_product_way_when_the_flag_was_already_set_does_not_log_a_warning()
    {
        await WithModeAsync(Flag, () =>
        {
            var log = new TestLog();
            using Process child = ChildProcessLauncher.Start(FakeLlama.ExePath, ["--list-devices"], null, log);
            child.WaitForExit();

            Assert.DoesNotContain(log.Messages, m => m.Contains("旗が外れていた", StringComparison.Ordinal));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task A_child_started_the_product_way_when_the_flag_was_cleared_logs_one_warning_with_the_before_and_after_values()
    {
        await WithModeAsync(FailCriticalErrors, () =>
        {
            var log = new TestLog();
            using Process child = ChildProcessLauncher.Start(FakeLlama.ExePath, ["--list-devices"], null, log);
            child.WaitForExit();

            string warning = Assert.Single(log.Messages);
            Assert.Equal(
                "WARN 起こす前に、Windows のエラー報告を止める旗が外れていた。立て直した(前 0x00000001 → 後 0x00000003)。起こす子: Ohanami.FakeLlamaServer.exe",
                warning);
            return Task.CompletedTask;
        });
    }

    // ---------------------------------------------------------------- Reapply

    [Fact]
    public async Task Reapply_writes_nothing_when_the_flag_is_set()
    {
        await WithModeAsync(Flag | FailCriticalErrors, () =>
        {
            ErrorModeReapplied r = WindowsErrorReporting.Reapply();

            Assert.False(r.WasCleared);
            Assert.True(r.IsSet);
            Assert.Equal(Flag | FailCriticalErrors, r.Before);
            Assert.Equal(Flag | FailCriticalErrors, r.After);
            Assert.Equal(Flag | FailCriticalErrors, GetErrorMode());
            return Task.CompletedTask;
        });

        // 書かないことを、書き込みを数えて確かめる(値が同じなので、プロセスの値を見るだけでは区別できない)
        int writes = 0;
        ErrorModeReapplied counted = WindowsErrorReporting.Reapply(() => Flag, _ => writes++, () => { });
        Assert.Equal(0, writes);
        Assert.False(counted.WasCleared);
    }

    [Fact]
    public async Task Reapply_sets_the_flag_when_it_is_cleared_and_keeps_the_other_flags()
    {
        await WithModeAsync(0, () =>
        {
            ErrorModeReapplied r = WindowsErrorReporting.Reapply();

            Assert.True(r.WasCleared);
            Assert.True(r.IsSet);
            Assert.Equal(0u, r.Before);
            Assert.Equal(Flag, r.After);
            Assert.Equal(Flag, GetErrorMode());
            return Task.CompletedTask;
        });
        await WithModeAsync(FailCriticalErrors, () =>
        {
            ErrorModeReapplied r = WindowsErrorReporting.Reapply();

            Assert.Equal(FailCriticalErrors | Flag, r.After);
            Assert.Equal(FailCriticalErrors | Flag, GetErrorMode());
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void Reapply_retries_when_another_thread_writes_back_an_old_value_and_gives_up_after_the_limit()
    {
        // 別のスレッドが古い値を書き戻して、旗が立たない状況を、読み書きの差し替えで作る(本物のプロセスの値では、再現が運任せになる)
        uint mode = 0;
        int writes = 0, pauses = 0;

        // 最初の 2 回の書き込みは、すぐ古い値(0)に戻される → 3 回目で立つ
        ErrorModeReapplied recovered = WindowsErrorReporting.Reapply(() => mode, m => { if (++writes >= 3) mode = m; }, () => pauses++);
        Assert.True(recovered.WasCleared);
        Assert.True(recovered.IsSet);
        Assert.Equal(3, writes);
        Assert.Equal(2, pauses);
        Assert.Equal(Flag, recovered.After);

        // いつまでも古い値に戻される → 上限で諦めて、立たなかったと返す(例外にしない)
        mode = 0;
        writes = 0;
        pauses = 0;
        ErrorModeReapplied failed = WindowsErrorReporting.Reapply(() => mode, _ => writes++, () => pauses++);
        Assert.True(failed.WasCleared);
        Assert.False(failed.IsSet);
        Assert.Equal(WindowsErrorReporting.ReapplyAttempts, writes);
        Assert.Equal(WindowsErrorReporting.ReapplyAttempts - 1, pauses);
        Assert.Equal(0u, failed.Before);
        Assert.Equal(0u, failed.After);
    }

    // ---------------------------------------------------------------- 子を起こす前の立て直し

    [Fact]
    public void The_launcher_refuses_to_start_a_child_when_the_flag_cannot_be_set_again()
    {
        var log = new TestLog();
        using var dir = new TempDirectory();
        // 存在しない exe を渡す: 起こそうとすれば Win32Exception になる。InvalidOperationException なら、起こす前に断った
        InvalidOperationException e = Assert.Throws<InvalidOperationException>(() =>
            ChildProcessLauncher.Start(dir.File("never-started.exe"), [], null, log, () => new ErrorModeReapplied(WasCleared: true, IsSet: false, Before: 1, After: 1)));

        Assert.Contains("旗の無い子は起こさない", e.Message, StringComparison.Ordinal);
        Assert.Contains("前 0x00000001 → 後 0x00000001", e.Message, StringComparison.Ordinal);
        Assert.Contains("never-started.exe", e.Message, StringComparison.Ordinal);
        Assert.Empty(log.Messages);
    }
}

/// <summary>
/// プロセス全体のエラーモードを読み書きするテストを、ほかのテストと同時に動かさない。子を起こす道(<see cref="ChildProcessLauncher"/>)は、起こす前にプロセスのエラーモードへ旗を足すので、
/// ほかのクラスが子を起こしている間は、このクラスの「親を 0 にして、子と親の値を読む」測りが狂う。
/// </summary>
[CollectionDefinition(nameof(ProcessErrorModeCollection), DisableParallelization = true)]
public sealed class ProcessErrorModeCollection;
