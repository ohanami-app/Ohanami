using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Ohanami.Core.Gpu;

namespace Ohanami.Core.Embedding.Child;

/// <summary>子のあいさつの結果。</summary>
internal enum EmbedHelloResult
{
    /// <summary>使える。</summary>
    Ok,

    /// <summary>待っても直らない(ファイルが無い・版が合わない・GPU を選べない・自己検査に失敗)。親は数えずに止める。</summary>
    Unusable,

    /// <summary>セッションを作れなかった(作成か最初の Run の例外)。待てば直りうる。最初の子なら止め、起こし直した子なら異常に数える。</summary>
    Failed,
}

/// <summary><see cref="EmbedHello.FailureKind"/> の値(JSON の文字列)。</summary>
internal static class EmbedFailureKinds
{
    public const string FilesMissing = "files_missing";
    public const string GpuUnavailable = "gpu_unavailable";
    public const string SelfCheckFailed = "self_check_failed";
    public const string ModelInvalid = "model_invalid";
    public const string CreateFailed = "create_failed";

    public static bool IsKnown(string kind) => kind is FilesMissing or GpuUnavailable or SelfCheckFailed or ModelInvalid or CreateFailed;
}

/// <summary>
/// 子が、パイプの最初に 1 回送るあいさつ(UTF-8 の JSON)。親は、これで「どの GPU で、どの ORT と DirectML.dll で動いているか」を知り、
/// <c>runs.runtime_json</c> に記録し、起こし直した子が最初の子と同じ環境かを照らす。
/// キーを 1 つずつ書き、1 つずつ読む(リフレクションの自動の割り付けは使わない)。読めない・足りない・知らない値は <see cref="EmbedProtocolException"/>。
/// </summary>
/// <param name="Protocol">子が話す取り決めの版(<see cref="EmbedProtocol.Version"/>)。</param>
/// <param name="Result">結果。</param>
/// <param name="Message">結果が Ok でないときの、画面に出せる平らな文。Ok のときは null。</param>
/// <param name="FailureKind">結果が Ok でないときの原因の種類(<see cref="EmbedFailureKinds"/>)。Ok のときは null。</param>
/// <param name="SelfCheck">自己検査の結果(DirectML.dll の場所と版、ORT の版を含む)。取れなかったときは null。</param>
/// <param name="Gpu">使った GPU(DXGI の番号は、この子の中での番号)。選べなかったときは null。</param>
/// <param name="Settings">実際に使った実行の設定(DirectML のオプションの device_id、セッションの設定)。Ok のときだけ。</param>
internal sealed record EmbedHello(
    int Protocol,
    EmbedHelloResult Result,
    string? Message,
    string? FailureKind,
    SelfCheckReport? SelfCheck,
    SelectedGpu? Gpu,
    IReadOnlyDictionary<string, string>? Settings)
{
    public static EmbedHello Ok(SelfCheckReport selfCheck, SelectedGpu gpu, IReadOnlyDictionary<string, string> settings) =>
        new(EmbedProtocol.Version, EmbedHelloResult.Ok, null, null, selfCheck, gpu, settings);

    public static EmbedHello Unusable(string failureKind, string message, SelfCheckReport? selfCheck = null, SelectedGpu? gpu = null) =>
        new(EmbedProtocol.Version, EmbedHelloResult.Unusable, message, failureKind, selfCheck, gpu, null);

    public static EmbedHello Failed(string message) =>
        new(EmbedProtocol.Version, EmbedHelloResult.Failed, message, EmbedFailureKinds.CreateFailed, null, null, null);

    /// <summary>
    /// 「同じ環境で動いているか」の照合に使う文字列(使った GPU の名前と LUID、ORT の版、DirectML の DLL の場所と版)。
    /// 起こし直した子のあいさつが、最初の子のあいさつと違えば、子の環境が途中で変わっている(ドライバの更新・DLL の差し替え)。
    /// </summary>
    public string Identity()
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("gpu=").Append(Gpu is null ? "(なし)" : Describe(Gpu));
        sb.Append(" / ort=").Append(SelfCheck?.OrtVersion ?? "(なし)");
        if (SelfCheck is not null)
        {
            foreach (LoadedModule m in SelfCheck.Modules.Where(m => m.Name.StartsWith("DirectML", StringComparison.OrdinalIgnoreCase)).OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase))
                sb.Append(" / ").Append(m.Name).Append('=').Append(m.Path).Append(" v").Append(m.Version ?? "(版なし)");
        }
        return sb.ToString();
    }

    private static string Describe(SelectedGpu gpu) => $"{gpu.Name}(LUID {GpuIdentity.FormatLuid(gpu.Luid)})";

    // ------------------------------------------------------------------ 書く

    public byte[] ToJson()
    {
        var buffer = new ArrayBufferWriter<byte>(2048);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("protocol", Protocol);
            w.WriteString("result", Result switch
            {
                EmbedHelloResult.Ok => "ok",
                EmbedHelloResult.Unusable => "unusable",
                EmbedHelloResult.Failed => "failed",
                _ => throw new InvalidOperationException("知らない結果: " + Result),
            });
            WriteNullableString(w, "message", Message);
            WriteNullableString(w, "failure_kind", FailureKind);
            if (SelfCheck is null)
            {
                w.WriteNull("self_check");
            }
            else
            {
                w.WriteStartObject("self_check");
                w.WriteBoolean("passed", SelfCheck.Passed);
                w.WriteString("ort", SelfCheck.OrtVersion);
                w.WriteStartArray("modules");
                foreach (LoadedModule m in SelfCheck.Modules)
                {
                    w.WriteStartObject();
                    w.WriteString("name", m.Name);
                    w.WriteString("path", m.Path);
                    WriteNullableString(w, "version", m.Version);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteStartArray("violations");
                foreach (string v in SelfCheck.Violations) w.WriteStringValue(v);
                w.WriteEndArray();
                w.WriteEndObject();
            }
            if (Gpu is null)
            {
                w.WriteNull("gpu");
            }
            else
            {
                w.WritePropertyName("gpu");
                GpuJson.Write(w, Gpu);
            }
            if (Settings is null)
            {
                w.WriteNull("settings");
            }
            else
            {
                w.WriteStartObject("settings");
                foreach (KeyValuePair<string, string> kv in Settings.OrderBy(kv => kv.Key, StringComparer.Ordinal)) w.WriteString(kv.Key, kv.Value);
                w.WriteEndObject();
            }
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteNullableString(Utf8JsonWriter w, string name, string? value)
    {
        if (value is null) w.WriteNull(name); else w.WriteString(name, value);
    }

    // ------------------------------------------------------------------ 読む

    /// <summary>JSON から読む。形が違えば <see cref="EmbedProtocolException"/>。取り決めの版の照合は、呼び出し側(<see cref="Protocol"/> を見る)。</summary>
    public static EmbedHello Parse(ReadOnlySpan<byte> json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json.ToArray());
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new EmbedProtocolException("あいさつが JSON のオブジェクトでない");
            int protocol = Required(root, "protocol").GetInt32();
            string resultText = RequiredString(root, "result");
            EmbedHelloResult result = resultText switch
            {
                "ok" => EmbedHelloResult.Ok,
                "unusable" => EmbedHelloResult.Unusable,
                "failed" => EmbedHelloResult.Failed,
                _ => throw new EmbedProtocolException($"あいさつの result が知らない値: {resultText}"),
            };
            string? message = OptionalString(root, "message");
            string? failureKind = OptionalString(root, "failure_kind");
            if (failureKind is not null && !EmbedFailureKinds.IsKnown(failureKind))
                throw new EmbedProtocolException($"あいさつの failure_kind が知らない値: {failureKind}");
            if (result != EmbedHelloResult.Ok && (message is null || failureKind is null))
                throw new EmbedProtocolException($"あいさつの結果が {resultText} なのに、message か failure_kind が無い");

            SelfCheckReport? selfCheck = null;
            if (Required(root, "self_check") is { ValueKind: not JsonValueKind.Null } sc) selfCheck = ReadSelfCheck(sc);
            SelectedGpu? gpu = null;
            if (Required(root, "gpu") is { ValueKind: not JsonValueKind.Null } g) gpu = GpuJson.ReadSelected(g, requireDxgiIndex: true);
            Dictionary<string, string>? settings = null;
            if (Required(root, "settings") is { ValueKind: not JsonValueKind.Null } st)
            {
                settings = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (JsonProperty p in st.EnumerateObject()) settings[p.Name] = p.Value.GetString() ?? throw new EmbedProtocolException($"settings.{p.Name} が文字列でない");
            }
            if (result == EmbedHelloResult.Ok && (selfCheck is null || gpu is null || settings is null))
                throw new EmbedProtocolException("あいさつの結果が ok なのに、self_check・gpu・settings のどれかが無い");
            return new EmbedHello(protocol, result, message, failureKind, selfCheck, gpu, settings);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            throw new EmbedProtocolException("あいさつの JSON を読めない: " + e.Message, e);
        }
    }

    private static SelfCheckReport ReadSelfCheck(JsonElement e)
    {
        bool passed = Required(e, "passed").GetBoolean();
        string ort = RequiredString(e, "ort");
        var modules = new List<LoadedModule>();
        foreach (JsonElement m in Required(e, "modules").EnumerateArray())
            modules.Add(new LoadedModule(RequiredString(m, "name"), RequiredString(m, "path"), OptionalString(m, "version")));
        var violations = new List<string>();
        foreach (JsonElement v in Required(e, "violations").EnumerateArray()) violations.Add(v.GetString() ?? throw new EmbedProtocolException("violations に文字列でない値がある"));
        return new SelfCheckReport(passed, ort, modules, violations);
    }

    internal static JsonElement Required(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out JsonElement v) ? v : throw new EmbedProtocolException($"JSON にキー {name} が無い");

    internal static string RequiredString(JsonElement parent, string name)
    {
        JsonElement v = Required(parent, name);
        return v.ValueKind == JsonValueKind.String ? v.GetString()! : throw new EmbedProtocolException($"JSON のキー {name} が文字列でない");
    }

    internal static string? OptionalString(JsonElement parent, string name)
    {
        JsonElement v = Required(parent, name);
        return v.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => v.GetString(),
            _ => throw new EmbedProtocolException($"JSON のキー {name} が文字列か null でない"),
        };
    }
}

