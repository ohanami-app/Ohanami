using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace Ohanami.Core.Tests.Embedding.Child;

/// <summary>
/// 画像の埋め込みの子プロセス(src/Ohanami.Embedder。ADR 0056)の作りを、ソースと csproj を読んで見張る。部品のテストは、この 1 行や 1 項目が消えても落ちない。
/// </summary>
public sealed class EmbedderGuardTests
{
    private static string EmbedderDir => Path.Combine(RepoPaths.Root, "src", "Ohanami.Embedder");

    [Fact]
    public void Main_starts_by_stopping_the_windows_error_reporting_before_anything_else()
    {
        // 落ちた子が、Windows のエラー報告の画面で止まらないように(ADR 0053)。子は、アプリとは別のプロセスなので、アプリの分とは別に要る
        string main = File.ReadAllText(Path.Combine(EmbedderDir, "EmbedderMain.cs"));

        int start = main.IndexOf("public static async Task<int> Main(string[] args)", StringComparison.Ordinal);
        Assert.True(start > 0, "Main が見つからない");
        int open = main.IndexOf('{', start);
        string firstStatement = main[(open + 1)..].Split('\n').Select(l => l.Trim()).First(l => l.Length > 0 && !l.StartsWith("//", StringComparison.Ordinal));

        Assert.Contains("WindowsErrorReporting.Disable()", firstStatement, StringComparison.Ordinal);
        Assert.Equal(1, main.Split("WindowsErrorReporting.Disable(").Length - 1);
        Assert.True(main.IndexOf("EmbedChildEntry.RunAsync(", StringComparison.Ordinal) > main.IndexOf("WindowsErrorReporting.Disable(", StringComparison.Ordinal));
    }

    [Fact]
    public void The_embedder_has_only_the_main_file_and_no_other_source()
    {
        // 中身は Core の EmbedChildEntry(テストできる所)。ここに足していくと、テストの外に処理が増える
        string[] sources = Directory.GetFiles(EmbedderDir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                     && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetFileName).ToArray()!;
        Assert.Equal(["EmbedderMain.cs"], sources);
    }

    [Fact]
    public void The_embedder_csproj_has_no_windows_target_no_ui_switch_and_no_package_and_refers_only_to_core()
    {
        var doc = XDocument.Load(Path.Combine(EmbedderDir, "Ohanami.Embedder.csproj"));
        foreach (string tfm in doc.Descendants().Where(e => e.Name.LocalName is "TargetFramework" or "TargetFrameworks").Select(e => e.Value.Trim()))
            Assert.DoesNotContain("-windows", tfm, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(doc.Descendants(), e => e.Name.LocalName is "UseWPF" or "UseWindowsForms" or "UseWinUI" or "EnableWindowsTargeting");
        Assert.DoesNotContain(doc.Descendants(), e => e.Name.LocalName is "PackageReference" or "FrameworkReference" or "Reference");
        string[] projects = doc.Descendants().Where(e => e.Name.LocalName == "ProjectReference").Select(e => (string?)e.Attribute("Include") ?? "").ToArray();
        Assert.Equal([@"..\Ohanami.Core\Ohanami.Core.csproj"], projects);
        // 子は framework-dependent(アプリと同じ .NET を使う)。self-contained にすると、フォルダに .NET がもう 1 つ入る
        Assert.Equal("false", doc.Descendants().Single(e => e.Name.LocalName == "SelfContained").Value);
    }
}
