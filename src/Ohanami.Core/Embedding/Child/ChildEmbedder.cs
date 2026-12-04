using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Ohanami.Core.Gpu;
using Ohanami.Core.Indexing;
using Ohanami.Core.Models;
using Ohanami.Core.Native;

namespace Ohanami.Core.Embedding.Child;

/// <summary>
/// 画像のエンコーダの実物: 子プロセス(<c>Ohanami.Embedder.exe</c>)を使う(ADR 0056)。GPU のセッションは子が持つ。
/// このクラスは、子の起動・停止・起こし直しと、答えの L2 正規化(親の側で行う)を受け持つ。待ちの長さ・数え方は呼び出し側(<see cref="EmbedRunner"/>)が決める。
/// <list type="bullet">
/// <item>最初の子(<see cref="CreateAsync"/>)のあいさつを、基準として覚える。<see cref="SelfCheck"/>・<see cref="Gpu"/>・<see cref="ExecutionSettings"/> は、これ。</item>
/// <item>起こし直した子(<see cref="RestartAsync"/>)のあいさつが、基準と違う GPU・ORT・DirectML.dll なら、続けない(<see cref="NativeRuntimeException"/>。数えない)。
/// 途中で違うドライバ・違う DLL に替わった環境では、runs.runtime_json の記録(どのビルドで作ったか)が、後半の結果に当てはまらなくなる。</item>
/// <item>止めた子が終わらなければ(<see cref="EmbedChildProcess.StopFailed"/>)、新しい子を起こさない。</item>
/// </list>
/// </summary>
internal sealed class ChildEmbedder : IImageEmbedder
{
    private readonly EmbedChildLaunch _launch;
    private readonly ICoreLog _log;
    private readonly EmbedHello _baseline;
    private readonly string _baselineIdentity;
    private EmbedChildProcess? _child;
    private bool _stopFailed;
    private bool _disposed;

    private ChildEmbedder(EmbedChildLaunch launch, ICoreLog log, EmbedChildProcess first)
    {
        _launch = launch;
        _log = log;
        _child = first;
        _baseline = first.Hello;
        _baselineIdentity = _baseline.Identity();
    }

    /// <summary>
    /// 最初の子を起こして、あいさつを受け取る。ここでの失敗は、数えない致命的な失敗にする: 起こせない・あいさつが来ない・セッションを作れないも、
    /// <see cref="NativeRuntimeException"/>(メッセージは原因のとおり)。取り消されたら <see cref="OperationCanceledException"/>。
    /// </summary>
    public static async Task<ChildEmbedder> CreateAsync(EmbedChildLaunch launch, ICoreLog log, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(log);
        EmbedChildProcess first;
        try
        {
            first = await EmbedChildProcess.StartAsync(launch, log, ct).ConfigureAwait(false);
        }
        catch (EmbedAnomalyException e)
        {
            throw new NativeRuntimeException("画像の埋め込みの子を準備できなかった: " + e.Message, e, NativeFailureKind.Other);
        }
        EmbedHello hello = first.Hello;
        if (hello.Gpu is { } gpu) log.Info($"画像の埋め込みに使う GPU: {gpu}");
        log.Info("画像の埋め込みの子の環境: " + hello.Identity());
        return new ChildEmbedder(launch, log, first);
    }

    public SelfCheckReport? SelfCheck => _baseline.SelfCheck;

    public IReadOnlyDictionary<string, string>? ExecutionSettings => _baseline.Settings;

    public SelectedGpu? Gpu => _baseline.Gpu;

    public int? ChildProtocol => _baseline.Protocol;

    /// <summary>今動いている子の pid(止めたあとは null)。ログと、GPU のテストが子の VRAM を読むため。</summary>
    public int? ProcessId => _child?.ProcessId;

    public bool IsAlive => !_disposed && _child is { IsAlive: true };

    public async Task<float[]> EmbedAsync(float[] chwTensor, string imageHash, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(chwTensor);
        ObjectDisposedException.ThrowIf(_disposed, this);
        EmbedChildProcess child = _child ?? throw new EmbedAnomalyException("子が動いていない(止めたあと)");
        float[] raw = await child.RunAsync(chwTensor, imageHash, ct).ConfigureAwait(false);
        try
        {
            return Embeddings.L2Normalize(raw);   // 正規化は親の側(境が運ぶのは、正規化前のベクトル)。ノルムが 0・NaN・無限大なら例外
        }
        catch (InvalidDataException e)
        {
            throw new EmbedAnomalyException("子の出力が使えない(ノルムが 0 か NaN・無限大): " + e.Message, e);
        }
    }

    public async Task StopAsync()
    {
        EmbedChildProcess? child = _child;
        _child = null;
        if (child is null) return;
        await child.StopAsync().ConfigureAwait(false);
        if (child.StopFailed) _stopFailed = true;
    }

    /// <summary>起こし直した子が、最初の子と同じ環境だったときのログの文。Bench の SleepCheck(<c>SleepCheckLogic.SessionRecreated</c>)が、この文の頭を読んで数える。</summary>
    internal const string RestartedLogMessage = RestartedLogHead + "。環境は最初の子と同じ";

    /// <summary><see cref="RestartedLogMessage"/> の頭(SleepCheck が探す句)。</summary>
    internal const string RestartedLogHead = "画像の埋め込みの子を起こし直した";

    public async Task RestartAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await StopAsync().ConfigureAwait(false);
        if (_stopFailed)
            throw new NativeRuntimeException("止めた画像の埋め込みの子が、kill のあとも終わらない。新しい子を起こさない(VRAM を握ったままの子の横に、立てない)", NativeFailureKind.Other);

