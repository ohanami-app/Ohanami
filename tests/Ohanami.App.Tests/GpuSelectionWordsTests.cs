using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Ohanami.Core;
using Xunit;

namespace Ohanami.App.Tests;

/// <summary>
/// GPU を選べなかったときの文(ADR 0054。Core の <c>GpuSelectionMessages</c> が作る)が、画面に出る形(<c>UiText.Plain</c> のあと)でそのまま読めること、
/// 準備の失敗の行(左パネルの 1 行)で、最初の文が切れずに見えること。文面は、Core の文を書き写している(Core の文を変えたら、ここも変える。App は Core の内部の型を参照できない)。
/// </summary>
public sealed class GpuSelectionWordsTests
{
    private static readonly (string First, string Full)[] Sentences =
    [
        ("GPU を使えません。", "GPU を使えません。GPU のドライバを確かめてください (Windows が見つけた GPU は、ソフトウェアで動くものだけでした)"),
        ("専用のメモリを持つ GPU を使えません。", "専用のメモリを持つ GPU を使えません。専用の GPU (VRAM 8GB 以上) を載せた PC で使ってください (見つかったのは内蔵 GPU だけでした)"),
        ("テキスト検索のインデックスを作れません。", "テキスト検索のインデックスを作れません。VRAM 8GB 以上の GPU を載せた PC で使ってください (Example GPU: 専用メモリ 6029 MiB。下限 7168 MiB。特徴ベクトル検索は使えます)"),
        ("GPU の種類を確かめられません。", "GPU の種類を確かめられません。GPU のドライバを更新するか、入れ直してください (Example GPU: ドライバが「内蔵か」に答えませんでした)"),
        ("使う GPU を特定できません。", "使う GPU を特定できません。アプリを起動し直し、直らなければ GPU のドライバを入れ直してください (Example GPU: LUID 00000000-00010C90 が、Windows のグラフィックスの一覧に見つかりませんでした)"),
        ("GPU の一覧を Windows から読めません。", "GPU の一覧を Windows から読めません。GPU のドライバを確かめ、Windows を更新してください (CreateDXGIFactory1 が失敗しました。HRESULT 0x887A0004)"),
    ];

    public static IEnumerable<object[]> Cases() => Sentences.Select(s => new object[] { s.First, s.Full });

    [Fact]
    public void Plain_keeps_the_sentences_as_they_are()
    {
        foreach (var s in Sentences) Assert.Equal(s.Full, UiText.Plain(s.Full));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task The_first_sentence_is_visible_in_the_left_panel_line_and_the_hint_has_the_whole_sentence(string firstSentence, string reason)
    {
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
