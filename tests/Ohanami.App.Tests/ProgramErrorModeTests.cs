using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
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

        // 1 つだけ、Main の本体と同じ深さの using var で(Main の終わりまで生きて、終わるときに止まる)、ログを作った直後に始める(ADR 0053)
        Assert.Empty(KeeperProblems(code));
        int log = code.IndexOf("new FileCoreLog(", StringComparison.Ordinal);
        int keeper = code.IndexOf("new ErrorModeKeeper(", StringComparison.Ordinal);
        Assert.True(log > 0 && keeper > log, "ErrorModeKeeper を、ログを作る前に始めている");
        // 窓・ダイアログ・子の起動より前(モーダルの間も立て直す)
        foreach (string later in new[] { "new Application", "StartupGate.Run(", "application.Run(" })
            Assert.True(code.IndexOf(later, StringComparison.Ordinal) > keeper, later + " が、定期的な立て直しを始める前にある");
    }

    [Theory]
    [InlineData("public static int Main() { var log = new L(); using var k = new ErrorModeKeeper(log); return 0; }", true)]
    [InlineData("public static int Main() { var log = new L(); { using var k = new ErrorModeKeeper(log); } return 0; }", false)]                         // 入れ子のブロック(ブロックの終わりで止まる)
    [InlineData("public static int Main() { var log = new L(); if (a) { using var k = new ErrorModeKeeper(log); } return 0; }", false)]                // 条件の中
    [InlineData("public static int Main() { var log = new L(); try { using var k = new ErrorModeKeeper(log); } finally { } return 0; }", false)]       // try の中
    [InlineData("public static int Main() { var log = new L(); static void Local(L log) { using var k = new ErrorModeKeeper(log); } return 0; }", false)]  // ローカル関数の中
    [InlineData("public static int Main() { var log = new L(); var k = new ErrorModeKeeper(log); return 0; }", false)]                                  // using が無い
    [InlineData("public static int Main() { var log = new L(); using (var k = new ErrorModeKeeper(log)) { } return 0; }", false)]                       // using 文(var の形でない)
    [InlineData("public static int Main() { var log = new L(); using var k = new ErrorModeKeeper(log); using var j = new ErrorModeKeeper(log); return 0; }", false)]   // 2 つ
    [InlineData("public static int Main() { var log = new L(); return 0; } static void Other(L log) { using var k = new ErrorModeKeeper(log); }", false)]       // Main の外
    [InlineData("static void Other(L log) { using var k = new ErrorModeKeeper(log); }", false)]                                                          // Main が無い
    public void The_keeper_check_detects_what_it_claims(string code, bool expectOk)
    {
        Assert.Equal(expectOk, KeeperProblems(code).Count == 0);
    }

    /// <summary>ErrorModeKeeper の始め方の問題(空なら無し): ちょうど 1 つ、<c>using var x = new ErrorModeKeeper(log);</c> の形で、<c>Main</c> の本体と同じ深さ(入れ子のブロックや、ローカル関数の中でない)。</summary>
    private static List<string> KeeperProblems(string code)
    {
        var problems = new List<string>();
        if (CountOf(code, "new ErrorModeKeeper(") != 1) problems.Add("new ErrorModeKeeper( が、ちょうど 1 つでない");
        if (!Regex.IsMatch(code, @"\busing\s+var\s+\w+\s*=\s*new\s+ErrorModeKeeper\s*\(\s*log\s*\)\s*;")) problems.Add("using var x = new ErrorModeKeeper(log); の形でない");
        int main = code.IndexOf("public static int Main()", StringComparison.Ordinal);
        int keeper = code.IndexOf("new ErrorModeKeeper(", StringComparison.Ordinal);
        if (main < 0) { problems.Add("Main が見つからない"); return problems; }
        if (keeper < main) { problems.Add("ErrorModeKeeper が Main の中にない"); return problems; }
        int open = code.IndexOf('{', main);
        int depth = 0;
        for (int i = open; i < keeper; i++)
        {
            if (code[i] == '{') depth++;
            else if (code[i] == '}') depth--;
            if (depth == 0) { problems.Add("ErrorModeKeeper が Main の本体の外にある(Main の閉じ括弧のあと)"); return problems; }
        }
        if (depth != 1) problems.Add($"ErrorModeKeeper が Main の本体と同じ深さにない(深さ {depth}。入れ子のブロックの終わりで止まる)");
        return problems;
    }

    private static int CountOf(string text, string needle)
    {
        int n = 0, i = 0;
        while ((i = text.IndexOf(needle, i, StringComparison.Ordinal)) >= 0) { n++; i += needle.Length; }
        return n;
    }
}
