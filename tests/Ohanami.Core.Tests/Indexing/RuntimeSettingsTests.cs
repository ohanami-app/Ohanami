using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Ohanami.Core.Embedding;
using Ohanami.Core.Gpu;
using Ohanami.Core.Indexing;
using Ohanami.Core.Native;
using Xunit;

namespace Ohanami.Core.Tests.Indexing;

/// <summary>実行の設定の記録(runs.runtime_json)と、画像側 GPU(DirectML EP)のプロバイダーのオプション。</summary>
public sealed class RuntimeSettingsTests
{
    private static readonly SelectedGpu Gpu = new("Test GPU", 0x1_0000_ABCDL, 1, 8UL * 1024 * 1024 * 1024, "32.0.15.1234");

    [Fact]
    public void Image_dml_provider_options_carry_only_the_device_id()
    {
        IReadOnlyDictionary<string, string> o = OrtSessions.ImageDmlProviderOptions(0);
        Assert.Equal(["device_id"], o.Keys.ToArray());
        Assert.Equal("0", o["device_id"]);
        Assert.Equal("3", OrtSessions.ImageDmlProviderOptions(3)["device_id"]);
    }

    [Fact]
    public void Image_session_settings_name_the_dml_requirements()
    {
        // DirectML EP の条件: メモリパターンを切り、実行を直列にする(並行の Run をしない)
        IReadOnlyDictionary<string, string> s = OrtSessions.ImageSessionSettings();
        Assert.Equal("0", s["enable_mem_pattern"]);
        Assert.Equal("ORT_SEQUENTIAL", s["execution_mode"]);
        Assert.Equal("2", s["intra_op_threads"]);
        Assert.Equal("1", s["session.disable_cpu_ep_fallback"]);
    }

    [Fact]
    public void Runtime_json_contains_the_settings_in_sorted_key_order()
    {
        var settings = new Dictionary<string, string>
        {
            ["session.intra_op_threads"] = "2",
            ["dml.device_id"] = "1",
            ["session.enable_mem_pattern"] = "0",
        };

        string json = RuntimeInfo.RuntimeJson(null, RuntimeInfo.DmlExecutionProvider, settings);

        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement s = doc.RootElement.GetProperty("settings");
        Assert.Equal("1", s.GetProperty("dml.device_id").GetString());
        Assert.Equal(["dml.device_id", "session.enable_mem_pattern", "session.intra_op_threads"], s.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal("DmlExecutionProvider", doc.RootElement.GetProperty("execution_provider").GetString());
    }

    [Fact]
    public void Runtime_json_has_null_settings_when_none_are_reported()
    {
        using JsonDocument doc = JsonDocument.Parse(RuntimeInfo.RuntimeJson(null, "unknown"));
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("settings").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("self_check").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("method").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("ort_version").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("directml").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("gpu").ValueKind);
    }

    [Fact]
    public void Runtime_json_records_the_method_the_ort_version_the_directml_dll_and_the_gpu()
    {
        var report = new SelfCheckReport(
            true, "1.24.4",
            [new LoadedModule("DirectML.dll", @"C:pp\DirectML.dll", "1.15.4+241025-1615.1.dml-1.15.fac7597"), new LoadedModule("onnxruntime.dll", @"C:pp\onnxruntime.dll", "1.24.4")],
            []);

        string json = RuntimeInfo.RuntimeJson(report, RuntimeInfo.DmlExecutionProvider, null, Gpu);

        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        Assert.Equal("DirectML", root.GetProperty("method").GetString());
        Assert.Equal("1.24.4", root.GetProperty("ort_version").GetString());
        JsonElement dml = root.GetProperty("directml");
        Assert.Equal(@"C:pp\DirectML.dll", dml.GetProperty("path").GetString());
        Assert.Equal("1.15.4+241025-1615.1.dml-1.15.fac7597", dml.GetProperty("version").GetString());
        JsonElement gpu = root.GetProperty("gpu");
        Assert.Equal("Test GPU", gpu.GetProperty("name").GetString());
        Assert.Equal(GpuIdentity.FormatLuid(Gpu.Luid), gpu.GetProperty("luid").GetString());
        Assert.Equal("32.0.15.1234", gpu.GetProperty("driver_version").GetString());
        Assert.Equal(1, gpu.GetProperty("dxgi_index").GetInt32());
        // 既存の鍵は、そのまま
        Assert.Equal("DmlExecutionProvider", root.GetProperty("execution_provider").GetString());
        Assert.Equal(JsonValueKind.Object, root.GetProperty("self_check").ValueKind);
    }

