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
/// <item>製品のコードが、ORT の環境・オプション・セッションを <c>OrtSessions</c> の 1 か所からだけ作ること(診断イベントを止める呼び出しを、通らずに済ませる道を作らない)。
///   ORT の名前空間を使ってよいファイルの一覧を決め、<c>OrtSessions.cs</c> の外では ORT の環境・オプションの型と、セッションを作る書き方を禁じる。</item>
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

    /// <summary>同梱する ORT のネイティブ DLL と DirectML.dll。どちらかが無ければ(見張る物が無いまま通らないように)落ちる。</summary>
    private static List<string> BundledOrtDlls()
    {
        string dir = AppContext.BaseDirectory;
        List<string> files = [.. Directory.GetFiles(dir, "onnxruntime*.dll")];
        string directMl = Path.Combine(dir, "DirectML.dll");
        Assert.True(File.Exists(directMl), $"DirectML.dll が見つからない(探した場所: {dir})");
        files.Add(directMl);
        Assert.True(files.Any(f => Path.GetFileName(f).Equals("onnxruntime.dll", StringComparison.OrdinalIgnoreCase)), $"onnxruntime.dll が見つからない(探した場所: {dir})");
        return files;
    }

    /// <summary>DLL のファイルごとに、禁じた DLL を読み込む形(静的・遅延読み込み)になっていれば、その説明を返す。</summary>
    internal static List<string> ImportViolations(IEnumerable<string> files)
    {
        var violations = new List<string>();
        foreach (string file in files)
        {
            PeImports.Result imports = PeImports.Read(file);
            foreach (string name in Forbidden(imports.Static)) violations.Add($"{Path.GetFileName(file)}: {name}(静的なインポート)");
            foreach (string name in Forbidden(imports.Delayed)) violations.Add($"{Path.GetFileName(file)}: {name}(遅延読み込みのインポート)");
        }
        return violations;
    }

    [Fact]
    public void The_bundled_ort_native_dlls_import_no_network_dll_statically_or_delay_loaded()
    {
        List<string> violations = ImportViolations(BundledOrtDlls());

        Assert.True(violations.Count == 0,
            "同梱の ORT の DLL が、ネットワークの DLL を読み込む形になっている(約束: ネットワークに出るのは、モデルのファイルを取るときだけ)。ORT の版や、ビルドの種類を確かめる(ADR 0053):\n"
            + string.Join("\n", violations));
    }

    [Fact]
    public void The_guard_reports_a_real_os_dll_that_imports_network_dlls()
    {
        // 「禁じた DLL が入っていたら落ちる」ことの通し(実物): winhttp.dll は、通信の DLL(ws2_32・webio)を静的に読む。
        // OS の版で中身は変わりうるので、見つかるものの名前は固定せず、1 つ以上あることだけを確かめる。
        List<string> violations = ImportViolations([Path.Combine(Environment.SystemDirectory, "winhttp.dll")]);
        Assert.NotEmpty(violations);
        Assert.All(violations, v => Assert.StartsWith("winhttp.dll: ", v));
    }

    [Fact]
    public void The_guard_reports_forbidden_imports_in_hand_made_dlls_static_and_delay_loaded()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ohanami-guard-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string staticDll = Path.Combine(dir, "static.dll"), delayDll = Path.Combine(dir, "delay.dll"), cleanDll = Path.Combine(dir, "clean.dll");
            File.WriteAllBytes(staticDll, TinyPe.WithStaticImport("WS2_32.dll"));
            File.WriteAllBytes(delayDll, TinyPe.WithDelayImport("wininet.dll"));
            File.WriteAllBytes(cleanDll, TinyPe.WithStaticImport("kernel32.dll"));

            Assert.Equal(["static.dll: ws2_32.dll(静的なインポート)"], ImportViolations([staticDll]));
            Assert.Equal(["delay.dll: wininet.dll(遅延読み込みのインポート)"], ImportViolations([delayDll]));
            Assert.Empty(ImportViolations([cleanDll]));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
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

    /// <summary>
    /// ORT の名前空間(<c>Microsoft.ML.OnnxRuntime</c>)を使ってよい製品のファイル。新しいファイルが ORT を使い始めたら、ここで落ちる
    /// (診断イベントを止める呼び出しを通らない作り方を、書かせない。使ってよいファイルに足すときは、下の禁じる書き方を避けているかを見る)。
    /// </summary>
    private static readonly string[] OrtUsers = ["NativeFailure.cs", "OrtSessions.cs", "Siglip2ImageEncoder.cs", "Siglip2TextEncoder.cs"];

    /// <summary>
    /// <c>OrtSessions.cs</c> の外で書いてはいけない書き方。ORT の環境・オプション・セッションを作る道を、型の名前ごと禁じる
    /// (<c>new(...)</c> のように型の名前が式に出ない書き方と、<c>SessionOptions.Make...</c> のような静的な作り方も、型の名前で当たる)。
    /// </summary>
    private static readonly (string Name, string Pattern)[] OutsideOrtSessions =
    [
        ("OrtEnv", @"\bOrtEnv\b"),
        ("SessionOptions", @"\bSessionOptions\b"),
        ("MakeSessionOption", @"\bMakeSessionOption\w*"),
        ("プロバイダーのオプション", @"\bOrt\w*ProviderOptions\b"),
        ("new InferenceSession", @"\bnew\s+InferenceSession\b"),
        ("InferenceSession の型へ new(...)", @"\bInferenceSession\b[^;{}]*=\s*new\s*\("),
    ];

    /// <summary>製品のソース(ファイル名とコメントを除いたコード)の、決まりを破っている所の説明。</summary>
    internal static List<string> CreationViolations(IReadOnlyList<(string File, string Code)> sources)
    {
        var violations = new List<string>();
        foreach ((string file, string code) in sources)
        {
            bool usesOrt = Regex.IsMatch(code, @"\bMicrosoft\.ML\.OnnxRuntime\b");
            if (usesOrt && !OrtUsers.Contains(file)) violations.Add($"{file}: ORT の名前空間を使っているが、使ってよいファイルの一覧にない");
            if (file == "OrtSessions.cs") continue;
            foreach ((string name, string pattern) in OutsideOrtSessions)
            {
                if (Regex.IsMatch(code, pattern)) violations.Add($"{file}: OrtSessions.cs の外で、ORT を作る書き方({name})");
            }
        }
        return violations;
    }

    private static List<(string File, string Code)> ProductSources()
    {
        string src = Path.Combine(RepoPaths.Root, "src");
        string sep = Path.DirectorySeparatorChar.ToString();
        List<(string, string)> sources = [.. Directory.GetFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{sep}obj{sep}", StringComparison.OrdinalIgnoreCase) && !f.Contains($"{sep}bin{sep}", StringComparison.OrdinalIgnoreCase))
            .Select(f => (Path.GetFileName(f), CommentStripper.StripCSharp(File.ReadAllText(f))))];
        Assert.True(sources.Count >= 100, $"ソースを読めていない(読んだのは {sources.Count} 個)");
        Assert.Equal(sources.Count, sources.Select(s => s.Item1).Distinct().Count()); // ファイル名で見分けるので、同じ名前が 2 つあってはいけない
        return sources;
    }

    [Fact]
    public void Only_OrtSessions_creates_ort_environments_options_and_sessions()
    {
        List<(string File, string Code)> sources = ProductSources();
        Assert.Contains(sources, s => s.File == "OrtSessions.cs");
        // 使ってよいファイルの一覧は、実在するファイルだけ(名前を変えたのに一覧が古いまま、にならない)
        Assert.All(OrtUsers, f => Assert.Contains(sources, s => s.File == f));

        List<string> violations = CreationViolations(sources);
        Assert.True(violations.Count == 0,
            "ORT の環境・セッションを、診断イベントを止める呼び出し(OrtSessions.EnsureEnv)を通らずに作れる書き方がある(ADR 0053):\n" + string.Join("\n", violations));
    }

    [Fact]
    public void OrtSessions_turns_the_telemetry_off_before_every_session_is_created()
    {
        string ortSessions = ProductSources().Single(s => s.File == "OrtSessions.cs").Code;
        Assert.Matches(@"\.DisableTelemetryEvents\s*\(\s*\)", ortSessions);
        // セッションのオプションを作る口(NewOptions)が、EnsureEnv を呼んでから作る(どのセッションも、止めたあとの環境で作られる)
        Assert.Matches(@"NewOptions\s*\(\s*int\s+threads\s*\)\s*\{\s*EnsureEnv\s*\(\s*\)\s*;", ortSessions);
        // セッションを作る所(InferenceSession ... = new(...))と、その前に NewOptions を呼ぶ所が、同じ数だけある(どのセッションも NewOptions を通る)
        int sessions = Regex.Matches(ortSessions, @"\bInferenceSession\s+\w+\s*=\s*new\s*\(").Count;
        int options = Regex.Matches(ortSessions, @"=\s*NewOptions\s*\(").Count;
        Assert.True(sessions > 0, "OrtSessions.cs でセッションを作る所が見つからない(見張りの正規表現が古い)");
        Assert.Equal(sessions, options);
    }

    [Fact]
    public void EnsureEnv_returns_the_one_process_wide_environment_every_time()
    {
        // 診断イベントを止める呼び出し(DisableTelemetryEvents)は、呼ぶたびに通る。何度呼んでも例外にならず、同じ環境を返す。
        // 止まったかどうか(ETW に出ないこと)は、テストの中からは見えない。測り方と結果は ADR 0053。
        var first = Ohanami.Core.Embedding.OrtSessions.EnsureEnv();
        Assert.Same(first, Ohanami.Core.Embedding.OrtSessions.EnsureEnv());
    }

    // ---------------------------------------------------------------- 見張りが、すり抜ける書き方を捕まえること(例)

    private static List<string> Violations(string file, string code) => CreationViolations([(file, CommentStripper.StripCSharp(code))]);

    [Theory]
    [InlineData("var e = OrtEnv.Instance();")]
    [InlineData("var e = OrtEnv . Instance ();")]
    [InlineData("OrtEnv.CreateInstanceWithOptions(ref o);")]
    [InlineData("new InferenceSession(path, so)")]
    [InlineData("new InferenceSession(path)")]
    [InlineData("InferenceSession s = new(path, so);")]
    [InlineData("private readonly InferenceSession _s = new(path);")]
    [InlineData("using var so = new SessionOptions();")]
    [InlineData("SessionOptions so = new();")]
    [InlineData("var so = SessionOptions.MakeSessionOptionWithCudaProvider(0);")]
    [InlineData("using var cuda = new OrtCUDAProviderOptions();")]
    [InlineData("using var dml = new OrtDirectMLProviderOptions();")]
    public void A_creation_outside_OrtSessions_is_reported(string code)
    {
        Assert.NotEmpty(Violations("Elsewhere.cs", code));
        Assert.Empty(Violations("OrtSessions.cs", code)); // 作ってよい場所では、同じ書き方が通る
    }

    [Theory]
    [InlineData("var e = OrtSessions.EnsureEnv();")]
    [InlineData("OrtSessions.OpenImageCuda(path)")]
    [InlineData("InferenceSession session = OrtSessions.OpenImageCuda(path);")]
    [InlineData("private readonly InferenceSession _session;")]
    [InlineData("private Siglip2TextEncoder(InferenceSession session) => _session = session;")]
    [InlineData("catch (OnnxRuntimeException e) { }")]
    public void The_allowed_ways_to_use_ort_are_not_reported(string code) => Assert.Empty(Violations("Elsewhere.cs", code));

    [Fact]
    public void A_file_that_starts_using_the_ort_namespace_is_reported_unless_it_is_in_the_list()
    {
        Assert.NotEmpty(Violations("NewFile.cs", "using Microsoft.ML.OnnxRuntime;"));
        Assert.NotEmpty(Violations("NewFile.cs", "var s = Microsoft.ML.OnnxRuntime.OrtValue.CreateTensorValueFromMemory(a, b);"));
        Assert.Empty(Violations("Siglip2TextEncoder.cs", "using Microsoft.ML.OnnxRuntime;"));
        Assert.Empty(Violations("NewFile.cs", "// using Microsoft.ML.OnnxRuntime; は書かない")); // コメントは見ない
    }
}
