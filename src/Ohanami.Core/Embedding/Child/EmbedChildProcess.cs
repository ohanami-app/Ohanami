using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ohanami.Core.Indexing;
using Ohanami.Core.Native;
using Ohanami.Core.Vlm;

namespace Ohanami.Core.Embedding.Child;

/// <summary>
/// 画像の埋め込みの子プロセス(<c>Ohanami.Embedder.exe</c>)の起動の指定。
/// </summary>
/// <param name="ExePath">子の実行ファイル。</param>
/// <param name="ModelPath">画像側の ONNX(<c>visual.onnx</c>)のフルパス。ハッシュの検証は、親が済ませてから渡す(子は、存在とサイズだけ確かめる)。</param>
/// <param name="HelloTimeout">起動してから、子のあいさつ(セッション作成とダミー Run を済ませた知らせ)が届くまでの上限。</param>
/// <param name="RequestTimeout">1 つの要求を送ってから、答えが届くまでの上限。</param>
/// <param name="Environment">子に足す環境変数(テストが偽の子の動きを指定する。製品では null)。</param>
internal sealed record EmbedChildLaunch(
    string ExePath,
    string ModelPath,
    TimeSpan HelloTimeout,
    TimeSpan RequestTimeout,
    IReadOnlyDictionary<string, string>? Environment = null)
{
    /// <summary>あいさつの上限(秒)。セッション作成とダミー Run は、実機で 1.3〜1.6 秒。TDR のあとの再作成にかかる時間は未確認(上限を決める測定は、別の作業)。</summary>
    public static readonly TimeSpan DefaultHelloTimeout = TimeSpan.FromSeconds(60);

    /// <summary>要求の上限(秒)。1 枚の Run は約 66ms。</summary>
    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(60);

    /// <summary>kill のあと、終わるのを待つ上限。これを過ぎても終わらなければ、次の子は起こさない(VRAM を握ったプロセスの横に、新しい子を立てない)。</summary>
    public TimeSpan KillWait { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>終わった子の出力を最後まで読むのを待つ上限。</summary>
    public TimeSpan OutputDrainTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>子の名前(ログ用)。</summary>
    public const string ChildName = "画像の埋め込みの子";

    /// <summary>子の実行ファイルの名前(アプリのフォルダに、アプリの exe と並べて置く)。</summary>
    public const string ExeName = "Ohanami.Embedder.exe";
}

/// <summary>
/// 子プロセス 1 つの寿命(起動 → あいさつ → 要求 → kill)。使い捨て: 落ちた・答えなかった子は、使い続けずに止めて、新しく起こす(<see cref="ChildEmbedder"/> が行う)。
/// <list type="bullet">
/// <item>つなぎ方は、無名パイプ 2 本(親 → 子、子 → 親。<see cref="EmbedProtocol"/> の枠)。子へは、パイプの端のハンドルを、引数で渡す。親は、子を起動した直後に、自分の持つ子の側の端を閉じる(閉じないと、子が死んでも、親の読み取りが終わらない)。</item>
/// <item>無名パイプは、読み書きの待ちを取り消せない。時間切れ・取り消しのときは、子を kill して、待ちを終わらせる。</item>
/// <item>子は、ジョブオブジェクト(<see cref="JobObject"/>)に入れる。親が強制終了されたら、OS が子を終わらせる。</item>
/// <item>標準エラーは、アプリのログに流す(子はファイルを書かない)。末尾 <see cref="ChildExitReport.TailLines"/> 行は、異常に終わったとき 1 件にまとめて記録する(<see cref="ChildExitReport"/>)。</item>
/// <item>止める: <c>Kill(entireProcessTree: true)</c> → <see cref="EmbedChildLaunch.KillWait"/> まで終了を待つ。終わらなければ警告して <see cref="StopFailed"/> を立てる。</item>
/// </list>
/// 呼び出しは 1 本のワーカーから。<see cref="StopAsync"/> は何度呼んでもよい。
/// </summary>
internal sealed class EmbedChildProcess
{
    private const int KilledExitCode = -1;
    private const int ToChildBufferSize = 1 << 20;
    private const int FromChildBufferSize = 1 << 16;
    private const long NoExitCodeKept = long.MinValue;

    private readonly Process _process;
    private readonly JobObject? _job;
    private readonly AnonymousPipeServerStream _toChild;
    private readonly AnonymousPipeServerStream _fromChild;
    private readonly EmbedChildLaunch _launch;
    private readonly ICoreLog _log;
    private readonly int _pid;

    private readonly object _gate = new();
    private readonly Queue<string> _errTail = new();
    private readonly TaskCompletionSource _exitReported = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _stopTask;
    private volatile bool _stopRequested;
    /// <summary>時間切れ・取り消しで、こちらから kill した(<see cref="IsAlive"/> には掛けない旗。kill した子の終わり(終了コード -1)を、異常として記録しないためだけに使う)。</summary>
    private volatile bool _killedByDeadline;
    private volatile bool _broken;
    private volatile bool _ready;
    private volatile bool _nonOkHelloReceived;   // 使えない(または作れなかった)というあいさつを受け取った(そのあと子が ExitNotUsable で終わるのは、決めた終わり方)
    private readonly TaskCompletionSource _helloSettled = new(TaskCreationOptions.RunContinuationsAsynchronously);   // あいさつの受け取りが終わった(受け取れても、受け取れなくても)
    private int _exitHandled;
    private long _exitCodeKept = NoExitCodeKept;
    private int _requestCount;
    private string? _activeImageHash;
    private uint _seq;
    private byte[]? _readScratch;
    private bool _noMoreStop;

    private EmbedChildProcess(Process process, JobObject? job, AnonymousPipeServerStream toChild, AnonymousPipeServerStream fromChild, EmbedChildLaunch launch, ICoreLog log)
    {
        _process = process;
        _job = job;
        _toChild = toChild;
        _fromChild = fromChild;
        _launch = launch;
        _log = log;
        _pid = process.Id;
    }

    public int ProcessId => _pid;

    /// <summary>子のあいさつ(<see cref="StartAsync"/> が返したとき、結果は Ok)。</summary>
    public EmbedHello Hello { get; private set; } = null!;

    /// <summary>止めようとして、終わりを確かめられなかった(kill のあと <see cref="EmbedChildLaunch.KillWait"/> 待っても、子が終わらない)。</summary>
    public bool StopFailed { get; private set; }

    public bool HasExited
    {
        get
        {
            try { return _process.HasExited; }
            catch (InvalidOperationException) { return true; }
        }
    }

    /// <summary>要求を送れる状態か(あいさつが済み、止めておらず、取り決めに外れたことが無く、プロセスが生きている)。</summary>
    public bool IsAlive => _ready && !_broken && !_stopRequested && !HasExited;

    /// <summary>異常な終わりの記録が、書き終わった(または、記録しない終わりだと決まった)ときに完了する。テストが待つ。</summary>
    internal Task ExitReported => _exitReported.Task;

    // ------------------------------------------------------------------ 起動

    /// <summary>
    /// 子を起動して、あいさつが Ok で届くまで待つ。失敗したら、子を止めてから例外:
    /// <list type="bullet">
    /// <item><see cref="EmbedAnomalyException"/>: 起動できない(実行ファイルはある)・あいさつの前に終わった・時間内に来ない・取り決めに外れたあいさつ・あいさつの結果が「セッションを作れなかった」。</item>
    /// <item><see cref="NativeRuntimeException"/>: 子が「待っても直らない」と知らせた(ファイルが無い・GPU を選べない・自己検査の失敗・モデルが使えない)、取り決めの版が違う、実行ファイルが無い。</item>
    /// <item><see cref="OperationCanceledException"/>: <paramref name="ct"/> が切れた。</item>
    /// </list>
    /// </summary>
    public static async Task<EmbedChildProcess> StartAsync(EmbedChildLaunch launch, ICoreLog log, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(log);
        ct.ThrowIfCancellationRequested();
        string exe = Path.GetFullPath(launch.ExePath);
        if (!File.Exists(exe))
            throw new NativeRuntimeException($"画像の埋め込みの実行ファイルが無い: {exe}。zip を展開し直す", NativeFailureKind.FilesMissing);

        var toChild = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable, ToChildBufferSize);
        var fromChild = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable, FromChildBufferSize);
        Process? process = null;
        JobObject? job = null;
        EmbedChildProcess? child = null;
        try
        {
            string[] arguments = ["--model", launch.ModelPath, "--pipe-in", toChild.GetClientHandleAsString(), "--pipe-out", fromChild.GetClientHandleAsString()];

            try
            {
                process = ChildProcessLauncher.Start(exe, arguments, launch.Environment, log);
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException)
            {
                throw new EmbedAnomalyException($"子を起動できなかった: {exe}: {e.Message}", e);
            }
            // 親が持つ、子の側の端を閉じる(子が死んだら、親の読み書きが終わるように)。起動は 1 度に 1 つずつ(別の子に、この端を引き継がせない)
            toChild.DisposeLocalCopyOfClientHandle();
            fromChild.DisposeLocalCopyOfClientHandle();

            try
            {
                job = JobObject.CreateKillOnClose();
                job.Assign(process);
            }
            catch (Win32Exception e)
            {
                // 親が落ちたときに子を道連れにできない。VRAM を握った孤児を残しうるので、使わない
                throw new EmbedAnomalyException($"子をジョブオブジェクトに入れられなかった(pid {process.Id.ToString(CultureInfo.InvariantCulture)}): {e.Message}", e);
            }

            child = new EmbedChildProcess(process, job, toChild, fromChild, launch, log);
            process.OutputDataReceived += static (_, _) => { /* 読み捨てる(出力のパイプを詰まらせない)。子の標準出力は、--list-gpu のときだけ使う */ };
            process.ErrorDataReceived += (_, e) => child.AppendErr(e.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            process.Exited += (_, _) => child.OnProcessExited();
            process.EnableRaisingEvents = true;   // すでに終わっていれば、すぐに Exited が来る
            log.Info($"{EmbedChildLaunch.ChildName}を起動した(pid {child.ProcessId.ToString(CultureInfo.InvariantCulture)})");

            await child.ReceiveHelloAsync(ct).ConfigureAwait(false);
            return child;
        }
        catch
        {
            if (child is not null) await child.StopAsync().ConfigureAwait(false);
            else
            {
                // 子のオブジェクトを作る前に失敗した: 起動していれば、止める
                KillQuietly(process);
                job?.Dispose();
                toChild.Dispose();
                fromChild.Dispose();
                process?.Dispose();
            }
            throw;
        }
    }

    private async Task ReceiveHelloAsync(CancellationToken ct)
    {
        try { await ReceiveHelloCoreAsync(ct).ConfigureAwait(false); }
        finally { _helloSettled.TrySetResult(); }
    }

    private async Task ReceiveHelloCoreAsync(CancellationToken ct)
    {
        EmbedMessage? message;
        try
        {
            message = await WithDeadlineAsync(EmbedProtocol.ReadMessageAsync(_fromChild, null, CancellationToken.None).AsTask(), _launch.HelloTimeout, ct, "あいさつ").ConfigureAwait(false);
        }
        catch (IOException e)
        {
            throw new EmbedAnomalyException("子のあいさつを読めなかった: " + await DescribeDeathAsync(e.Message).ConfigureAwait(false), e);
        }
        catch (EmbedProtocolException e)
        {
            _broken = true;
            throw new EmbedAnomalyException("子のあいさつが取り決めに外れていた: " + e.Message, e);
        }
        if (message is not { } m)
            throw new EmbedAnomalyException("子があいさつの前に終わった: " + await DescribeDeathAsync(null).ConfigureAwait(false));
        if (m.Kind != EmbedMessageKind.Hello)
        {
            _broken = true;
            throw new EmbedAnomalyException($"子の最初のメッセージがあいさつでない(種類 {m.Kind})");
        }

        EmbedHello hello;
        try
        {
            hello = EmbedHello.Parse(m.Body);
        }
        catch (EmbedProtocolException e)
        {
            _broken = true;
            throw new EmbedAnomalyException("子のあいさつを読めなかった: " + e.Message, e);
        }
        if (hello.Protocol != EmbedProtocol.Version)
        {
            _broken = true;
            throw new NativeRuntimeException(
                $"画像の埋め込みの子と、やりとりの取り決めの版が違う(子 {hello.Protocol.ToString(CultureInfo.InvariantCulture)}、親 {EmbedProtocol.Version.ToString(CultureInfo.InvariantCulture)})。アプリのフォルダの一部だけが古い。zip を展開し直す",
                NativeFailureKind.FilesMissing);
        }
        switch (hello.Result)
        {
            case EmbedHelloResult.Ok:
                Hello = hello;
                _ready = true;
                return;
            case EmbedHelloResult.Unusable:
                _broken = true;
                _nonOkHelloReceived = true;
                throw new NativeRuntimeException(hello.Message!, hello.FailureKind switch
                {
                    EmbedFailureKinds.FilesMissing => NativeFailureKind.FilesMissing,
                    EmbedFailureKinds.GpuUnavailable => NativeFailureKind.GpuUnavailable,
                    EmbedFailureKinds.SelfCheckFailed => NativeFailureKind.SelfCheckFailed,
                    _ => NativeFailureKind.Other,
                });
            default:
                _broken = true;
                _nonOkHelloReceived = true;
                throw new EmbedAnomalyException("子がセッションを作れなかった: " + hello.Message);
        }
    }

    // ------------------------------------------------------------------ 要求

    /// <summary>
    /// 1 つの要求を送って、答え(正規化する前のベクトル)を受け取る。異常(子が落ちた・時間内に答えない・取り決めに外れた答え・Run の失敗の知らせ)は <see cref="EmbedAnomalyException"/>。
    /// 異常のあとは、この子を使わない(<see cref="IsAlive"/> が false。止めるのは呼び出し側)。<paramref name="ct"/> が切れたら子を kill して <see cref="OperationCanceledException"/>。
    /// </summary>
    public async Task<float[]> RunAsync(float[] tensor, string imageHash, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tensor);
        ArgumentException.ThrowIfNullOrEmpty(imageHash);
        if (!IsAlive) throw new EmbedAnomalyException("子が動いていない(止めた・落ちた・取り決めに外れたあと)");
        ct.ThrowIfCancellationRequested();

        uint seq = ++_seq;
        lock (_gate)
        {
            _requestCount++;
            _activeImageHash = imageHash;
        }
        try
        {
            float[] vector = await WithDeadlineAsync(ExchangeAsync(tensor, seq), _launch.RequestTimeout, ct, "要求").ConfigureAwait(false);
            lock (_gate) _activeImageHash = null;   // 答えが来た。異常のときは残す(子の終了は、答えが切れたあとに分かる。記録に「どの画像の途中か」を入れるため)
            return vector;
        }
        catch (EmbedAnomalyException)
        {
            _broken = true;
            throw;
        }
        catch (OperationCanceledException)
        {
            _broken = true;
            lock (_gate) _activeImageHash = null;
            throw;
        }
    }

    private async Task<float[]> ExchangeAsync(float[] tensor, uint seq)
    {
        try
        {
            await EmbedProtocol.WriteRequestAsync(_toChild, seq, tensor, CancellationToken.None).ConfigureAwait(false);
            EmbedMessage? message = await EmbedProtocol.ReadMessageAsync(_fromChild, _readScratch, CancellationToken.None).ConfigureAwait(false);
            if (message is not { } m)
                throw new EmbedAnomalyException("子が答えずに終わった: " + await DescribeDeathAsync(null).ConfigureAwait(false));
            _readScratch = m.Buffer;   // 次の読み取りで使い回す(Response / Failure は、どちらも小さい)
            switch (m.Kind)
            {
                case EmbedMessageKind.Response:
                {
                    (uint answered, float[] vector) = EmbedProtocol.DecodeResponse(m);
                    if (answered != seq) throw new EmbedAnomalyException($"子の答えの番号が違う(要求 {seq.ToString(CultureInfo.InvariantCulture)}、答え {answered.ToString(CultureInfo.InvariantCulture)})");
                    return vector;
                }
                case EmbedMessageKind.Failure:
                {
                    (uint answered, EmbedFailureKind kind, string text) = EmbedProtocol.DecodeFailure(m);
                    if (answered != seq) throw new EmbedAnomalyException($"子の失敗の知らせの番号が違う(要求 {seq.ToString(CultureInfo.InvariantCulture)}、知らせ {answered.ToString(CultureInfo.InvariantCulture)})");
                    throw kind switch
                    {
                        EmbedFailureKind.RunFailed => new EmbedAnomalyException("子の Run が失敗した: " + text),
                        EmbedFailureKind.Internal => new EmbedAnomalyException("子の中で想定外のエラーが起きた: " + text),
                        // 要求の形が、取り決めと違うと子が言っている(親か子のバグ)。待っても直らない。数えずに止める
                        _ => new InvalidOperationException("子が要求を受け付けなかった(" + kind + "): " + text),
                    };
                }
                default:
                    throw new EmbedAnomalyException($"子から想定外のメッセージが来た(種類 {m.Kind})");
            }
        }
        catch (IOException e)
        {
            throw new EmbedAnomalyException("子とのやりとりが切れた: " + await DescribeDeathAsync(e.Message).ConfigureAwait(false), e);
        }
        catch (EmbedProtocolException e)
        {
            throw new EmbedAnomalyException("子の答えが取り決めに外れていた: " + e.Message, e);
        }
        catch (ObjectDisposedException e)
        {
            throw new EmbedAnomalyException("子とのやりとりが閉じられた(止められた)", e);
        }
    }

    /// <summary>
    /// 読み書きの待ちに、上限と取り消しを付ける(無名パイプの待ちは取り消せないので、上限に来たら子を kill して、待ちを終わらせる)。
    /// 上限 → <see cref="EmbedAnomalyException"/>、<paramref name="ct"/> → <see cref="OperationCanceledException"/>。どちらも、待ちの仕事が終わるのを確かめてから返す。
    /// </summary>
    private async Task<T> WithDeadlineAsync<T>(Task<T> work, TimeSpan timeout, CancellationToken ct, string what)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task delay = Task.Delay(timeout, timer.Token);
        Task done = await Task.WhenAny(work, delay).ConfigureAwait(false);
        if (done == work)
        {
            timer.Cancel();   // 待ち時計を止める
            return await work.ConfigureAwait(false);
        }

        _killedByDeadline = true;   // kill の前に立てる(kill した子の終了コード -1 の終わりを、異常として記録しない)
        KillQuietly(_process);
        // kill でパイプが閉じ、待ちは EOF・切断で終わるはず。終わらなくても、上限(KillWait)で諦めて、上限か取り消しのほうを返す
        try { await work.WaitAsync(_launch.KillWait).ConfigureAwait(false); }
        catch (Exception) { /* kill で待ちが終わるときの例外(EOF・切断)か、待ちの上限(TimeoutException) */ }
        ct.ThrowIfCancellationRequested();
        throw new EmbedAnomalyException($"子の{what}が {timeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} 秒以内に返らなかった。子を止めた");
    }

    // ------------------------------------------------------------------ 終わり方の説明

    /// <summary>
    /// 子が終わっていた(読み書きが切れた)ときの、原因の文。プロセスの終了を、少し待ってから、終了コードと標準エラーの末尾を入れる。
    /// 終わっていなければ(取り決めの外のパイプの異常)<paramref name="fallback"/>。
    /// </summary>
    private async Task<string> DescribeDeathAsync(string? fallback)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { /* まだ終わっていない */ }
        catch (InvalidOperationException) { /* 破棄済み */ }
        string tail;
        lock (_gate) tail = string.Join(" / ", ChildExitReport.Tail(_errTail));
        if (HasExited)
        {
            string code = TryExitCode() is { } c ? NativeFailure.ExitCodeText(c) : "不明";
            return $"子が終わっていた(終了コード {code})" + (tail.Length > 0 ? "。標準エラー: " + tail : "");
        }
        return fallback ?? "子は動いているが、パイプが閉じていた";
    }

    private int? TryExitCode()
    {
        try { return _process.HasExited ? _process.ExitCode : null; }
        catch (InvalidOperationException)
        {
            long kept = Volatile.Read(ref _exitCodeKept);
            return kept == NoExitCodeKept ? null : (int)kept;
        }
    }

    // ------------------------------------------------------------------ 標準エラー・終了の記録

    private void AppendErr(string? line)
    {
        if (line is null) return;
        lock (_gate)
        {
            _errTail.Enqueue(line);
            while (_errTail.Count > ChildExitReport.TailLines) _errTail.Dequeue();
        }
        try { _log.Info($"[{EmbedChildLaunch.ChildName} pid {_pid.ToString(CultureInfo.InvariantCulture)}] {line}"); }
        catch (Exception) { /* ログに書けなくても、末尾は持つ */ }
    }

    /// <summary>
    /// プロセスが終わった。こちらから止めた(kill した)のでなく、終了コードが 0 でなければ、異常な終わりとして、アプリのログに 1 件残す。
    /// ただし、使えない(または作れなかった)というあいさつを受け取ったあとの <see cref="EmbedChildHost.ExitNotUsable"/> は、子の決めた終わり方なので残さない
    /// (終了コード・段・処理中の画像のハッシュ・標準エラーの末尾。<see cref="ChildExitReport"/>)。記録は 1 回だけ。
    /// </summary>
    private void OnProcessExited()
    {
        if (Interlocked.Exchange(ref _exitHandled, 1) == 1) return;
        if (TryExitCode() is not { } code)
        {
            try { _log.Warning($"{EmbedChildLaunch.ChildName}(pid {_pid.ToString(CultureInfo.InvariantCulture)})の終了コードを読めず、終わり方を記録できなかった"); }
            catch (Exception) { /* ログ自体が書けない */ }
            _exitReported.TrySetResult();
            return;
        }
        // こちらから止めた(kill した)終わりは、記録しない(kill した子の終了コードは -1)。
        // 止める直前に、子が自分で落ちていた場合(別のコードで終わる)は、取り違えずに記録する
        if (((_stopRequested || _killedByDeadline) && code == KilledExitCode) || !ChildExitReport.IsAbnormal(code))
        {
            _exitReported.TrySetResult();
            return;
        }

        string stage;
        string? hash;
        lock (_gate)
        {
            hash = _activeImageHash;
            stage = !_ready ? ChildStages.BeforeHello : hash is not null ? ChildStages.InRequest(_requestCount) : ChildStages.Idle;
        }
        // 使えない・作れないというあいさつを送って ExitNotUsable で終わるのは、子の決めた終わり方(理由は、あいさつの内容として親が記録する)。
        // 終わりの知らせが、あいさつを読み終える前に来ることがあるので、あいさつの受け取りが終わるのを待ってから決める
        if (code == EmbedChildHost.ExitNotUsable && !_ready)
        {
            _ = ReportUnlessNotUsableAsync(code, stage, hash);
            return;
        }
        _ = ReportAbnormalExitAsync(code, stage, hash);
    }

    private async Task ReportUnlessNotUsableAsync(int code, string stage, string? hash)
    {
        // あいさつの待ちは HelloTimeout までで終わる。それを過ぎても受け取りが終わらなければ、あいさつは来なかったとして記録する
        await Task.WhenAny(_helloSettled.Task, Task.Delay(_launch.HelloTimeout + TimeSpan.FromSeconds(1))).ConfigureAwait(false);
        if (_nonOkHelloReceived)
        {
            _exitReported.TrySetResult();
            return;
        }
        await ReportAbnormalExitAsync(code, stage, hash).ConfigureAwait(false);
    }

    private async Task ReportAbnormalExitAsync(int code, string stage, string? hash)
    {
        try
        {
            bool drained = await DrainOutputAsync().ConfigureAwait(false);
            List<string> stderr;
            lock (_gate) stderr = [.. ChildExitReport.Tail(_errTail)];
            if (!drained) stderr.Add(OutputIncompleteNote);
            _log.Warning(ChildExitReport.Format(new ChildExit(EmbedChildLaunch.ChildName, _pid, code, stage, hash, stderr)));
        }
        catch (Exception e)
        {
            try { _log.Warning($"{EmbedChildLaunch.ChildName}の異常終了(終了コード {NativeFailure.ExitCodeText(code)})を記録できなかった: {e.Message}"); }
            catch (Exception) { /* ログ自体が書けない */ }
        }
        finally
        {
            _exitReported.TrySetResult();
        }
    }

    internal const string OutputIncompleteNote = "(注意: 子の出力を最後まで読めなかった。終了の直前の行が、この末尾に入っていないかもしれない)";

    private async Task<bool> DrainOutputAsync()
    {
        using var cts = new CancellationTokenSource(_launch.OutputDrainTimeout);
        try { await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) { return false; }
        catch (InvalidOperationException) { return true; }
    }

    // ------------------------------------------------------------------ 停止

    /// <summary>
    /// kill(子孫ごと)→ <see cref="EmbedChildLaunch.KillWait"/> まで終了を待つ → パイプとジョブを閉じる。2 回呼んでもよい(2 回目は 1 回目の終わりを待つ)。
    /// 終わりを確かめられなければ <see cref="StopFailed"/>(パイプとジョブは閉じる。ジョブを閉じると OS が子を終わらせる)。
    /// </summary>
    public Task StopAsync()
    {
        lock (_gate)
        {
            if (_noMoreStop) return _stopTask!;
            _noMoreStop = true;
            return _stopTask = StopCoreAsync();
        }
    }

    private async Task StopCoreAsync()
    {
        bool exited = false;
        try
        {
            if (!HasExited)
            {
                _stopRequested = true;   // これから kill する(終了コード -1 の終わりは、異常として記録しない)
                KillQuietly(_process);
            }
            _stopRequested = true;
            using var cts = new CancellationTokenSource(_launch.KillWait);
            try
            {
                await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                exited = true;
                // 異常な終わりの記録を書いている途中なら、書き終わるのを待つ(破棄の前に記録を落とさない)
                await Task.WhenAny(_exitReported.Task, Task.Delay(_launch.OutputDrainTimeout + TimeSpan.FromSeconds(1))).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                exited = HasExited;
                if (!exited) _log.Warning($"{EmbedChildLaunch.ChildName}(pid {_pid.ToString(CultureInfo.InvariantCulture)})が kill のあと {_launch.KillWait.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} 秒たっても終わらない");
            }
        }
        finally
        {
            StopFailed = !exited;
            try { if (_process.HasExited) Volatile.Write(ref _exitCodeKept, _process.ExitCode); }
            catch (InvalidOperationException) { /* 読めなければ、読めないまま */ }
            // 順序: 子を止める → パイプを閉じる → ジョブを閉じる(ジョブを閉じると、残っている子を OS が終わらせる)
            try { _toChild.Dispose(); } catch (IOException) { /* 切れていても閉じる */ }
            try { _fromChild.Dispose(); } catch (IOException) { /* 同上 */ }
            _job?.Dispose();
            if (exited) _log.Info($"{EmbedChildLaunch.ChildName}を止めた(pid {_pid.ToString(CultureInfo.InvariantCulture)})");
            _process.Dispose();
        }
    }

    private static void KillQuietly(Process? process)
    {
        if (process is null) return;
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { /* もう終わっている(または、まだ始まっていない) */ }
        catch (Win32Exception) { /* kill できない(権限・すでに終了中)。待ちの上限が、確かめる */ }
    }
}
