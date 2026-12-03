using System;
using System.IO;
using System.Reflection.PortableExecutable;
using Xunit;

namespace Ohanami.Core.Tests;

/// <summary>
/// <see cref="PeImports"/> の読み取りを、手で組んだ小さな PE(<see cref="TinyPe"/>)で試す。
/// 読める形が読めること(読み取りが空を返し続けても通ってしまうことを防ぐ)と、読めない形が黙って空にならず例外になること。
/// </summary>
public sealed class PeImportsTests
{
    private static PeImports.Result Read(byte[] pe)
    {
        string path = Path.Combine(Path.GetTempPath(), $"ohanami-tinype-{Guid.NewGuid():N}.dll");
        File.WriteAllBytes(path, pe);
        try
        {
            return PeImports.Read(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---------------------------------------------------------------- 読める形

    [Fact]
    public void A_pe_without_import_tables_has_no_imports()
    {
        PeImports.Result r = Read(TinyPe.Create());
        Assert.Empty(r.Static);
        Assert.Empty(r.Delayed);
    }

    [Fact]
    public void A_static_import_is_read_and_lowercased()
    {
        PeImports.Result r = Read(TinyPe.WithStaticImport("WINHTTP.dll"));
        Assert.Equal(["winhttp.dll"], r.Static);
        Assert.Empty(r.Delayed);
    }

    [Fact]
    public void A_delay_load_import_is_read_and_lowercased()
    {
        PeImports.Result r = Read(TinyPe.WithDelayImport("WinInet.dll"));
        Assert.Empty(r.Static);
        Assert.Equal(["wininet.dll"], r.Delayed);
    }

    // ---------------------------------------------------------------- 読めない形は、空にせず例外

    [Fact]
    public void A_file_that_is_not_a_pe_throws()
    {
        byte[] text = System.Text.Encoding.ASCII.GetBytes(new string('x', 600));
        Assert.ThrowsAny<BadImageFormatException>(() => Read(text));
    }

    [Fact]
    public void An_import_table_outside_every_section_throws()
    {
        Assert.Throws<InvalidDataException>(() => Read(TinyPe.Create(importTableRva: 0x5000)));
    }

    [Fact]
    public void A_dll_name_outside_every_section_throws()
    {
        byte[] pe = TinyPe.WithStaticImport("a.dll");
        TinyPe.Put32(pe, TinyPe.FileOffset(TinyPe.StaticTableRva) + 12, 0x5000);
        Assert.Throws<InvalidDataException>(() => Read(pe));
    }

    [Fact]
    public void A_dll_name_without_a_terminator_throws()
    {
        byte[] pe = TinyPe.WithStaticImport("a.dll");
        // 名前を、ファイルの終わりの 16 バイトに、0 を含めずに置く
        int nameRva = TinyPe.SectionRva + TinyPe.SectionSize - 16;
        TinyPe.Put32(pe, TinyPe.FileOffset(TinyPe.StaticTableRva) + 12, nameRva);
        for (int i = 0; i < 16; i++) pe[TinyPe.FileOffset(nameRva) + i] = (byte)'A';
        Assert.Throws<InvalidDataException>(() => Read(pe));
    }

    [Fact]
    public void An_import_table_that_never_ends_before_the_end_of_the_file_throws()
    {
        // セクションの全体を、名前が正しい記述子で埋める(終わりの印の 0 が来ない)
        byte[] pe = TinyPe.Create(importTableRva: TinyPe.StaticTableRva);
        for (int p = TinyPe.FileOffset(TinyPe.StaticTableRva); p + 20 <= pe.Length; p += 20)
        {
            TinyPe.Put32(pe, p + 12, TinyPe.StaticTableRva);   // 名前は、記述子の先頭(0x41 の並びのあとに 0)を指す
            for (int i = 0; i < 12; i++) pe[p + i] = (byte)'A';
        }
        Assert.Throws<InvalidDataException>(() => Read(pe));
    }

    [Fact]
    public void A_delay_load_table_in_the_old_non_rva_format_throws()
    {
        Assert.Throws<InvalidDataException>(() => Read(TinyPe.WithDelayImport("a.dll", attributes: 0)));
    }

    [Fact]
    public void A_delay_load_table_that_never_ends_before_the_end_of_the_file_throws()
    {
        byte[] pe = TinyPe.Create(delayTableRva: TinyPe.DelayTableRva);
        for (int p = TinyPe.FileOffset(TinyPe.DelayTableRva); p + 32 <= pe.Length; p += 32)
        {
            TinyPe.Put32(pe, p, 1);
            TinyPe.Put32(pe, p + 4, TinyPe.StaticTableRva);
        }
        for (int i = 0; i < 12; i++) pe[TinyPe.FileOffset(TinyPe.StaticTableRva) + i] = (byte)'A';
        Assert.Throws<InvalidDataException>(() => Read(pe));
    }

    [Fact]
    public void The_tiny_pe_itself_is_a_valid_pe_for_the_framework_reader()
    {
        // 手で組んだ PE が、.NET の PE の読み取りに通ること(上の「読めない形」の例外が、組み方の誤りで出ていないことの確認)
        using var reader = new PEReader(new MemoryStream(TinyPe.WithStaticImport("a.dll")));
        Assert.NotNull(reader.PEHeaders.PEHeader);
        Assert.Single(reader.PEHeaders.SectionHeaders);
    }
}
