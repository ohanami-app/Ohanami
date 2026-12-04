using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Ohanami.Core.Embedding.Child;

// 画像の埋め込みの子プロセスと親の、パイプの上のやりとり(ADR 0056)。
// このファイルは System の型だけに依存する(テスト用の偽の子のプロジェクトが、ソースのまま取り込む)。

/// <summary>メッセージの種類。向きは決まっている(Hello・Response・Failure は子から親、Request は親から子)。</summary>
internal enum EmbedMessageKind : byte
{
    /// <summary>子の最初の 1 回のあいさつ(UTF-8 の JSON。<see cref="EmbedHello"/>)。</summary>
    Hello = 1,

    /// <summary>1 枚分の入力(seq + float32 × 3×384×384、CHW)。</summary>
    Request = 2,

    /// <summary>1 枚分の出力(seq + float32 × 1152。L2 正規化の前)。</summary>
    Response = 3,

    /// <summary>1 枚の Run が失敗した(seq + 種類 + 文)。</summary>
    Failure = 4,
}

/// <summary><see cref="EmbedMessageKind.Failure"/> の種類。</summary>
internal enum EmbedFailureKind : byte
{
    /// <summary>ORT の Run が失敗した(GPU の一時的な失敗など。待てば直りうる)。</summary>
    RunFailed = 1,

    /// <summary>要求の形が違う(親の取り違え。待っても直らない)。</summary>
    BadRequest = 2,

    /// <summary>想定外の例外(診断のため文をログに残す)。</summary>
    Internal = 3,
}

/// <summary>やりとりの取り決めに反した(頭の magic が違う・長さが上限を超えた・途中で切れた・想定外の種類や seq)。呼ぶ側では「異常」と数える。</summary>
internal sealed class EmbedProtocolException : Exception
{
    public EmbedProtocolException(string message) : base(message) { }

    public EmbedProtocolException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>読んだメッセージ 1 つ。本体は <see cref="Buffer"/> の先頭 <see cref="Length"/> バイト(バッファは、呼び出し側が渡した物を使い回すことがある)。</summary>
internal readonly record struct EmbedMessage(EmbedMessageKind Kind, byte[] Buffer, int Length)
{
    public ReadOnlySpan<byte> Body => Buffer.AsSpan(0, Length);
}

/// <summary>
/// 取り決め。1 メッセージ = 12 バイトの頭 + 本体。全部リトルエンディアン。
/// <code>
/// 頭: magic u32 ('OHEM') / kind u8 / reserved u8×3(0) / bodyLength u32
/// Hello   : UTF-8 の JSON(上限 64 KiB)
/// Request : seq u32 + float32×(3×384×384)                      = 1,769,476 バイト(固定)
/// Response: seq u32 + float32×1152                              = 4,612 バイト(固定)
/// Failure : seq u32 + kind u8 + messageLength u32 + UTF-8 の文(文は上限 8 KiB)
/// </code>
/// 1 度に 1 要求。親は応答か失敗を受けるまで、次の要求を送らない。終わりの合図は無い(親がパイプを閉じれば、子の読みが EOF になって、子が終わる)。
/// 長さの上限は、種類ごとに固定の定数。読む前に検査して、外れたら本体を読まずに <see cref="EmbedProtocolException"/>。
/// </summary>
internal static class EmbedProtocol
{
    /// <summary>取り決めの版。やりとりの形(頭・種類・並び)を変えたら上げる。子のあいさつに入っていて、親が照合する。</summary>
    public const int Version = 1;

    /// <summary>'O' 'H' 'E' 'M' を、バイト列の順に並べたときの u32(リトルエンディアン)。</summary>
    public const uint Magic = 0x4D45484F;

    public const int HeaderSize = 12;

    /// <summary>モデルの入力の寸法(<c>Siglip2ImagePreprocessor.Size</c> と同じ。テストで突き合わせる)。</summary>
    public const int ImageSize = 384;

    /// <summary>モデルの出力の次元(<c>ModelCatalog.EmbeddingDim</c> と同じ。テストで突き合わせる)。</summary>
    public const int VectorLength = 1152;

    public const int TensorLength = 3 * ImageSize * ImageSize;

    public const int RequestBodyLength = sizeof(uint) + TensorLength * sizeof(float);

    public const int ResponseBodyLength = sizeof(uint) + VectorLength * sizeof(float);

    public const int MaxHelloBodyLength = 64 * 1024;

    /// <summary>Failure の文の上限(UTF-8 のバイト数)。超える文は、書く側が切る。</summary>
    public const int MaxFailureMessageBytes = 8 * 1024;

    private const int FailureFixedLength = sizeof(uint) + 1 + sizeof(uint);

