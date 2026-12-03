using System;
using System.Collections.Generic;
using System.Linq;
using Ohanami.Core.Native;
using Xunit;

namespace Ohanami.Core.Tests;

/// <summary>異常に終わった子の記録の形(ADR 0053)。純粋な関数。</summary>
public sealed class ChildExitReportTests
{
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Fact]
    public void A_report_has_the_exit_code_in_hex_the_stage_the_image_and_the_stderr_tail()
    {
        string text = ChildExitReport.Format(new ChildExit("llama-server", 4321, unchecked((int)0xC0000005), ChildStages.InRequest(3), Hash, ["first", "second"]));

        Assert.Equal(
            "子プロセスが異常に終了した: llama-server(pid 4321) | 終了コード 0xC0000005 | 段: 3 件目の要求の途中 | 処理中の画像: " + Hash + "\n"
            + "標準エラーの末尾:\nfirst\nsecond", text);
    }

    [Fact]
    public void Without_an_image_and_without_stderr_the_report_says_so()
    {
        string text = ChildExitReport.Format(new ChildExit("llama-server", 1, 3, ChildStages.Idle, null, []));

        Assert.Contains("| 段: 要求の合間 | 処理中の画像: なし\n", text, StringComparison.Ordinal);
        Assert.EndsWith("標準エラーの末尾:\n(出力なし)", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_long_line_is_clipped_and_says_so()
    {
        string text = ChildExitReport.Format(new ChildExit("llama-server", 1, 3, ChildStages.Starting, null, [new string('x', ChildExitReport.MaxLineLength + 50)]));

        Assert.Contains(new string('x', ChildExitReport.MaxLineLength) + "…(以降を省略)", text, StringComparison.Ordinal);
        Assert.DoesNotContain(new string('x', ChildExitReport.MaxLineLength + 1), text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_tail_keeps_the_last_lines()
    {
        IReadOnlyList<string> tail = ChildExitReport.Tail(Enumerable.Range(1, ChildExitReport.TailLines + 5).Select(i => "line " + i));

        Assert.Equal(ChildExitReport.TailLines, tail.Count);
        Assert.Equal("line 6", tail[0]);
        Assert.Equal("line " + (ChildExitReport.TailLines + 5), tail[^1]);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(-1, true)]
    [InlineData(unchecked((int)0xC0000135), true)]
    public void Only_a_nonzero_exit_code_is_abnormal(int code, bool abnormal)
    {
        Assert.Equal(abnormal, ChildExitReport.IsAbnormal(code));
    }

    [Fact]
    public void The_stage_words_are_fixed()
    {
        Assert.Equal("起動中", ChildStages.Starting);
        Assert.Equal("あいさつの前", ChildStages.BeforeHello);
        Assert.Equal("要求の合間", ChildStages.Idle);
        Assert.Equal("1 件目の要求の途中", ChildStages.InRequest(1));
        Assert.Equal("12 件目の要求の途中", ChildStages.InRequest(12));
    }
}
