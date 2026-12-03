using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
/// Windows のエラー報告を止める部品(<see cref="WindowsErrorReporting"/>。ADR 0053)。落とさずに確かめる: 値を読み、アプリと同じ起動のしかた
/// (<c>Process.Start</c>、標準入出力をつなぐ。<see cref="LlamaServer"/> の起動)で起こした子が、引き継いだエラーモードに旗を持っていること。
/// 子が落ちたときに、Windows のエラー報告が実際に止まるかは、ここでは測れない(落とすと報告が出うる)。
/// プロセス全体のエラーモードを書き換えるので、1 つのクラスにまとめ、終わったら元の値に戻す。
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

    /// <summary>子(偽の llama-server)が、起動時に出す「errormode 0x…」を読む。</summary>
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

    [Fact]
    public async Task A_child_started_like_the_app_starts_llama_server_inherits_the_flag()
    {
        await WithModeAsync(0, async () =>
        {
            // 対照: 親が旗を持たなければ、子も持たない(この試験が、引き継ぎを見分けられること)
            Assert.Equal(0u, await ChildErrorModeAsync());

            WindowsErrorReporting.Disable();

            uint child = await ChildErrorModeAsync();
            Assert.Equal(Flag, child & Flag);
        });
    }

    [Fact]
    public async Task A_child_inherits_the_other_flags_of_the_parent_too()
    {
        await WithModeAsync(FailCriticalErrors, async () =>
        {
            WindowsErrorReporting.Disable();

            Assert.Equal(FailCriticalErrors | Flag, await ChildErrorModeAsync());
        });
    }
}

/// <summary>プロセス全体のエラーモードを書き換えるテストを、同時に動かさない(ほかのクラスの子の起動とは干渉しないが、このクラスどうしは測りが狂う)。</summary>
[CollectionDefinition(nameof(ProcessErrorModeCollection))]
public sealed class ProcessErrorModeCollection;
