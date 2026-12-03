using System;
using System.Collections.Generic;
using System.Linq;
using Ohanami.Core.Gpu;
using Xunit;

namespace Ohanami.Core.Tests.Gpu;

/// <summary>
/// GPU を選ぶ規則(ADR 0054)を、合成したアダプターで確かめる。COM には触れない(この PC の実物の読みは GpuAdapterReaderTests)。
/// 合成に使う名前・LUID・メモリの量は作った値で、手元の機械の中身ではない。
/// </summary>
public sealed class GpuSelectionRuleTests
{
    private const ulong Min = GpuSelector.MinimumDedicatedBytes;

    private static DxCoreAdapter Core(int index, string name, long luid, bool? hardware, bool? integrated, ulong? mib, IReadOnlyList<string>? unanswered = null) =>
        new(index, name, luid, hardware, integrated, false, mib is { } m ? m * 1048576UL : null, 0, 0x0020_0000_0010_0001UL, unanswered ?? []);

    private static DxgiAdapter Dxgi(int index, string name, long luid) => new(index, name, 0, 0, 0, luid, 0);

    private static readonly DxgiAdapter[] FourAdapters =
    [
        Dxgi(0, "Big GPU", 100), Dxgi(1, "Small GPU", 101), Dxgi(2, "Twin GPU", 102), Dxgi(3, "Soft", 103),
    ];

    private static GpuSelection Select(IReadOnlyList<DxCoreAdapter> core, ulong min = Min) => GpuSelectionRule.Select(core, FourAdapters, min);

    [Fact]
    public void Picks_the_discrete_gpu_among_integrated_discrete_and_software()
    {
        var r = Select([Core(0, "Small GPU", 101, true, true, 486), Core(1, "Big GPU", 100, true, false, 8017), Core(2, "Soft", 103, false, false, 0)]);
        Assert.True(r.Succeeded);
        Assert.Equal(GpuSelectionFailure.None, r.Failure);
        Assert.Equal(new SelectedGpu("Big GPU", 100, 0, 8017UL * 1048576UL, "32.0.16.1"), r.Gpu);
        Assert.Equal(new GpuIdentity(100, "Big GPU"), r.Gpu!.Identity);
    }

    [Fact]
    public void An_integrated_gpu_is_never_chosen_even_when_it_looks_larger()
    {
        var r = Select([Core(0, "Small GPU", 101, true, true, 16000), Core(1, "Big GPU", 100, true, false, 8017)]);
        Assert.Equal("Big GPU", r.Gpu!.Name);
    }

    [Fact]
    public void The_largest_dedicated_memory_wins_regardless_of_the_dxgi_index()
    {
        var r = Select([Core(0, "Small GPU", 101, true, false, 8017), Core(1, "Twin GPU", 102, true, false, 16000)]);
        Assert.Equal(2, r.Gpu!.DxgiIndex);
    }

    [Fact]
    public void A_tie_goes_to_the_lower_dxgi_index_not_the_dxcore_order()
    {
        // DXCore の並びは逆(Twin が先)でも、DXGI の番号が小さい Big を取る
        var r = Select([Core(0, "Twin GPU", 102, true, false, 8017), Core(1, "Big GPU", 100, true, false, 8017)]);
        Assert.Equal("Big GPU", r.Gpu!.Name);
        Assert.Equal(0, r.Gpu.DxgiIndex);
    }

    [Fact]
    public void The_name_and_index_come_from_dxgi_by_luid()
    {
        var r = GpuSelectionRule.Select([Core(0, "Name From DXCore", 101, true, false, 8017)], FourAdapters, Min);
        Assert.Equal("Small GPU", r.Gpu!.Name);
        Assert.Equal(1, r.Gpu.DxgiIndex);
    }

    [Fact]
    public void The_driver_version_is_formatted_as_four_numbers_and_is_null_when_unanswered()
    {
        var noDriver = new DxCoreAdapter(0, "Big GPU", 100, true, false, false, 8017UL * 1048576UL, 0, null, ["ドライバーの版"]);
        Assert.Equal("32.0.16.1", Select([Core(0, "Big GPU", 100, true, false, 8017)]).Gpu!.DriverVersion);
        Assert.Null(Select([noDriver]).Gpu!.DriverVersion);
    }

