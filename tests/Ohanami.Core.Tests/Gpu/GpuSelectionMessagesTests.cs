using System;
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

    [Fact]
    public void The_sentences_without_arguments_are_fixed()
    {
        Assert.Equal("GPU を使えません。GPU のドライバを確かめてください (Windows が見つけた GPU は、ソフトウェアで動くものだけでした)", GpuSelectionMessages.NoHardwareGpu());
        Assert.Equal("専用のメモリを持つ GPU を使えません。専用の GPU (VRAM 8GB 以上) を載せた PC で使ってください (見つかったのは内蔵 GPU だけでした)", GpuSelectionMessages.OnlyIntegratedGpu());
    }

    [Fact]
    public void The_vram_sentence_stops_the_text_search_stage_only_and_names_the_gpu_its_memory_and_the_line_in_MiB()
    {
        Assert.Equal(
            "テキスト検索のインデックスを作れません。VRAM 8GB 以上の GPU を載せた PC で使ってください (Alpha GPU: 専用メモリ 6029 MiB。下限 7168 MiB。特徴ベクトル検索は使えます)",
            GpuSelectionMessages.BelowMinimumVram("Alpha GPU", 6029UL * 1048576UL, GpuSelector.MinimumDedicatedBytes));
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

    [Fact]
    public void Every_sentence_leads_with_what_cannot_be_used_and_what_to_do_then_puts_the_detail_in_parentheses()
    {
        foreach (string s in All)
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
