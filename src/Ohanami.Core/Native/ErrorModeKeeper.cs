using System;
using System.Threading;

namespace Ohanami.Core.Native;

/// <summary>
/// Windows のエラー報告を止める旗(<see cref="WindowsErrorReporting.NoGpFaultErrorBox"/>)が、動いている間に外れても、一定の間隔で立て直す(ADR 0053)。
/// 旗は、起動の最初に立てたあとも、Windows の部品が置き換える(シェルのフォルダ選択ダイアログ、画像のエクスプローラーへのドラッグ。どちらも、表示・操作の最中に値を
/// <c>0x1</c> や <c>0x8001</c> に置き換えて、終わっても戻さない)。部品ごとに包むのでなく、間隔で見る。外れてから立て直すまでは、最大でおよそ <see cref="DefaultPeriod"/>。
/// 間隔の呼び出しは <see cref="Timer"/> のスレッドで来る(画面のスレッドは、モーダルの間、アイドルが来ないので使わない)。
/// 外れていて立て直せたら、ログに 1 行(Info)。立たなかったら警告(例外にしない。タイマーの中で投げると、プロセスが落ちる)。
/// 立たない状態が続くときは、最初の 1 回だけ警告し、立て直せたあとにまた立たなくなったら、もう一度警告する(毎回出すと、ログがあふれる)。
/// <see cref="Dispose"/> で止める。止めたあとは、立て直さない。
/// </summary>
public sealed class ErrorModeKeeper : IDisposable
{
    /// <summary>立て直す間隔。</summary>
    public static readonly TimeSpan DefaultPeriod = TimeSpan.FromSeconds(1);

    private readonly ICoreLog _log;
    private readonly Func<ErrorModeReapplied> _reapply;
    private readonly Timer? _timer;
    private readonly object _gate = new();
    private bool _disposed;
    private bool _warnedStillUnset;

    /// <summary>1 秒ごとに立て直す。</summary>
    public ErrorModeKeeper(ICoreLog log) : this(log, WindowsErrorReporting.Reapply, DefaultPeriod)
    {
    }

    /// <summary>
    /// <paramref name="reapply"/> を差し替えられる。<paramref name="period"/> が null なら、タイマーを作らず、<see cref="Tick"/> を呼んだときだけ 1 回分を動かす(時を進めずに確かめるため)。
    /// </summary>
    internal ErrorModeKeeper(ICoreLog log, Func<ErrorModeReapplied> reapply, TimeSpan? period)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(reapply);
        _log = log;
        _reapply = reapply;
        if (period is { } p)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(p, TimeSpan.Zero);
            _timer = new Timer(static state => ((ErrorModeKeeper)state!).Tick(), this, p, p);
        }
    }

    /// <summary>
    /// 立て直しを 1 回分動かす。止めたあとは何もしない。立たなくても、例外にしない(警告を出す)。
    /// 想定外の例外(<see cref="WindowsErrorReporting.Reapply()"/> は投げない作り)は握りつぶさない。
    /// </summary>
    internal void Tick()
    {
        lock (_gate)
        {
            if (_disposed) return;
            ErrorModeReapplied result = _reapply();
            if (result.IsSet)
            {
                _warnedStillUnset = false;
                if (result.WasCleared)
                    _log.Info($"動いている間に、Windows のエラー報告を止める旗が外れていた。立て直した(前 {WindowsErrorReporting.Text(result.Before)} → 後 {WindowsErrorReporting.Text(result.After)})");
            }
            else if (!_warnedStillUnset)
            {
                _warnedStillUnset = true;
                _log.Warning($"動いている間に、Windows のエラー報告を止める旗が外れていて、立て直せなかった(前 {WindowsErrorReporting.Text(result.Before)} → 後 {WindowsErrorReporting.Text(result.After)})");
            }
        }
    }

    /// <summary>タイマーを止める。動いている呼び出しがあれば、終わるのを待つ。</summary>
    public void Dispose()
    {
        _timer?.Dispose();
        lock (_gate) _disposed = true;
    }
}
