using System;
using System.Text;

namespace Ohanami.Core.Tests;

/// <summary>
/// テスト用の、手で組んだ最小の PE ファイル(x64 の DLL の形。セクションは 1 つ)。インポート表の読み取り(<see cref="PeImports"/>)を、
/// 実物の DLL では作れない壊れ方でも試すために使う。
/// ファイルの配置: 0x000〜0x1FF がヘッダー、0x200〜0x3FF がセクション(RVA 0x1000〜0x11FF)。
/// </summary>
internal static class TinyPe
{
    public const int HeadersSize = 0x200;
    public const int SectionSize = 0x200;
    public const int SectionRva = 0x1000;

    /// <summary>セクションの中の、静的なインポートの記述子(RVA)と、遅延読み込みの記述子(RVA)と、DLL の名前を置く場所(RVA)。</summary>
    public const int StaticTableRva = 0x1000, DelayTableRva = 0x1040, StaticNameRva = 0x1100, DelayNameRva = 0x1140;

    public static int FileOffset(int rva) => rva - SectionRva + HeadersSize;

    /// <summary>インポートも遅延読み込みも持たない PE。表の場所(RVA)を渡すと、その場所をデータのディレクトリに書く(0 は表なし)。</summary>
    public static byte[] Create(int importTableRva = 0, int delayTableRva = 0)
    {
        var b = new byte[HeadersSize + SectionSize];
        Put16(b, 0, 0x5A4D);          // "MZ"
        Put32(b, 0x3C, 0x40);         // e_lfanew
        const int pe = 0x40;
        Put32(b, pe, 0x00004550);     // "PE\0\0"
        const int coff = pe + 4;
        Put16(b, coff, 0x8664);       // x64
        Put16(b, coff + 2, 1);        // セクションの数
        Put16(b, coff + 16, 240);     // オプションヘッダーの大きさ(PE32+)
        Put16(b, coff + 18, 0x2022);  // 実行可能・DLL
        const int opt = coff + 20;
        Put16(b, opt, 0x20B);         // PE32+
        Put32(b, opt + 16, SectionRva);
        Put64(b, opt + 24, 0x180000000);
        Put32(b, opt + 32, 0x1000);   // セクションの境界
        Put32(b, opt + 36, 0x200);    // ファイルの境界
        Put16(b, opt + 40, 6);
        Put16(b, opt + 48, 6);
        Put32(b, opt + 56, 0x2000);   // SizeOfImage
        Put32(b, opt + 60, HeadersSize);
        Put16(b, opt + 68, 3);        // コンソール
        Put32(b, opt + 108, 16);      // データのディレクトリの数
        const int directories = opt + 112;
        Put32(b, directories + 1 * 8, importTableRva);
        Put32(b, directories + 1 * 8 + 4, importTableRva == 0 ? 0 : 40);
        Put32(b, directories + 13 * 8, delayTableRva);
        Put32(b, directories + 13 * 8 + 4, delayTableRva == 0 ? 0 : 64);
        const int section = opt + 240;
        Encoding.ASCII.GetBytes(".text").CopyTo(b, section);
        Put32(b, section + 8, SectionSize);     // VirtualSize
        Put32(b, section + 12, SectionRva);
        Put32(b, section + 16, SectionSize);    // SizeOfRawData
        Put32(b, section + 20, HeadersSize);    // PointerToRawData
        Put32(b, section + 36, 0x40000040);
        return b;
    }

    /// <summary>静的なインポートの 1 つ目の記述子を書き、DLL の名前を置く(2 つ目は全部 0 の終わりの印)。</summary>
    public static byte[] WithStaticImport(string dll)
    {
        byte[] b = Create(importTableRva: StaticTableRva);
        Put32(b, FileOffset(StaticTableRva) + 12, StaticNameRva);
        PutName(b, StaticNameRva, dll);
        return b;
    }

    /// <summary>遅延読み込みの 1 つ目の記述子(RVA 形式)を書き、DLL の名前を置く。</summary>
    public static byte[] WithDelayImport(string dll, int attributes = 1)
    {
        byte[] b = Create(delayTableRva: DelayTableRva);
        Put32(b, FileOffset(DelayTableRva), attributes);
        Put32(b, FileOffset(DelayTableRva) + 4, DelayNameRva);
        PutName(b, DelayNameRva, dll);
        return b;
    }

    public static void PutName(byte[] b, int rva, string name) => Encoding.ASCII.GetBytes(name).CopyTo(b, FileOffset(rva));

    public static void Put16(byte[] b, int at, int v) => BitConverter.GetBytes((ushort)v).CopyTo(b, at);
    public static void Put32(byte[] b, int at, int v) => BitConverter.GetBytes(v).CopyTo(b, at);
    public static void Put64(byte[] b, int at, long v) => BitConverter.GetBytes(v).CopyTo(b, at);
}
