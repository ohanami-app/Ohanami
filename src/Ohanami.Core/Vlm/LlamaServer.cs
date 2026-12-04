using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ohanami.Core.Native;

namespace Ohanami.Core.Vlm;

/// <summary>
/// llama-server の起動・待ち・停止の失敗の種類。VLM の実行(<see cref="VlmRunner"/>)が、異常のあとの待ちとやり直しの対象にするかを決めるのに使う(ADR 0026)。
/// 待てば直りうる種類(<see cref="LlamaServerFailureKinds.IsCounted"/>)だけを「異常」に数える。それ以外(<see cref="Other"/> を含む)は、数えずに実行を止める。
/// </summary>
internal enum LlamaServerFailureKind
{
    /// <summary>上のどれでもない失敗(既定)。待っても直るとは言えないので、数えずに止める。</summary>
    Other = 0,

    /// <summary>/health の前にプロセスが終わった(ポートを替えたやり直しも尽きた)。数える。</summary>
    ExitedAtStart,

    /// <summary>/health が上限の時間内に 200 にならなかった。数える。</summary>
    HealthTimeout,

    /// <summary>llama-server が、使える GPU を見つけられなかった(出力の <see cref="NativeFailure.LlamaNoUsableGpuMarker"/>、または <c>--list-devices</c> に Vulkan の GPU が無い)。数える(ドライバの立ち上がりを待てば直りうる)。</summary>
    NoUsableGpu,

    /// <summary><c>--list-devices</c> が失敗した(起動しない・時間内に終わらない・終了コードが 0 でない・読めない)。数える。</summary>
    DeviceListFailed,

    /// <summary>実行の頭で一意に決まった GPU の名前が、起こし直しのときの <c>--list-devices</c> に無い(GPU の構成が変わった)。数える。</summary>
    DeviceNameChanged,

    /// <summary>DLL が読めない(終了コード 0xC0000135)。ファイルが足りない。数えない。</summary>
    FilesMissing,

    /// <summary><c>--list-devices</c> に Vulkan 以外の GPU の行がある(古い版のファイルが残っている)。数えない。</summary>
    StaleBackendFiles,

    /// <summary>/health が、200 でも 503 でもない応答を返した。数えない。</summary>
    UnexpectedHealth,
}

internal static class LlamaServerFailureKinds
{
    /// <summary>
    /// 異常に数える種類か。<b>許可の列挙</b>: 列挙に無い種類(これから足す種類を含む)は、数えない(既定は false)。
    /// 数えない失敗は、待ってもやり直しても直らないので、すぐ実行を止める。
    /// </summary>
    public static bool IsCounted(LlamaServerFailureKind kind) => kind switch
    {
        LlamaServerFailureKind.ExitedAtStart => true,
        LlamaServerFailureKind.HealthTimeout => true,
        LlamaServerFailureKind.NoUsableGpu => true,
        LlamaServerFailureKind.DeviceListFailed => true,
        LlamaServerFailureKind.DeviceNameChanged => true,
        _ => false,
    };
}

/// <summary>llama-server の起動・待ち・停止の失敗。メッセージに、直近のログ(標準出力・標準エラーの末尾)を入れる。</summary>
internal sealed class LlamaServerException : Exception
{
    public LlamaServerException(string message, LlamaServerFailureKind kind = LlamaServerFailureKind.Other) : base(message) { Kind = kind; }

    public LlamaServerException(string message, Exception inner, LlamaServerFailureKind kind = LlamaServerFailureKind.Other) : base(message, inner) { Kind = kind; }

    /// <summary>失敗の種類(<see cref="LlamaServerFailureKinds.IsCounted"/> が、数えるかを決める)。</summary>
    public LlamaServerFailureKind Kind { get; }
}

