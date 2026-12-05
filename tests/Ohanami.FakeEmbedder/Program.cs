using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.IO.Pipes;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Ohanami.Core.Embedding.Child;

namespace Ohanami.FakeEmbedder;

/// <summary>
/// 偽の画像の埋め込みの子。環境変数 <c>OHANAMI_FAKE_EMBEDDER</c> が動きを決める(「名前」または「名前:引数」)。
/// 状態を残す動きは、環境変数 <c>OHANAMI_FAKE_EMBEDDER_MARKER</c> のファイルを使う(起こし直した子が、前の子の動きを知る手がかり)。
/// <list type="bullet">
/// <item><c>ok</c>: あいさつ(Ok)を送り、要求に答える。答えは、テンソルの先頭の値から決まる決まった値(1152 個、値は 1 + 添字 + テンソルの先頭の値)。</item>
/// <item><c>die-before-hello</c>: あいさつを送る前に、終了コード 7 で終わる(<c>die-before-hello:&lt;コード&gt;</c> は、そのコードで終わる)。<c>hang-hello</c>: あいさつを送らず、止まる。</item>
/// <item><c>unusable:&lt;種類&gt;</c>: あいさつの結果を unusable(failure_kind = 種類)にして終わる。<c>hello-failed-then-ok</c>: 1 回目はあいさつの結果が failed、2 回目から ok。</item>
/// <item><c>die-always-mid-request</c>: 要求を読んだあと、答えずに終了コード 9 で終わる。<c>die-once-mid-request</c>: 最初の子だけ、そうする。<c>die-after:&lt;n&gt;</c>: 子ごとに n 枚答えたあと、次の要求で終わる。</item>
/// <item><c>hang</c>: 要求を読んだあと、答えずに止まる。<c>slow:&lt;ミリ秒&gt;</c>: 答えるまで待つ。</item>
/// <item><c>garbage</c>: 答えの代わりに、取り決めに外れたバイト列を返す。<c>wrong-seq</c>: seq が違う答えを返す。<c>run-failed:&lt;n&gt;</c>: 子ごとに最初の n 枚に、Run の失敗を返す。</item>
/// <item><c>greeting-differs</c>: 最初の子と、2 つ目以降の子で、あいさつの GPU の LUID が違う。<c>ignore-eof</c>: 入力が閉じられても終わらない(親が kill するしかない)。</item>
/// </list>
/// </summary>
internal static class Program
{
    /// <summary>標準エラー(BOM なしの UTF-8。本物の子と同じ)。</summary>
    private static readonly StreamWriter Err = new(Console.OpenStandardError(), new System.Text.UTF8Encoding(false)) { AutoFlush = true };