        EmbedChildProcess next = await EmbedChildProcess.StartAsync(_launch, _log, ct).ConfigureAwait(false);
        string identity = next.Hello.Identity();
        if (!string.Equals(identity, _baselineIdentity, StringComparison.Ordinal))
        {
            _log.Warning($"起こし直した子の環境が、最初の子と違う。最初: {_baselineIdentity}");
            _log.Warning($"起こし直した子の環境が、最初の子と違う。今回: {identity}");
            await next.StopAsync().ConfigureAwait(false);
            throw new NativeRuntimeException("起こし直した画像の埋め込みの子が、最初の子と違う GPU・ORT・DirectML.dll で動いている。ドライバや DLL が途中で替わったので、続けない(ログに、両方の環境を残した)", NativeFailureKind.Other);
        }
        if (ct.IsCancellationRequested)
        {
            await next.StopAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        _child = next;
        _log.Info(RestartedLogMessage);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        EmbedChildProcess? child = _child;
        _child = null;
        // 呼び出し側は、先に StopAsync を待つ(ここで止まるのは、待たずに捨てられたときの保険)。同期コンテキストに戻らないよう、別のスレッドで待つ
        if (child is not null) Task.Run(child.StopAsync).GetAwaiter().GetResult();
    }
}

/// <summary>
/// 実物の工場: 画像側のモデルのハッシュ検証(起動時から裏で走っているタスク)の完了を待ち、<see cref="ChildEmbedder.CreateAsync"/> で最初の子を起こす。
/// 子の実行ファイルは、ネイティブのディレクトリ(アプリのフォルダ)にある <see cref="EmbedChildLaunch.ExeName"/>。
/// </summary>
internal sealed class ChildEmbedderFactory : IImageEmbedderFactory
{
    private readonly EmbedChildLaunch _launch;
    private readonly Task _imageSideVerified;
    private readonly ICoreLog _log;

    /// <param name="imageSideVerified">画像側のハッシュ検証のタスク(失敗なら <see cref="ModelMismatchException"/> で完了している)。</param>
    public ChildEmbedderFactory(EmbeddingModelSpec model, string modelName, EmbedChildLaunch launch, Task imageSideVerified, ICoreLog log)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(imageSideVerified);
        ArgumentNullException.ThrowIfNull(log);
        Model = model;
        ModelName = modelName;
        _launch = launch;
        _imageSideVerified = imageSideVerified;
        _log = log;
    }

    /// <summary>実物の起動の指定を組む(実行ファイルはネイティブのディレクトリ、モデルは <c>visual.onnx</c>)。</summary>
    public static EmbedChildLaunch LaunchFor(string modelDirectory, EmbeddingModelSpec model, string nativeDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelDirectory);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(nativeDirectory);
        ModelFile visual = model.File(ModelRole.VisualOnnx);
        return new EmbedChildLaunch(
            Path.Combine(nativeDirectory, EmbedChildLaunch.ExeName), ModelVerifier.PathOf(modelDirectory, visual),
            EmbedChildLaunch.DefaultHelloTimeout, EmbedChildLaunch.DefaultRequestTimeout);
    }

    public EmbeddingModelSpec Model { get; }

    public string ModelName { get; }

    public async Task<IImageEmbedder> CreateAsync(CancellationToken ct)
    {
        await _imageSideVerified.WaitAsync(ct).ConfigureAwait(false);
        return await ChildEmbedder.CreateAsync(_launch, _log, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// <c>Ohanami.Embedder.exe --list-gpu &lt;最小 MiB&gt;</c> を起動して、GPU の一覧と選択(<see cref="GpuInspection"/>)を受け取る。
/// DirectML の DLL を親に読み込ませずに、GPU を見るため(親は VLM の準備でこれを使う)。起動できない・終了コードが 0 でない・時間内に答えない・出力が読めない → <see cref="EmbedAnomalyException"/>。
/// </summary>
internal static class GpuListClient
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    public static async Task<GpuInspection> InspectAsync(string exePath, ulong minimumDedicatedMiB, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exePath);
        string exe = Path.GetFullPath(exePath);
        if (!File.Exists(exe)) throw new NativeRuntimeException($"画像の埋め込みの実行ファイルが無い: {exe}。zip を展開し直す", NativeFailureKind.FilesMissing);

        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        psi.ArgumentList.Add("--list-gpu");
        psi.ArgumentList.Add(minimumDedicatedMiB.ToString(CultureInfo.InvariantCulture));

        System.Diagnostics.Process process;
        try
        {
            process = System.Diagnostics.Process.Start(psi) ?? throw new EmbedAnomalyException("GPU の一覧の子を起動できなかった(Process.Start が null)");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new EmbedAnomalyException($"GPU の一覧の子を起動できなかった: {exe}: {e.Message}", e);
        }
        using (process)
        {
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            Task<string> stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { /* もう終わっている */ }
                ct.ThrowIfCancellationRequested();
                throw new EmbedAnomalyException($"GPU の一覧が {timeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} 秒以内に返らなかった。子を止めた");
            }
            string output = await stdout.ConfigureAwait(false);
            string errors = await stderr.ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new EmbedAnomalyException($"GPU の一覧の子が異常に終わった(終了コード {NativeFailure.ExitCodeText(process.ExitCode)})。標準エラー: {errors.Trim()}");
            try
            {
                return GpuListJson.Read(output.Trim());
            }
            catch (EmbedProtocolException e)
            {
                throw new EmbedAnomalyException("GPU の一覧の出力を読めなかった: " + e.Message, e);
            }
        }
    }
}
