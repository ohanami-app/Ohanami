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

    [Fact]
    public void Main_keeps_the_flag_set_with_an_error_mode_keeper_that_lives_until_the_end_of_Main()
    {
        string program = File.ReadAllText(Path.Combine(ShellBoundaryGuardTests.RepoRoot(), "src", "Ohanami.App", "Program.cs"));
        string code = ShellBoundaryGuardTests.StripComments(program);

        // 1 つだけ、using var で(Main の終わりまで生きて、終わるときに止まる)、ログを作った直後に始める(ADR 0053)
        Assert.Equal(1, CountOf(code, "new ErrorModeKeeper("));
        Assert.Matches(@"\busing\s+var\s+\w+\s*=\s*new\s+ErrorModeKeeper\s*\(\s*log\s*\)\s*;", code);
        int log = code.IndexOf("new FileCoreLog(", StringComparison.Ordinal);
        int keeper = code.IndexOf("new ErrorModeKeeper(", StringComparison.Ordinal);
        Assert.True(log > 0 && keeper > log, "ErrorModeKeeper を、ログを作る前に始めている");
        // 窓・ダイアログ・子の起動より前(モーダルの間も立て直す)
        foreach (string later in new[] { "new Application", "StartupGate.Run(", "application.Run(" })
            Assert.True(code.IndexOf(later, StringComparison.Ordinal) > keeper, later + " が、定期的な立て直しを始める前にある");
        // Main の外(別のメソッドや、ローカル関数)で始めない: Main の本体の中にある
        int main = code.IndexOf("public static int Main()", StringComparison.Ordinal);
        Assert.True(main > 0 && keeper > main, "ErrorModeKeeper が Main の中にない");
    }

    private static int CountOf(string text, string needle)
    {
        int n = 0, i = 0;
        while ((i = text.IndexOf(needle, i, StringComparison.Ordinal)) >= 0) { n++; i += needle.Length; }
        return n;
    }
}
