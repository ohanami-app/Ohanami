using Ohanami.Core.Gpu;
using Xunit;

namespace Ohanami.Core.Tests.Gpu;

/// <summary>ログ用の、アダプターの一覧(1 行ずつ)。</summary>
public sealed class GpuAdapterLogTests
{
    [Fact]
    public void One_line_per_adapter_with_name_integrated_memory_driver_and_unanswered_properties()
    {
        DxCoreAdapter[] core =
        [
            new(0, "Alpha GPU", 100, true, false, false, 8017UL * 1048576UL, 0, 0x0020_0000_0010_0001UL, []),
            new(1, "Beta GPU", 101, true, null, null, null, null, null, ["内蔵か", "取り外せるか", "専用メモリ", "ドライバーの版"]),
        ];
        DxgiAdapter[] dxgi = [new(0, "Alpha GPU", 0, 0, 8017UL * 1048576UL, 100, 0), new(1, "Beta GPU", 0, 0, 0, 101, 0)];

        var lines = GpuAdapterLog.Describe(core, dxgi);

        Assert.Equal(2, lines.Count);
        Assert.Contains("DXGI #0", lines[0]);
        Assert.Contains("Alpha GPU", lines[0]);
        Assert.Contains("内蔵: いいえ", lines[0]);
        Assert.Contains("8017 MiB", lines[0]);
        Assert.Contains("ドライバー 32.0.16.1", lines[0]);
        Assert.Contains("LUID 00000000-00000064", lines[0]);
        Assert.Contains("答えなかった性質: なし", lines[0]);

        Assert.Contains("内蔵: (答えなかった)", lines[1]);
        Assert.Contains("専用メモリ (答えなかった)", lines[1]);
        Assert.Contains("答えなかった性質: 内蔵か、取り外せるか、専用メモリ、ドライバーの版", lines[1]);
    }

    [Fact]
    public void An_adapter_only_in_dxgi_or_only_in_dxcore_gets_its_own_line()
    {
        DxCoreAdapter[] core = [new(0, "Only Core", 200, true, false, false, 1048576UL, 0, 1, [])];
        DxgiAdapter[] dxgi = [new(0, "Only Dxgi", 0, 0, 2097152UL, 100, 0)];

        var lines = GpuAdapterLog.Describe(core, dxgi);

        Assert.Equal(2, lines.Count);
        Assert.Contains("DXCore の一覧(D3D12 のグラフィックス)に無い", lines[0]);
        Assert.Contains("Only Dxgi", lines[0]);
        Assert.Contains("DXGI の一覧に無い", lines[1]);
        Assert.Contains("Only Core", lines[1]);
    }

    [Fact]
    public void An_empty_list_still_gives_a_line()
    {
        Assert.Single(GpuAdapterLog.Describe([], []));
    }

    [Fact]
    public void Lines_are_single_lines()
    {
        DxCoreAdapter[] core = [new(0, "Alpha GPU", 100, true, false, false, 1, 0, 1, [])];
        DxgiAdapter[] dxgi = [new(0, "Alpha GPU", 0, 0, 1, 100, 0)];
        Assert.All(GpuAdapterLog.Describe(core, dxgi), l => Assert.DoesNotContain('\n', l));
        Assert.All(GpuAdapterLog.Describe(core, dxgi), l => Assert.DoesNotContain(l, char.IsControl));
    }
}
