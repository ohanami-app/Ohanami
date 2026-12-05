using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using Ohanami.Core.Native;
using Ohanami.Core.Tests.Indexing;
using Xunit;

namespace Ohanami.Core.Tests;

/// <summary>
/// 旗(SEM_NOGPFAULTERRORBOX)の定期的な立て直し(<see cref="ErrorModeKeeper"/>。ADR 0053)。立て直しを偽物に替えて、時を進めずに 1 回分(<c>Tick</c>)を動かす。
/// プロセスのエラーモードには触れない(本物の立て直しは <c>WindowsErrorReportingTests</c> が見る)。
/// </summary>
public sealed class ErrorModeKeeperTests
{
    private static ErrorModeReapplied Standing(uint mode = 2) => new(WasCleared: false, IsSet: true, mode, mode);

    private static ErrorModeReapplied Restored(uint before, uint after) => new(WasCleared: true, IsSet: true, before, after);

    private static ErrorModeReapplied Failed(uint mode) => new(WasCleared: true, IsSet: false, mode, mode);

    [Fact]
    public void A_flag_that_was_cleared_is_set_again_and_logged_once_as_information_with_the_before_and_after_values()
    {
        var log = new TestLog();
        using var keeper = new ErrorModeKeeper(log, () => Restored(0x8001, 0x8003), period: null);

        keeper.Tick();

        Assert.Equal(
            ["INFO 動いている間に、Windows のエラー報告を止める旗が外れていた。立て直した(前 0x00008001 → 後 0x00008003)"],
            log.Messages);
    }

    [Fact]
    public void A_flag_that_is_still_set_writes_nothing_and_logs_nothing()
    {
        var log = new TestLog();
        int calls = 0;
        using var keeper = new ErrorModeKeeper(log, () => { calls++; return Standing(); }, period: null);

        keeper.Tick();
        keeper.Tick();

        Assert.Equal(2, calls);   // 見には行く(書くかどうかは Reapply が決める。旗が立っていれば Reapply は何も書かない)
        Assert.Empty(log.Messages);
    }

    [Fact]
    public void A_flag_that_cannot_be_set_is_a_warning_and_not_an_exception()
    {
        var log = new TestLog();
        using var keeper = new ErrorModeKeeper(log, () => Failed(0x8001), period: null);

        keeper.Tick();   // 例外が出ない

        Assert.Equal(
            ["WARN 動いている間に、Windows のエラー報告を止める旗が外れていて、立て直せなかった(前 0x00008001 → 後 0x00008001)"],
            log.Messages);
    }

    [Fact]
    public void A_flag_that_stays_unset_warns_once_and_warns_again_only_after_it_was_set_in_between()
    {
        var log = new TestLog();
        var results = new Queue<ErrorModeReapplied>([Failed(1), Failed(1), Failed(1), Restored(1, 3), Failed(1)]);
        using var keeper = new ErrorModeKeeper(log, results.Dequeue, period: null);

        for (int i = 0; i < 5; i++) keeper.Tick();

        Assert.Equal(
            [
                "WARN 動いている間に、Windows のエラー報告を止める旗が外れていて、立て直せなかった(前 0x00000001 → 後 0x00000001)",
                "INFO 動いている間に、Windows のエラー報告を止める旗が外れていた。立て直した(前 0x00000001 → 後 0x00000003)",
                "WARN 動いている間に、Windows のエラー報告を止める旗が外れていて、立て直せなかった(前 0x00000001 → 後 0x00000001)",
            ],
            log.Messages);
    }

    [Fact]
    public void After_Dispose_it_does_not_run_again()
    {
        var log = new TestLog();
        int calls = 0;
        var keeper = new ErrorModeKeeper(log, () => { calls++; return Restored(0, 2); }, period: null);
        keeper.Tick();
        keeper.Dispose();

        keeper.Tick();
        keeper.Dispose();   // 2 回呼んでも安全

        Assert.Equal(1, calls);
        Assert.Single(log.Messages);
    }

    [Fact]
    public void The_timer_runs_it_repeatedly_and_stops_for_good_when_disposed()
    {
        var log = new TestLog();
        int calls = 0;
        var keeper = new ErrorModeKeeper(log, () => { Interlocked.Increment(ref calls); return Standing(); }, TimeSpan.FromMilliseconds(10));

        SpinWait.SpinUntil(() => Volatile.Read(ref calls) >= 3, TimeSpan.FromSeconds(20));
        Assert.True(Volatile.Read(ref calls) >= 3, "タイマーが、繰り返し立て直しを呼ばない");

        keeper.Dispose();
        int stopped = Volatile.Read(ref calls);
        Thread.Sleep(200);
        Assert.Equal(stopped, Volatile.Read(ref calls));   // Dispose のあとは、間隔が来ても呼ばない
    }

    [Fact]
    public void The_public_constructor_uses_a_one_second_period_and_a_zero_period_is_refused()
    {
        Assert.Equal(TimeSpan.FromSeconds(1), ErrorModeKeeper.DefaultPeriod);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ErrorModeKeeper(new TestLog(), () => Standing(), TimeSpan.Zero));
    }

    [Theory]
    [InlineData("public ErrorModeKeeper(ICoreLog log) : this(log, WindowsErrorReporting.Reapply, DefaultPeriod) { }", true)]
    [InlineData("public ErrorModeKeeper(ICoreLog log) : this(log, () => default, DefaultPeriod) { }", false)]                         // 偽物を渡す
    [InlineData("public ErrorModeKeeper(ICoreLog log) : this(log, WindowsErrorReporting.Reapply, null) { }", false)]                 // タイマーを作らない
    [InlineData("public ErrorModeKeeper(ICoreLog log) : this(log, WindowsErrorReporting.Reapply, TimeSpan.FromHours(1)) { }", false)] // 間隔が違う
    [InlineData("internal ErrorModeKeeper(ICoreLog log) : this(log, WindowsErrorReporting.Reapply, DefaultPeriod) { }", false)]       // public でない
    public void The_check_of_the_public_constructor_detects_what_it_claims(string code, bool expectOk)
    {
        Assert.Equal(expectOk, PublicConstructorUsesTheRealReapply(code));
    }

    [Fact]
    public void The_public_constructor_passes_the_real_reapply_and_the_default_period()
    {
        string code = CommentStripper.StripCSharp(File.ReadAllText(Path.Combine(RepoPaths.Root, "src", "Ohanami.Core", "Native", "ErrorModeKeeper.cs")));
        Assert.True(PublicConstructorUsesTheRealReapply(code),
            "ErrorModeKeeper(ICoreLog) が、WindowsErrorReporting.Reapply と DefaultPeriod を渡していない(偽物や、別の間隔にすると、本物が動かない)");
    }

    private static bool PublicConstructorUsesTheRealReapply(string code) =>
        Regex.IsMatch(code, @"\bpublic\s+ErrorModeKeeper\s*\(\s*ICoreLog\s+\w+\s*\)\s*:\s*this\s*\(\s*\w+\s*,\s*WindowsErrorReporting\.Reapply\s*,\s*DefaultPeriod\s*\)");
}
