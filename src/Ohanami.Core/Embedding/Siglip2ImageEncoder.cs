using System;
using System.Collections.Generic;
using Microsoft.ML.OnnxRuntime;
using Ohanami.Core.Gpu;
using Ohanami.Core.Models;
using Ohanami.Core.Native;

namespace Ohanami.Core.Embedding;

/// <summary>画像のセッションの Run が失敗したとき(ORT の例外)。子プロセスの中で、Failure(RunFailed)として親に伝わる。</summary>
internal sealed class ImageRunException : Exception
{
    public ImageRunException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// 画像側の 1 つのセッション(ORT)。子プロセスの境は、ここが運ぶ物: テンソル(形 [3,384,384] の float32)を入れて、正規化前のベクトルが出る(ADR 0056)。
/// L2 正規化は、境の外(親)が行う。テストで偽物に替えられる。
/// </summary>
internal interface IImageSession : IDisposable
{
    /// <summary>形 [3,384,384] の float32(CHW)を入れて、モデルの出力(正規化前)を返す。Run の失敗は <see cref="ImageRunException"/>。</summary>
    float[] Run(float[] chwTensor);
}

/// <summary>セッションを作った結果。GPU の画像エンコーダを作ったときは、自己検査の結果と、使った GPU が付く。</summary>
internal sealed record ImageSessionCreation(IImageSession Session, SelfCheckReport? SelfCheck, SelectedGpu? Gpu = null);

/// <summary>画像側のセッションを作るもの。GPU なら、手順は自己検査まで(<see cref="DmlImageSessionFactory"/>)。</summary>
internal interface IImageSessionFactory
{
    ImageSessionCreation Create();
}

/// <summary>
/// SigLIP2 の画像側を、このプロセスの中で動かす入れ物(1 つのセッションを持ち、<see cref="Embed"/> で L2 正規化まで行う)。
/// 製品では、画像の埋め込みは子プロセスで動く(ADR 0056)ので、製品のコードはこれを使わない。使うのは、
/// <list type="bullet">
/// <item>テスト: CPU のエンコーダ(<see cref="CreateCpuForTests"/>)と、GPU の出力の正解(子を通した出力との比較。<c>Category=Gpu</c>)。</item>
/// </list>
/// 入力は形 [3,384,384] の float32(CHW。<see cref="Siglip2ImagePreprocessor.ToTensor"/> の結果)、出力は L2 正規化した 1152 次元。
/// Run が失敗したときの作り直しや再試行はしない(<see cref="ImageRunException"/> をそのまま投げる): プロセスの中で DirectML を作り直すと、
/// GPU のドライバーのリセット(TDR)のあとは、プロセスごと落ちる。作り直しは、親が子プロセスごと起こし直す形で行う。
/// 呼び出しは 1 本のワーカーから(DirectML EP は、同時の Run に対応しない)。Dispose は <see cref="Embed"/> が終わってから。
/// </summary>
internal sealed class Siglip2ImageEncoder : IDisposable
{
    private readonly IImageSession _session;
    private bool _disposed;

    /// <summary>セッションを作った時の自己検査の結果(GPU のとき。偽物や CPU の工場では null)。</summary>
    public SelfCheckReport? SelfCheck { get; }

    /// <summary>セッションが使っている GPU(GPU のとき。偽物や CPU の工場では null)。</summary>
    public SelectedGpu? Gpu { get; }

    /// <summary>セッションを作ってエンコーダにする(作成に失敗したら例外。エンコーダは作られない)。</summary>
    internal Siglip2ImageEncoder(IImageSessionFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ImageSessionCreation creation = factory.Create();
        _session = creation.Session;
        SelfCheck = creation.SelfCheck;
        Gpu = creation.Gpu;
    }

