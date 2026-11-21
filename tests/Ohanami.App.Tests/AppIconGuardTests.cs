using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace Ohanami.App.Tests;

/// <summary>
/// アプリのアイコンの入口が、<c>Ohanami.App.csproj</c> の <c>ApplicationIcon</c> の 1 か所だけであることの見張り。
/// 窓の <c>Icon</c> は設定しない(WPF は、<c>Icon</c> の無い窓に、起動した exe のアイコンを使う)。窓ごとに設定すると、アイコンの決め場所が増える。
/// ソースを読んで確かめる(コメントは除く。<see cref="ShellBoundaryGuardTests"/> と同じ流儀)。
/// .ico の中身(画像)は見ない。見るのは目録(先頭 6 バイト + 16 バイト × 枠)だけ。作り直す道具の出力は PC で変わりうるので、道具との突き合わせはしない。
/// </summary>
public sealed class AppIconGuardTests
{
    /// <summary>.ico に入れる枠の大きさ(tools/icon/New-AppIcon.ps1 と同じ)。</summary>
    private static readonly int[] FrameSizes = { 16, 20, 24, 32, 40, 48, 64, 256 };

    private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    /// <summary>窓の Icon の設定(<c>Icon = …</c>、<c>IconProperty</c>)。<c>TrayIcon = …</c> などは、単語の境目で除く。</summary>
    private static readonly Regex WindowIcon = new(@"\bIcon\s*=(?![=>])|\bIconProperty\b", RegexOptions.CultureInvariant);

    internal static IEnumerable<string> IconSettings(string source) =>
        WindowIcon.Matches(ShellBoundaryGuardTests.StripComments(source)).Select(m => m.Value);

    [Fact]
    public void The_csproj_has_exactly_one_application_icon_pointing_at_a_complete_ico()
    {
        string csproj = Path.Combine(ShellBoundaryGuardTests.RepoRoot(), "src", "Ohanami.App", "Ohanami.App.csproj");
        var icons = XDocument.Load(csproj).Descendants().Where(e => e.Name.LocalName == "ApplicationIcon").ToList();
        Assert.True(icons.Count == 1, $"ApplicationIcon は csproj にちょうど 1 つ(今は {icons.Count} 個)");

        string ico = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(csproj)!, icons[0].Value.Trim()));
        Assert.True(File.Exists(ico), "ApplicationIcon の指す .ico が無い: " + ico);
        Assert.Equal(Path.Combine(ShellBoundaryGuardTests.RepoRoot(), "assets", "icon", "icon.ico"), ico);

        string? problem = CheckDirectory(File.ReadAllBytes(ico));
        Assert.True(problem is null, "icon.ico の目録がおかしい: " + problem);
    }

    /// <summary>.ico の目録を確かめる。問題が無ければ null。枠は全部 PNG で 32bpp、大きさは <see cref="FrameSizes"/> の順。</summary>
    internal static string? CheckDirectory(byte[] ico)
    {
        if (ico.Length < 6) return "6 バイトに満たない";
        ushort reserved = BitConverter.ToUInt16(ico, 0), type = BitConverter.ToUInt16(ico, 2), count = BitConverter.ToUInt16(ico, 4);
        if (reserved != 0 || type != 1) return $"先頭が .ico ではない(reserved={reserved}, type={type})";
        if (count != FrameSizes.Length) return $"枠の数が {FrameSizes.Length} ではない: {count}";
        if (ico.Length < 6 + 16 * count) return "目録が途中で切れている";
        for (int i = 0; i < count; i++)
        {
            int e = 6 + 16 * i;
            int width = ico[e] == 0 ? 256 : ico[e], height = ico[e + 1] == 0 ? 256 : ico[e + 1];
            ushort planes = BitConverter.ToUInt16(ico, e + 4), bits = BitConverter.ToUInt16(ico, e + 6);
            uint size = BitConverter.ToUInt32(ico, e + 8), offset = BitConverter.ToUInt32(ico, e + 12);
            if (width != FrameSizes[i] || height != FrameSizes[i]) return $"{i} 番目の枠が {FrameSizes[i]} 四方ではない: {width}x{height}";
            if (bits != 32) return $"{FrameSizes[i]} の枠が 32bpp ではない: {bits}";
            if (planes != 1) return $"{FrameSizes[i]} の枠の planes が 1 ではない: {planes}";
            if ((long)offset + size > ico.Length) return $"{FrameSizes[i]} の枠が、ファイルの外に出ている";
            // 枠は全部 PNG(先頭 8 バイトの印)
            if (size < 8 || !ico.AsSpan((int)offset, 8).SequenceEqual(PngSignature)) return $"{FrameSizes[i]} の枠が PNG ではない";
        }
        return null;
    }

    [Fact]
    public void The_app_source_sets_no_window_icon()
    {
        string src = Path.Combine(ShellBoundaryGuardTests.RepoRoot(), "src", "Ohanami.App");
        var found = new List<string>();
        int scanned = 0;
        foreach (string file in Directory.GetFiles(src, "*.cs", SearchOption.AllDirectories).Where(f => !ShellBoundaryGuardTests.IsGenerated(f)))
        {
            scanned++;
            foreach (string hit in IconSettings(File.ReadAllText(file))) found.Add($"{Path.GetFileName(file)}: {hit}");
        }

        Assert.True(scanned >= 20, $"ソースを読めていない(読んだのは {scanned} 個)");
        Assert.True(found.Count == 0, "窓の Icon を設定している(アイコンは csproj の ApplicationIcon だけで決める):\n" + string.Join("\n", found));
    }

    [Theory]
    [InlineData("window.Icon = frame;", 1)]
    [InlineData("var w = new Foo { Icon = frame };", 1)]
    [InlineData("w.SetValue(Window.IconProperty, frame);", 1)]
    [InlineData("// window.Icon = frame;(コメントは除く)", 0)]
    [InlineData("var tray = new Tray { TrayIcon = x };", 0)]       // 単語の境目
    [InlineData("bool same = Icon == other;", 0)]                  // 比較
    [InlineData("int iconSize = 16;", 0)]
    public void The_detector_finds_what_it_claims(string source, int expected)
    {
        Assert.Equal(expected, IconSettings(source).Count());
    }

    [Fact]
    public void The_directory_check_accepts_a_good_ico_and_rejects_broken_ones()
    {
        Assert.Null(CheckDirectory(Build(FrameSizes, 32)));
        Assert.NotNull(CheckDirectory(Build(FrameSizes.Take(7).ToArray(), 32)));     // 枠が足りない
        Assert.NotNull(CheckDirectory(Build(FrameSizes, 24)));                       // 32bpp ではない
        Assert.NotNull(CheckDirectory(Build(FrameSizes.Reverse().ToArray(), 32)));   // 大きさの順が違う
        Assert.NotNull(CheckDirectory(new byte[] { 0, 0, 2, 0, 8, 0 }));            // .cur
    }

    /// <summary>目録だけの本物らしい .ico を作る(中身は、PNG の印だけの小さな枠)。</summary>
    private static byte[] Build(int[] sizes, ushort bits)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)sizes.Length);
        int offset = 6 + 16 * sizes.Length;
        foreach (int s in sizes)
        {
            byte dim = (byte)(s >= 256 ? 0 : s);
            w.Write(dim); w.Write(dim); w.Write((byte)0); w.Write((byte)0);
            w.Write((ushort)1); w.Write(bits); w.Write(8u); w.Write((uint)offset);
            offset += 8;
        }
        foreach (int _ in sizes) w.Write(PngSignature);
        w.Flush();
        return ms.ToArray();
    }
}
