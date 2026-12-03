using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Text;

namespace Ohanami.Core.Tests;

/// <summary>
/// PE ファイル(DLL)が読み込む DLL の名前を、ファイルを読むだけで(読み込まず、動かさずに)取り出す。
/// 静的なインポート表と、遅延読み込み(delay-load)のインポート表の両方を読む。名前は小文字にして返す。
/// 読めない形(PE でない・データのディレクトリがセクションの外を指す・表や名前が終わらない・遅延読み込みの表が古い形式)は、黙って空を返さず例外にする。
/// 見えない範囲: 実行中に <c>LoadLibrary("名前")</c> で読む DLL(文字列の中にしか名前が無い)。
/// </summary>
internal static class PeImports
{
    internal readonly record struct Result(IReadOnlyList<string> Static, IReadOnlyList<string> Delayed)
    {
        public IEnumerable<string> All => Static.Concat(Delayed);
    }

    public static Result Read(string path)
    {
        byte[] image = File.ReadAllBytes(path);
        using var pe = new PEReader(new MemoryStream(image));
        PEHeader header = pe.PEHeaders.PEHeader ?? throw new InvalidDataException($"PE ファイルではない: {path}");

        var statics = new List<string>();
        int importAt = FileOffset(pe, header.ImportTableDirectory.RelativeVirtualAddress, path);
        if (importAt >= 0)
        {
            // IMAGE_IMPORT_DESCRIPTOR(20 バイト)。Name は 12 バイト目。名前の RVA が 0 の項目で終わる
            for (int p = importAt; ; p += 20)
            {
                if (p + 20 > image.Length) throw new InvalidDataException($"インポート表が終わらないまま、ファイルの終わりに来た: {path}");
                int nameRva = BitConverter.ToInt32(image, p + 12);
                if (nameRva == 0) break;
                statics.Add(AsciiAt(image, FileOffset(pe, nameRva, path), path));
            }
        }

        var delayed = new List<string>();
        int delayAt = FileOffset(pe, header.DelayImportTableDirectory.RelativeVirtualAddress, path);
        if (delayAt >= 0)
        {
            // IMAGE_DELAYLOAD_DESCRIPTOR(32 バイト)。DllNameRVA は 4 バイト目。Attributes の下位ビットが 1(RVA 形式)の項目だけを想定する
            for (int p = delayAt; ; p += 32)
            {
                if (p + 32 > image.Length) throw new InvalidDataException($"遅延読み込みの表が終わらないまま、ファイルの終わりに来た: {path}");
                int attributes = BitConverter.ToInt32(image, p);
                int nameRva = BitConverter.ToInt32(image, p + 4);
                if (nameRva == 0) break;
                if ((attributes & 1) == 0) throw new InvalidDataException($"遅延読み込みの表が RVA 形式でない(想定外): {path}");
                delayed.Add(AsciiAt(image, FileOffset(pe, nameRva, path), path));
            }
        }

        return new Result(statics.Select(s => s.ToLowerInvariant()).ToList(), delayed.Select(s => s.ToLowerInvariant()).ToList());
    }

    /// <summary>RVA → ファイルの位置。RVA が 0(その表が無い)なら -1。どのセクションにも無ければ例外。</summary>
    private static int FileOffset(PEReader pe, int rva, string path)
    {
        if (rva == 0) return -1;
        foreach (SectionHeader s in pe.PEHeaders.SectionHeaders)
        {
            int size = Math.Max(s.VirtualSize, s.SizeOfRawData);
            if (rva >= s.VirtualAddress && rva < s.VirtualAddress + size) return rva - s.VirtualAddress + s.PointerToRawData;
        }
        throw new InvalidDataException($"RVA 0x{rva:X} がどのセクションにも無い: {path}");
    }

    private static string AsciiAt(byte[] image, int offset, string path)
    {
        int end = offset;
        while (end < image.Length && image[end] != 0) end++;
        if (end >= image.Length) throw new InvalidDataException($"DLL の名前が終わらない: {path}");
        return Encoding.ASCII.GetString(image, offset, end - offset);
    }
}
