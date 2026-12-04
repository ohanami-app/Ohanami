using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ohanami.Core.Embedding;
using Ohanami.Core.Gpu;
using Ohanami.Core.Models;

namespace Ohanami.Core.Indexing;

// 埋め込みのジョブ(EmbedRunner)と、画像のエンコーダの実物(Embedding/Siglip2ImageEncoder)の間の「小さな継ぎ目」。
// テストでは偽物に替える(GPU もモデルも要らない)。

/// <summary>前処理の結果: 元画像の幅・高さ(images に入れる)と、形 [3,384,384] の float32(CHW)のテンソル。</summary>
internal sealed record PreprocessedImage(int Width, int Height, float[] Tensor);

/// <summary>
/// 画像ファイルのバイト列(PNG / JPEG / WebP)を、エンコーダの入力にする(デコード → リサイズ → 正規化)。CPU のワーカーから呼ばれる(並列に呼ばれうる)。
/// デコードできない・壊れた画像は例外にする(EmbedRunner はその画像を failed にして先へ進む)。
/// </summary>
internal interface IImagePreprocessor
{
    PreprocessedImage Preprocess(byte[] encoded);
}

/// <summary>
/// 画像のエンコーダ 1 つ。製品では、GPU のセッションを持つ子プロセス(<c>Ohanami.Embedder.exe</c>。ADR 0056)と、その起動・停止・再起動を包む。
/// 子がやること: 形 [3,384,384] の float32(CHW)のテンソルを受け取り、正規化する前のベクトル(1152 次元)を返す。L2 正規化は、親(この側)が行う。
/// 呼び出し側(<see cref="EmbedRunner"/>)の扱い:
/// <list type="bullet">
/// <item><see cref="EmbedAnomalyException"/>(子が落ちた・答えなかった・取り決めに外れた答えを返した・Run が失敗した)→ 異常として数える。<see cref="StopAsync"/> で子を止め、待ってから、<see cref="RestartAsync"/> で起こし直して、同じ画像をもう一度送る(<see cref="EmbedRunner"/> の「異常の数え方」)。</item>
/// <item>それ以外の例外(<see cref="NativeRuntimeException"/>: 起こし直した子が別の GPU・別の DLL で動いている、ファイルが無い、GPU を選べない。ObjectDisposed など)→ 数えず、致命的。ジョブを止めて Run = Failed。</item>
/// </list>
/// 呼び出しは 1 本のワーカーから。Dispose は呼び出し側(ランナーの ReleaseAsync)が行う(子を止める)。
/// </summary>
internal interface IImageEmbedder : IDisposable
{
    /// <summary>最初に起こした子が、あいさつで返した自己検査の結果(偽物では null)。</summary>
    SelfCheckReport? SelfCheck { get; }

    /// <summary>実際に使っている実行の設定(DirectML のプロバイダーのオプション、セッションの設定)。runs.runtime_json に記録する。偽物では null。</summary>
    IReadOnlyDictionary<string, string>? ExecutionSettings { get; }

    /// <summary>使っている GPU(名前・LUID・ドライバの版)。runs.runtime_json に記録する。偽物では null。</summary>
    SelectedGpu? Gpu { get; }

    /// <summary>子とのやりとりの取り決めの版。runs.runtime_json に記録する(<c>embed_child</c>)。子を使わない偽物では null。</summary>
    int? ChildProtocol { get; }

    /// <summary>子が、いま要求を受けられる状態か。止めたあと・落ちたあと・起こす前は false。</summary>
    bool IsAlive { get; }

    /// <summary>
    /// 形 [3,384,384] の float32(CHW)から、L2 正規化した埋め込み(モデルの次元)を返す。<paramref name="imageHash"/> は処理する画像のハッシュ
    /// (子が要求の途中で落ちたとき、アプリのログに入れる)。1 度に 1 つだけ呼ぶ。
    /// 異常は <see cref="EmbedAnomalyException"/>。<paramref name="ct"/> が切れたら <see cref="OperationCanceledException"/>(子は止めて、<see cref="IsAlive"/> は false になる)。
    /// </summary>
    Task<float[]> EmbedAsync(float[] chwTensor, string imageHash, CancellationToken ct);

    /// <summary>子を止める(kill して、終わるのを待つ)。止まっていれば何もしない。何度呼んでもよい。</summary>
    Task StopAsync();

    /// <summary>
    /// 子を起こし直す(いまの子が残っていれば止めてから)。あいさつが、最初の子と同じ GPU・同じ ORT・同じ DirectML.dll であることを確かめる。
    /// 起こせない・あいさつが来ない・セッションを作れない → <see cref="EmbedAnomalyException"/>。違う環境で動いている・ファイルが無い・GPU を選べない → <see cref="NativeRuntimeException"/>。
    /// </summary>
    Task RestartAsync(CancellationToken ct);
}

/// <summary>
/// 子プロセスの異常(<see cref="IImageEmbedder"/> の説明)。待てば直るかもしれないもの(子が落ちた・時間内に答えなかった・取り決めに外れた答え・Run の失敗・
/// 起こし直した子がセッションを作れなかった)だけを、この型にする。直らないもの(環境の食い違い・ファイルが無い)は、これにしない。
/// </summary>
internal sealed class EmbedAnomalyException : Exception
{
    public EmbedAnomalyException(string message) : base(message) { }

    public EmbedAnomalyException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// エンコーダの工場。<see cref="Model"/> は GPU を作らずに分かる(現行の model_id の判定や Outdated の件数に使う)。
/// <see cref="CreateAsync"/> は、画像側のモデルのハッシュ検証の完了待ち → 子プロセスの起動 → 子のあいさつ(検索パスの設定・必要ファイルの事前検査・GPU の選択・セッション作成・
/// ダミー Run・自己検査を済ませたという知らせ)の受け取り、までを済ませて返す。最初の子が使えなければ(自己検査の失敗を含む)、数えずに例外(<see cref="NativeRuntimeException"/> など。エンコーダは返さない=1 枚も書かせない)。
/// </summary>
internal interface IImageEmbedderFactory
{
    EmbeddingModelSpec Model { get; }

    /// <summary>models.name に入れる名前。</summary>
    string ModelName { get; }

    Task<IImageEmbedder> CreateAsync(CancellationToken ct);
}

/// <summary><see cref="IImagePreprocessor"/> の実物: SkiaSharp でデコードし、Pillow と一致するリサイズ・正規化(<see cref="Siglip2ImagePreprocessor"/>)をする。</summary>
internal sealed class SkiaImagePreprocessor : IImagePreprocessor
{
    private readonly IImageDecoder _decoder;

    public SkiaImagePreprocessor() : this(new SkiaImageDecoder()) { }

    public SkiaImagePreprocessor(IImageDecoder decoder)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        _decoder = decoder;
    }

    public PreprocessedImage Preprocess(byte[] encoded)
    {
        ArgumentNullException.ThrowIfNull(encoded);
        RgbImage rgb = _decoder.DecodeRgb(encoded);
        return new PreprocessedImage(rgb.Width, rgb.Height, Siglip2ImagePreprocessor.ToTensor(Siglip2ImagePreprocessor.Resize(rgb)));
    }
}