    private static async Task<int> Main(string[] args)
    {
        string spec = Environment.GetEnvironmentVariable("OHANAMI_FAKE_EMBEDDER") ?? "ok";
        string mode = spec.Contains(':') ? spec[..spec.IndexOf(':')] : spec;
        string arg = spec.Contains(':') ? spec[(spec.IndexOf(':') + 1)..] : "";
        string? marker = Environment.GetEnvironmentVariable("OHANAMI_FAKE_EMBEDDER_MARKER");

        string? pipeIn = null, pipeOut = null;
        for (int i = 0; i + 1 < args.Length; i++)
        {
            if (args[i] == "--pipe-in") pipeIn = args[i + 1];
            if (args[i] == "--pipe-out") pipeOut = args[i + 1];
        }
        if (pipeIn is null || pipeOut is null) { Err.WriteLine("fake: --pipe-in / --pipe-out が無い"); return 2; }
        Err.WriteLine($"fake: 起動 mode={mode} arg={arg}");

        using var input = new AnonymousPipeClientStream(PipeDirection.In, new SafePipeHandle(new IntPtr(long.Parse(pipeIn)), ownsHandle: true));
        using var output = new AnonymousPipeClientStream(PipeDirection.Out, new SafePipeHandle(new IntPtr(long.Parse(pipeOut)), ownsHandle: true));
        CancellationToken ct = CancellationToken.None;

        bool first = marker is null || !File.Exists(marker);   // 最初の子か(マーカーが無い)
        bool greetingDiffers = mode == "greeting-differs";
        bool markerWritten = false;
        void WriteMarker()
        {
            if (marker is not null && !markerWritten) { File.WriteAllText(marker, "x"); markerWritten = true; }
        }

        switch (mode)
        {
            case "die-before-hello":
                return arg.Length > 0 ? int.Parse(arg) : 7;
            case "hang-hello":
                await Task.Delay(Timeout.Infinite, ct);
                return 0;
            case "unusable":
                await EmbedProtocol.WriteHelloAsync(output, Encoding.UTF8.GetBytes(HelloJson("unusable", failureKind: arg, message: "偽の子: 使えない(" + arg + ")")), ct);
                return 10;
            case "hello-failed-then-ok" when first:
                WriteMarker();
                await EmbedProtocol.WriteHelloAsync(output, Encoding.UTF8.GetBytes(HelloJson("failed", failureKind: "create_failed", message: "偽の子: セッションを作れなかった")), ct);
                return 10;
        }

        string luid = greetingDiffers && !first ? "00000000-00000002" : "00000000-00000001";
        if (greetingDiffers) WriteMarker();
        await EmbedProtocol.WriteHelloAsync(output, Encoding.UTF8.GetBytes(HelloJson("ok", luid: luid)), ct);

        var tensor = new float[EmbedProtocol.TensorLength];
        byte[]? scratch = null;
        int served = 0;
        while (true)
        {
            EmbedMessage? message = await EmbedProtocol.ReadMessageAsync(input, scratch, ct);
            if (message is not { } m)
            {
                if (mode == "ignore-eof") { await Task.Delay(Timeout.Infinite, ct); }
                return 0;
            }
            scratch = m.Buffer;
            uint seq = EmbedProtocol.DecodeRequest(m, tensor);
            served++;
            Err.WriteLine($"fake: 要求 {served} 枚目(seq {seq})");

            switch (mode)
            {
                case "die-always-mid-request":
                    return 9;
                case "die-once-mid-request" when first:
                    WriteMarker();
                    return 9;
                case "die-after" when served > int.Parse(arg):
                    return 9;
                case "hang":
                    await Task.Delay(Timeout.Infinite, ct);
                    return 0;
                case "slow":
                    await Task.Delay(int.Parse(arg), ct);
                    break;
                case "garbage":
                    await output.WriteAsync(new byte[EmbedProtocol.HeaderSize + 8], ct);   // magic が 0
                    await output.FlushAsync(ct);
                    continue;
                case "run-failed" when served <= int.Parse(arg):
                    await EmbedProtocol.WriteFailureAsync(output, seq, EmbedFailureKind.RunFailed, "偽の子: Run の失敗", ct);
                    continue;
            }

            var vector = new float[EmbedProtocol.VectorLength];
            for (int i = 0; i < vector.Length; i++) vector[i] = 1f + i + tensor[0];
            await EmbedProtocol.WriteResponseAsync(output, mode == "wrong-seq" ? seq + 1 : seq, vector, ct);
        }
    }

    private static string HelloJson(string result, string? failureKind = null, string? message = null, string luid = "00000000-00000001")
    {
        string Q(string? s) => s is null ? "null" : "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        bool ok = result == "ok";
        string selfCheck = ok
            ? """{"passed":true,"ort":"1.24.4","modules":[{"name":"onnxruntime.dll","path":"C:\\fake\\onnxruntime.dll","version":"1.24.4"},{"name":"DirectML.dll","path":"C:\\fake\\DirectML.dll","version":"1.15.4"}],"violations":[]}"""
            : "null";
        string gpu = ok ? $$"""{"name":"Fake GPU","luid":"{{luid}}","driver_version":"1.0","dxgi_index":0,"dedicated_mib":8192}""" : "null";
        string settings = ok ? """{"dml.device_id":"0"}""" : "null";
        return $$"""{"protocol":1,"result":"{{result}}","message":{{Q(message)}},"failure_kind":{{Q(failureKind)}},"self_check":{{selfCheck}},"gpu":{{gpu}},"settings":{{settings}}}""";
    }
}
