using System;
using System.Runtime.InteropServices;

namespace Ohanami.Core.Native;

/// <summary>
/// Windows のエラー報告(WER)を、このプロセスと、これから起動する子プロセスについて止める(ADR 0053)。
/// プロセス全体のエラーモードに <c>SEM_NOGPFAULTERRORBOX</c> を足す。子プロセスは、起動のときにこの値を引き継ぐ(<c>Process.Start</c> で起こした子で確かめている。
/// スレッド単位の <c>SetThreadErrorMode</c> は、引き継がれない)。<b>戻さない</b>: 戻すと、そのあいだに落ちたプロセスが報告される。
/// <see cref="Disable"/> を呼ぶのは、プロセスの起動の最初に 1 度(アプリの <c>Main</c>、子プロセスの exe の <c>Main</c>)。何度呼んでも、足すのは同じ旗だけ。
/// そのあと、ほかの部品がプロセスのエラーモードを置き換えることがある(シェルのファイル選択ダイアログは、表示の間に値を <c>0x1</c> に置き換えて、閉じても戻さない。
/// 画像のエクスプローラーへのドラッグも、値を <c>0x8001</c> に置き換えて残す)。アプリは、<see cref="ErrorModeKeeper"/> が一定の間隔で、子を起こす前(<see cref="ChildProcessLauncher"/>)と、
/// フォルダを選ぶダイアログのあとも、<see cref="Reapply()"/> で立て直す。
/// </summary>
public static class WindowsErrorReporting
{
    /// <summary><c>SEM_NOGPFAULTERRORBOX</c>(errhandlingapi.h)。落ちたプロセスについて、Windows のエラー報告を呼ばない。</summary>
    public const uint NoGpFaultErrorBox = 0x0002;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint SetErrorMode(uint mode);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetErrorMode();

    /// <summary>
    /// エラーモードに <see cref="NoGpFaultErrorBox"/> を足す。ほかの旗(<c>SEM_FAILCRITICALERRORS</c> など。.NET の実行環境や起動した側が立てたもの)は、そのまま残す
    /// (<c>SetErrorMode</c> は値を丸ごと置き換えるので、呼ぶ前の値を読んで、足した値を渡す)。
    /// 足したあとに値を読み直し、旗が立っていなければ例外にする(止められなかったのに、止めたつもりでいない)。戻り値は、呼ぶ前と後の値。
    /// </summary>
    public static (uint Before, uint After) Disable()
    {
        uint before = GetErrorMode();
        SetErrorMode(before | NoGpFaultErrorBox);
        uint after = GetErrorMode();
        if ((after & NoGpFaultErrorBox) == 0)
            throw new InvalidOperationException(
                $"SetErrorMode のあとも SEM_NOGPFAULTERRORBOX が立っていない(呼ぶ前 {Text(before)}、呼んだあと {Text(after)})。Windows のエラー報告を止められなかった。");
        return (before, after);
    }

    /// <summary>立て直しの、やり直しの上限(別のスレッドが古い値を書き戻す競合に備える)。</summary>
    internal const int ReapplyAttempts = 5;

    /// <summary>
    /// <see cref="NoGpFaultErrorBox"/> が外れていたら、足し直す。旗が立っていれば、何も書かない。
    /// 外れていれば、読んだ値に旗を足して書き、読み直す。立っていなければ、少し待ってやり直す(最大 <see cref="ReapplyAttempts"/> 回。別のスレッドが、保存しておいた古い値を書き戻す競合に備える)。
    /// 例外にしない。戻り値で、外れていたか、最後に立ったかを返す(例外にするか、警告で済ませるかは、呼ぶ側が決める)。
    /// <see cref="Disable"/> は、起動の最初に 1 度だけ呼ぶ。こちらは、そのあとプロセスのエラーモードが置き換えられうる所(子を起こす前、シェルのダイアログのあと)で呼ぶ。
    /// </summary>
    public static ErrorModeReapplied Reapply() => Reapply(GetErrorMode, mode => SetErrorMode(mode), static () => System.Threading.Thread.Sleep(5));

    /// <summary><see cref="Reapply()"/> の本体。読み書きと待ちを差し替えられる(旗が立たない状況を、テストで作るため)。</summary>
    internal static ErrorModeReapplied Reapply(Func<uint> read, Action<uint> write, Action pause)
    {
        uint before = read();
        if ((before & NoGpFaultErrorBox) != 0) return new ErrorModeReapplied(WasCleared: false, IsSet: true, before, before);
        uint after = before;
        for (int attempt = 0; attempt < ReapplyAttempts; attempt++)
        {
            if (attempt > 0) pause();
            write(read() | NoGpFaultErrorBox);
            after = read();
            if ((after & NoGpFaultErrorBox) != 0) break;
        }
        return new ErrorModeReapplied(WasCleared: true, IsSet: (after & NoGpFaultErrorBox) != 0, before, after);
    }

    /// <summary>エラーモードを 16 進で(旗の組み合わせなので、10 進にしない)。</summary>
    public static string Text(uint mode) => "0x" + mode.ToString("X8", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary><see cref="WindowsErrorReporting.Reapply()"/> の結果。<paramref name="WasCleared"/>: 呼んだとき、旗が外れていたか。<paramref name="IsSet"/>: 最後に、旗が立っていたか。<paramref name="Before"/>・<paramref name="After"/>: 呼ぶ前と最後の値。</summary>
public readonly record struct ErrorModeReapplied(bool WasCleared, bool IsSet, uint Before, uint After);