/// <summary>
/// GPU の JSON の書き方と読み方(1 か所。<c>runs.runtime_json</c> の <c>gpu</c> と、子のあいさつの <c>gpu</c> と、<c>--list-gpu</c> の <c>selected</c> が使う)。
/// キー: name・luid(<see cref="GpuIdentity.FormatLuid"/> の形)・driver_version・dxgi_index・dedicated_mib。
/// </summary>
internal static class GpuJson
{
    /// <summary>DXGI の番号が無いとき(別のプロセスが選んだ GPU を読んだ。番号はプロセスをまたいで渡さない)の値。</summary>
    public const int NoDxgiIndex = -1;

    /// <summary>
    /// <c>runs.runtime_json</c> の <c>gpu</c> と同じ形で書く(値だけ。キー名は呼び出し側が先に書く)。DXGI の番号が無い(<see cref="NoDxgiIndex"/>)ときは dxgi_index が null。
    /// dedicated_mib は、専用メモリのバイト数を MiB に切り捨てた値。
    /// </summary>
    public static void Write(Utf8JsonWriter w, SelectedGpu gpu)
    {
        ArgumentNullException.ThrowIfNull(w);
        ArgumentNullException.ThrowIfNull(gpu);
        w.WriteStartObject();
        w.WriteString("name", gpu.Name);
        w.WriteString("luid", GpuIdentity.FormatLuid(gpu.Luid));
        if (gpu.DriverVersion is null) w.WriteNull("driver_version"); else w.WriteString("driver_version", gpu.DriverVersion);
        if (gpu.DxgiIndex == NoDxgiIndex) w.WriteNull("dxgi_index"); else w.WriteNumber("dxgi_index", gpu.DxgiIndex);
        w.WriteNumber("dedicated_mib", gpu.DedicatedBytes / 1048576UL);
        w.WriteEndObject();
    }