    /// <summary>
    /// GPU の画像エンコーダを、このプロセスの中で作る(GPU のテスト用。製品は子プロセス)。<paramref name="nativeDirectory"/> は <c>NativeRuntime.Configure</c> に渡したディレクトリ。
    /// Configure が済んでいなければ <see cref="NativeRuntimeException"/>。
    /// モデルのハッシュの検証(<see cref="ModelVerifier.VerifyImageSideAsync"/>)は呼び出し側が済ませておく(ここでは存在とサイズだけ確かめる)。
    /// </summary>
    public static Siglip2ImageEncoder CreateGpuForTests(string modelDirectory, EmbeddingModelSpec spec, string nativeDirectory, ICoreLog? log = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ModelFile visual = spec.File(ModelRole.VisualOnnx);
        ModelVerifier.CheckPresence(modelDirectory, [visual]);
        return new Siglip2ImageEncoder(new DmlImageSessionFactory(ModelVerifier.PathOf(modelDirectory, visual), nativeDirectory, log));
    }

    /// <summary>CPU の画像エンコーダ(GPU が要らないテスト用)。</summary>
    internal static Siglip2ImageEncoder CreateCpuForTests(string modelDirectory, EmbeddingModelSpec spec, int threads)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ModelFile visual = spec.File(ModelRole.VisualOnnx);
        ModelVerifier.CheckPresence(modelDirectory, [visual]);
        return new Siglip2ImageEncoder(new CpuImageSessionFactory(ModelVerifier.PathOf(modelDirectory, visual), threads));
    }

    /// <summary>形 [3,384,384] の float32(CHW)から、L2 正規化した 1152 次元の埋め込みを返す。Run の失敗は <see cref="ImageRunException"/>。</summary>
    public float[] Embed(float[] chwTensor)
    {
        ArgumentNullException.ThrowIfNull(chwTensor);
        int expected = 3 * Siglip2ImagePreprocessor.Size * Siglip2ImagePreprocessor.Size;
        if (chwTensor.Length != expected) throw new ArgumentException($"テンソルの長さが 3×{Siglip2ImagePreprocessor.Size}×{Siglip2ImagePreprocessor.Size} = {expected} でない(実際 {chwTensor.Length})", nameof(chwTensor));
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Embeddings.L2Normalize(_session.Run(chwTensor));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _session.Dispose();
    }
}

/// <summary>
/// GPU(DirectML EP)の画像セッションを、Configure 済みの確認 → 必要ファイルの確認 → GPU を選ぶ → 作成 → ダミー入力で 1 回 Run → 自己検査、の順で作る。
/// GPU は、VRAM の線なし(<see cref="GpuSelector.NoMinimum"/>)で選ぶ: 線で止めるのは VLM の段だけ(ADR 0054)。
/// </summary>
internal sealed class DmlImageSessionFactory : IImageSessionFactory
{
    private readonly string _visualOnnxPath;
    private readonly string _nativeDirectory;
    private readonly ICoreLog? _log;

