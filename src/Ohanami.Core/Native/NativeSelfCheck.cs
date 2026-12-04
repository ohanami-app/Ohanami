using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Ohanami.Core.Native;

/// <summary>
/// 自己検査の判定(純粋な関数。GPU も DLL も要らない)。「ロードされているモジュールの一覧」と「アプリのディレクトリ」を受けて、
/// 外れたもの(ORT と DirectML の DLL がアプリのディレクトリの外から読まれている、DirectML.dll の版が同梱の版と違う、必要な DLL がロードされていない)を返す。
/// 目的: DirectML.dll は Windows にも入っている(System32。版は Windows 更新で変わる)。アプリのフォルダに同梱が無い、または別の場所の物が先に読まれると、
/// 手元で試した版と違う DirectML で動いてしまい、気づかない。それを検出する(ADR 0055)。
/// </summary>
internal static class NativeSelfCheck
{
    /// <summary>同梱する DirectML.dll(Microsoft.AI.DirectML)の版。Core.csproj と build/OhanamiDirectML.targets の版と同じ(DistributionLayoutTests が突き合わせる)。</summary>
    public const string ExpectedDirectMLVersion = "1.15.4";

    /// <summary>
    /// 報告の一覧(<see cref="SelfCheckReport.Modules"/>)に載せる DLL の名前(先頭一致。大文字小文字を区別しない): directml*、onnxruntime*、msvcp140*、vcruntime140*。
    /// 載せるだけで、違反の判定の対象は <see cref="IsEnforced"/> が決める。
    /// msvcp140*・vcruntime140* は VC++ ランタイム(ADR 0044)。アプリのフォルダに同梱するが、違反の対象にはしない:
    /// 同じ名前の DLL が、アプリの DLL より先に別のモジュール(IME・常駐ソフトの注入など)から System32 の物としてロード済みだと、ローダーは同名のロード済みの物を使う。
    /// System32 の物で正常に動く環境を落とさず、どこから・どの版が読まれたかを、報告(パスと版)に残す。
    /// </summary>
    public static readonly string[] ReportedPrefixes = ["directml", "onnxruntime", "msvcp140", "vcruntime140"];

    /// <summary>
    /// 画像エンコーダ(GPU)を作る前に、アプリのディレクトリにあるべきファイル(平らに置く。RuntimeIdentifier = win-x64 で ORT は平らに入る)。
    /// ORT 本体(2 個)と DirectML.dll(build/OhanamiDirectML.targets が置く)。
    /// </summary>
    public static readonly string[] RequiredFiles =
    [
        "onnxruntime.dll", "onnxruntime_providers_shared.dll", DirectMLFileName,
    ];

    /// <summary>DirectML の DLL のファイル名。</summary>
    public const string DirectMLFileName = "DirectML.dll";

    /// <summary>
    /// GPU の画像エンコーダを動かしたあとにロードされているべき DLL(ファイル名のパターン。先頭 + 末尾の一致。* は 1 か所だけ)。
    /// ORT 本体と DirectML。1 つでも無ければ、動いたように見えても環境が想定と違う。
    /// </summary>
    public static readonly string[] RequiredAfterRun =
    [
        "onnxruntime.dll",
        DirectMLFileName,
    ];

    public static SelfCheckReport Evaluate(
        string ortVersion,
        IReadOnlyList<LoadedModule> loadedModules,
        string nativeDirectory,
        string systemDirectory,
        string expectedDirectMLVersion = ExpectedDirectMLVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ortVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedDirectMLVersion);
        ArgumentNullException.ThrowIfNull(loadedModules);
        ArgumentException.ThrowIfNullOrWhiteSpace(nativeDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(systemDirectory);

        string nativeDir = NormalizeDirectory(nativeDirectory);
        string systemDir = NormalizeDirectory(systemDirectory);

        var relevant = loadedModules
            .Where(m => IsReported(m.Name))
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var violations = new List<string>();

        foreach (LoadedModule m in relevant)
        {
            if (!IsEnforced(m.Name)) continue; // ドライバ・オーバーレイの部品など。報告には載せるが、違反にしない
            string dir = NormalizeDirectory(Path.GetDirectoryName(m.Path) ?? "");
            if (IsUnder(dir, nativeDir)) continue;
            violations.Add($"{m.Name} がアプリのディレクトリの外から読まれている: {m.Path} (アプリのディレクトリ: {nativeDirectory})");
        }

        foreach (LoadedModule m in relevant)
        {
            if (!string.Equals(m.Name, DirectMLFileName, StringComparison.OrdinalIgnoreCase)) continue;
            if (m.Version is null) violations.Add($"{m.Name} の版を読めない: {m.Path}(同梱の版は {expectedDirectMLVersion})");
            else if (!DirectMLVersionMatches(m.Version, expectedDirectMLVersion))
                violations.Add($"{m.Name} の版が同梱の版と違う: {m.Version}(同梱の版は {expectedDirectMLVersion}。読まれた場所: {m.Path})");
        }

        foreach (string pattern in RequiredAfterRun)
        {
            if (!loadedModules.Any(m => MatchesPattern(m.Name, pattern)))
                violations.Add($"{pattern} がロードされていない(同梱の漏れ、または読み込みの失敗)");
        }

        return new SelfCheckReport(violations.Count == 0, ortVersion, relevant, violations);
    }

