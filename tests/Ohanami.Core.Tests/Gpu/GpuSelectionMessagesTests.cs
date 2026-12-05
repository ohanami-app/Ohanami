using System;
using System.Linq;
using System.Text.RegularExpressions;
using Ohanami.Core.Gpu;
using Xunit;

namespace Ohanami.Core.Tests.Gpu;

/// <summary>GPU を選べなかったときの文(ADR 0038・0047・0054)。文面を固定し、決まりごと(すべきことが先、細部は括弧の後ろ、GPU の会社の名前を入れない)を見張る。</summary>
public sealed class GpuSelectionMessagesTests
{
    private static readonly string[] All =
    [
        GpuSelectionMessages.NoHardwareGpu(),
        GpuSelectionMessages.OnlyIntegratedGpu(),
        GpuSelectionMessages.BelowMinimumVram("Alpha GPU", 6029UL * 1048576UL, GpuSelector.MinimumDedicatedBytes),
        GpuSelectionMessages.PropertyUnanswered("Alpha GPU", "内蔵か"),
        GpuSelectionMessages.PropertyUnanswered("", "専用メモリ"),

        GpuSelectionMessages.NotFoundInGraphicsList("Alpha GPU", "LUID 00000000-00010C90 が、Windows のグラフィックスの一覧に見つかりませんでした"),
        GpuSelectionMessages.EnumerationFailed("CreateDXGIFactory1 が失敗しました。HRESULT 0x887A0004"),
    ];

    /// <summary>括弧を含む名前(実際の GPU の名前にある形)。会社名が入るので、会社名の見張りには使わない。</summary>
    private static readonly string[] WithParenthesizedNames =
    [
        GpuSelectionMessages.BelowMinimumVram("AMD Radeon(TM) Graphics", 485UL * 1048576UL, GpuSelector.MinimumDedicatedBytes),
        GpuSelectionMessages.PropertyUnanswered("Intel(R) Arc(TM) A770 Graphics", "内蔵か"),
        GpuSelectionMessages.NotFoundInGraphicsList("Example (Pro) GPU", "LUID 00000000-00010C90 の GPU の名前が違いました。今は「" + GpuSelectionMessages.ScreenName("Other(R) GPU(TM)") + "」です"),
    ];

    [Fact]
    public void The_sentences_without_arguments_are_fixed()
    {
        Assert.Equal("GPU を使えません。GPU のドライバが入っているか確かめてください (Windows が見つけたのは、GPU の代わりに CPU で画面を描く仕組みだけでした)", GpuSelectionMessages.NoHardwareGpu());
        Assert.Equal("内蔵でない別付けの GPU が見つかりません。別付けの GPU (VRAM 8GB 以上) を載せた PC で使ってください。載せている場合は、その GPU のドライバが入っているか確かめてください (見つかったのは内蔵 GPU だけでした)", GpuSelectionMessages.OnlyIntegratedGpu());
    }