    [Fact]
    public void Software_adapters_only_stops_with_NoHardwareGpu()
    {
        var r = Select([Core(0, "Soft", 103, false, false, 0)]);
        Assert.Equal(GpuSelectionFailure.NoHardwareGpu, r.Failure);
        Assert.Null(r.Gpu);
        Assert.False(r.Succeeded);
    }

    [Fact]
    public void An_empty_list_stops_with_NoHardwareGpu()
    {
        Assert.Equal(GpuSelectionFailure.NoHardwareGpu, Select([]).Failure);
    }

    [Fact]
    public void Integrated_only_stops_with_OnlyIntegratedGpu()
    {
        var r = Select([Core(0, "Small GPU", 101, true, true, 16000), Core(1, "Soft", 103, false, false, 0)]);
        Assert.Equal(GpuSelectionFailure.OnlyIntegratedGpu, r.Failure);
    }

    [Theory]
    [InlineData(7168UL, true)]    // 線ちょうどは通る
    [InlineData(7167UL, false)]   // 1 MiB 下は止まる
    [InlineData(8017UL, true)]    // 8GB 級(この PC の RTX 3070 の、Windows の読み)
    [InlineData(8192UL, true)]
    [InlineData(12288UL, true)]
    [InlineData(6144UL, false)]   // 6GB 級の上限(専用メモリは、搭載量を超えない)
    [InlineData(5900UL, false)]
    [InlineData(4096UL, false)]
    [InlineData(2048UL, false)]
    public void The_vram_line_passes_8GB_class_and_stops_6GB_class(ulong mib, bool passes)
    {
        var r = Select([Core(0, "Big GPU", 100, true, false, mib)]);
        Assert.Equal(passes, r.Succeeded);
        if (!passes) Assert.Equal(GpuSelectionFailure.BelowMinimumVram, r.Failure);
    }

    [Theory]
    [InlineData(6029UL)]
    [InlineData(2048UL)]
    [InlineData(1UL)]
    public void Without_the_line_a_small_discrete_gpu_is_still_chosen(ulong mib)
    {
        // 特徴ベクトルを作る段は、線を使わずに選ぶ(線で止めるのは VLM の段だけ)
        var r = Select([Core(0, "Big GPU", 100, true, false, mib)], GpuSelector.NoMinimum);
        Assert.True(r.Succeeded);
        Assert.Equal("Big GPU", r.Gpu!.Name);
    }

    [Fact]
    public void Without_the_line_integrated_only_and_no_hardware_still_stop()
    {
        Assert.Equal(GpuSelectionFailure.OnlyIntegratedGpu, Select([Core(0, "Small GPU", 101, true, true, 16000)], GpuSelector.NoMinimum).Failure);
        Assert.Equal(GpuSelectionFailure.NoHardwareGpu, Select([Core(0, "Soft", 103, false, false, 0)], GpuSelector.NoMinimum).Failure);
        Assert.Equal(GpuSelectionFailure.PropertyUnanswered, Select([Core(0, "Big GPU", 100, true, false, null, ["専用メモリ"])], GpuSelector.NoMinimum).Failure);
    }

    [Fact]
    public void The_vram_line_is_7_GiB()
    {
        Assert.Equal(7168UL, GpuSelector.MinimumDedicatedMiB);
        Assert.Equal(7168UL * 1024 * 1024, GpuSelector.MinimumDedicatedBytes);
    }

    [Fact]
    public void The_line_is_checked_against_the_largest_gpu_only()
    {
        // 小さい GPU が線の下でも、大きい GPU が線の上なら通る
        var r = Select([Core(0, "Small GPU", 101, true, false, 2048), Core(1, "Big GPU", 100, true, false, 8017)]);
        Assert.True(r.Succeeded);
    }

    [Fact]
    public void A_luid_missing_from_dxgi_stops_with_NotFoundInGraphicsList()
    {
        var r = Select([Core(0, "Ghost GPU", 999, true, false, 8017)]);
        Assert.Equal(GpuSelectionFailure.NotFoundInGraphicsList, r.Failure);
        Assert.Contains("00000000-000003E7", r.Message);   // 999 の LUID の文字列
    }

    [Fact]
    public void A_gpu_below_the_line_is_reported_before_the_missing_luid()
    {
        var r = Select([Core(0, "Ghost GPU", 999, true, false, 2048)]);
        Assert.Equal(GpuSelectionFailure.BelowMinimumVram, r.Failure);
    }

