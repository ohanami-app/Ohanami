using Ohanami.Core.Embedding.Child;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Ohanami.Core.Gpu;
using Ohanami.Core.Native;

namespace Ohanami.Core.Indexing;

/// <summary>runs.app_version(アプリのビルドの版)と runs.runtime_json(実行環境)の作り方。</summary>
internal static class RuntimeInfo
{
    /// <summary>runtime_json の書式の版。</summary>
    public const int Format = 1;

    /// <summary>
    /// このアセンブリの <c>AssemblyInformationalVersion</c>(無ければアセンブリの版)。コミットの識別子が入るかは、ビルドの設定しだいで
    /// (SDK が SourceRevisionId を付けたときだけ)。実行時に取れなければ "unknown" ではなく例外にはせず、版だけを返す。
    /// </summary>
    public static string AppVersion()
    {
        Assembly assembly = typeof(RuntimeInfo).Assembly;
        string? informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational)) return informational;
        return assembly.GetName().Version?.ToString() ?? throw new InvalidOperationException("アプリの版が取れない");
    }

    /// <summary>VLM の実行の方式(<c>runs.runtime_json</c> の <c>method</c>)。llama-server は Vulkan の版だけを同梱し、起動の前に Vulkan 以外のデバイスが無いことを確かめるので、定数でよい(ADR 0057)。</summary>
    public const string VlmMethod = "Vulkan";

    /// <summary>画像の埋め込みの実行プロバイダの名前(ORT の DirectML EP の名前)。</summary>
    public const string DmlExecutionProvider = "DmlExecutionProvider";

    /// <summary>
    /// runs.runtime_json: 実行環境。実行プロバイダ(<c>execution_provider</c>。埋め込みの行は ORT の実行プロバイダの名前、VLM の行は "llama-server"。行で意味が違う)、
    /// 実行の方式(<c>method</c>。DirectML)、ORT の版(<c>ort_version</c>)、読まれた DirectML.dll の場所と版(<c>directml</c>)、
    /// 使った GPU(<c>gpu</c>: 名前・LUID・ドライバの版・DXGI の番号)、自己検査で実際にロードされた directml* / onnxruntime* などのモジュール(名前・パス・版)。
    /// 自己検査の結果が無いとき(CPU の実行や偽物)は、<c>selfCheck</c>・<c>ort_version</c>・<c>directml</c> が null。<c>gpu</c> は、選んだ GPU が無いとき null。
    /// <c>settings</c> は、実際に使った実行の設定(<c>dml.device_id</c> など)。
    /// <c>embed_child</c> は、画像の埋め込みを子プロセスで動かしたときは取り決めの版(<c>protocol</c>)を持つオブジェクト、そうでないとき(テストの偽物など)は null。子で動かしたとき、ORT の版・DirectML.dll・gpu・settings・self_check は、子のあいさつが運んだ値。
    /// </summary>
    public static string RuntimeJson(
        SelfCheckReport? selfCheck, string executionProvider, IReadOnlyDictionary<string, string>? settings = null, SelectedGpu? gpu = null,
        int? childProtocol = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionProvider);
        var buffer = new ArrayBufferWriter<byte>(1024);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("format", Format);
            w.WriteString("execution_provider", executionProvider);
            if (executionProvider == DmlExecutionProvider) w.WriteString("method", "DirectML"); else w.WriteNull("method");
            if (selfCheck is null) w.WriteNull("ort_version"); else w.WriteString("ort_version", selfCheck.OrtVersion);
            LoadedModule? directMl = selfCheck?.Modules.FirstOrDefault(m => string.Equals(m.Name, NativeSelfCheck.DirectMLFileName, StringComparison.OrdinalIgnoreCase));
            if (directMl is null)
            {
                w.WriteNull("directml");
            }
            else
            {
                w.WriteStartObject("directml");
                w.WriteString("path", directMl.Path);
                if (directMl.Version is null) w.WriteNull("version"); else w.WriteString("version", directMl.Version);
                w.WriteEndObject();
            }
            if (gpu is null)
            {
                w.WriteNull("gpu");
            }
            else
            {
                w.WritePropertyName("gpu");
                GpuJson.Write(w, gpu);
            }
            if (settings is null)
            {
                w.WriteNull("settings");
            }
            else
            {
                // どの設定で作ったか(DirectML のプロバイダーのオプションそのもの、セッションの設定)。キーの順は固定(辞書順)
                w.WriteStartObject("settings");
                foreach (KeyValuePair<string, string> kv in settings.OrderBy(kv => kv.Key, StringComparer.Ordinal)) w.WriteString(kv.Key, kv.Value);
                w.WriteEndObject();
            }
            if (selfCheck is null)
            {
                w.WriteNull("self_check");
            }
            else
            {
                w.WriteStartObject("self_check");
                w.WriteBoolean("passed", selfCheck.Passed);
                w.WriteString("ort", selfCheck.OrtVersion);
                w.WriteStartArray("modules");
                foreach (LoadedModule m in selfCheck.Modules)
                {
                    w.WriteStartObject();
                    w.WriteString("name", m.Name);
                    w.WriteString("path", m.Path);
                    if (m.Version is null) w.WriteNull("version"); else w.WriteString("version", m.Version);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteStartArray("violations");
                foreach (string v in selfCheck.Violations) w.WriteStringValue(v);
                w.WriteEndArray();
                w.WriteEndObject();
            }
            if (childProtocol is { } protocol)
            {
                // 画像の埋め込みを子プロセスで動かした(親とのやりとりの取り決めの版)。ORT の版・DirectML.dll・gpu・settings・self_check は、子のあいさつの値(上のキー)
                w.WriteStartObject("embed_child");
                w.WriteNumber("protocol", protocol);
                w.WriteEndObject();
            }
            else
            {
                w.WriteNull("embed_child");
            }
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// VLM の実行の runs.runtime_json: 実行の方式(<c>method</c>。Vulkan。<see cref="VlmMethod"/>)、使った GPU(<c>gpu</c>。埋め込みの行と同じ形・同じ書き手。
    /// 実行の頭に選んだ GPU。実行の途中の起こし直しでは書き直さない)、llama-server のビルド(<c>--version</c> の全文・build・commit)、exe のパスと sha256、実際に渡した起動の引数、
    /// プロセスの pid とポート、GPU の指定(<c>device_arg</c>: <c>-dev</c> の値。付けなかったら null。<c>device_match</c>: 名前の照合の結果 exact・none・ambiguous。
    /// <c>devices</c>: <c>--list-devices</c> の行。いずれも最初の起動のときの値)、使ったモデルのファイル名と画像トークンの上限。
    /// model_id には入れない設定(ビルド・-ngl・-c・GPU の指定など)を、実行ごとにここに残す。
    /// </summary>
    public static string VlmRuntimeJson(
        string executionProvider, SelectedGpu gpu, string versionText, int build, string commit, string exePath, string exeSha256,
        IReadOnlyList<string> arguments, int pid, int port, string? deviceArg, string deviceMatch, IReadOnlyList<string> devices,
        string ggufName, string mmprojName, int? imageMaxTokens)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionProvider);
        ArgumentNullException.ThrowIfNull(gpu);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceMatch);
        ArgumentNullException.ThrowIfNull(devices);
        var buffer = new ArrayBufferWriter<byte>(1024);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("format", Format);
            w.WriteString("execution_provider", executionProvider);
            w.WriteString("method", VlmMethod);
            w.WritePropertyName("gpu");
            GpuJson.Write(w, gpu);
            w.WriteStartObject("llama_server");
            w.WriteString("version_text", versionText);
            w.WriteNumber("build", build);
            w.WriteString("commit", commit);
            w.WriteString("exe", exePath);
            w.WriteString("exe_sha256", exeSha256);
            w.WriteNumber("pid", pid);
            w.WriteNumber("port", port);
            w.WriteStartArray("arguments");
            foreach (string a in arguments) w.WriteStringValue(a);
            w.WriteEndArray();
            if (deviceArg is null) w.WriteNull("device_arg"); else w.WriteString("device_arg", deviceArg);
            w.WriteString("device_match", deviceMatch);
            w.WriteStartArray("devices");
            foreach (string d in devices) w.WriteStringValue(d);
            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteStartObject("model");
            w.WriteString("gguf", ggufName);
            w.WriteString("mmproj", mmprojName);
            if (imageMaxTokens is { } max) w.WriteNumber("image_max_tokens", max); else w.WriteNull("image_max_tokens");
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
