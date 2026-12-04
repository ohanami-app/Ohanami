using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Ohanami.Core.Native;

/// <summary>異常に終わった子プロセスの記録の中身(ADR 0053)。<see cref="ChildExitReport.Format"/> が、アプリのログの 1 件にする。</summary>
/// <param name="Child">どの子か(ログに出す名前。llama-server、画像の埋め込みの子など)。</param>
/// <param name="ProcessId">子の pid。</param>
/// <param name="ExitCode">終了コード。ネイティブの落ち(アクセス違反など)は、例外のコード(NTSTATUS)がそのまま入る。</param>
/// <param name="Stage">どの段で終わったか(<see cref="ChildStages"/> の言い方)。</param>
/// <param name="ImageHash">処理中だった画像のハッシュ(ファイルのバイト列の SHA-256)。処理中の画像が無ければ null。</param>
/// <param name="StderrTail">標準エラーの末尾の行。出力が無ければ空。</param>
internal sealed record ChildExit(string Child, int ProcessId, int ExitCode, string Stage, string? ImageHash, IReadOnlyList<string> StderrTail);

/// <summary>子プロセスが終わった「段」の言い方(ログの語をそろえる。llama-server の子も、画像の埋め込みの子も、これを使う)。</summary>
internal static class ChildStages
{
    /// <summary>起動してから、準備ができたと分かるまで(llama-server は /health が 200 になるまで)。</summary>
    public const string Starting = "起動中";

    /// <summary>子が最初のあいさつを返す前(画像の埋め込みの子。プロトコルの最初のやりとりの前)。</summary>
    public const string BeforeHello = "あいさつの前";

    /// <summary>準備ができたあとで、要求を処理していないとき。</summary>
    public const string Idle = "要求の合間";

    /// <summary>n 件目の要求の処理中(数えるのは、その子が起動してからの要求。1 から)。</summary>
    public static string InRequest(int number) =>
        number.ToString(CultureInfo.InvariantCulture) + " 件目の要求の途中";
}

/// <summary>
/// 異常に終わった子プロセスを、アプリのログに 1 件残す形にする(ADR 0053)。Windows のエラー報告を止める(<see cref="WindowsErrorReporting"/>)と、
/// 落ちた子の情報が Windows に残らない。その代わりに、アプリ自身が、終了コード・段・処理中の画像・標準エラーの末尾を残す。
/// 子に、自分でログのファイルを書かせない(書くのは親だけ。データの場所に残す物を増やさない)。
/// </summary>
internal static class ChildExitReport
{
    /// <summary>標準エラーの末尾として持つ行の数。</summary>
    public const int TailLines = 20;

    /// <summary>1 行の長さの上限(文字)。超えた分は切る。</summary>
    public const int MaxLineLength = 400;

    /// <summary>異常な終わりか(終了コードが 0 でない)。呼び出し側が自分で止めた(kill した)終わりは、これの前に外す。</summary>
    public static bool IsAbnormal(int exitCode) => exitCode != 0;

    public static string Format(ChildExit e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var sb = new StringBuilder();
        sb.Append("子プロセスが異常に終了した: ").Append(e.Child).Append("(pid ").Append(e.ProcessId.ToString(CultureInfo.InvariantCulture)).Append(')')
          .Append(" | 終了コード ").Append(NativeFailure.ExitCodeText(e.ExitCode))
          .Append(" | 段: ").Append(e.Stage)
          .Append(" | 処理中の画像: ").Append(e.ImageHash ?? "なし");
        sb.Append('\n').Append("標準エラーの末尾:");
        if (e.StderrTail.Count == 0) sb.Append("\n(出力なし)");
        else foreach (string line in e.StderrTail) sb.Append('\n').Append(Clip(line));
        return sb.ToString();
    }

    /// <summary>標準エラーの行を、末尾 <see cref="TailLines"/> 行にする(古い方を捨てる)。</summary>
    public static IReadOnlyList<string> Tail(IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        return lines.Reverse().Take(TailLines).Reverse().ToList();
    }

    private static string Clip(string line) =>
        line.Length <= MaxLineLength ? line : line[..MaxLineLength] + "…(以降を省略)";
}