    /// <summary>
    /// <see cref="Write"/> の形から読む。専用メモリは MiB の単位に切り捨てて書いてあるので、読み戻した <see cref="SelectedGpu.DedicatedBytes"/> は MiB の倍数になる。
    /// <paramref name="requireDxgiIndex"/> が true のとき、dxgi_index が null なら例外(子のあいさつ。子は自分で番号を引いている)。
    /// </summary>
    public static SelectedGpu ReadSelected(JsonElement e, bool requireDxgiIndex)
    {
        string name = EmbedHello.RequiredString(e, "name");
        string luidText = EmbedHello.RequiredString(e, "luid");
        if (!GpuIdentity.TryParseLuid(luidText, out long luid)) throw new EmbedProtocolException($"gpu.luid の形が違う: {luidText}");
        string? driver = EmbedHello.OptionalString(e, "driver_version");
        JsonElement index = EmbedHello.Required(e, "dxgi_index");
        int dxgi;
        if (index.ValueKind == JsonValueKind.Null)
        {
            if (requireDxgiIndex) throw new EmbedProtocolException("gpu.dxgi_index が null");
            dxgi = NoDxgiIndex;
        }
        else
        {
            dxgi = index.GetInt32();
        }
        ulong mib = EmbedHello.Required(e, "dedicated_mib").GetUInt64();
        return new SelectedGpu(name, luid, dxgi, mib * 1048576UL, driver);
    }
}