    public const int MaxFailureBodyLength = FailureFixedLength + MaxFailureMessageBytes;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    // ------------------------------------------------------------------ 読む

    /// <summary>
    /// メッセージを 1 つ読む。頭の 1 バイト目の前で EOF なら null(相手がパイプを閉じた)。頭や本体の途中で切れた・magic が違う・種類を知らない・長さが上限と合わないなら
    /// <see cref="EmbedProtocolException"/>。<paramref name="scratch"/> が本体に足りれば、それを使う(足りなければ新しく作る)。
    /// </summary>
    public static async ValueTask<EmbedMessage?> ReadMessageAsync(Stream stream, byte[]? scratch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] header = new byte[HeaderSize];
        int got = await ReadAtLeastAsync(stream, header, HeaderSize, ct).ConfigureAwait(false);
        if (got == 0) return null;
        if (got < HeaderSize) throw new EmbedProtocolException($"頭の途中でパイプが切れた({got} / {HeaderSize} バイト)");

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (magic != Magic) throw new EmbedProtocolException($"頭の magic が違う(0x{magic:X8}。期待 0x{Magic:X8})");
        var kind = (EmbedMessageKind)header[4];
        if (!Enum.IsDefined(kind)) throw new EmbedProtocolException($"知らない種類のメッセージ({header[4]})");
        uint declared = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
        CheckBodyLength(kind, declared);
        int length = (int)declared;

        byte[] body = scratch is not null && scratch.Length >= length ? scratch : new byte[length];
        got = await ReadAtLeastAsync(stream, body, length, ct).ConfigureAwait(false);
        if (got < length) throw new EmbedProtocolException($"{kind} の本体の途中でパイプが切れた({got} / {length} バイト)");
        return new EmbedMessage(kind, body, length);
    }

    private static void CheckBodyLength(EmbedMessageKind kind, uint length)
    {
        bool ok = kind switch
        {
            EmbedMessageKind.Hello => length is >= 2 and <= MaxHelloBodyLength,
            EmbedMessageKind.Request => length == RequestBodyLength,
            EmbedMessageKind.Response => length == ResponseBodyLength,
            EmbedMessageKind.Failure => length is >= FailureFixedLength and <= MaxFailureBodyLength,
            _ => false,
        };
        if (!ok) throw new EmbedProtocolException($"{kind} の本体の長さが取り決めと合わない({length} バイト)");
    }

