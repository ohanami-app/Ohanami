using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ohanami.Core.Tests.Data;
using Ohanami.Core.Tests.Indexing;
using Ohanami.Core.Vlm;
using Xunit;

namespace Ohanami.Core.Tests.Vlm;

/// <summary>
/// <c>--list-devices</c> の読み取りと、GPU の名前のデバイスへの結びつけ(<see cref="LlamaServerDevices"/>)、失敗の種類の数え方(<see cref="LlamaServerFailureKinds"/>)。
/// 出力の形は、実機の llama-server b12110 の出力(RTX 3070 の PC)と同じ形の、作った行。
/// </summary>
public sealed class LlamaServerDevicesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Rtx = "Vulkan0: NVIDIA GeForce RTX 3070 (8017 MiB, 7240 MiB free)";
    private const string Amd = "Vulkan1: AMD Radeon(TM) Graphics (48261 MiB, 45848 MiB free)";

    private static string Output(params string[] lines) => "Available devices:\n" + string.Concat(lines.Select(l => "  " + l + "\n"));

    // ------------------------------------------------------------------ Parse

    [Fact]
    public void Parse_reads_the_device_lines_including_names_with_parentheses()
    {
        IReadOnlyList<LlamaDevice> devices = LlamaServerDevices.Parse(Output(Rtx, Amd));

        Assert.Equal(2, devices.Count);
        Assert.Equal(new LlamaDevice("Vulkan0", "NVIDIA GeForce RTX 3070", 8017, 7240, Rtx), devices[0]);
        Assert.Equal("Vulkan1", devices[1].Id);
        Assert.Equal("AMD Radeon(TM) Graphics", devices[1].Description);
        Assert.Equal(48261, devices[1].TotalMiB);
        Assert.All(devices, d => Assert.True(d.IsVulkan));
    }

    [Fact]
    public void Parse_reads_windows_line_endings_and_none_as_an_empty_list()
    {
        Assert.Single(LlamaServerDevices.Parse("Available devices:\r\n  " + Rtx + "\r\n"));
        Assert.Empty(LlamaServerDevices.Parse("Available devices:\n  (none)\n"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("this is not a device list\n")]
    [InlineData("  Vulkan0: NVIDIA GeForce RTX 3070 (8017 MiB, 7240 MiB free)\n")]          // ヘッダーが無い
    [InlineData("Available devices:\n  Vulkan0 NVIDIA GeForce RTX 3070 (8017 MiB, 7240 MiB free)\n")]   // コロンが無い
    [InlineData("Available devices:\n  Vulkan0: NVIDIA GeForce RTX 3070\n")]                // 容量が無い
    [InlineData("Available devices:\n  Vulkan0: NVIDIA GeForce RTX 3070 (8017 MiB, 7240 MiB free)\n  garbage\n")]   // 読めない行を黙って捨てない
    public void Parse_fails_loudly_on_anything_it_cannot_read(string stdout)
    {
        LlamaServerException e = Assert.Throws<LlamaServerException>(() => LlamaServerDevices.Parse(stdout));
        Assert.Equal(LlamaServerFailureKind.DeviceListFailed, e.Kind);
    }

    // ------------------------------------------------------------------ Choose

    private static IReadOnlyList<LlamaDevice> Devices(params string[] lines) => LlamaServerDevices.Parse(Output(lines));

    [Fact]
    public void An_exact_name_match_among_the_vulkan_devices_gives_the_dev_argument()
    {
        LlamaDeviceChoice choice = LlamaServerDevices.Choose(Devices(Rtx, Amd), "NVIDIA GeForce RTX 3070", headMatch: null);

        Assert.Equal("Vulkan0", choice.DeviceArg);
        Assert.Equal(LlamaDeviceMatch.Exact, choice.Match);
        Assert.Equal([Rtx, Amd], choice.Lines);
    }

    [Fact]
    public void The_match_ignores_case_and_surrounding_spaces_but_not_a_different_name()
    {
        Assert.Equal("Vulkan1", LlamaServerDevices.Choose(Devices(Rtx, Amd), "  amd radeon(tm) graphics ", null).DeviceArg);
        Assert.Equal(LlamaDeviceMatch.None, LlamaServerDevices.Choose(Devices(Rtx, Amd), "NVIDIA GeForce RTX 3070 Ti", null).Match);   // 部分一致はしない
    }

    [Fact]
    public void No_match_and_several_matches_at_the_head_give_no_dev_argument_and_say_why()
    {
        LlamaDeviceChoice none = LlamaServerDevices.Choose(Devices(Rtx), "Some Other GPU", null);
        Assert.Null(none.DeviceArg);
        Assert.Equal(LlamaDeviceMatch.None, none.Match);

        string twin = "Vulkan1: NVIDIA GeForce RTX 3070 (8017 MiB, 7240 MiB free)";
        LlamaDeviceChoice ambiguous = LlamaServerDevices.Choose(Devices(Rtx, twin), "NVIDIA GeForce RTX 3070", null);
        Assert.Null(ambiguous.DeviceArg);
        Assert.Equal(LlamaDeviceMatch.Ambiguous, ambiguous.Match);
    }

    [Fact]
    public void A_device_that_is_not_vulkan_means_old_backend_files_are_mixed_in_and_it_is_never_counted()
    {
        string cuda = "CUDA0: NVIDIA GeForce RTX 3070 (8191 MiB, 7104 MiB free)";

        LlamaServerException e = Assert.Throws<LlamaServerException>(() => LlamaServerDevices.Choose(Devices(cuda, Rtx), "NVIDIA GeForce RTX 3070", null));

        Assert.Equal(LlamaServerFailureKind.StaleBackendFiles, e.Kind);
        Assert.False(LlamaServerFailureKinds.IsCounted(e.Kind));
        Assert.Contains("古い版", e.Message, StringComparison.Ordinal);
        Assert.Contains(cuda, e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("llama-server", e.Message, StringComparison.OrdinalIgnoreCase);   // 画面の文は、内部の名前を出さない
    }

    [Fact]
    public void An_empty_list_is_no_usable_gpu_and_is_counted()
    {
        LlamaServerException e = Assert.Throws<LlamaServerException>(() => LlamaServerDevices.Choose([], "NVIDIA GeForce RTX 3070", null));

        Assert.Equal(LlamaServerFailureKind.NoUsableGpu, e.Kind);
        Assert.True(LlamaServerFailureKinds.IsCounted(e.Kind));
        Assert.StartsWith(Ohanami.Core.Native.NativeFailure.VlmGpuUnavailableMessage, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_restart_keeps_the_device_the_head_chose_even_if_the_numbering_changed()
    {
        // 頭では Vulkan0 だった GPU が、起こし直しでは Vulkan1 になっていても、名前で同じ GPU を指す
        LlamaDeviceChoice choice = LlamaServerDevices.Choose(Devices("Vulkan0: Another GPU (4096 MiB, 4000 MiB free)", "Vulkan1: NVIDIA GeForce RTX 3070 (8017 MiB, 7240 MiB free)"),
            "NVIDIA GeForce RTX 3070", LlamaDeviceMatch.Exact);

        Assert.Equal("Vulkan1", choice.DeviceArg);
        Assert.Equal(LlamaDeviceMatch.Exact, choice.Match);
    }

    [Theory]
    [InlineData(false)]   // 名前が一覧から消えた
    [InlineData(true)]    // 同じ名前が 2 つになった
    public void A_restart_where_a_name_that_was_unique_no_longer_is_a_counted_failure(bool twin)
    {
        IReadOnlyList<LlamaDevice> now = twin
            ? Devices(Rtx, "Vulkan1: NVIDIA GeForce RTX 3070 (8017 MiB, 7240 MiB free)")
            : Devices("Vulkan0: Another GPU (4096 MiB, 4000 MiB free)");

        LlamaServerException e = Assert.Throws<LlamaServerException>(() => LlamaServerDevices.Choose(now, "NVIDIA GeForce RTX 3070", LlamaDeviceMatch.Exact));

        Assert.Equal(LlamaServerFailureKind.DeviceNameChanged, e.Kind);
        Assert.True(LlamaServerFailureKinds.IsCounted(e.Kind));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_restart_after_a_head_that_could_not_match_starts_without_dev_the_same_way(bool headWasAmbiguous)
    {
        LlamaDeviceMatch headMatch = headWasAmbiguous ? LlamaDeviceMatch.Ambiguous : LlamaDeviceMatch.None;
        LlamaDeviceChoice choice = LlamaServerDevices.Choose(Devices(Rtx), "NVIDIA GeForce RTX 3070", headMatch);   // 今は一意に決まるが、頭と同じ形で起動する

        Assert.Null(choice.DeviceArg);
    }

    // ------------------------------------------------------------------ 失敗の種類

    [Fact]
    public void Only_the_listed_kinds_are_counted_and_an_unknown_kind_is_not()
    {
        LlamaServerFailureKind[] counted =
        [
            LlamaServerFailureKind.ExitedAtStart, LlamaServerFailureKind.HealthTimeout, LlamaServerFailureKind.NoUsableGpu,
            LlamaServerFailureKind.DeviceListFailed, LlamaServerFailureKind.DeviceNameChanged,
        ];
        foreach (LlamaServerFailureKind kind in Enum.GetValues<LlamaServerFailureKind>())
            Assert.Equal(counted.Contains(kind), LlamaServerFailureKinds.IsCounted(kind));
        Assert.False(LlamaServerFailureKinds.IsCounted((LlamaServerFailureKind)999));
        Assert.False(LlamaServerFailureKinds.IsCounted(LlamaServerFailureKind.Other));        // 種類の無い失敗は、数えずに止める
    }

    // ------------------------------------------------------------------ ListAsync(偽のサーバ)

    private static Task<IReadOnlyList<LlamaDevice>> List(IReadOnlyDictionary<string, string>? env = null, TimeSpan? timeout = null, CancellationToken? ct = null) =>
        LlamaServerDevices.ListAsync(FakeLlama.ExePath, env, timeout ?? TimeSpan.FromSeconds(20), new TestLog(), ct ?? Ct);

    [Fact]
    public async Task List_runs_the_executable_and_reads_the_default_device()
    {
        IReadOnlyList<LlamaDevice> devices = await List();

        LlamaDevice only = Assert.Single(devices);
        Assert.Equal("Vulkan0", only.Id);
        Assert.Equal("NVIDIA GeForce RTX 3070", only.Description);
    }

    [Fact]
    public async Task List_reads_several_devices_and_none()
    {
        IReadOnlyList<LlamaDevice> two = await List(FakeLlama.Env(("FAKE_LLAMA_DEVICES", Rtx + ";" + Amd)));
        Assert.Equal(["Vulkan0", "Vulkan1"], two.Select(d => d.Id));

        Assert.Empty(await List(FakeLlama.Env(("FAKE_LLAMA_DEVICES_NONE", "1"))));
    }

    [Fact]
    public async Task List_fails_with_a_counted_kind_when_the_executable_exits_nonzero_or_prints_garbage()
    {
        LlamaServerException exit = await Assert.ThrowsAsync<LlamaServerException>(() => List(FakeLlama.Env(("FAKE_LLAMA_DEVICES_EXIT", "5"))));
        Assert.Equal(LlamaServerFailureKind.DeviceListFailed, exit.Kind);
        Assert.Contains("0x00000005", exit.Message, StringComparison.Ordinal);

        LlamaServerException garbage = await Assert.ThrowsAsync<LlamaServerException>(() => List(FakeLlama.Env(("FAKE_LLAMA_DEVICES_GARBAGE", "1"))));
        Assert.Equal(LlamaServerFailureKind.DeviceListFailed, garbage.Kind);
    }

    [Fact]
    public async Task List_reports_missing_dlls_as_missing_files_and_never_counts_it()
    {
        // 起動できない DLL の終了コード(0xC0000135 = -1073741515)
        LlamaServerException e = await Assert.ThrowsAsync<LlamaServerException>(() => List(FakeLlama.Env(("FAKE_LLAMA_DEVICES_EXIT", "-1073741515"))));

        Assert.Equal(LlamaServerFailureKind.FilesMissing, e.Kind);
        Assert.False(LlamaServerFailureKinds.IsCounted(e.Kind));
    }

    [Fact]
    public async Task List_that_does_not_finish_in_time_is_killed_and_fails()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        LlamaServerException e = await Assert.ThrowsAsync<LlamaServerException>(() => List(FakeLlama.Env(("FAKE_LLAMA_DEVICES_HANG_MS", "20000")), TimeSpan.FromSeconds(1)));

        Assert.Equal(LlamaServerFailureKind.DeviceListFailed, e.Kind);
        Assert.Contains("秒以内に終わらなかった", e.Message, StringComparison.Ordinal);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task List_that_is_cancelled_stops_the_process_and_throws_cancellation_not_a_failure()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMilliseconds(500));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => List(FakeLlama.Env(("FAKE_LLAMA_DEVICES_HANG_MS", "20000")), ct: cts.Token));
    }

    [Fact]
    public async Task List_of_an_executable_that_does_not_exist_fails_to_start()
    {
        using var dir = new TempDirectory();

        LlamaServerException e = await Assert.ThrowsAsync<LlamaServerException>(() =>
            LlamaServerDevices.ListAsync(dir.File("no-such-llama-server.exe"), null, TimeSpan.FromSeconds(5), new TestLog(), Ct));

        Assert.Equal(LlamaServerFailureKind.DeviceListFailed, e.Kind);
    }
}
