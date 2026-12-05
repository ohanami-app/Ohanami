using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace Ohanami.Core.Tests;

/// <summary>
/// 子プロセスを、<c>ChildProcessLauncher</c>(起こす直前に、Windows のエラー報告を止める旗を立て直す。ADR 0053)の 1 か所からだけ起こすことの見張り。
/// ソースを読んで(コメントは除く)、次を確かめる。
/// <list type="number">
/// <item><c>src/Ohanami.Core</c> で、子を起こす書き方(<c>ProcessStartInfo</c>・<c>Process.Start</c>・<c>new Process</c>・型を書かない <c>Process p = new()</c>・<c>StartInfo</c>・
///   <c>using static</c> や別名・<c>CreateProcess</c>/<c>ShellExecute</c> の P/Invoke)を使ってよいファイルは、<c>ChildProcessLauncher.cs</c> だけ。</item>
/// <item>子を起こす 5 つの場所(llama-server の起動・<c>--list-devices</c>・<c>--version</c>、画像の埋め込みの子の起動・<c>--list-gpu</c>)が、<c>ChildProcessLauncher.Start(</c> を呼ぶ。</item>
/// <item><c>ChildProcessLauncher.cs</c> の中で、立て直しが <c>Process.Start</c> より前にある。</item>
/// </list>
/// 見張れない範囲: <c>src/Ohanami.Core</c> の外(App は <c>ShellBoundaryGuardTests</c> が <c>Process.Start</c> を禁じる。<c>tools/</c> は手元専用の道具で、対象にしない)、リフレクションや <c>LoadLibrary</c> のような、名前を書かない起こし方、
/// 別の部品が起こす子(シェルが開く別のアプリなど)。
/// </summary>
public sealed class ChildProcessLauncherGuardTests
{
    private const string LauncherFile = "ChildProcessLauncher.cs";

    /// <summary>子の起こし方。<c>ChildProcessLauncher.cs</c> の外では禁じる。</summary>
    private static readonly (string Name, string Pattern)[] Launching =
    [
        ("ProcessStartInfo", @"\bProcessStartInfo\b"),
        ("Process.Start", @"\bProcess\s*\.\s*Start\b"),
        ("new Process", @"\bnew\s+(?:System\s*\.\s*Diagnostics\s*\.\s*)?Process\b"),
        ("Process x = new(...)", @"\bProcess\s+\w+\s*=\s*new\s*\("),       // 目的の型が決まる new()
        ("StartInfo", @"\bStartInfo\b"),                                    // p.StartInfo = new() { ... } のように、型の名前を書かずに組む
        ("using static ...Process", @"\busing\s+static\s+System\s*\.\s*Diagnostics\s*\.\s*Process\b"),   // Start(...) だけで起こせる
        ("using 別名 = ...Process", @"\busing\s+\w+\s*=\s*System\s*\.\s*Diagnostics\s*\.\s*Process\w*\b"),   // 別名で起こせる
        ("CreateProcess / ShellExecute", @"\b(?:CreateProcess|ShellExecute)\w*\b"),   // P/Invoke
    ];

    /// <summary>子を起こす場所のファイル(どれも <c>ChildProcessLauncher.Start(</c> を呼ぶ)。</summary>
    private static readonly string[] Launchers =
        ["LlamaServer.cs", "LlamaServerDevices.cs", "VlmVerifier.cs", "EmbedChildProcess.cs", "ChildEmbedder.cs"];

    internal static List<string> LaunchViolations(IReadOnlyList<(string File, string Code)> sources)
    {
        var violations = new List<string>();
        foreach ((string file, string code) in sources)
        {
            if (file == LauncherFile) continue;
            foreach ((string name, string pattern) in Launching)
            {
                if (Regex.IsMatch(code, pattern)) violations.Add($"{file}: {LauncherFile} の外で、子を起こす書き方({name})");
            }
        }
        return violations;
    }

    private static List<(string File, string Code)> CoreSources()
    {
        string src = Path.Combine(RepoPaths.Root, "src", "Ohanami.Core");
        string sep = Path.DirectorySeparatorChar.ToString();
        List<(string, string)> sources = [.. Directory.GetFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{sep}obj{sep}", StringComparison.OrdinalIgnoreCase) && !f.Contains($"{sep}bin{sep}", StringComparison.OrdinalIgnoreCase))
            .Select(f => (Path.GetFileName(f), CommentStripper.StripCSharp(File.ReadAllText(f))))];
        Assert.True(sources.Count >= 100, $"ソースを読めていない(読んだのは {sources.Count} 個)");
        Assert.Equal(sources.Count, sources.Select(s => s.Item1).Distinct().Count());   // ファイル名で見分けるので、同じ名前が 2 つあってはいけない
        return sources;
    }

