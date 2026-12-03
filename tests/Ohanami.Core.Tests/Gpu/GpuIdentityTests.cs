using System.Collections.Generic;
using Ohanami.Core.Gpu;
using Xunit;

namespace Ohanami.Core.Tests.Gpu;

/// <summary>プロセスをまたいで GPU を指す印(LUID と名前)と、DXGI の番号(device_id)を引く関数。</summary>
public sealed class GpuIdentityTests
{
    private static readonly DxgiAdapter[] Adapters =
    [
        new(0, "Alpha GPU", 0, 0, 0, 0x10C90, 0),
        new(1, "Beta GPU ", 0, 0, 0, 0x11E68, 0),             // 名前の後ろに空白(DXGI の固定長の欄の名残)があっても合わせる
        new(2, "Alpha GPU", 0, 0, 0, 0x1DC9C, 0),             // 同じ名前が 2 つあっても、LUID で引く
        new(3, "High Luid GPU", 0, 0, 0, (5L << 32) | 7, 0),
    ];

    [Theory]
    [InlineData(0x10C90L, "00000000-00010C90")]
    [InlineData(0L, "00000000-00000000")]
    [InlineData((5L << 32) | 7, "00000005-00000007")]
    [InlineData(-1L, "FFFFFFFF-FFFFFFFF")]
    [InlineData(unchecked((long)0x80000000_00000001UL), "80000000-00000001")]
    public void Luid_text_round_trips(long luid, string text)
    {
        Assert.Equal(text, GpuIdentity.FormatLuid(luid));
        Assert.True(GpuIdentity.TryParseLuid(text, out long back));
        Assert.Equal(luid, back);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("10C90")]
    [InlineData("0000000000010C90")]       // 区切りが無い
    [InlineData("00000000-00010C9G")]
    [InlineData("00000000-00010C900")]
    [InlineData("+0000000-00010C90")]
    public void Luid_text_with_a_wrong_form_is_rejected(string? text)
    {
        Assert.False(GpuIdentity.TryParseLuid(text, out _));
    }

    [Fact]
    public void The_identity_shows_its_luid_text()
    {
        Assert.Equal("00000000-00010C90", new GpuIdentity(0x10C90, "Alpha GPU").LuidText);
    }

    [Fact]
    public void The_device_id_is_the_dxgi_index_found_by_luid()
    {
        Assert.Equal(0, GpuDeviceLookup.Resolve(new GpuIdentity(0x10C90, "Alpha GPU"), Adapters).DeviceId);
        Assert.Equal(2, GpuDeviceLookup.Resolve(new GpuIdentity(0x1DC9C, "Alpha GPU"), Adapters).DeviceId);
        Assert.Equal(3, GpuDeviceLookup.Resolve(new GpuIdentity((5L << 32) | 7, "High Luid GPU"), Adapters).DeviceId);
    }

    [Fact]
    public void The_name_is_compared_without_case_and_surrounding_spaces()
    {
        var r = GpuDeviceLookup.Resolve(new GpuIdentity(0x11E68, "beta gpu"), Adapters);
        Assert.True(r.Succeeded);
        Assert.Equal(1, r.DeviceId);
    }

    [Fact]
    public void A_luid_that_points_to_another_gpu_is_refused()
    {
        var r = GpuDeviceLookup.Resolve(new GpuIdentity(0x11E68, "Alpha GPU"), Adapters);
        Assert.False(r.Succeeded);
        Assert.Equal(-1, r.DeviceId);
        Assert.Contains("Beta GPU", r.Message);   // 今の名前を出す
    }

    [Fact]
    public void A_luid_missing_from_the_list_is_refused()
    {
        var r = GpuDeviceLookup.Resolve(new GpuIdentity(0x999, "Alpha GPU"), Adapters);
        Assert.False(r.Succeeded);
        Assert.Contains("00000000-00000999", r.Message);
    }

    [Fact]
    public void An_empty_list_refuses()
    {
        Assert.False(GpuDeviceLookup.Resolve(new GpuIdentity(1, "x"), new List<DxgiAdapter>()).Succeeded);
    }
}