    /// <summary>ちょうど <paramref name="count"/> バイト読む。EOF が来たらそこまでの数を返す。</summary>
    private static async ValueTask<int> ReadAtLeastAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        int total = 0;
        while (total < count)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total, count - total), ct).ConfigureAwait(false);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    // ------------------------------------------------------------------ 本体の読み取り

    /// <summary>Request の本体から、seq とテンソルを取り出す。<paramref name="tensor"/> は <see cref="TensorLength"/> 個。</summary>
    public static uint DecodeRequest(EmbedMessage message, float[] tensor)
    {
        ExpectKind(message, EmbedMessageKind.Request);
        ArgumentNullException.ThrowIfNull(tensor);
        if (tensor.Length != TensorLength) throw new ArgumentException($"テンソルの長さが {TensorLength} でない(実際 {tensor.Length})", nameof(tensor));
        ReadOnlySpan<byte> body = message.Body;
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(body);
        CopyFloats(body[sizeof(uint)..], tensor);
        return seq;
    }

    /// <summary>Response の本体から、seq とベクトルを取り出す。</summary>
    public static (uint Seq, float[] Vector) DecodeResponse(EmbedMessage message)
    {
        ExpectKind(message, EmbedMessageKind.Response);
        ReadOnlySpan<byte> body = message.Body;
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(body);
        var vector = new float[VectorLength];
        CopyFloats(body[sizeof(uint)..], vector);
        return (seq, vector);
    }

    /// <summary>Failure の本体から、seq・種類・文を取り出す。種類を知らない・文の長さが本体と合わないなら <see cref="EmbedProtocolException"/>。</summary>
    public static (uint Seq, EmbedFailureKind Kind, string Message) DecodeFailure(EmbedMessage message)
    {
        ExpectKind(message, EmbedMessageKind.Failure);
        ReadOnlySpan<byte> body = message.Body;
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(body);
        var kind = (EmbedFailureKind)body[sizeof(uint)];
        if (!Enum.IsDefined(kind)) throw new EmbedProtocolException($"知らない種類の失敗({body[sizeof(uint)]})");
        uint messageLength = BinaryPrimitives.ReadUInt32LittleEndian(body[(sizeof(uint) + 1)..]);
        if (messageLength > MaxFailureMessageBytes || messageLength != (uint)(body.Length - FailureFixedLength))
            throw new EmbedProtocolException($"Failure の文の長さが本体と合わない({messageLength} バイト。本体の残り {body.Length - FailureFixedLength})");
        return (seq, kind, Utf8.GetString(body[FailureFixedLength..]));
    }

    private static void ExpectKind(EmbedMessage message, EmbedMessageKind expected)
    {
        if (message.Kind != expected) throw new EmbedProtocolException($"{expected} のはずが {message.Kind} だった");
    }

    private static void CopyFloats(ReadOnlySpan<byte> source, float[] destination)
    {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("リトルエンディアンの環境だけに対応する(Windows の x64)");
        source.CopyTo(MemoryMarshal.AsBytes(destination.AsSpan()));
    }

    // ------------------------------------------------------------------ 書く

    /// <summary>Hello を書く。<paramref name="json"/> は UTF-8 のバイト列。</summary>
    public static ValueTask WriteHelloAsync(Stream stream, ReadOnlyMemory<byte> json, CancellationToken ct)
    {
        if (json.Length is < 2 or > MaxHelloBodyLength) throw new ArgumentException($"Hello の本体の長さが {json.Length} バイト(上限 {MaxHelloBodyLength})", nameof(json));
        byte[] buffer = RentWithHeader(EmbedMessageKind.Hello, json.Length);
        json.Span.CopyTo(buffer.AsSpan(HeaderSize));
        return SendAsync(stream, buffer, HeaderSize + json.Length, ct);
    }

    /// <summary>Request を書く(親から子)。</summary>
    public static ValueTask WriteRequestAsync(Stream stream, uint seq, float[] tensor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tensor);
        if (tensor.Length != TensorLength) throw new ArgumentException($"テンソルの長さが {TensorLength} でない(実際 {tensor.Length})", nameof(tensor));
        byte[] buffer = RentWithHeader(EmbedMessageKind.Request, RequestBodyLength);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(HeaderSize), seq);
        MemoryMarshal.AsBytes(tensor.AsSpan()).CopyTo(buffer.AsSpan(HeaderSize + sizeof(uint)));
        return SendAsync(stream, buffer, HeaderSize + RequestBodyLength, ct);
    }

    /// <summary>Response を書く(子から親)。</summary>
    public static ValueTask WriteResponseAsync(Stream stream, uint seq, float[] vector, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(vector);
        if (vector.Length != VectorLength) throw new ArgumentException($"ベクトルの長さが {VectorLength} でない(実際 {vector.Length})", nameof(vector));
        byte[] buffer = RentWithHeader(EmbedMessageKind.Response, ResponseBodyLength);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(HeaderSize), seq);
        MemoryMarshal.AsBytes(vector.AsSpan()).CopyTo(buffer.AsSpan(HeaderSize + sizeof(uint)));
        return SendAsync(stream, buffer, HeaderSize + ResponseBodyLength, ct);
    }

    /// <summary>Failure を書く(子から親)。文が上限(UTF-8 で 8 KiB)を超えるときは、切って書く。</summary>
    public static ValueTask WriteFailureAsync(Stream stream, uint seq, EmbedFailureKind kind, string message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        byte[] text = Utf8.GetBytes(message);
        int count = text.Length;
        if (count > MaxFailureMessageBytes)
        {
            count = MaxFailureMessageBytes;
            while (count > 0 && (text[count] & 0xC0) == 0x80) count--;   // 文字の途中で切らない(UTF-8 の続きのバイトの前まで戻る)
        }
        int bodyLength = FailureFixedLength + count;
        byte[] buffer = RentWithHeader(EmbedMessageKind.Failure, bodyLength);
        Span<byte> body = buffer.AsSpan(HeaderSize, bodyLength);
        BinaryPrimitives.WriteUInt32LittleEndian(body, seq);
        body[sizeof(uint)] = (byte)kind;
        BinaryPrimitives.WriteUInt32LittleEndian(body[(sizeof(uint) + 1)..], (uint)count);
        text.AsSpan(0, count).CopyTo(body[FailureFixedLength..]);
        return SendAsync(stream, buffer, HeaderSize + bodyLength, ct);
    }

    /// <summary>頭を書き込んだ貸し出しバッファ(本体は呼び出し側が埋める)。<see cref="SendAsync"/> が返却する。</summary>
    private static byte[] RentWithHeader(EmbedMessageKind kind, int bodyLength)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(HeaderSize + bodyLength);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, Magic);
        buffer[4] = (byte)kind;
        buffer[5] = buffer[6] = buffer[7] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(8), (uint)bodyLength);
        return buffer;
    }

    /// <summary>頭と本体を 1 回で書いて、バッファを返す。</summary>
    private static async ValueTask SendAsync(Stream stream, byte[] buffer, int total, CancellationToken ct)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(stream);
            await stream.WriteAsync(buffer.AsMemory(0, total), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
