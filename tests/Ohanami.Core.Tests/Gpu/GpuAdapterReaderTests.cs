using System;
using System.Linq;
using Ohanami.Core.Gpu;
using Xunit;

namespace Ohanami.Core.Tests.Gpu;

/// <summary>
/// DXGI と DXCore を、この PC の実物で読む(Windows のテスト。デバイスは作らず、GPU に負荷は掛けない)。
/// 見るのは「読めること」と、読んだ値の矛盾の無さ。この PC のアダプターの数・名前・メモリの量は、固定しない(GPU の無いランナーでも、ソフトウェアのアダプターが読める)。
/// vtable の番号を 1 つ間違えると、別のメソッドを呼んで、読んだ値が壊れる(名前が空・LUID が一致しない・メモリが 0 など)ので、その矛盾で見張る。
/// </summary>
public sealed class GpuAdapterReaderTests
{
    private static void RequireWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows でだけ読める");

    [Fact]
    public void DXGI_adapters_can_be_listed_with_names_and_unique_luids()
    {
        RequireWindows();
        var list = DxgiReader.List();
        Assert.NotEmpty(list);   // Windows には、ソフトウェアのアダプター(Microsoft Basic Render Driver)が必ずある
        Assert.Equal(Enumerable.Range(0, list.Count), list.Select(a => a.Index));
        Assert.All(list, a => Assert.False(string.IsNullOrWhiteSpace(a.Name)));
        Assert.Equal(list.Count, list.Select(a => a.Luid).Distinct().Count());
    }

    [Fact]
    public void DXCore_graphics_adapters_can_be_listed_and_each_one_is_found_in_DXGI_by_luid()
    {
        RequireWindows();
        var dxgi = DxgiReader.List();
        var core = DxCoreReader.List(DxCoreReader.AttributeD3D12Graphics);
        Assert.NotEmpty(core);
        Assert.All(core, a => Assert.Contains(dxgi, d => d.Luid == a.Luid));
        Assert.All(core, a => Assert.False(string.IsNullOrWhiteSpace(a.Name)));
    }

    [Fact]
    public void The_names_read_by_DXCore_and_DXGI_agree_for_the_same_luid()
    {
        RequireWindows();
        var dxgi = DxgiReader.List();
        foreach (var a in DxCoreReader.List(DxCoreReader.AttributeD3D12Graphics))
            Assert.Equal(dxgi.First(d => d.Luid == a.Luid).Name.Trim(), a.Name.Trim());   // 名前の読みの型と大きさが合っている印
    }

    [Fact]
    public void The_dedicated_memory_read_by_DXGI_and_DXCore_agree_for_the_same_luid()
    {
        RequireWindows();
        var dxgi = DxgiReader.List();
        foreach (var a in DxCoreReader.List(DxCoreReader.AttributeD3D12Graphics).Where(a => a.IsHardware == true && a.DedicatedBytes is not null))
            Assert.Equal(a.DedicatedBytes!.Value, dxgi.First(d => d.Luid == a.Luid).DedicatedBytes);   // DXGI の構造体の欄の並びが合っている印
    }

    [Fact]
    public void The_DXGI_description_struct_has_the_size_of_the_native_one()
    {
        RequireWindows();
        // DXGI_ADAPTER_DESC1: WCHAR[128] 256 + uint 4 つ 16 + SIZE_T 3 つ 24 + LUID 8 + Flags 4 + 詰め 4 = 312(x64)
        Assert.Equal(312, System.Runtime.InteropServices.Marshal.SizeOf<DxgiReader.Desc1>());
    }

    [Fact]
    public void Hardware_adapters_answer_the_properties_the_rule_needs_and_the_values_make_sense()
    {
        RequireWindows();
        var core = DxCoreReader.List(DxCoreReader.AttributeD3D12Graphics);
        Assert.All(core, a => Assert.NotNull(a.IsHardware));
        foreach (var a in core.Where(a => a.IsHardware == true))
        {
            Assert.NotNull(a.IsIntegrated);
            Assert.NotNull(a.DedicatedBytes);
            Assert.NotNull(a.DriverVersion);
            Assert.True(a.DriverVersion > 0UL);
            if (a.IsIntegrated == false) Assert.True(a.DedicatedBytes > 0UL, "内蔵でない GPU の専用メモリが 0");
            Assert.DoesNotContain("内蔵か", a.Unanswered);
        }
    }

    [Fact]
    public void A_property_the_driver_does_not_support_is_null_and_listed_not_read_as_zero()
    {
        RequireWindows();
        foreach (var a in DxCoreReader.List(DxCoreReader.AttributeD3D12Graphics))
        {
            Assert.Equal(a.IsIntegrated is null, a.Unanswered.Contains("内蔵か"));
            Assert.Equal(a.DedicatedBytes is null, a.Unanswered.Contains("専用メモリ"));
            Assert.Equal(a.DriverVersion is null, a.Unanswered.Contains("ドライバーの版"));
        }
    }

    [Fact]
    public void The_software_adapter_is_not_a_hardware_adapter()
    {
        RequireWindows();
        var soft = DxgiReader.List().Where(d => (d.Flags & 2) != 0).ToList();   // DXGI_ADAPTER_FLAG_SOFTWARE
        var core = DxCoreReader.List(DxCoreReader.AttributeD3D12Graphics);
        foreach (var d in soft)
            foreach (var c in core.Where(c => c.Luid == d.Luid)) Assert.False(c.IsHardware);   // DXGI のソフトウェア印と、DXCore の IsHardware が逆を言う
    }

    [Fact]
    public void Inspect_reads_this_machine_and_always_gives_adapter_lines()
    {
        RequireWindows();
        GpuInspection r = GpuSelector.Inspect(GpuSelector.MinimumDedicatedBytes);
        Assert.NotEmpty(r.AdapterLines);
        Assert.All(r.AdapterLines, l => Assert.False(string.IsNullOrWhiteSpace(l)));
        // 選べたなら、選んだ GPU は、一覧の中の、内蔵でない・線以上のもの。選べないなら、理由と文がある
        if (r.Selection.Succeeded)
        {
            SelectedGpu g = r.Selection.Gpu!;
            Assert.Equal(GpuSelectionFailure.None, r.Selection.Failure);
            Assert.True(g.DedicatedBytes >= GpuSelector.MinimumDedicatedBytes);
            Assert.Contains(DxgiReader.List(), d => d.Luid == g.Luid && d.Index == g.DxgiIndex && d.Name == g.Name);
            Assert.Contains(r.AdapterLines, l => l.Contains(GpuIdentity.FormatLuid(g.Luid), StringComparison.Ordinal));
            // 別のプロセスに渡す印から、同じ番号が引ける
            GpuDeviceResolution back = GpuSelector.ResolveDeviceId(g.Identity);
            Assert.True(back.Succeeded, back.Message);
            Assert.Equal(g.DxgiIndex, back.DeviceId);
        }
        else
        {
            Assert.NotEqual(GpuSelectionFailure.None, r.Selection.Failure);
            Assert.False(string.IsNullOrWhiteSpace(r.Selection.Message));
            Assert.Null(r.Selection.Gpu);
        }
    }

    [Fact]
    public void ResolveDeviceId_refuses_a_luid_that_does_not_exist()
    {
        RequireWindows();
        GpuDeviceResolution r = GpuSelector.ResolveDeviceId(new GpuIdentity(0x7FFF_FFFF_0000_0001L, "No Such GPU"));
        Assert.False(r.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(r.Message));
    }
}
