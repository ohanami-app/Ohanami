using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Ohanami.Core.Native;

namespace Ohanami.Embedder;

/// <summary>
/// 画像の埋め込みの子プロセスの入口(ADR 0056)。最初の 1 回、Windows のエラー報告を止める(落ちても、エラー報告のダイアログで止まらない)。
/// 中身は Core の <c>EmbedChildEntry</c>。ここは、標準出力・標準エラーを(BOM なしの)UTF-8 にして渡すだけ。子はファイルを書かない。
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        WindowsErrorReporting.Disable();
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        using var stdout = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true };
        using var stderr = new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true };
        return await Ohanami.Core.Embedding.Child.EmbedChildEntry.RunAsync(args, AppContext.BaseDirectory, stdout, stderr).ConfigureAwait(false);
    }
}