    public DmlImageSessionFactory(string visualOnnxPath, string nativeDirectory, ICoreLog? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(visualOnnxPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(nativeDirectory);
        _visualOnnxPath = visualOnnxPath;
        _nativeDirectory = nativeDirectory;
        _log = log;
    }

    public ImageSessionCreation Create()
    {
        // 1. 検索パスの設定が済んでいること(PATH の DLL に黙って頼らない)
        NativeRuntime.RequireConfigured(_nativeDirectory);
        // 2. 必要な DLL が exe のディレクトリに平らに揃っていること(DirectML.dll が無い・版が違うと、ORT は Windows の物を読む・読み込みで落ちるので、ORT を呼ぶ前に)
        NativeRuntime.VerifyRequiredFiles(_nativeDirectory, _log);
        // 3. 使う GPU を選ぶ(DXGI の番号が device_id)。選べなければ、理由の文で止める
        SelectedGpu gpu = SelectGpu(_log);
        // 4〜6. セッション作成・ダミー Run・自己検査
        ImageSessionCreation creation = Open(_visualOnnxPath, _nativeDirectory, gpu);
        if (creation.SelfCheck is { Passed: false } failed)
        {
            creation.Session.Dispose();
            throw new NativeRuntimeException(SelfCheckFailedMessage(failed), NativeFailureKind.SelfCheckFailed);
        }
        return creation;
    }

    /// <summary>自己検査に失敗したときの文。</summary>
    internal static string SelfCheckFailedMessage(SelfCheckReport report) => "GPU の自己検査に失敗した: " + string.Join(" / ", report.Violations);

    /// <summary>
    /// 選んだ GPU で、セッション作成(CPU に落ちるノードがあれば失敗)→ ダミー入力(0)で 1 回 Run → 自己検査、までを行う。
    /// 自己検査に失敗しても例外にせず、結果(<see cref="SelfCheckReport.Passed"/> = false)を返す(呼び出し側が、失敗の扱いを決める。セッションは返す)。
    /// 作成と Run の失敗は、ORT の例外・<see cref="NativeRuntimeException"/> として投げる。
    /// </summary>
    internal static ImageSessionCreation Open(string visualOnnxPath, string nativeDirectory, SelectedGpu gpu)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(visualOnnxPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(nativeDirectory);
        ArgumentNullException.ThrowIfNull(gpu);
        // 4. セッション作成
        InferenceSession session = OrtSessions.OpenImageDml(visualOnnxPath, gpu.DxgiIndex);
        try
        {
            // 5. ダミー入力(0)で 1 回 Run。DirectML の初期化は、ここまでに終わっているが、最初の Run で、GPU 側の準備が済む
            try
            {
                OrtSessions.RunImage(session, new float[3 * Siglip2ImagePreprocessor.Size * Siglip2ImagePreprocessor.Size]);
            }
            catch (OnnxRuntimeException e)
            {
                throw new NativeRuntimeException($"GPU の最初の Run に失敗した(DirectML か GPU のドライバの問題の可能性): {e.Message}", e);
            }

            // 6. 自己検査: ロードされた directml* / onnxruntime* の DLL がアプリのディレクトリから読まれていて、DirectML.dll が同梱の版であること
            SelfCheckReport report = NativeSelfCheck.Evaluate(
                OrtSessions.EnsureEnv().GetVersionString(), NativeRuntime.CaptureLoadedModules(), nativeDirectory, Environment.SystemDirectory);
            return new ImageSessionCreation(new OrtImageSession(session), report, gpu);
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    /// <summary>
    /// GPU を選ぶ(VRAM の線なし)。選べなければ <see cref="NativeRuntimeException"/>(<see cref="NativeFailureKind.GpuUnavailable"/>)。
    /// <paramref name="log"/> には、GPU の一覧(ログ用の 1 行ずつ)と、選んだ GPU を書く(null なら書かない)。
    /// </summary>
    internal static SelectedGpu SelectGpu(ICoreLog? log)
    {
        GpuInspection inspection = GpuSelector.Inspect(GpuSelector.NoMinimum);
        if (log is not null)
        {
            foreach (string line in inspection.AdapterLines) log.Info(line);
        }
        GpuSelection selection = inspection.Selection;
        if (selection.Gpu is not { } gpu)
        {
            log?.Warning($"GPU を選べなかった({selection.Failure}): {selection.Message}");
            throw new NativeRuntimeException(selection.Message, selection.Error ?? new InvalidOperationException(selection.Failure.ToString()), NativeFailureKind.GpuUnavailable);
        }
        log?.Info($"画像の埋め込みに使う GPU: {gpu}");
        return gpu;
    }
}

/// <summary>CPU の画像セッションの工場(GPU が要らないテスト用)。</summary>
internal sealed class CpuImageSessionFactory : IImageSessionFactory
{
    private readonly string _visualOnnxPath;
    private readonly int _threads;

    public CpuImageSessionFactory(string visualOnnxPath, int threads)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(visualOnnxPath);
        _visualOnnxPath = visualOnnxPath;
        _threads = threads;
    }

    public ImageSessionCreation Create() => new(new OrtImageSession(OrtSessions.OpenImageCpu(_visualOnnxPath, _threads)), null);
}

/// <summary>ORT の <see cref="InferenceSession"/> を <see cref="IImageSession"/> にする。Run の ORT の例外を <see cref="ImageRunException"/> にする。</summary>
internal sealed class OrtImageSession : IImageSession
{
    private readonly InferenceSession _session;

    public OrtImageSession(InferenceSession session) => _session = session;

    public float[] Run(float[] chwTensor)
    {
        try
        {
            return OrtSessions.RunImage(_session, chwTensor);
        }
        catch (OnnxRuntimeException e)
        {
            throw new ImageRunException("ORT の Run が失敗した: " + e.Message, e);
        }
    }

    public void Dispose() => _session.Dispose();
}
