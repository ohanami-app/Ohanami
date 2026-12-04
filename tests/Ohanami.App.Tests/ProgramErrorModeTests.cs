using System;
using System.IO;
using System.Linq;
using Xunit;

namespace Ohanami.App.Tests;

/// <summary>
/// 起動の最初に、Windows のエラー報告を止めていること(ADR 0053)を、ソースを読んで見張る。
/// 子プロセス(llama-server)は、起動した側のエラーモードを引き継ぐので、何かを起動するより前、つまり <c>Main</c> の最初の文で呼ぶ。
/// この 1 行を消す・後ろへ動かしても、部品のテストは落ちない。
/// </summary>
public sealed class ProgramErrorModeTests
{
    [Fact]
    public void Main_starts_by_stopping_the_windows_error_reporting_before_anything_else()
    {
        string program = File.ReadAllText(Path.Combine(ShellBoundaryGuardTests.RepoRoot(), "src", "Ohanami.App", "Program.cs"));

        int main = program.IndexOf("public static int Main()", StringComparison.Ordinal);
        Assert.True(main > 0, "Program.Main が見つからない");
        int open = program.IndexOf('{', main);
        string firstStatement = program[(open + 1)..]
            .Split('\n').Select(l => l.Trim()).First(l => l.Length > 0 && !l.StartsWith("//", StringComparison.Ordinal));

        Assert.Contains("WindowsErrorReporting.Disable()", firstStatement, StringComparison.Ordinal);
        Assert.Equal(1, CountOf(program, "WindowsErrorReporting.Disable("));
        // 場所を決める・単一インスタンス・ログ・窓より前
        int disable = program.IndexOf("WindowsErrorReporting.Disable(", StringComparison.Ordinal);
        foreach (string later in new[] { "AppPaths.ResolveDefault(", "SingleInstance.Acquire(", "new FileCoreLog(", "new Application", "StartupGate.Run(" })
            Assert.True(program.IndexOf(later, StringComparison.Ordinal) > disable, later + " が、エラー報告を止める前にある");
    }

    private static int CountOf(string text, string needle)
    {
        int n = 0, i = 0;
        while ((i = text.IndexOf(needle, i, StringComparison.Ordinal)) >= 0) { n++; i += needle.Length; }
        return n;
    }
}
