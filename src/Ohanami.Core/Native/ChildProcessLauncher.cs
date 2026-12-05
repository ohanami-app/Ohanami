using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Ohanami.Core.Native;

/// <summary>
/// 子プロセス(llama-server・画像の埋め込みの子)を起こす、製品で唯一の入口(ADR 0053)。<c>src/Ohanami.Core</c> で <c>ProcessStartInfo</c> と <c>Process.Start</c> を使ってよいのは、このファイルだけ
/// (<c>ChildProcessLauncherGuardTests</c> が見張る。見張るのは <c>src</c> だけで、<c>tools/</c> の手元専用の道具(<c>Ohanami.KanaYardstick</c> が llama-server を直接起こす)は対象にしない)。
/// 子は、起こす時点の親のエラーモードを引き継ぐ。親のエラーモードは、起動の最初に <see cref="WindowsErrorReporting.Disable"/> で旗を立てたあとも、ほかの部品が置き換えることがある
/// (シェルのファイル選択ダイアログは、表示の間に <c>0x1</c> に置き換えて、閉じても戻さない)。だから、起こす直前に毎回 <see cref="WindowsErrorReporting.Reapply()"/> で立て直す。
/// 立て直しても立たなければ、旗の無い子を、分かっていて起こさない(<see cref="InvalidOperationException"/>。呼ぶ側の「起動できなかった」の扱いに乗る)。
/// 標準出力・標準エラーは UTF-8 で読むためにつなぎ、コンソールの窓は出さない。
/// </summary>
internal static class ChildProcessLauncher
{
    /// <summary>
    /// <paramref name="exePath"/> を、<paramref name="arguments"/> と <paramref name="environment"/>(親の環境に上書きする分)で起こす。起こす直前にエラーモードの旗を立て直し、
    /// 外れていたら <paramref name="log"/> に警告を出す。起動の失敗は、<c>Process.Start</c> の例外(<see cref="System.ComponentModel.Win32Exception"/>)か <see cref="InvalidOperationException"/>。
    /// </summary>
    public static Process Start(string exePath, IEnumerable<string> arguments, IEnumerable<KeyValuePair<string, string>>? environment, ICoreLog log) =>
        Start(exePath, arguments, environment, log, WindowsErrorReporting.Reapply);

    /// <summary><see cref="Start(string, IEnumerable{string}, IEnumerable{KeyValuePair{string, string}}?, ICoreLog)"/> の本体。立て直しを差し替えられる(旗が立たない状況を、テストで作るため)。</summary>
    internal static Process Start(
        string exePath, IEnumerable<string> arguments, IEnumerable<KeyValuePair<string, string>>? environment, ICoreLog log, Func<ErrorModeReapplied> reapply)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exePath);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(reapply);

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string a in arguments) psi.ArgumentList.Add(a);
        if (environment is not null)
        {
            foreach (KeyValuePair<string, string> kv in environment) psi.Environment[kv.Key] = kv.Value;
        }

        string name = Path.GetFileName(exePath);
        ErrorModeReapplied result = reapply();
        if (!result.IsSet)
        {
            throw new InvalidOperationException(
                $"起こす前に、Windows のエラー報告を止める旗が外れていて、立て直せなかった(前 {WindowsErrorReporting.Text(result.Before)} → 後 {WindowsErrorReporting.Text(result.After)})。旗の無い子は起こさない: {name}");
        }
        if (result.WasCleared)
        {
            log.Warning(
                $"起こす前に、Windows のエラー報告を止める旗が外れていた。立て直した(前 {WindowsErrorReporting.Text(result.Before)} → 後 {WindowsErrorReporting.Text(result.After)})。起こす子: {name}");
        }

        return Process.Start(psi) ?? throw new InvalidOperationException($"{name} を起動できなかった(Process.Start が null)");
    }
}