    /// <summary>
    /// 事前の検査(純粋な関数): <see cref="RequiredFiles"/> のうち、アプリのディレクトリ(<paramref name="existingFileNames"/> = そこにあるファイル名)に無いものを返す。
    /// セッションを作る前に行う。理由: DirectML.dll が無いと、ORT は System32 の DirectML.dll(Windows に入っている版)を読んで動いてしまい、
    /// 同梱の版で確かめた動作とは別の物で動く。そうなる前に、足りないファイル名を挙げて <see cref="NativeRuntimeException"/> にする。
    /// </summary>
    public static IReadOnlyList<string> FindMissingFiles(IEnumerable<string> existingFileNames)
    {
        ArgumentNullException.ThrowIfNull(existingFileNames);
        var present = new HashSet<string>(existingFileNames, StringComparer.OrdinalIgnoreCase);
        return RequiredFiles.Where(f => !present.Contains(f)).ToList();
    }

    /// <summary>
    /// DirectML.dll のファイルの版(「1.15.4+241025-1615.1.dml-1.15.fac7597」の形)が、期待する版(「1.15.4」)か。
    /// 版の数字の次が「+」か「.」のときだけ一致(「1.15.40」を「1.15.4」と取り違えない)。
    /// </summary>
    public static bool DirectMLVersionMatches(string fileVersion, string expected)
    {
        ArgumentNullException.ThrowIfNull(fileVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(expected);
        if (string.Equals(fileVersion, expected, StringComparison.Ordinal)) return true;
        return fileVersion.Length > expected.Length
            && fileVersion.StartsWith(expected, StringComparison.Ordinal)
            && fileVersion[expected.Length] is '+' or '.';
    }

    /// <summary>
    /// アプリのフォルダに置いた DirectML.dll の版の検査(純粋な関数。セッションを作る前に行う)。<paramref name="fileVersion"/> は、置いたファイルの版(読めなければ null)。
    /// 合えば true。理由: 版の違う DirectML.dll(たとえば Windows の System32 の物をコピーした)を置くと、ORT のセッション初期化が、版の比較より前に、
    /// 読み込みの失敗の例外(HRESULT 80070715)で落ちる。その文は ORT の内部の文のままになるので、読み込む前に、置いた物の版で止める。
    /// 読み込まれたあとの比較(<see cref="Evaluate"/>)は、そのまま残す(置いた物と、実際に読まれた物が同じことの確認)。
    /// </summary>
    public static bool PlacedDirectMLVersionIsExpected(string? fileVersion, string expected = ExpectedDirectMLVersion)
        => fileVersion is not null && DirectMLVersionMatches(fileVersion, expected);

    /// <summary>報告の一覧に載せる名前か(directml* / onnxruntime* / msvcp140* / vcruntime140*)。</summary>
    public static bool IsReported(string moduleName) => StartsWithAny(moduleName, ReportedPrefixes);

    /// <summary>違反の判定の対象か: directml*、onnxruntime*(アプリのディレクトリの下から読まれていること)。</summary>
    public static bool IsEnforced(string moduleName) => StartsWithAny(moduleName, ["directml", "onnxruntime"]);

    private static bool StartsWithAny(string name, string[] prefixes)
    {
        foreach (string prefix in prefixes)
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>"onnxruntime*.dll" のような、* が高々 1 つのパターンとの一致(大文字小文字を区別しない)。</summary>
    internal static bool MatchesPattern(string name, string pattern)
    {
        int star = pattern.IndexOf('*', StringComparison.Ordinal);
        if (star < 0) return string.Equals(name, pattern, StringComparison.OrdinalIgnoreCase);
        if (pattern.IndexOf('*', star + 1) >= 0) throw new ArgumentException($"* は 1 つまで: {pattern}", nameof(pattern));
        string head = pattern[..star], tail = pattern[(star + 1)..];
        return name.Length >= head.Length + tail.Length
            && name.StartsWith(head, StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(tail, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>フルパスにし、末尾の区切りを 1 つにそろえる(「配下か」の判定を、前方一致の取り違え(C:\app と C:\app2)なしで行うため)。</summary>
    internal static string NormalizeDirectory(string dir)
    {
        if (dir.Length == 0) return "";
        string full = Path.GetFullPath(dir);
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
    }

    private static bool IsUnder(string dir, string root) =>
        dir.Length > 0 && dir.StartsWith(root, StringComparison.OrdinalIgnoreCase);
}