    [Fact]
    public void The_sentences_call_a_GPU_that_is_not_built_in_a_separate_GPU_and_do_not_use_words_a_reader_cannot_place()
    {
        // 「専用」は VRAM の専用メモリを指す。内蔵でない GPU は「別付けの GPU」と言う
        Assert.DoesNotContain("専用の GPU", GpuSelectionMessages.OnlyIntegratedGpu(), StringComparison.Ordinal);
        Assert.DoesNotContain("専用のメモリを持つ", GpuSelectionMessages.OnlyIntegratedGpu(), StringComparison.Ordinal);
        Assert.StartsWith("内蔵でない別付けの GPU が見つかりません。", GpuSelectionMessages.OnlyIntegratedGpu(), StringComparison.Ordinal);
        // 「ソフトウェアで動く GPU」は、何のことか伝わらない。何が見つかったかを、CPU で画面を描く仕組みと言う
        Assert.DoesNotContain("ソフトウェア", GpuSelectionMessages.NoHardwareGpu(), StringComparison.Ordinal);
        Assert.Contains("CPU で画面を描く仕組み", GpuSelectionMessages.NoHardwareGpu(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_vram_sentence_stops_the_text_search_stage_only_and_names_the_gpu_its_memory_and_the_line_in_MiB()
    {
        Assert.Equal(
            "テキスト検索のインデックスを作れません。VRAM 8GB 以上の GPU を載せた PC で使ってください (Alpha GPU: 専用メモリ 6029 MiB。下限 7168 MiB)",
            GpuSelectionMessages.BelowMinimumVram("Alpha GPU", 6029UL * 1048576UL, GpuSelector.MinimumDedicatedBytes));
        Assert.Equal(   // 名前が空でも、「(: 」にならない
            "テキスト検索のインデックスを作れません。VRAM 8GB 以上の GPU を載せた PC で使ってください (専用メモリ 6029 MiB。下限 7168 MiB)",
            GpuSelectionMessages.BelowMinimumVram("", 6029UL * 1048576UL, GpuSelector.MinimumDedicatedBytes));
    }

    [Fact]
    public void The_unanswered_sentence_names_the_property_and_the_gpu_when_known()
    {
        Assert.Equal(
            "GPU の種類を確かめられません。GPU のドライバを更新するか、入れ直してください (Alpha GPU: ドライバが「内蔵か」に答えませんでした)",
            GpuSelectionMessages.PropertyUnanswered("Alpha GPU", "内蔵か"));
        Assert.Equal(
            "GPU の種類を確かめられません。GPU のドライバを更新するか、入れ直してください (ドライバが「専用メモリ」に答えませんでした)",
            GpuSelectionMessages.PropertyUnanswered("", "専用メモリ"));
    }

    [Theory]
    [InlineData("AMD Radeon(TM) Graphics", "AMD Radeon Graphics")]
    [InlineData("Intel(R) Arc(TM) A770 Graphics", "Intel Arc A770 Graphics")]
    [InlineData("AMD Radeon(TM)Graphics", "AMD Radeon Graphics")]   // 印の後ろに空白が無くても、語がつながらない
    [InlineData("Intel(R)Arc(TM)A770", "Intel Arc A770")]
    [InlineData("Example (Pro) GPU", "Example [Pro] GPU")]
    [InlineData("  Spaced   Name  ", "Spaced Name")]
    [InlineData("Alpha GPU", "Alpha GPU")]
    [InlineData("", "")]
    public void The_name_on_screen_has_no_parentheses_so_the_detail_stays_one_pair(string name, string onScreen)
    {
        Assert.Equal(onScreen, GpuSelectionMessages.ScreenName(name));
    }

    [Fact]
    public void A_name_with_parentheses_keeps_the_sentence_form_and_the_original_name_stays_in_the_log_lines()
    {
        string s = GpuSelectionMessages.BelowMinimumVram("AMD Radeon(TM) Graphics", 485UL * 1048576UL, GpuSelector.MinimumDedicatedBytes);
        Assert.Equal("テキスト検索のインデックスを作れません。VRAM 8GB 以上の GPU を載せた PC で使ってください (AMD Radeon Graphics: 専用メモリ 485 MiB。下限 7168 MiB)", s);
        string unanswered = GpuSelectionMessages.PropertyUnanswered("Intel(R) Arc(TM) A770", "内蔵か");
        Assert.Equal("GPU の種類を確かめられません。GPU のドライバを更新するか、入れ直してください (Intel Arc A770: ドライバが「内蔵か」に答えませんでした)", unanswered);
        // ログの行には、DXGI が返した名前のまま書く
        var line = Assert.Single(GpuAdapterLog.Describe([], [new DxgiAdapter(0, "AMD Radeon(TM) Graphics", 0, 0, 0, 1, 0)]));
        Assert.Contains("AMD Radeon(TM) Graphics", line);
    }

    [Fact]
    public void The_name_in_a_lookup_failure_is_written_for_the_screen_too()
    {
        var r = GpuDeviceLookup.Resolve(new GpuIdentity(1, "Wanted GPU"), [new DxgiAdapter(0, "Other(R) GPU(TM)", 0, 0, 0, 1, 0)]);
        Assert.False(r.Succeeded);
        Assert.Contains("今は「Other GPU」です", r.Message);
        Assert.DoesNotContain("(R)", r.Message);
    }

    [Fact]
    public void Every_sentence_leads_with_what_cannot_be_used_or_found_and_what_to_do_then_puts_the_detail_in_parentheses()
    {
        foreach (string s in All.Concat(WithParenthesizedNames))
        {
            // 「{使えないもの}。{すべきこと} ({細部})」: 最後に細部の括弧(入れ子にしない)。括弧の前は半角の空白 1 つ(ADR 0038)
            Assert.Matches(new Regex(@"^[^。]+。.+ \([^()]*\)$"), s);
            Assert.EndsWith(")", s);
            Assert.DoesNotContain("  ", s);
        }
    }

    [Fact]
    public void The_sentences_do_not_name_a_gpu_vendor_or_a_compute_stack()
    {
        foreach (string s in All)
        {
            Assert.DoesNotContain("NVIDIA", s, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("CUDA", s, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("AMD", s, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Radeon", s, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void The_sentences_carry_no_code_spellings_or_enum_names()
    {
        string[] spellings = ["GpuSelection", "NoHardwareGpu", "OnlyIntegratedGpu", "BelowMinimumVram", "PropertyUnanswered", "NotFoundInGraphicsList", "EnumerationFailed", "IDXCore", "IDXGI", "Exception", "ComCall"];
        foreach (string s in All)
            foreach (string spelling in spellings) Assert.DoesNotContain(spelling, s, StringComparison.Ordinal);
    }

    [Fact]
    public void The_sentences_use_the_polite_style_and_end_the_leading_part_with_a_full_stop()
    {
        foreach (string s in All)
        {
            int stop = s.IndexOf('。', StringComparison.Ordinal);
            Assert.True(stop > 0, s);
            string lead = s[..stop];
            Assert.True(lead.EndsWith("ません", StringComparison.Ordinal) || lead.EndsWith("です", StringComparison.Ordinal), $"最初の文が、です・ます調でない: {lead}");
        }
    }

    [Fact]
    public void The_8GB_wording_matches_the_line()
    {
        // 文は「VRAM 8GB 以上」と言い、線の数字は 8GB 級(8017 MiB)を通し、6GB 級(最大 6144 MiB)を止める
        Assert.True(8017UL >= GpuSelector.MinimumDedicatedMiB);
        Assert.True(6144UL < GpuSelector.MinimumDedicatedMiB);
        Assert.Contains("VRAM 8GB 以上", GpuSelectionMessages.OnlyIntegratedGpu());
    }
}