/// <summary>
/// llama-server の起動の指定。引数は <see cref="LlamaServerArguments.Build"/> が明示的に組み立てる(評価で決めた構成。ADR 0019: <c>-ngl 99 -c 8192 -np 1 -cram 0 -lm none --no-mmproj-offload</c>。
/// Vulkan 版では、これに <c>-sm none</c> と、GPU が一意に決まったときの <c>-dev</c> を足す。ADR 0057)。
/// </summary>
/// <param name="ExePath">llama-server.exe(検証は <see cref="VlmVerifier"/> が済ませてから渡す)。</param>
/// <param name="GgufPath">GGUF のフルパス。</param>
/// <param name="MmprojPath">mmproj のフルパス。</param>
/// <param name="ImageMinTokens"><c>--image-min-tokens</c>。null なら付けない(GGUF の既定)。</param>
/// <param name="ImageMaxTokens"><c>--image-max-tokens</c>。null なら付けない。</param>
/// <param name="ChatTemplateKwargs"><c>--chat-template-kwargs</c> の JSON。空・null なら付けない。</param>
/// <param name="LogDirectory"><c>llama-server-*.log</c> を置くディレクトリ(最新 3 回分を残す)。</param>
/// <param name="HealthTimeout">/health が 200 になるまでの上限(既定 300 秒)。</param>
/// <param name="MaxPortAttempts">起動に失敗した(プロセスが早く終わった)ときの、ポートを替えてのやり直しを含む試行の上限(既定 3)。</param>
/// <param name="Environment">子プロセスに足す環境変数(テストで偽サーバの動きを指定する。製品では null)。</param>
/// <param name="OutputDrainTimeout">終わったプロセスの出力を最後まで読むのを待つ上限(既定 2 秒。<see cref="LlamaServer.LogTailAfterExitAsync"/>)。テストが短くするためのもの。製品では null。</param>
/// <param name="DeviceName"><c>-dev</c> に渡す llama-server のデバイス名(<c>Vulkan0</c> など。<see cref="LlamaServerDevices.Choose"/> が決める)。null なら付けない(GPU を一意に決められなかったとき)。</param>
internal sealed record LlamaServerLaunch(
    string ExePath,
    string GgufPath,
    string MmprojPath,
    int? ImageMinTokens,
    int? ImageMaxTokens,
    string? ChatTemplateKwargs,
    string LogDirectory,
    TimeSpan HealthTimeout,
    int MaxPortAttempts = 3,
    IReadOnlyDictionary<string, string>? Environment = null,
    TimeSpan? OutputDrainTimeout = null,
    string? DeviceName = null)
{
    public static readonly TimeSpan DefaultHealthTimeout = TimeSpan.FromSeconds(300);

    public static readonly TimeSpan DefaultOutputDrainTimeout = TimeSpan.FromSeconds(2);
}

/// <summary>llama-server の引数を、明示的に組み立てる(文字列の連結の寄せ集めにしない)。</summary>
internal static class LlamaServerArguments
{
    public const int ContextSize = 8192;
    public const int GpuLayers = 99;

    public static IReadOnlyList<string> Build(LlamaServerLaunch l, int port)
    {
        ArgumentNullException.ThrowIfNull(l);
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port), port, "ポートの範囲外");
        foreach (string path in new[] { l.GgufPath, l.MmprojPath })
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            if (path.Contains('"', StringComparison.Ordinal)) throw new ArgumentException("パスに二重引用符が入っている: " + path, nameof(l));
        }

        var args = new List<string>
        {
            "-m", l.GgufPath,
            "--mmproj", l.MmprojPath,
            "--host", "127.0.0.1",
            "--port", port.ToString(CultureInfo.InvariantCulture),
            "-lm", "none",
            "-ngl", GpuLayers.ToString(CultureInfo.InvariantCulture),
            "-c", ContextSize.ToString(CultureInfo.InvariantCulture),
            "-np", "1",
            "-cram", "0",
            "--no-mmproj-offload",
            // 1 つの GPU だけを使う(複数の GPU があっても、層を分けない)。-dev は、その GPU を名前で指す(一意に決まったときだけ)
            "-sm", "none",
        };
        if (!string.IsNullOrWhiteSpace(l.DeviceName)) { args.Add("-dev"); args.Add(l.DeviceName); }
        if (l.ImageMinTokens is { } min) { args.Add("--image-min-tokens"); args.Add(min.ToString(CultureInfo.InvariantCulture)); }
        if (l.ImageMaxTokens is { } max) { args.Add("--image-max-tokens"); args.Add(max.ToString(CultureInfo.InvariantCulture)); }
        if (!string.IsNullOrEmpty(l.ChatTemplateKwargs)) { args.Add("--chat-template-kwargs"); args.Add(l.ChatTemplateKwargs); }
        args.Add("--no-webui");
        return args;
    }
}