    [Fact]
    public void An_unanswered_integrated_flag_stops_instead_of_passing_the_adapter()
    {
        var r = Select([Core(0, "Big GPU", 100, true, null, 8017, ["内蔵か"])]);
        Assert.Equal(GpuSelectionFailure.PropertyUnanswered, r.Failure);
        Assert.Contains("内蔵か", r.Message);
        Assert.Contains("Big GPU", r.Message);
    }

    [Fact]
    public void An_unanswered_hardware_flag_stops()
    {
        var r = Select([Core(0, "Big GPU", 100, null, false, 8017, ["実体があるか"])]);
        Assert.Equal(GpuSelectionFailure.PropertyUnanswered, r.Failure);
        Assert.Contains("実体があるか", r.Message);
    }

    [Fact]
    public void An_unanswered_integrated_flag_on_a_software_adapter_does_not_matter()
    {
        // 実体でないものの「内蔵か」は、規則に使わない
        var r = Select([Core(0, "Big GPU", 100, true, false, 8017), Core(1, "Soft", 103, false, null, 0, ["内蔵か"])]);
        Assert.True(r.Succeeded);
    }

    [Fact]
    public void An_integrated_gpu_with_unanswered_dedicated_memory_does_not_matter()
    {
        // 内蔵の GPU は、規則の 2 で外れる。専用メモリを答えるかどうかは見ない
        var r = Select([Core(0, "Small GPU", 101, true, true, null, ["専用メモリ"]), Core(1, "Big GPU", 100, true, false, 8017)]);
        Assert.True(r.Succeeded);
        Assert.Equal("Big GPU", r.Gpu!.Name);
    }

    [Fact]
    public void Of_two_equal_sized_gpus_the_one_found_in_dxgi_wins_even_with_a_larger_dxcore_index()
    {
        // DXGI に無い方(LUID 999)は、番号を持たないので、同じ大きさなら後ろに回る
        var r = Select([Core(0, "Ghost GPU", 999, true, false, 8017), Core(1, "Big GPU", 100, true, false, 8017)]);
        Assert.True(r.Succeeded);
        Assert.Equal("Big GPU", r.Gpu!.Name);
    }

    [Fact]
    public void A_larger_gpu_missing_from_dxgi_is_chosen_and_stops_with_NotFoundInGraphicsList()
    {
        // 大きさが先。DXGI に無い方が大きいなら、それを取って、番号が決められずに止める(小さい方に、黙って替えない)
        var r = Select([Core(0, "Ghost GPU", 999, true, false, 16000), Core(1, "Big GPU", 100, true, false, 8017)]);
        Assert.Equal(GpuSelectionFailure.NotFoundInGraphicsList, r.Failure);
    }

    [Fact]
    public void One_byte_below_the_line_stops()
    {
        var below = new DxCoreAdapter(0, "Big GPU", 100, true, false, false, Min - 1, 0, 0x0020_0000_0010_0001UL, []);
        var at = new DxCoreAdapter(0, "Big GPU", 100, true, false, false, Min, 0, 0x0020_0000_0010_0001UL, []);
        Assert.Equal(GpuSelectionFailure.BelowMinimumVram, Select([below]).Failure);
        Assert.True(Select([at]).Succeeded);
    }

    [Fact]
    public void An_unanswered_dedicated_memory_stops_instead_of_reading_it_as_zero()
    {
        var r = Select([Core(0, "Big GPU", 100, true, false, null, ["専用メモリ"])]);
        Assert.Equal(GpuSelectionFailure.PropertyUnanswered, r.Failure);
        Assert.Contains("専用メモリ", r.Message);
    }

    [Fact]
    public void Failures_carry_a_message_and_success_carries_none()
    {
        Assert.Equal("", Select([Core(0, "Big GPU", 100, true, false, 8017)]).Message);
        foreach (var r in new[]
                 {
                     Select([]),
                     Select([Core(0, "Small GPU", 101, true, true, 1)]),
                     Select([Core(0, "Big GPU", 100, true, false, 1)]),
                     Select([Core(0, "Big GPU", 100, true, null, 8017)]),
                     Select([Core(0, "Ghost", 999, true, false, 8017)]),
                 })
            Assert.False(string.IsNullOrWhiteSpace(r.Message));
    }
}
