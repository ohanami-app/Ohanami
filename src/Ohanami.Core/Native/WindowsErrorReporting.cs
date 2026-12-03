using System;
using System.Runtime.InteropServices;

namespace Ohanami.Core.Native;

/// <summary>
/// Windows のエラー報告(WER)を、このプロセスと、これから起動する子プロセスについて止める(ADR 0053)。
/// プロセス全体のエラーモードに <c>SEM_NOGPFAULTERRORBOX</c> を足す。子プロセスは、起動のときにこの値を引き継ぐ(<c>Process.Start</c> で起こした子で確かめている。
/// スレッド単位の <c>SetThreadErrorMode</c> は、引き継がれない)。<b>戻さない</b>: 戻すと、そのあいだに落ちたプロセスが報告される。
/// 呼ぶのは、プロセスの起動の最初に 1 度(アプリの <c>Main</c>、子プロセスの exe の <c>Main</c>)。何度呼んでも、足すのは同じ旗だけ。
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

    /// <summary>エラーモードを 16 進で(旗の組み合わせなので、10 進にしない)。</summary>
    public static string Text(uint mode) => "0x" + mode.ToString("X8", System.Globalization.CultureInfo.InvariantCulture);
}
