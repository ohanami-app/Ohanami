using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Ohanami.Core.Indexing;
using Ohanami.Core.Gpu;

namespace Ohanami.Core.Embedding.Child;

/// <summary>
/// 画像の埋め込みの子プロセスの、中身(<c>Ohanami.Embedder.exe</c> の Main から呼ばれる。ADR 0056)。ここは Stream だけを相手にするので、
/// テストは、パイプの代わりにメモリ上の Stream で動かせる(プロセスを起こさずに、取り決めの実装を確かめる)。
/// <list type="number">
/// <item>セッションを作る(GPU を選ぶ・DirectML でセッション作成・ダミー Run・自己検査)。結果を、あいさつ(<see cref="EmbedHello"/>)として 1 回送る。</item>
/// <item>あいさつが Ok なら、要求(テンソル)を 1 つずつ読んで、答え(正規化前のベクトル)か失敗の知らせを返す。入力が閉じられたら(親が止めた)、静かに終わる。</item>
/// </list>
/// 子は、ファイルを書かない。ログは標準エラー(親がアプリのログに流す)。
/// </summary>
internal static class EmbedChildHost
{
    /// <summary>終了コード: 親が入力を閉じた(通常の終わり)、またはあいさつが Ok でなく、送り終えた。</summary>
    public const int ExitOk = 0;

    /// <summary>終了コード: あいさつの結果が Ok でなかった(親が、あいさつの内容で扱いを決める。終了コードは記録のため)。</summary>
    public const int ExitNotUsable = 10;

    /// <summary>終了コード: 親が取り決めに外れた(頭の magic・長さ・種類)。</summary>
    public const int ExitProtocolViolation = 11;

    /// <summary>終了コード: 想定外の例外。</summary>
    public const int ExitUnexpected = 12;

    /// <summary>セッションを作って、あいさつを送り、要求に答え続ける。戻り値は、プロセスの終了コード。</summary>
    public static async Task<int> RunAsync(Stream input, Stream output, IImageSessionFactory factory, TextWriter log, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(log);

        ImageSessionCreation? creation = null;
        try
        {
            EmbedHello hello = Open(factory, log, out creation);
            await EmbedProtocol.WriteHelloAsync(output, hello.ToJson(), ct).ConfigureAwait(false);
            if (hello.Result != EmbedHelloResult.Ok) return ExitNotUsable;
            return await ServeAsync(input, output, creation!.Session, log, ct).ConfigureAwait(false);
        }
        catch (IOException)
        {
            return ExitOk;   // 親がパイプを閉じていた(親が先に止めた)。静かに終わる
        }
        catch (OperationCanceledException)
        {
            return ExitOk;
        }
        catch (EmbedProtocolException e)
        {
            log.WriteLine("親のメッセージが取り決めに外れていた: " + e.Message);
            return ExitProtocolViolation;
        }
        finally
        {
            creation?.Session.Dispose();
        }
    }

    /// <summary>セッションを作る。結果(Ok・待っても直らない・作れなかった)を、あいさつにする。作れたとき、<paramref name="creation"/> に入る。</summary>
    internal static EmbedHello Open(IImageSessionFactory factory, TextWriter log, out ImageSessionCreation? creation)
    {
        creation = null;
        try
        {
            ImageSessionCreation made = factory.Create();
            if (made.SelfCheck is null || made.Gpu is null)
            {
                made.Session.Dispose();
                throw new InvalidOperationException("セッションの工場が、自己検査か GPU を返さなかった(子のあいさつに要る)");
            }
            creation = made;
            return EmbedHello.Ok(made.SelfCheck, made.Gpu, OrtSessions.ImageExecutionSettings(made.Gpu.DxgiIndex));
        }
        catch (NativeRuntimeException e)
        {
            log.WriteLine($"セッションを作れなかった({e.Kind}): {e.Message}");
            return e.Kind switch
            {
                NativeFailureKind.FilesMissing => EmbedHello.Unusable(EmbedFailureKinds.FilesMissing, e.Message),
                NativeFailureKind.GpuUnavailable => EmbedHello.Unusable(EmbedFailureKinds.GpuUnavailable, e.Message),
                NativeFailureKind.SelfCheckFailed => EmbedHello.Unusable(EmbedFailureKinds.SelfCheckFailed, e.Message),
                _ => EmbedHello.Failed(e.Message),
            };
        }
        catch (ModelMismatchException e)
        {
            log.WriteLine("モデルが使えない: " + e.Message);
            return EmbedHello.Unusable(EmbedFailureKinds.ModelInvalid, e.Message);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.WriteLine("セッションを作れなかった: " + e);
            return EmbedHello.Failed(e.Message);
        }
    }

    private static async Task<int> ServeAsync(Stream input, Stream output, IImageSession session, TextWriter log, CancellationToken ct)
    {
        var tensor = new float[EmbedProtocol.TensorLength];
        byte[]? scratch = null;
        while (true)
        {
            EmbedMessage? message = await EmbedProtocol.ReadMessageAsync(input, scratch, ct).ConfigureAwait(false);
            if (message is not { } m) return ExitOk;   // 親が入力を閉じた
            scratch = m.Buffer;
            if (m.Kind != EmbedMessageKind.Request)
            {
                await EmbedProtocol.WriteFailureAsync(output, 0, EmbedFailureKind.BadRequest, $"要求でないメッセージが来た(種類 {m.Kind})", ct).ConfigureAwait(false);
                return ExitProtocolViolation;
            }
            uint seq = EmbedProtocol.DecodeRequest(m, tensor);
            float[] vector;
            try
            {
                vector = session.Run(tensor);
            }
            catch (ImageRunException e)
            {
                log.WriteLine("Run が失敗した: " + e.Message);
                await EmbedProtocol.WriteFailureAsync(output, seq, EmbedFailureKind.RunFailed, e.Message, ct).ConfigureAwait(false);
                continue;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.WriteLine("Run の中で想定外の例外: " + e);
                await EmbedProtocol.WriteFailureAsync(output, seq, EmbedFailureKind.Internal, e.GetType().Name + ": " + e.Message, ct).ConfigureAwait(false);
                continue;
            }
            if (vector.Length != EmbedProtocol.VectorLength)
            {
                await EmbedProtocol.WriteFailureAsync(output, seq, EmbedFailureKind.Internal,
                    $"出力の長さが {EmbedProtocol.VectorLength} でない(実際 {vector.Length})", ct).ConfigureAwait(false);
                continue;
            }
            await EmbedProtocol.WriteResponseAsync(output, seq, vector, ct).ConfigureAwait(false);
        }
    }

    /// <summary><c>--list-gpu</c>: GPU の一覧と選択(VRAM の最小値つき)を、1 行の JSON にして <paramref name="stdout"/> に書く。VLM の起動の前の選択(別の作業)が使う。</summary>
    public static void ListGpu(ulong minimumDedicatedMiB, TextWriter stdout)
    {
        ArgumentNullException.ThrowIfNull(stdout);
        GpuInspection inspection = GpuSelector.Inspect(checked(minimumDedicatedMiB * 1048576UL));
        stdout.WriteLine(GpuListJson.Write(inspection));
        stdout.Flush();
    }
}
