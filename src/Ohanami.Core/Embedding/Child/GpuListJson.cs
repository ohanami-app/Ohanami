using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using Ohanami.Core.Gpu;

namespace Ohanami.Core.Embedding.Child;

/// <summary>
/// <c>Ohanami.Embedder.exe --list-gpu &lt;最小 MiB&gt;</c> の出力(標準出力に 1 行の JSON)の、書き方と読み方。
/// <see cref="GpuInspection"/>(T4 の型)をそのまま運ぶ: 選べなかった理由(<see cref="GpuSelectionFailure"/> の名前。知らない値は例外)・画面に出す文・
/// ログ用のアダプターの行(文字列のまま)・選んだ GPU(device_id は渡さない。読み戻した <see cref="SelectedGpu.DxgiIndex"/> は <see cref="GpuJson.NoDxgiIndex"/>)。
/// 元の例外(<see cref="GpuSelection.Error"/>)はプロセスをまたげないので、運ばない(読み戻すと null)。
/// </summary>
internal static class GpuListJson
{
    public static string Write(GpuInspection inspection)
    {
        ArgumentNullException.ThrowIfNull(inspection);
        var buffer = new ArrayBufferWriter<byte>(1024);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("protocol", EmbedProtocol.Version);
            w.WriteString("failure", inspection.Selection.Failure.ToString());
            w.WriteString("message", inspection.Selection.Message);
            if (inspection.Selection.Gpu is { } gpu)
            {
                w.WritePropertyName("selected");
                GpuJson.Write(w, gpu with { DxgiIndex = GpuJson.NoDxgiIndex });   // 番号は、プロセスをまたいで渡さない(渡すのは LUID と名前)
            }
            else
            {
                w.WriteNull("selected");
            }
            w.WriteStartArray("adapter_lines");
            foreach (string line in inspection.AdapterLines) w.WriteStringValue(line);
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>JSON から <see cref="GpuInspection"/> に戻す。形が違う・知らない失敗の種類・選んだ GPU の有無と失敗の種類が食い違うなら <see cref="EmbedProtocolException"/>。</summary>
    public static GpuInspection Read(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new EmbedProtocolException("--list-gpu の出力が JSON のオブジェクトでない");
            int protocol = EmbedHello.Required(root, "protocol").GetInt32();
            if (protocol != EmbedProtocol.Version) throw new EmbedProtocolException($"--list-gpu の出力の取り決めの版が違う({protocol}。期待 {EmbedProtocol.Version})");
            string failureText = EmbedHello.RequiredString(root, "failure");
            if (!Enum.TryParse(failureText, ignoreCase: false, out GpuSelectionFailure failure) || !Enum.IsDefined(failure))
                throw new EmbedProtocolException($"--list-gpu の failure が知らない値: {failureText}");
            string message = EmbedHello.RequiredString(root, "message");
            SelectedGpu? gpu = null;
            if (EmbedHello.Required(root, "selected") is { ValueKind: not JsonValueKind.Null } sel) gpu = GpuJson.ReadSelected(sel, requireDxgiIndex: false);
            if ((gpu is not null) != (failure == GpuSelectionFailure.None))
                throw new EmbedProtocolException($"--list-gpu の selected と failure({failure})が食い違う");
            var lines = new List<string>();
            foreach (JsonElement line in EmbedHello.Required(root, "adapter_lines").EnumerateArray())
                lines.Add(line.GetString() ?? throw new EmbedProtocolException("adapter_lines に文字列でない値がある"));
            return new GpuInspection(new GpuSelection(gpu, failure, message), lines);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            throw new EmbedProtocolException("--list-gpu の出力の JSON を読めない: " + e.Message, e);
        }
    }
}
