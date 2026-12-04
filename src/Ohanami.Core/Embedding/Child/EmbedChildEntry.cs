using System;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Ohanami.Core.Native;

namespace Ohanami.Core.Embedding.Child;

/// <summary>
/// <c>Ohanami.Embedder.exe</c> の Main の中身(Main は、エラー報告を止めて、ここを呼ぶだけにする)。引数を読み、次のどちらかを行う。
/// <list type="bullet">
/// <item><c>--model &lt;visual.onnx&gt; --pipe-in &lt;ハンドル&gt; --pipe-out &lt;ハンドル&gt;</c>: 親が作った 2 本の匿名パイプのハンドルを受け取り、<see cref="EmbedChildHost"/> を動かす。</item>
/// <item><c>--list-gpu &lt;最小 MiB&gt;</c>: GPU の一覧と選択を標準出力に 1 行の JSON で書いて終わる(<see cref="GpuListClient"/> が読む)。</item>
/// </list>
/// 想定外の例外は、標準エラーに書いて終了コードで返す(落ちて Windows のエラー報告を出さない)。子はファイルを書かない。
/// </summary>
internal static class EmbedChildEntry
{
    /// <summary>終了コード: 引数が取り決めと合わない。</summary>
    public const int ExitBadArguments = 2;

    public static async Task<int> RunAsync(string[] args, string nativeDirectory, TextWriter stdout, TextWriter stderr)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentException.ThrowIfNullOrWhiteSpace(nativeDirectory);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        try
        {
            if (args is ["--list-gpu", string mib])
            {
                if (!ulong.TryParse(mib, NumberStyles.None, CultureInfo.InvariantCulture, out ulong minimumMiB))
                {
                    stderr.WriteLine($"--list-gpu の引数が数でない: {mib}");
                    return ExitBadArguments;
                }
                EmbedChildHost.ListGpu(minimumMiB, stdout);
                return EmbedChildHost.ExitOk;
            }
            if (args is ["--model", string model, "--pipe-in", string pipeIn, "--pipe-out", string pipeOut])
            {
                NativeRuntime.Configure(nativeDirectory);
                using var input = new AnonymousPipeClientStream(PipeDirection.In, new SafePipeHandle(ParseHandle(pipeIn), ownsHandle: true));
                using var output = new AnonymousPipeClientStream(PipeDirection.Out, new SafePipeHandle(ParseHandle(pipeOut), ownsHandle: true));
                var factory = new DmlImageSessionFactory(model, nativeDirectory, new TextWriterCoreLog(stderr));
                return await EmbedChildHost.RunAsync(input, output, factory, stderr, CancellationToken.None).ConfigureAwait(false);
            }
            stderr.WriteLine("引数が取り決めと合わない。使い方: --model <visual.onnx> --pipe-in <h> --pipe-out <h> / --list-gpu <最小 MiB>");
            return ExitBadArguments;
        }
        catch (Exception e)
        {
            stderr.WriteLine("想定外の例外: " + e);
            return EmbedChildHost.ExitUnexpected;
        }
    }

    private static IntPtr ParseHandle(string text)
    {
        if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long value) || value <= 0)
            throw new ArgumentException($"パイプのハンドルが数でない: {text}");
        return new IntPtr(value);
    }

    /// <summary>子のログは標準エラーへ(親が行ごとに、アプリのログへ流す)。</summary>
    private sealed class TextWriterCoreLog(TextWriter writer) : ICoreLog
    {
        public void Info(string message) => writer.WriteLine(message);

        public void Warning(string message) => writer.WriteLine("警告: " + message);

        public void Error(string message, Exception? exception = null) => writer.WriteLine(exception is null ? "エラー: " + message : $"エラー: {message}: {exception}");
    }
}
