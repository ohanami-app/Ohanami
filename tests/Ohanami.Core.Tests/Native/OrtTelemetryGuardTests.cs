using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace Ohanami.Core.Tests;

/// <summary>
/// ORT(ONNX Runtime)の診断イベントを止める作り(ADR 0053)の見張り。2 つ。
/// <list type="number">
/// <item>同梱する ORT のネイティブ DLL(<c>onnxruntime*.dll</c> と <c>DirectML.dll</c>)が、ネットワークの DLL(winhttp・wininet・ws2_32・wsock32・urlmon・webio)を、
///   静的なインポート表にも、遅延読み込みのインポート表にも持たないこと。今の DLL は持たない。それでも見張るのは、ORT の NuGet の <c>Privacy.md</c> が、公式ビルドは
///   診断データを 1DS(Microsoft の送信の部品。ネットワークで直接送る)でも出せると書いているため。版を上げたり自前でビルドしたりして、
///   そういう DLL が入ったら、ここで落ちる。</item>
/// <item>製品のコードが、ORT の環境とセッションを <c>OrtSessions</c> の 1 か所からだけ作ること(診断イベントを止める呼び出しを、通らずに済ませる道を作らない)。</item>
/// </list>
/// 見張れない範囲: 実行中に <c>LoadLibrary("名前")</c> で読む DLL(名前が文字列の中にしか無い)、DLL が読む別の DLL の中身(OS の DLL は見ない)。
/// DLL は、テストの実行ファイルの隣(アプリの実行ファイルの隣と同じ、NuGet が置く場所)から読む。
/// </summary>
public sealed class OrtTelemetryGuardTests
{
    /// <summary>ネットワークの通信を担う DLL(拡張子なし・小文字)。</summary>
    private static readonly string[] ForbiddenImports = ["winhttp", "wininet", "ws2_32", "wsock32", "urlmon", "webio"];

    internal static IEnumerable<string> Forbidden(IEnumerable<string> importedDlls) =>
        importedDlls.Where(n => ForbiddenImports.Contains(Path.GetFileNameWithoutExtension(n).ToLowerInvariant(), StringComparer.Ordinal));

    /// <summary>同梱する ORT のネイティブ DLL。<c>onnxruntime.dll</c> が無ければ(見張る物が無いまま通らないように)例外。DirectML.dll は、あれば足す。</summary>
    private static List<string> BundledOrtDlls()
    {
        string dir = AppContext.BaseDirectory;
        List<string> files = [.. Directory.GetFiles(dir, "onnxruntime*.dll")];
        string directMl = Path.Combine(dir, "DirectML.dll");
        if (File.Exists(directMl)) files.Add(directMl);
        Assert.True(files.Any(f => Path.GetFileName(f).Equals("onnxruntime.dll", StringComparison.OrdinalIgnoreCase)), $"onnxruntime.dll が見つからない(探した場所: {dir})");
        return files;
    }

    [Fact]
    public void The_bundled_ort_native_dlls_import_no_network_dll_statically_or_delay_loaded()
    {
        var violations = new List<string>();
        foreach (string file in BundledOrtDlls())
        {
            PeImports.Result imports = PeImports.Read(file);
            foreach (string name in Forbidden(imports.Static)) violations.Add($"{Path.GetFileName(file)}: {name}(静的なインポート)");
            foreach (string name in Forbidden(imports.Delayed)) violations.Add($"{Path.GetFileName(file)}: {name}(遅延読み込みのインポート)");
        }

        Assert.True(violations.Count == 0,
            "同梱の ORT の DLL が、ネットワークの DLL を読み込む形になっている(約束: ネットワークに出るのは、モデルのファイルを取るときだけ)。ORT の版や、ビルドの種類を確かめる(ADR 0053):\n"
            + string.Join("\n", violations));
    }

    [Fact]
    public void The_import_reader_sees_static_and_delay_loaded_imports_of_real_dlls()
    {
        // 何も読めないまま「違反なし」で通ることを防ぐ: 静的なインポートは onnxruntime.dll が kernel32.dll を必ず持つ。
        PeImports.Result ort = PeImports.Read(Path.Combine(AppContext.BaseDirectory, "onnxruntime.dll"));
        Assert.Contains("kernel32.dll", ort.Static);

        // 遅延読み込みの表は、テストの隣の DLL のどれかが持っていれば読めている(どの DLL が持つかは、版によって変わる)
        int delayedTotal = Directory.GetFiles(AppContext.BaseDirectory, "*.dll").Sum(f => PeImports.Read(f).Delayed.Count);
        Assert.True(delayedTotal > 0, "遅延読み込みのインポートを持つ DLL が 1 つも読めなかった(読み取りの不具合の疑い)");
    }