    [Fact]
    public void Only_ChildProcessLauncher_starts_child_processes_in_Core()
    {
        List<(string File, string Code)> sources = CoreSources();
        Assert.Contains(sources, s => s.File == LauncherFile);

        List<string> violations = LaunchViolations(sources);
        Assert.True(violations.Count == 0,
            "子プロセスを、起こす直前の旗の立て直し(ChildProcessLauncher.Start)を通らずに起こせる書き方がある(ADR 0053):\n" + string.Join("\n", violations));
    }

    [Fact]
    public void Every_place_that_starts_a_child_calls_ChildProcessLauncher()
    {
        List<(string File, string Code)> sources = CoreSources();
        foreach (string file in Launchers)
        {
            (string File, string Code) source = Assert.Single(sources, s => s.File == file);
            Assert.True(Regex.IsMatch(source.Code, @"\bChildProcessLauncher\s*\.\s*Start\s*\("), $"{file} が、ChildProcessLauncher.Start を呼んでいない(子を起こす場所のはず)");
        }
    }

    [Fact]
    public void ChildProcessLauncher_sets_the_flag_again_before_it_starts_the_process()
    {
        string code = CoreSources().Single(s => s.File == LauncherFile).Code;

        int reapply = code.IndexOf("reapply()", StringComparison.Ordinal);
        int start = Regex.Match(code, @"\bProcess\s*\.\s*Start\s*\(").Index;
        Assert.True(reapply >= 0, "立て直し(reapply())の呼び出しが見つからない(見張りの書き方が古い)");
        Assert.True(Regex.IsMatch(code, @"\bProcess\s*\.\s*Start\s*\("), "Process.Start が見つからない(見張りの書き方が古い)");
        Assert.True(reapply < start, "立て直しが Process.Start より後にある(起こしたあとに立て直しても、子には間に合わない)");
        // 製品の入口は、本物の立て直し(WindowsErrorReporting.Reapply)を渡す
        Assert.Matches(@"Start\s*\(\s*exePath\s*,\s*arguments\s*,\s*environment\s*,\s*log\s*,\s*WindowsErrorReporting\s*\.\s*Reapply\s*\)", code);
    }

    // ---------------------------------------------------------------- 見張りが、すり抜ける書き方を捕まえること(例)

    private static List<string> Violations(string file, string code) => LaunchViolations([(file, CommentStripper.StripCSharp(code))]);

    [Theory]
    [InlineData("var psi = new ProcessStartInfo { FileName = exe };")]
    [InlineData("var psi = new System.Diagnostics.ProcessStartInfo();")]
    [InlineData("using Process p = Process.Start(psi)!;")]
    [InlineData("var p = System.Diagnostics.Process.Start(psi);")]
    [InlineData("var p = Process . Start(psi);")]
    [InlineData("var p = new Process { StartInfo = psi };")]
    [InlineData("Process p = new(); p.StartInfo = new() { FileName = exe }; p.Start();")]               // 型の名前を書かない組み方
    [InlineData("var p = new System.Diagnostics.Process(); p.Start();")]
    [InlineData("p.StartInfo.FileName = exe;")]
    [InlineData("using static System.Diagnostics.Process;")]
    [InlineData("using P = System.Diagnostics.Process;")]
    [InlineData("using PSI = System.Diagnostics.ProcessStartInfo;")]
    [InlineData("[DllImport(\"kernel32.dll\")] static extern bool CreateProcessW(string app);")]
    [InlineData("ShellExecuteEx(ref info);")]
    public void A_start_outside_the_launcher_is_reported(string code)
    {
        Assert.NotEmpty(Violations("Elsewhere.cs", code));
    }

    [Theory]
    [InlineData("// Process.Start(psi) は使わない")]
    [InlineData("/* new ProcessStartInfo() */ int a = 1;")]
    [InlineData("using Process p = ChildProcessLauncher.Start(exe, [\"--version\"], null, log);")]
    [InlineData("Process.GetProcessById(pid).Kill();")]
    [InlineData("process.Kill(entireProcessTree: true);")]
    [InlineData("Process[] all = Process.GetProcessesByName(\"x\");")]
    [InlineData("using Process owner = Process.GetCurrentProcess();")]
    [InlineData("var info = new ChildStartInfo();")]
    public void Ordinary_process_code_and_comments_are_not_reported(string code)
    {
        Assert.Empty(Violations("Elsewhere.cs", code));
    }

    [Fact]
    public void The_launcher_file_itself_is_allowed()
    {
        Assert.Empty(LaunchViolations([(LauncherFile, "var psi = new ProcessStartInfo(); Process.Start(psi);")]));
    }
}