/// <summary>
/// llama-server の子プロセス 1 つの寿命(ADR 0026): 起動 → <c>/health</c> が 200 になるまで待つ(503 = 読み込み中) → 使う → kill。
/// 状態を持たない使い捨て(穏やかな終了は要らない)。
/// <list type="bullet">
/// <item>起動の前に、前回の孤児を掃除する(<see cref="ChildProcessGuard.SweepOrphans"/>)。起動した直後に、ジョブオブジェクトと pid ファイルに登録する(モデルを読み始める前)。</item>
/// <item>ポートは OS に決めさせた空きポート(<c>--host 127.0.0.1</c>)。プロセスが /health の前に終わったら(ポートの競合など)、別のポートで最大 <see cref="LlamaServerLaunch.MaxPortAttempts"/> 回まで。</item>
/// <item>/health: 0.5 秒おき。503 は待つ。200 で完了。それ以外の HTTP の状態、プロセスの終了は即失敗(メッセージにログの末尾 40 行)。タイムアウトも失敗。</item>
/// <item>標準出力・標準エラーは <c>llama-server-*.log</c> に書き(最新 3 回分を残す)、末尾 40 行をメモリに持つ。</item>
/// <item>停止: <c>Kill(entireProcessTree: true)</c> → 10 秒まで終了を待つ。2 回呼んでもよい。<b>終わったと確かめられたときだけ、pid ファイルの記録を消す</b>(10 秒たっても終わらないなら、警告だけで記録を残す。次の起動の掃除がそのプロセスを見つけられる。消すと、VRAM を握ったままのプロセスの横に新しいサーバを立てて失敗する)。</item>
/// </list>
/// 使う側(VlmRunner)は、実行のたびにここから作る。スリープからの復帰などで「疑わしい」と思ったら <see cref="Suspect"/> を立て、次の画像の前に <see cref="CheckHealthAsync"/> する。
/// </summary>
internal sealed class LlamaServer : IAsyncDisposable
{
    private const int TailLines = 40;
    private const int KilledExitCode = -1;
    private const int KeepLogs = 3;
    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HealthPoll = TimeSpan.FromMilliseconds(500);

    private readonly Process _process;
    private readonly TimeSpan _drainTimeout;
    private readonly int _pid;
    private readonly ChildProcessGuard _guard;
    private readonly ICoreLog _log;
    private readonly HttpClient _health = new() { Timeout = TimeSpan.FromSeconds(5) };
    private readonly StreamWriter _logWriter;
    private readonly object _logGate = new();
    private readonly Queue<string> _tail = new();
    private Task? _stopTask;
    private readonly object _stopGate = new();
    private volatile bool _noUsableGpu;

