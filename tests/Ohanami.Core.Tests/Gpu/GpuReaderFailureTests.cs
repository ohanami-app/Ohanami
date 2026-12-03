using System;
using System.Collections.Generic;
using System.Linq;
using Ohanami.Core.Gpu;
using Xunit;
using static Ohanami.Core.Tests.Gpu.FakeCom;

namespace Ohanami.Core.Tests.Gpu;

/// <summary>
/// 読む処理(DxgiReader・DxCoreReader)を、偽の COM のオブジェクト(<see cref="FakeCom"/>)で動かす。
/// 失敗の道(一覧の途中の失敗・DLL が無い・GetProperty の失敗)と、読みの型・大きさ、解放の漏れを見る。実機の COM には触れない。
/// </summary>
public sealed class GpuReaderFailureTests
{
    private static readonly Guid Graphics = DxCoreReader.AttributeD3D12Graphics;

    // ---- DXGI の一覧 ----

    [Fact]
    public void DXGI_list_ends_at_NOT_FOUND_and_reads_every_adapter_and_releases_everything()
    {
        using var com = new FakeCom();
        var list = DxgiReader.List(com.DxgiFactory(new DxgiEntry(0, "Alpha GPU", 8017UL << 20, 0x10C90), new DxgiEntry(0, "Beta GPU", 0, (3L << 32) | 7)));
        Assert.Equal(2, list.Count);
        Assert.Equal(new DxgiAdapter(0, "Alpha GPU", 0, 0, 8017UL << 20, 0x10C90, 0), list[0]);
        Assert.Equal((3L << 32) | 7, list[1].Luid);
        com.AssertAllReleased();
    }

    [Fact]
    public void DXGI_failure_midway_is_a_failure_with_the_hresult_not_the_end_of_the_list()
    {
        using var com = new FakeCom();
        var e = Assert.Throws<GpuEnumerationException>(() =>
            DxgiReader.List(com.DxgiFactory(new DxgiEntry(0, "Alpha GPU", 1, 1), new DxgiEntry(DeviceRemoved))));
        Assert.Equal(DeviceRemoved, e.FailedHresult);
        Assert.Equal("IDXGIFactory1::EnumAdapters1", e.Stage);
        com.AssertAllReleased();
    }

    [Fact]
    public void DXGI_S_FALSE_is_not_the_end_of_the_list_either()
    {
        using var com = new FakeCom();
        var e = Assert.Throws<GpuEnumerationException>(() => DxgiReader.List(com.DxgiFactory(new DxgiEntry(1))));
        Assert.Equal(1, e.FailedHresult);
        com.AssertAllReleased();
    }

    [Fact]
    public void DXGI_GetDesc1_failure_is_a_failure_and_the_adapter_is_released()
    {
        using var com = new FakeCom();
        var e = Assert.Throws<GpuEnumerationException>(() => DxgiReader.List(com.DxgiFactory(new DxgiEntry(0, "Alpha GPU", 1, 1, GetDescHr: Fail))));
        Assert.Equal(Fail, e.FailedHresult);
        Assert.Equal("IDXGIAdapter1::GetDesc1", e.Stage);
        com.AssertAllReleased();
    }

    [Fact]
    public void DXGI_factory_failure_has_the_hresult()
    {
        var e = Assert.Throws<GpuEnumerationException>(() => DxgiReader.List(FailingFactory(Fail)));
        Assert.Equal(Fail, e.FailedHresult);
        Assert.Equal("CreateDXGIFactory1", e.Stage);
    }

    // ---- DLL が無い ----

    [Fact]
    public void A_missing_dll_is_a_failure_without_an_hresult_for_both_readers()
    {
        var dxgi = Assert.Throws<GpuEnumerationException>(() => DxgiReader.List(MissingDll("dxgi.dll")));
        var core = Assert.Throws<GpuEnumerationException>(() => DxCoreReader.List(Graphics, MissingDll("dxcore.dll")));
        Assert.Null(dxgi.FailedHresult);
        Assert.Null(core.FailedHresult);
        Assert.Equal("CreateDXGIFactory1", dxgi.Stage);
        Assert.Equal("DXCoreCreateAdapterFactory", core.Stage);
        Assert.IsType<DllNotFoundException>(dxgi.InnerException);
    }

