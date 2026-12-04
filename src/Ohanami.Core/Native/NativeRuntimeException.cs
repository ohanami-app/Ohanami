using System;

namespace Ohanami.Core;

/// <summary>
/// ネイティブ DLL の環境が想定と違うとき(検索パスを設定できない、自己検査で ORT・DirectML の DLL がアプリのディレクトリ以外から読まれていた、
/// 必要な DLL がロードされていない、など)。メッセージに DLL の名前とパスを入れる。黙って進まない(AGENTS.md「想定外は大声で落とす」)。
/// </summary>
public sealed class NativeRuntimeException : Exception
{
    public NativeRuntimeException(string message) : base(message) { }

    public NativeRuntimeException(string message, Exception inner) : base(message, inner) { }

    public NativeRuntimeException(string message, Exception inner, NativeFailureKind kind) : base(message, inner) => Kind = kind;

    /// <summary>元の例外が無いとき(別のプロセスが見つけた失敗の知らせを、プロセスの境を越えて受け取ったとき)。</summary>
    public NativeRuntimeException(string message, NativeFailureKind kind) : base(message) => Kind = kind;

    /// <summary>原因の種類(利用者に次の行動を言える失敗だけを分ける。それ以外は <see cref="NativeFailureKind.Other"/>)。</summary>
    public NativeFailureKind Kind { get; }
}

/// <summary><see cref="NativeRuntimeException"/> の原因の種類。</summary>
public enum NativeFailureKind
{
    /// <summary>分けていない失敗(メッセージのとおり)。</summary>
    Other = 0,

    /// <summary>GPU を使えない(GPU・ドライバが無い、DirectML・Vulkan で GPU を使えない)。</summary>
    GpuUnavailable,

    /// <summary>アプリのフォルダの DLL が足りない・壊れていて、読めない(zip の展開し直しで直る)。</summary>
    FilesMissing,

    /// <summary>自己検査に失敗した(ORT・DirectML の DLL が、アプリのフォルダ以外から読まれた、など)。待っても直らない。</summary>
    SelfCheckFailed,
}