    // 異常な終わりの記録(ADR 0053)。Windows のエラー報告を止めている(WindowsErrorReporting)ので、落ちた子の情報はアプリのログにしか残らない
    private readonly Queue<string> _errTail = new();                       // 標準エラーだけの末尾(_logGate で守る)
    private readonly object _workGate = new();
    private volatile bool _ready;                                         // /health が 200 になったあと
    private volatile bool _stopRequested;                                  // こちらから止める(kill する)。このあとの終わりは、異常として記録しない
    private int _exitHandled;
    private const long NoExitCodeKept = long.MinValue;
    private long _exitCodeBeforeDispose = NoExitCodeKept;                  // 破棄の前に読んだ終了コード(int の範囲。無ければ NoExitCodeKept)
    private int _requestCount;                                             // この子が起動してから受けた要求の数(_workGate)
    private string? _activeImageHash;                                      // 処理中の要求の画像のハッシュ。無ければ null(_workGate)
    private readonly TaskCompletionSource _exitReported = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private LlamaServer(Process process, ChildProcessGuard guard, ICoreLog log, int port, IReadOnlyList<string> arguments, string exePath, string logPath, StreamWriter logWriter, TimeSpan drainTimeout)
    {
        _drainTimeout = drainTimeout;
        _process = process;
        _pid = process.Id;
        _guard = guard;
        _log = log;
        Port = port;
        Arguments = arguments;
        ExePath = exePath;
        LogPath = logPath;
        _logWriter = logWriter;
        BaseUri = new Uri("http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture));
    }

    public int Port { get; }

    public int ProcessId => _pid;

    public Uri BaseUri { get; }

    /// <summary>実際に渡した引数(<c>runs.runtime_json</c> の記録用)。</summary>
    public IReadOnlyList<string> Arguments { get; }

    public string ExePath { get; }

    public string LogPath { get; }

    /// <summary>
    /// 要求を 1 件始める(<paramref name="imageHash"/> は処理する画像のハッシュ)。子が要求の途中で異常に終わったとき、記録に「何件目の要求の途中か」と画像のハッシュを入れるため。
    /// 終えたら <see cref="EndRequest"/>。ただし <b>try / finally では組まない</b>: サーバが壊れた(接続が切れた・タイムアウト)ときは、終えずに残す
    /// (理由は <see cref="EndRequest"/>)。
    /// </summary>
    public void BeginRequest(string imageHash)
    {
        ArgumentException.ThrowIfNullOrEmpty(imageHash);
        lock (_workGate)
        {
            _requestCount++;
            _activeImageHash = imageHash;
        }
    }

    /// <summary>
    /// 要求を終える(<see cref="BeginRequest"/> の対)。サーバが答えたとき(答えが失敗でも)に呼ぶ。接続が切れた・タイムアウトしたときは、呼ばない:
    /// 子の終了は、接続が切れたあとに分かるので、呼ぶと、記録に「どの画像の要求の途中か」が入らない。
    /// </summary>
    public void EndRequest()
    {
        lock (_workGate) _activeImageHash = null;
    }

    /// <summary>
    /// 異常な終わりの記録が、アプリのログに書き終わった(または、記録しない終わりだと決まった)ときに完了する。テストが待つ。
    /// プロセスがまだ終わっていなければ、終わるまで完了しない。
    /// </summary>
    internal Task ExitReported => _exitReported.Task;

    /// <summary>プロセスが終わっているか。</summary>
    public bool HasExited
    {
        get
        {
            try { return _process.HasExited; }
            catch (InvalidOperationException) { return true; }
        }
    }

    /// <summary>
    /// 終了コード。終わっていなければ null。止めたあと(<see cref="Process"/> を破棄したあと)も、止める時点で読んでおいた値を返す
    /// (異常終了の記録が、破棄と競っても、終了コードを失わない)。
    /// </summary>
    public int? ExitCode
    {
        get
        {
            try { return _process.HasExited ? _process.ExitCode : null; }
            catch (InvalidOperationException)
            {
                long kept = Volatile.Read(ref _exitCodeBeforeDispose);
                return kept == NoExitCodeKept ? null : (int)kept;
            }
        }
    }

    /// <summary>「疑わしい」の印(スリープからの復帰など)。次の画像の前に <see cref="CheckHealthAsync"/> で確かめ、失敗なら kill → 起動し直す。使う側が立てて、確かめたら下ろす。</summary>
    public volatile bool Suspect;

    /// <summary>直近の標準出力・標準エラー(末尾 40 行)。</summary>
    /// <remarks>
    /// 出力は非同期のイベントで溜まるので、<see cref="HasExited"/> が true になった直後は、終了の直前の行(失敗の理由)が、まだ入っていないことがある
    /// (<c>Process.HasExited</c> は、出力の読み取りの終わりを待たない)。終わったプロセスの末尾は <see cref="LogTailAfterExitAsync"/> で読む。
    /// </remarks>
    public string LogTail()
    {
        lock (_logGate) return string.Join("\n", _tail);
    }

    /// <summary>
    /// 終わったプロセスの直近のログ(末尾 40 行)。プロセスの出力が最後まで読まれるのを、上限(<see cref="LlamaServerLaunch.OutputDrainTimeout"/>、既定 2 秒)まで待ってから返す。
    /// 上限までに読み切れなかったら(子孫のプロセスが出力のパイプを握り続けていると、終了のあとも読み終わらない)、末尾に、欠けているかもしれないという一行を足す。
    /// 異常終了の最後の行(CUDA のメモリ不足など)は、まさに見たい行なので、ログの欠けを黙って返さない。
    /// </summary>
    public async Task<string> LogTailAfterExitAsync()
    {
        bool drained = await DrainOutputAsync().ConfigureAwait(false);
        string tail = LogTail();
        return drained ? tail : tail + "\n" + OutputIncompleteNote;
    }

    internal const string OutputIncompleteNote = "(注意: プロセスの出力を最後まで読めなかった。終了の直前の行が、この末尾に入っていないかもしれない。完全なログはログファイルにある)";

    // ------------------------------------------------------------------ 起動

    /// <summary>
    /// 起動して、/health が 200 になるまで待って返す。失敗したら(起動できない・早く終わった・タイムアウト・200 以外の応答)、プロセスを残さず <see cref="LlamaServerException"/>。
    /// <paramref name="ct"/> が切れたら、プロセスを kill して <see cref="OperationCanceledException"/>。
    /// </summary>
    public static async Task<LlamaServer> StartAsync(LlamaServerLaunch launch, ChildProcessGuard guard, ICoreLog log, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentException.ThrowIfNullOrWhiteSpace(launch.ExePath);
        ArgumentOutOfRangeException.ThrowIfLessThan(launch.MaxPortAttempts, 1);

        guard.SweepOrphans();   // 前回の孤児(ジョブオブジェクトが効かなかった場合の保険)

        string exe = Path.GetFullPath(launch.ExePath);
        LlamaServerException? last = null;
        for (int attempt = 1; attempt <= launch.MaxPortAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            int port = FindFreePort();
            LlamaServer server = Launch(launch, exe, port, guard, log);
            try
            {
                await server.WaitHealthyAsync(launch.HealthTimeout, ct).ConfigureAwait(false);
                server._ready = true;
                log.Info($"llama-server を起動した(pid {server.ProcessId}、ポート {port.ToString(CultureInfo.InvariantCulture)}、ログ {server.LogPath})");
                return server;
            }
            catch (EarlyExitException e)
            {
                // /health の前にプロセスが終わった: ポートの競合の可能性があるので、別のポートでやり直す
                await server.StopAsync().ConfigureAwait(false);
                last = new LlamaServerException(e.Message, LlamaServerFailureKind.ExitedAtStart);
                log.Warning($"llama-server が起動中に終わった(試行 {attempt.ToString(CultureInfo.InvariantCulture)} / {launch.MaxPortAttempts.ToString(CultureInfo.InvariantCulture)}、ポート {port.ToString(CultureInfo.InvariantCulture)}): {e.Message}");
            }
            catch (Exception)
            {
                await server.StopAsync().ConfigureAwait(false);   // 待ちの失敗・キャンセル: プロセスを残さない
                throw;
            }
        }
        throw last ?? new LlamaServerException("llama-server を起動できなかった");
    }

    private static LlamaServer Launch(LlamaServerLaunch launch, string exe, int port, ChildProcessGuard guard, ICoreLog log)
    {
        IReadOnlyList<string> args = LlamaServerArguments.Build(launch, port);
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string a in args) psi.ArgumentList.Add(a);
        if (launch.Environment is not null)
        {
            foreach (KeyValuePair<string, string> kv in launch.Environment) psi.Environment[kv.Key] = kv.Value;
        }

        Directory.CreateDirectory(launch.LogDirectory);
        string logPath = Path.Combine(launch.LogDirectory, "llama-server-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + ".log");
        var writer = new StreamWriter(new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true };
        PruneLogs(launch.LogDirectory, logPath, log);

        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new LlamaServerException("llama-server を起動できなかった(Process.Start が null)");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            writer.Dispose();
            throw new LlamaServerException($"llama-server を起動できなかった: {exe}: {e.Message}", e);
        }

        var server = new LlamaServer(process, guard, log, port, args, exe, logPath, writer, launch.OutputDrainTimeout ?? LlamaServerLaunch.DefaultOutputDrainTimeout);
        process.OutputDataReceived += (_, e) => server.AppendLog("out", e.Data);
        process.ErrorDataReceived += (_, e) => server.AppendLog("err", e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.Exited += (_, _) => server.OnProcessExited();
        process.EnableRaisingEvents = true;   // すでに終わっていれば、すぐに Exited が来る
        guard.Register(process, exe, port);   // 起動の直後(モデルを読み始める前)に、ジョブオブジェクトと pid ファイルへ
        return server;
    }

    private static void PruneLogs(string directory, string current, ICoreLog log)
    {
        try
        {
            FileInfo[] old = new DirectoryInfo(directory).GetFiles("llama-server-*.log")
                .Where(f => !string.Equals(f.FullName, current, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.Name, StringComparer.Ordinal)   // 名前が日時の順(新しい順)
                .Skip(KeepLogs - 1)                                       // 今回のぶんを入れて KeepLogs 個
                .ToArray();
            foreach (FileInfo f in old) f.Delete();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Warning("古い llama-server のログを消せない: " + e.Message);
        }
    }

    private void AppendLog(string stream, string? line)
    {
        if (line is null) return;
        lock (_logGate)
        {
            try { _logWriter.WriteLine($"[{stream}] {line}"); }
            catch (ObjectDisposedException) { return; }
            catch (IOException) { /* ログに書けなくても、末尾は持つ */ }
            _tail.Enqueue(line);
            while (_tail.Count > TailLines) _tail.Dequeue();
            if (stream == "err")
            {
                _errTail.Enqueue(line);
                while (_errTail.Count > ChildExitReport.TailLines) _errTail.Dequeue();
            }
        }
        // 使える GPU が無いと、llama-server は CPU に落ちて動き続ける(8B のモデルを CPU で回すと、実用にならない遅さ)。気づけるよう、出力の行を見張る
        if (line.Contains(NativeFailure.LlamaNoUsableGpuMarker, StringComparison.Ordinal)) _noUsableGpu = true;
    }

    /// <summary>
    /// プロセスが終わった。こちらから止めた(kill した)のでなく、終了コードが 0 でなければ、異常な終わりとして、アプリのログに 1 件残す
    /// (終了コード・段・処理中の画像のハッシュ・標準エラーの末尾。<see cref="ChildExitReport"/>)。標準エラーの末尾は、出力を読み切ってから取る
    /// (<see cref="DrainOutputAsync"/>。終了の直前の行が、落ちた理由であることが多い)。記録は 1 回だけ。
    /// </summary>
    private void OnProcessExited()
    {
        if (Interlocked.Exchange(ref _exitHandled, 1) == 1) return;
        int code;
        if (ExitCode is not { } read)
        {
            // 終了コードが読めない(破棄の前にも読めていない)。記録できなかったことを残す。黙って捨てない
            try { _log.Warning($"llama-server(pid {_pid.ToString(CultureInfo.InvariantCulture)})の終了コードを読めず、終わり方を記録できなかった"); }
            catch (Exception) { /* ログ自体が書けない */ }
            _exitReported.TrySetResult();
            return;
        }
        code = read;
        // こちらから止めた(kill した)終わりは、記録しない。kill した子の終了コードは -1(.NET の Process.Kill は、TerminateProcess(-1) で終える)。
        // 止める直前に、子が自分で落ちていた場合(別のコードで終わる)は、こちらが止めた終わりと取り違えずに、記録する
        if ((_stopRequested && code == KilledExitCode) || !ChildExitReport.IsAbnormal(code))
        {
            _exitReported.TrySetResult();
            return;
        }

        string stage;
        string? hash;
        lock (_workGate)
        {
            hash = _activeImageHash;
            stage = !_ready ? ChildStages.Starting : hash is not null ? ChildStages.InRequest(_requestCount) : ChildStages.Idle;
        }
        _ = ReportAbnormalExitAsync(code, stage, hash);
    }

    private async Task ReportAbnormalExitAsync(int code, string stage, string? hash)
    {
        try
        {
            bool drained = await DrainOutputAsync().ConfigureAwait(false);
            List<string> stderr;
            lock (_logGate) stderr = [.. ChildExitReport.Tail(_errTail)];
            // 読み切れなかったら、そう書く(終了の直前の行は、落ちた理由であることが多い。欠けを黙って記録しない。LogTailAfterExitAsync と同じ決まり)
            if (!drained) stderr.Add(OutputIncompleteNote);
            _log.Warning(ChildExitReport.Format(new ChildExit("llama-server", _pid, code, stage, hash, stderr)));
        }
        catch (Exception e)
        {
            // 記録できなくても、子の扱い(起動し直し・失敗の判断)は止めない。記録できなかったことは、残す
            try { _log.Warning($"llama-server の異常終了(終了コード {NativeFailure.ExitCodeText(code)})を記録できなかった: {e.Message}"); }
            catch (Exception) { /* ログ自体が書けない */ }
        }
        finally
        {
            _exitReported.TrySetResult();
        }
    }

    private sealed class EarlyExitException : Exception
    {
        public EarlyExitException(string message) : base(message) { }
    }

    /// <summary>
    /// 使える GPU を見つけられなかった起動を、失敗にする(呼び出し側が kill する)。CPU に落ちて起動を続けても、画像側(GPU の CPU 落ちを失敗にしている)と同じく、黙って遅くならない。
    /// </summary>
    private void ThrowIfNoUsableGpu()
    {
        if (!_noUsableGpu) return;
        _log.Warning($"llama-server が使える GPU を見つけられなかった(CPU では動かさず、失敗にする)。ログ: {LogPath}");
        throw new LlamaServerException(NativeFailure.VlmGpuUnavailableMessage, LlamaServerFailureKind.NoUsableGpu);
    }

    private async Task WaitHealthyAsync(TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        string last = "(まだ応答なし)";
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            ThrowIfNoUsableGpu();
            if (HasExited)
            {
                if (ExitCode == NativeFailure.StatusDllNotFound)
                {
                    // DLL を読めずに終わる(何も出力しない)。ポートの競合ではないので、やり直さない(EarlyExitException にしない)
                    _log.Warning($"llama-server が DLL を読めずに終了した(終了コード {NativeFailure.ExitCodeText(NativeFailure.StatusDllNotFound)})。{ExePath}");
                    string? exeDirectory = Path.GetDirectoryName(ExePath);
                    throw new LlamaServerException(NativeFailure.LlamaServerFilesMissingMessage(NativeFailure.StatusDllNotFound, NativeFailure.MissingFiles(exeDirectory)), LlamaServerFailureKind.FilesMissing);
                }
                string tail = await LogTailAfterExitAsync().ConfigureAwait(false);   // 終了の直前の出力(失敗の理由)をログの末尾に入れてから、メッセージを作る(読み切れなければ、その旨の一行つき)
                throw new EarlyExitException($"llama-server が起動中に終了した(終了コード {ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "?"})。直近のログ:\n{tail}");
            }
            try
            {
                using HttpResponseMessage r = await _health.GetAsync(new Uri(BaseUri, "/health"), ct).ConfigureAwait(false);
                int code = (int)r.StatusCode;
                if (code == 200)
                {
                    ThrowIfNoUsableGpu();   // 読み込みの途中で見つけていなければ、ここで(CPU で動いてしまったものを、使わせない)
                    return;
                }
                if (code != 503)
                {
                    throw new LlamaServerException($"/health が想定外の HTTP {code.ToString(CultureInfo.InvariantCulture)} を返した(200 = 準備完了、503 = 読み込み中 以外)。直近のログ:\n{LogTail()}", LlamaServerFailureKind.UnexpectedHealth);
                }
                last = "HTTP 503(読み込み中)";
            }
            catch (HttpRequestException e) { last = "接続できない: " + e.Message; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { last = "/health が 5 秒でタイムアウト"; }

            if (sw.Elapsed > timeout)
            {
                throw new LlamaServerException($"/health が {timeout.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} 秒以内に 200 にならなかった。最後の状態: {last}。直近のログ:\n{LogTail()}", LlamaServerFailureKind.HealthTimeout);
            }
            await Task.Delay(HealthPoll, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 終わったプロセスの出力が最後まで読まれるのを、上限まで待つ。読み切れたら true。
    /// <c>Process.WaitForExitAsync</c> は、プロセスの終了のあと、非同期で読んでいる標準出力・標準エラーの終わり(EOF。最後の行のイベントの処理が済んだあと)まで待つ
    /// (dotnet/runtime の Process.cs の WaitForExitAsync の WaitUntilOutputEOF、AsyncStreamReader.EOF)。
    /// </summary>
    private async Task<bool> DrainOutputAsync()
    {
        using var cts = new CancellationTokenSource(_drainTimeout);
        try { await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) { return false; }   // 子孫が出力のハンドルを持ち続けている(または、まだ終わっていない)。今ある分で続ける
        catch (InvalidOperationException) { return true; }     // もう破棄されている(止めたあと。ログは止める側が読み切っている)
    }

    // ------------------------------------------------------------------ 使っている間

    /// <summary><c>GET /health</c> を 1 回叩く。200 なら true。接続できない・タイムアウト・200 以外・プロセスの終了は false(例外にしない。使う側が kill → 起動し直しを決める)。</summary>
    public async Task<bool> CheckHealthAsync(CancellationToken ct = default)
    {
        if (HasExited) return false;
        try
        {
            using HttpResponseMessage r = await _health.GetAsync(new Uri(BaseUri, "/health"), ct).ConfigureAwait(false);
            return r.StatusCode == HttpStatusCode.OK;
        }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }   // 5 秒のタイムアウト
    }

    // ------------------------------------------------------------------ 停止

    /// <summary>kill(子孫ごと)→ 10 秒まで終了を待つ。ログを閉じ、pid ファイルの記録を消す。2 回呼んでもよい(2 回目は 1 回目の終わりを待つ)。</summary>
    public Task StopAsync()
    {
        lock (_stopGate)
        {
            return _stopTask ??= StopCoreAsync();
        }
    }

    private async Task StopCoreAsync()
    {
        int pid = -1;
        // 終わったことを確かめられたときだけ pid ファイルの記録を消す。終わらない(VRAM を握ったゾンビ)なら記録を残し、
        // 次の起動の掃除(SweepOrphanedLlamaServer)がそのプロセスを見つけられるようにする(消すと、ゾンビの横に新しいサーバを立てて失敗する)
        bool exited = false;
        try
        {
            pid = _pid;
            if (!_process.HasExited)
            {
                _stopRequested = true;   // これから kill する(終了コード -1 の終わりは、異常として記録しない。OnProcessExited)
                try { _process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { /* もう終わっている */ }
                catch (System.ComponentModel.Win32Exception e) { _log.Warning($"llama-server(pid {pid.ToString(CultureInfo.InvariantCulture)})を kill できなかった: {e.Message}"); }
            }
            using var cts = new CancellationTokenSource(StopWait);
            try
            {
                await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                exited = true;
                // すでに終わっていて、異常な終わりの記録を書いている途中なら、書き終わるのを待つ(ログとプロセスの破棄の前に、記録を落とさない)
                await Task.WhenAny(_exitReported.Task, Task.Delay(_drainTimeout + TimeSpan.FromSeconds(1))).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 終了の待ちが切れても、プロセス自体が終わっていれば(出力の読み切りだけが遅れた場合)、記録は消してよい
                exited = _process.HasExited;
                if (!exited) _log.Warning($"llama-server(pid {pid.ToString(CultureInfo.InvariantCulture)})が kill のあと 10 秒たっても終わらない。pid ファイルの記録は残す(次の起動の掃除に任せる)");
            }
        }
        finally
        {
            if (pid > 0 && exited)
            {
                _guard.Unregister(pid);
                // 正常な停止の行(理由は呼び出し側の Indexer が「ジョブ: VLM を止める(理由: …)」で出す)。終わらないとき・kill できないときは、上の Warning
                _log.Info($"llama-server を止めた(pid {pid.ToString(CultureInfo.InvariantCulture)})");
            }
            lock (_logGate)
            {
                try { _logWriter.Dispose(); } catch (IOException) { /* ログを閉じられなくても続ける */ }
            }
            _health.Dispose();
            // 破棄のあとは終了コードを読めない。異常終了の記録(OnProcessExited)が、破棄と競っても読めるように、先に取っておく
            try { if (_process.HasExited) Volatile.Write(ref _exitCodeBeforeDispose, _process.ExitCode); }
            catch (InvalidOperationException) { /* 読めなければ、読めないまま */ }
            _process.Dispose();
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private static int FindFreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try { return ((IPEndPoint)l.LocalEndpoint).Port; }
        finally { l.Stop(); }
    }
}
