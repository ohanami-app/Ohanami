using System;

namespace Ohanami.Core.Indexing;

/// <summary>
/// 画像の埋め込みの子プロセスが異常になったときの、待ちの長さと打ち切りの枚数(<see cref="EmbedRunner"/> の「異常の数え方」。ADR 0056)。
/// 待ちの秒数は暫定値: GPU のドライバが落ちたあと(TDR)から戻るまでの時間を測って決める。
/// </summary>
internal sealed record EmbedBackoff(TimeSpan LongWait, TimeSpan ShortWait, int MaxConsecutiveFailedImages)
{
    public static EmbedBackoff Default { get; } = new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5), 3);

    public EmbedBackoff Validated()
    {
        if (LongWait < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(LongWait));
        if (ShortWait < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(ShortWait));
        if (MaxConsecutiveFailedImages < 1) throw new ArgumentOutOfRangeException(nameof(MaxConsecutiveFailedImages));
        return this;
    }
}

/// <summary>
/// 子の異常のために failed にした画像が <see cref="EmbedBackoff.MaxConsecutiveFailedImages"/> 枚続いたので、ジョブを止める。
/// 準備の失敗(<see cref="Native.NativeRuntimeException"/>)ではないので、エンジンの状態は Failed にならない。メッセージが、そのまま「直近の失敗」の文になる。
/// </summary>
internal sealed class EmbedChildGaveUpException : Exception
{
    public EmbedChildGaveUpException(string message) : base(message) { }
}
