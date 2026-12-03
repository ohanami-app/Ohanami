using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Ohanami.Core;
using Ohanami.Core.Gpu;
using Xunit;

namespace Ohanami.App.Tests;

/// <summary>
/// GPU を選べなかったときの文(ADR 0054。Core の <c>GpuSelectionMessages</c> が作る)が、画面に出る形(<c>UiText.Plain</c> のあと)でそのまま読めること、
/// 準備の失敗の行(左パネルの 1 行)で、最初の文が切れずに見えること。文は、Core の関数が作ったものを使う(App のテストには、Core の内部が見える)ので、
/// Core の文を変えても、このテストは、その新しい文を測る。名前には、括弧を含むもの(<c>AMD Radeon(TM) Graphics</c>)を入れる:
/// 画面は半角の「(」の前に空白を入れるので、名前の括弧が、細部の括弧の入れ子や、名前の書き換えにならないことを見る。
/// </summary>
public sealed class GpuSelectionWordsTests
{
    private const ulong Mib = 1048576UL;

    private static IEnumerable<string> AllSentences()
    {
        foreach (string name in new[] { "Example GPU", "AMD Radeon(TM) Graphics", "Intel(R) Arc(TM) A770", "" })
        {
            yield return GpuSelectionMessages.BelowMinimumVram(name, 6029UL * Mib, GpuSelector.MinimumDedicatedBytes);
            yield return GpuSelectionMessages.PropertyUnanswered(name, "内蔵か");
            yield return GpuSelectionMessages.NotFoundInGraphicsList(name, "LUID 00000000-00010C90 が、Windows のグラフィックスの一覧に見つかりませんでした");
        }
        yield return GpuSelectionMessages.NoHardwareGpu();
        yield return GpuSelectionMessages.OnlyIntegratedGpu();
        yield return GpuSelectionMessages.EnumerationFailed("CreateDXGIFactory1 が失敗しました。HRESULT 0x887A0004");
        yield return GpuSelectionMessages.EnumerationFailed("DXCoreCreateAdapterFactory を呼べませんでした");
    }

    public static IEnumerable<object[]> Cases() => AllSentences().Select(s => new object[] { s });

    [Fact]
    public void Plain_keeps_every_sentence_as_it_is_even_with_parentheses_in_the_gpu_name()
    {
        foreach (string s in AllSentences()) Assert.Equal(s, UiText.Plain(s));
    }

    [Fact]
    public void Parentheses_are_never_nested_and_the_last_one_closes_the_sentence()
    {
        foreach (string s in AllSentences())
        {
            int depth = 0;
            foreach (char c in s)
            {
                if (c == '(') depth++;
                if (c == ')') depth--;
                Assert.InRange(depth, 0, 1);
            }
            Assert.Equal(0, depth);
            Assert.EndsWith(")", s);
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task The_first_sentence_is_visible_in_the_left_panel_line_and_the_hint_has_the_whole_sentence(string reason)
    {
        string firstSentence = reason[..(reason.IndexOf('。', StringComparison.Ordinal) + 1)];
        await StaDispatcher.RunAsync(() =>
        {
            foreach (JobKind? job in new JobKind?[] { JobKind.Embed, JobKind.Vlm, null })
            {
                var panel = new IndexPanel(new TestLog(), _ => { }, () => false, new FakeShell());
                var state = new IndexState(IndexRunState.Failed, job, [], new EngineStatus(EnginePhase.Failed, reason, null), null, null, null, null, reason, 0);
                panel.ShowForTests(state, null);
                var host = new Grid { Width = WindowLayout.LeftColumnWidth, Height = 700 };
                host.Children.Add(panel);
                TestLook.Setup(host);
                host.Measure(new Size(WindowLayout.LeftColumnWidth, 700));
                host.Arrange(new Rect(0, 0, WindowLayout.LeftColumnWidth, 700));
                host.UpdateLayout();

                TextBlock note = Walk(panel).OfType<IndexRowsView>().First().Rows[6];
                Assert.StartsWith(firstSentence, note.Text, StringComparison.Ordinal);
                double needed = SecondaryWidth(firstSentence);
                Assert.True(needed <= note.ActualWidth, $"最初の文が、左パネルの 1 行に収まらない: 必要 {needed:0}、行 {note.ActualWidth:0}({firstSentence})");
                Assert.Contains(ProcessingWords.PrepareFailedPrefix(job) + reason, note.ToolTip as string ?? "", StringComparison.Ordinal);
            }
            return Task.CompletedTask;
        });
    }

    /// <summary>補足の行と同じ大きさ(12)の文字の幅。</summary>
    private static double SecondaryWidth(string text)
    {
        var tb = new TextBlock { Text = text, FontSize = 12, TextWrapping = TextWrapping.NoWrap };
        var host = new Grid();
        host.Children.Add(tb);
        TestLook.Setup(host);
        host.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return tb.DesiredSize.Width;
    }

    private static IEnumerable<DependencyObject> Walk(DependencyObject root)
    {
        yield return root;
        foreach (object child in LogicalTreeHelper.GetChildren(root))
            if (child is DependencyObject d)
                foreach (DependencyObject x in Walk(d)) yield return x;
    }
}