    [Fact]
    public void Inspect_turns_a_missing_dll_into_EnumerationFailed_with_a_sentence_and_one_log_line()
    {
        GpuInspection r = GpuSelector.Inspect(GpuSelector.MinimumDedicatedBytes,
            () => DxCoreReader.List(Graphics, MissingDll("dxcore.dll")), () => DxgiReader.List(MissingDll("dxgi.dll")));
        Assert.Equal(GpuSelectionFailure.EnumerationFailed, r.Selection.Failure);
        Assert.False(r.Selection.Succeeded);
        Assert.Equal("GPU の一覧を Windows から読めません。GPU のドライバを確かめ、Windows を更新してください (DXCoreCreateAdapterFactory を呼べませんでした)", r.Selection.Message);
        Assert.IsType<GpuEnumerationException>(r.Selection.Error);
        Assert.Single(r.AdapterLines);
    }

    [Fact]
    public void Inspect_turns_a_failure_midway_into_EnumerationFailed_with_the_hresult()
    {
        using var com = new FakeCom();
        GpuInspection r = GpuSelector.Inspect(GpuSelector.MinimumDedicatedBytes,
            () => DxCoreReader.List(Graphics, com.DxCoreFactory(Adapter("Alpha GPU", 100))),
            () => DxgiReader.List(com.DxgiFactory(new DxgiEntry(0, "Alpha GPU", 8UL << 30, 100), new DxgiEntry(DeviceRemoved))));
        Assert.Equal(GpuSelectionFailure.EnumerationFailed, r.Selection.Failure);
        Assert.Equal("GPU の一覧を Windows から読めません。GPU のドライバを確かめ、Windows を更新してください (IDXGIFactory1::EnumAdapters1 が失敗しました。HRESULT 0x887A0005)", r.Selection.Message);
        com.AssertAllReleased();
    }

    [Fact]
    public void ResolveDeviceId_turns_a_read_failure_into_a_failed_resolution_with_a_sentence()
    {
        GpuDeviceResolution r = GpuSelector.ResolveDeviceId(new GpuIdentity(100, "Alpha GPU"), () => DxgiReader.List(FailingFactory(DeviceRemoved)));
        Assert.False(r.Succeeded);
        Assert.Equal(-1, r.DeviceId);
        Assert.Contains("HRESULT 0x887A0005", r.Message);
        Assert.NotNull(r.Error);
    }

    // ---- DXCore の読み ----

    [Fact]
    public void DXCore_values_are_read_with_the_right_types_and_sizes()
    {
        using var com = new FakeCom();
        var list = DxCoreReader.List(Graphics, com.DxCoreFactory(
            Adapter("Alpha GPU", 0x10C90, hardware: true, integrated: false, dedicated: 8017UL << 20, driver: 0x0020_0000_0010_0001UL),
            Adapter("Beta GPU", (5L << 32) | 7, hardware: true, integrated: true, dedicated: 485UL << 20)));
        Assert.Equal(2, list.Count);
        DxCoreAdapter a = list[0];
        Assert.Equal("Alpha GPU", a.Name);   // 終端の NUL と、その後ろの余りを含めない
        Assert.Equal(0x10C90, a.Luid);
        Assert.True(a.IsHardware);
        Assert.False(a.IsIntegrated);
        Assert.False(a.IsDetachable);
        Assert.Equal(8017UL << 20, a.DedicatedBytes);
        Assert.Equal("32.0.16.1", DxCoreReader.FormatDriverVersion(a.DriverVersion!.Value));
        Assert.Equal((5L << 32) | 7, list[1].Luid);
        Assert.True(list[1].IsIntegrated);
        com.AssertAllReleased();
    }

    [Fact]
    public void A_property_the_driver_does_not_support_is_null_and_named_in_the_unanswered_list()
    {
        using var com = new FakeCom();
        var a = DxCoreReader.List(Graphics, com.DxCoreFactory(Adapter("Alpha GPU", 100, integrated: null, dedicated: null, driver: null))).Single();
        Assert.Null(a.IsIntegrated);
        Assert.Null(a.DedicatedBytes);
        Assert.Null(a.DriverVersion);
        Assert.Null(a.SharedBytes);
        Assert.Contains("内蔵か", a.Unanswered);
        Assert.Contains("専用メモリ", a.Unanswered);
        Assert.Contains("ドライバーの版", a.Unanswered);
        Assert.Contains("共有メモリ", a.Unanswered);
        Assert.Equal(4, a.Unanswered.Count);
        com.AssertAllReleased();
    }