    [Theory]
    [InlineData("kernel32.dll", false)]
    [InlineData("WINHTTP.dll", true)]
    [InlineData("wininet.dll", true)]
    [InlineData("WS2_32.DLL", true)]
    [InlineData("wsock32.dll", true)]
    [InlineData("urlmon.dll", true)]
    [InlineData("webio.dll", true)]
    [InlineData("dxgi.dll", false)]
    [InlineData("d3d12.dll", false)]
    [InlineData("directml.dll", false)]
    public void The_forbidden_list_matches_by_name_regardless_of_case(string imported, bool forbidden) =>
        Assert.Equal(forbidden, Forbidden([imported]).Any());

    // ---------------------------------------------------------------- ORT の環境とセッションを作る口

    /// <summary>ORT の環境・セッション・オプションを作る式。診断イベントを止める呼び出しを含む <c>OrtSessions</c> のファイルだけが書いてよい。</summary>
    private const string EnvironmentCreation = @"\bOrtEnv\s*\.\s*(Instance|CreateInstanceWithOptions)\b|\bnew\s+InferenceSession\s*\(|\bnew\s+SessionOptions\b";

    private static List<(string File, string Code)> ProductSources()
    {
        string src = Path.Combine(RepoPaths.Root, "src");
        string sep = Path.DirectorySeparatorChar.ToString();
        List<(string, string)> sources = [.. Directory.GetFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{sep}obj{sep}", StringComparison.OrdinalIgnoreCase) && !f.Contains($"{sep}bin{sep}", StringComparison.OrdinalIgnoreCase))
            .Select(f => (Path.GetFileName(f), CommentStripper.StripCSharp(File.ReadAllText(f))))];
        Assert.True(sources.Count >= 100, $"ソースを読めていない(読んだのは {sources.Count} 個)");
        return sources;
    }

    [Fact]
    public void Only_OrtSessions_creates_the_ort_environment_and_sessions_and_it_turns_the_telemetry_off()
    {
        List<(string File, string Code)> sources = ProductSources();

        string[] creators = [.. sources.Where(s => Regex.IsMatch(s.Code, EnvironmentCreation)).Select(s => s.File).Distinct()];
        Assert.True(creators.SequenceEqual(["OrtSessions.cs"]),
            "ORT の環境・セッションを OrtSessions.cs の外で作っている(診断イベントを止める呼び出し EnsureEnv を通らない): " + string.Join(", ", creators));

        string ortSessions = sources.Single(s => s.File == "OrtSessions.cs").Code;
        Assert.Matches(@"\.DisableTelemetryEvents\s*\(\s*\)", ortSessions);
        // セッションのオプションを作る口(NewOptions)が、EnsureEnv を呼んでから作る(どのセッションも、止めたあとの環境で作られる)
        Assert.Matches(@"NewOptions\s*\(\s*int\s+threads\s*\)\s*\{\s*EnsureEnv\s*\(\s*\)\s*;", ortSessions);
        // ほかのファイルは、環境が要るときも EnsureEnv を使う
        Assert.DoesNotContain(sources.Where(s => s.File != "OrtSessions.cs"), s => Regex.IsMatch(s.Code, @"\bOrtEnv\b\s*\.\s*Instance"));
    }

    [Fact]
    public void EnsureEnv_returns_the_one_process_wide_environment_every_time()
    {
        // 診断イベントを止める呼び出し(DisableTelemetryEvents)は、環境ができたあとに 1 回通る。2 回目以降も例外にならず、同じ環境を返す。
        // 止まったかどうか(ETW に出ないこと)は、テストの中からは見えない。測り方と結果は ADR 0053。
        var first = Ohanami.Core.Embedding.OrtSessions.EnsureEnv();
        Assert.Same(first, Ohanami.Core.Embedding.OrtSessions.EnsureEnv());
    }

    [Theory]
    [InlineData("var e = OrtEnv.Instance();", true)]
    [InlineData("var e = OrtEnv . Instance ();", true)]
    [InlineData("OrtEnv.CreateInstanceWithOptions(ref o);", true)]
    [InlineData("new InferenceSession(path, so)", true)]
    [InlineData("using var so = new SessionOptions();", true)]
    [InlineData("var e = OrtSessions.EnsureEnv();", false)]
    [InlineData("OrtSessions.OpenImageCuda(path)", false)]
    public void The_creation_pattern_finds_what_it_must(string code, bool expected) =>
        Assert.Equal(expected, Regex.IsMatch(code, EnvironmentCreation));
}
