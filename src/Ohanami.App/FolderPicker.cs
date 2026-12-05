using System;
using System.Windows;
using Microsoft.Win32;
using Ohanami.Core;
using Ohanami.Core.Native;

namespace Ohanami.App;

/// <summary>
/// フォルダを選ぶダイアログ(<see cref="OpenFolderDialog"/>)を開く、アプリで唯一の入口(ADR 0053)。
/// このダイアログ(シェルの共通ダイアログ)は、表示の間に、プロセス全体のエラーモードを <c>0x1</c>(<c>SEM_FAILCRITICALERRORS</c>)に置き換え、閉じても元に戻さない
/// (実機で測った。複数のスレッドが「値を保存して、足して、戻す」を同時にやる競合で、最後に古い値が書かれて残る)。
/// その結果、起動の最初に立てた <c>SEM_NOGPFAULTERRORBOX</c>(<see cref="WindowsErrorReporting.Disable"/>)が外れる。ダイアログが閉じたあと、<c>finally</c> で必ず立て直す。
/// 立て直しが立たなくても、利用者の操作は止めない(警告をログに出すだけ)。子を起こす前にも立て直す(<see cref="ChildProcessLauncher"/>)ので、子には旗が引き継がれる。
/// </summary>
internal static class FolderPicker
{
    /// <summary>フォルダを 1 つ選ばせる。選んだフォルダのパス。取り消したら null。</summary>
    public static string? Pick(string title, Window? owner, ICoreLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        var dialog = new OpenFolderDialog { Title = title, Multiselect = false };
        try
        {
            return dialog.ShowDialog(owner) == true ? dialog.FolderName : null;
        }
        finally
        {
            AfterDialog(log, WindowsErrorReporting.Reapply);
        }
    }

    /// <summary>ダイアログのあとの立て直しの結果をログに出す。例外にしない(外れていて立て直せたときは記録、立たなかったときは警告)。</summary>
    internal static void AfterDialog(ICoreLog log, Func<ErrorModeReapplied> reapply)
    {
        ErrorModeReapplied result = reapply();
        if (!result.IsSet)
        {
            log.Warning($"フォルダを選ぶダイアログのあとに、Windows のエラー報告を止める旗が外れていて、立て直せなかった(前 {WindowsErrorReporting.Text(result.Before)} → 後 {WindowsErrorReporting.Text(result.After)})");
        }
        else if (result.WasCleared)
        {
            log.Info($"フォルダを選ぶダイアログのあとに、Windows のエラー報告を止める旗が外れていた。立て直した(前 {WindowsErrorReporting.Text(result.Before)} → 後 {WindowsErrorReporting.Text(result.After)})");
        }
    }
}