    [Fact]
    public void A_name_without_a_terminator_is_cut_at_its_size_and_not_read_past_it()
    {
        using var com = new FakeCom();
        var a = DxCoreReader.List(Graphics, com.DxCoreFactory(Adapter("Alpha GPU", 100, nameWithoutTerminator: true))).Single();
        Assert.Equal("Alpha GPU", a.Name);
        com.AssertAllReleased();
    }

    [Fact]
    public void A_GetProperty_failure_is_a_failure_naming_the_property_and_everything_is_released()
    {
        using var com = new FakeCom();
        DxCoreEntry gpu = Adapter("Alpha GPU", 100) with { FailingProperties = new HashSet<uint> { 12 } };   // IsIntegrated
        var e = Assert.Throws<GpuEnumerationException>(() => DxCoreReader.List(Graphics, com.DxCoreFactory(gpu)));
        Assert.Equal("IDXCoreAdapter::GetProperty(内蔵か)", e.Stage);
        Assert.Equal(Fail, e.FailedHresult);
        com.AssertAllReleased();
    }

    [Fact]
    public void A_GetPropertySize_failure_for_the_name_is_a_failure()
    {
        using var com = new FakeCom();
        var e = Assert.Throws<GpuEnumerationException>(() => DxCoreReader.List(Graphics, com.DxCoreFactory(Adapter("Alpha GPU", 100) with { GetSizeHr = Fail })));
        Assert.Equal("IDXCoreAdapter::GetPropertySize(名前)", e.Stage);
        com.AssertAllReleased();
    }

    [Fact]
    public void An_unsupported_luid_is_a_failure_because_it_cannot_be_matched_to_DXGI()
    {
        using var com = new FakeCom();
        DxCoreEntry gpu = Adapter("Alpha GPU", 100);
        var props = new Dictionary<uint, byte[]?>(gpu.Properties) { [0] = null };
        var e = Assert.Throws<GpuEnumerationException>(() => DxCoreReader.List(Graphics, com.DxCoreFactory(gpu with { Properties = props })));
        Assert.Contains("LUID", e.Stage);
        Assert.Null(e.FailedHresult);
        com.AssertAllReleased();
    }

    [Fact]
    public void A_GetAdapter_failure_is_a_failure_with_the_hresult()
    {
        using var com = new FakeCom();
        var e = Assert.Throws<GpuEnumerationException>(() => DxCoreReader.List(Graphics, com.DxCoreFactory(Adapter("Alpha GPU", 100) with { GetAdapterHr = DeviceRemoved })));
        Assert.Equal("IDXCoreAdapterList::GetAdapter", e.Stage);
        Assert.Equal(DeviceRemoved, e.FailedHresult);
        com.AssertAllReleased();
    }

    [Fact]
    public void DXCore_factory_failure_has_the_hresult()
    {
        var e = Assert.Throws<GpuEnumerationException>(() => DxCoreReader.List(Graphics, FailingFactory(Fail)));
        Assert.Equal(Fail, e.FailedHresult);
    }

    // ---- 偽の COM を通した、選ぶところまで ----

    [Fact]
    public void Inspect_through_fake_COM_selects_the_discrete_gpu_and_logs_every_adapter()
    {
        using var com = new FakeCom();
        GpuInspection r = GpuSelector.Inspect(GpuSelector.MinimumDedicatedBytes,
            () => DxCoreReader.List(Graphics, com.DxCoreFactory(
                Adapter("AMD Radeon(TM) Graphics", 101, integrated: true, dedicated: 485UL << 20),
                Adapter("Alpha GPU", 100, integrated: false, dedicated: 8017UL << 20))),
            () => DxgiReader.List(com.DxgiFactory(
                new DxgiEntry(0, "Alpha GPU", 8017UL << 20, 100),
                new DxgiEntry(0, "AMD Radeon(TM) Graphics", 485UL << 20, 101),
                new DxgiEntry(0, "Soft", 0, 103))));
        Assert.True(r.Selection.Succeeded);
        Assert.Equal(new SelectedGpu("Alpha GPU", 100, 0, 8017UL << 20, "32.0.16.1"), r.Selection.Gpu);
        Assert.Equal(3, r.AdapterLines.Count);
        Assert.Contains("DXCore の一覧(D3D12 のグラフィックス)に無い", r.AdapterLines[2]);
        com.AssertAllReleased();
    }
}