    [Fact]
    public void Runtime_json_records_a_gpu_whose_driver_version_is_unknown_as_null()
    {
        using JsonDocument doc = JsonDocument.Parse(RuntimeInfo.RuntimeJson(null, RuntimeInfo.DmlExecutionProvider, null, Gpu with { DriverVersion = null }));
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("gpu").GetProperty("driver_version").ValueKind);
    }

    [Fact]
    public void Runtime_json_records_the_child_protocol_when_the_embedding_ran_in_a_child_process_and_null_otherwise()
    {
        using JsonDocument inProcess = JsonDocument.Parse(RuntimeInfo.RuntimeJson(null, RuntimeInfo.DmlExecutionProvider));
        Assert.Equal(JsonValueKind.Null, inProcess.RootElement.GetProperty("embed_child").ValueKind);

        using JsonDocument child = JsonDocument.Parse(RuntimeInfo.RuntimeJson(null, RuntimeInfo.DmlExecutionProvider, null, null, childProtocol: 1));
        Assert.Equal(1, child.RootElement.GetProperty("embed_child").GetProperty("protocol").GetInt32());
    }

    [Fact]
    public void Vlm_runtime_json_fixes_the_method_and_writes_the_gpu_the_same_way_as_the_embedding_row()
    {
        string vlm = RuntimeInfo.VlmRuntimeJson("llama-server", Gpu, "version: 12110 (cd959bae9)", 12110, "cd959bae9", @"C:pp\llama-server.exe", "ab12",
            ["-ngl", "99", "-sm", "none", "-dev", "Vulkan0"], 1234, 5678, "Vulkan0", "exact", ["Vulkan0: Test GPU (8192 MiB, 7000 MiB free)"], "model.gguf", "mmproj.gguf", 3584);
        string embed = RuntimeInfo.RuntimeJson(null, RuntimeInfo.DmlExecutionProvider, null, Gpu);

        using JsonDocument v = JsonDocument.Parse(vlm);
        using JsonDocument e = JsonDocument.Parse(embed);
        JsonElement root = v.RootElement;
        Assert.Equal("Vulkan", root.GetProperty("method").GetString());
        Assert.Equal(1, root.GetProperty("format").GetInt32());
        Assert.Equal("llama-server", root.GetProperty("execution_provider").GetString());   // 行によって意味が違う(埋め込みは ORT の EP の名前。ADR 0056・0057)
        Assert.Equal(e.RootElement.GetProperty("gpu").GetRawText(), root.GetProperty("gpu").GetRawText());   // 同じ書き手
        JsonElement server = root.GetProperty("llama_server");
        Assert.Equal("Vulkan0", server.GetProperty("device_arg").GetString());
        Assert.Equal("exact", server.GetProperty("device_match").GetString());
        Assert.Equal("Vulkan0: Test GPU (8192 MiB, 7000 MiB free)", server.GetProperty("devices")[0].GetString());
    }

    [Fact]
    public void Vlm_runtime_json_records_a_missing_dev_argument_as_null()
    {
        string vlm = RuntimeInfo.VlmRuntimeJson("llama-server", Gpu, "v", 1, "c", "e", "s", ["-sm", "none"], 1, 2, null, "none", [], "g", "m", null);

        using JsonDocument doc = JsonDocument.Parse(vlm);
        JsonElement server = doc.RootElement.GetProperty("llama_server");
        Assert.Equal(JsonValueKind.Null, server.GetProperty("device_arg").ValueKind);
        Assert.Equal("none", server.GetProperty("device_match").GetString());
        Assert.Equal(0, server.GetProperty("devices").GetArrayLength());
    }
}
