using System.Collections.Generic;
using System.IO;
using System.Linq;
using Ohanami.Core.Native;
using Xunit;

namespace Ohanami.Core.Tests.Native;

/// <summary>自己検査の判定(純粋な関数)。GPU も実際の DLL も要らない。</summary>
public sealed class NativeSelfCheckTests
{
    private const string App = @"C:\Apps\Ohanami";
    private const string System32 = @"C:\Windows\System32";

    /// <summary>同梱の DirectML.dll のファイルの版(実物の形。+ のあとはビルドの識別)。</summary>
    private const string BundledDirectMl = "1.15.4+241025-1615.1.dml-1.15.fac7597";

    /// <summary>Windows に入っている DirectML.dll の版の例(同梱の版とは別。Windows 更新で変わる)。</summary>
    private const string WindowsDirectMl = "1.15.6+260914-0959.1.os-germanium.2f9444f";

    private static LoadedModule M(string name, string dir = App, string? version = "1.0") =>
        new(name, dir.TrimEnd('\\') + "\\" + name, version);

    private static LoadedModule DirectMl(string dir = App, string? version = BundledDirectMl) => M("DirectML.dll", dir, version);

    /// <summary>全部アプリのディレクトリから読まれている、正常な状態。</summary>
    private static List<LoadedModule> Healthy() =>
    [
        M("onnxruntime.dll"),
        M("onnxruntime_providers_shared.dll"),
        DirectMl(),
        M("d3d12.dll", System32),
        M("dxgi.dll", System32),
        M("kernel32.dll", System32),
        M("System.Private.CoreLib.dll", @"C:\Program Files\dotnet\shared\Microsoft.NETCore.App\10.0.0"),
    ];

    private static SelfCheckReport Run(List<LoadedModule> modules, string appDir = App) =>
        NativeSelfCheck.Evaluate("1.24.4", modules, appDir, System32);

    [Fact]
    public void Healthy_environment_passes_and_reports_only_checked_modules()
    {
        SelfCheckReport r = Run(Healthy());
        Assert.True(r.Passed, string.Join(" / ", r.Violations));
        Assert.Empty(r.Violations);
        Assert.Equal("1.24.4", r.OrtVersion);
        // 報告の対象は directml* / onnxruntime* / msvcp140* / vcruntime140* だけ(kernel32・d3d12 や .NET の DLL は含まない)
        Assert.All(r.Modules, m => Assert.True(NativeSelfCheck.IsReported(m.Name)));
        Assert.Contains(r.Modules, m => m.Name == "DirectML.dll" && m.Version == BundledDirectMl);
        Assert.DoesNotContain(r.Modules, m => m.Name == "kernel32.dll");
        Assert.DoesNotContain(r.Modules, m => m.Name == "d3d12.dll");
        // 名前順
        Assert.Equal(r.Modules.Select(m => m.Name).OrderBy(n => n, System.StringComparer.OrdinalIgnoreCase), r.Modules.Select(m => m.Name));
    }

    [Theory]
    [InlineData(@"C:\Apps\Ohanami")]            // 同梱した物がアプリのフォルダから読まれた(通常)
    [InlineData(@"C:\Windows\System32")]        // 別のモジュールが先に System32 の物をロード済み(同名のロード済みの物が使われる)。正常に動く環境を落とさない
    public void Vc_runtime_modules_are_reported_with_their_path_and_version_but_never_a_violation(string dir)
    {
        string[] names = ["msvcp140.dll", "msvcp140_1.dll", "msvcp140_atomic_wait.dll", "vcruntime140.dll", "vcruntime140_1.dll"];
        var modules = Healthy();
        foreach (string n in names) modules.Add(M(n, dir, "14.44.35211.0"));
        modules.Add(M("msvcp_win.dll", System32));           // OS の部品。名前は似ているが、報告しない
        modules.Add(M("vcruntime140_cor3.dll"));              // .NET 自身の写し(vcruntime140 で始まるので報告には載る。違反にはしない)

        SelfCheckReport r = Run(modules);

        Assert.True(r.Passed, string.Join(" / ", r.Violations));
        foreach (string n in names)
        {
            LoadedModule m = Assert.Single(r.Modules, x => x.Name == n);
            Assert.Equal(dir.TrimEnd('\\') + "\\" + n, m.Path);
            Assert.Equal("14.44.35211.0", m.Version);
        }
        Assert.DoesNotContain(r.Modules, m => m.Name == "msvcp_win.dll");
        Assert.All(names, n => Assert.False(NativeSelfCheck.IsEnforced(n)));
    }

    [Theory]
    [InlineData("nvcuda.dll", @"C:\Windows\System32")]
    [InlineData("cudart64_13.dll", @"D:\anywhere")]
    [InlineData("cublas64_13.dll", @"C:\Program Files\NVIDIA GPU Computing Toolkit\CUDA\v13.3\bin\x64")]
    [InlineData("nvspcap64.dll", @"C:\Windows\System32")]
    public void Cuda_and_nvidia_modules_are_neither_reported_nor_a_violation(string name, string dir)
    {
        // 画像の埋め込みは CUDA を使わない。VLM の llama-server は別のプロセス。このプロセスに CUDA の DLL が来ても、見ない
        var modules = Healthy();
        modules.Add(M(name, dir));
        SelfCheckReport r = Run(modules);
        Assert.True(r.Passed, string.Join(" / ", r.Violations));
        Assert.DoesNotContain(r.Modules, m => m.Name == name);
    }

    // ---------------------------------------------------------------- DirectML.dll と ORT の場所

    [Theory]
    [InlineData("DirectML.dll", @"C:\Windows\System32")]    // 同梱が無いか、先に Windows の物が読まれた
    [InlineData("DirectML.dll", @"D:\somewhere")]
    [InlineData("onnxruntime.dll", @"C:\Windows\System32")]
    [InlineData("onnxruntime_providers_shared.dll", @"D:\somewhere")]
    public void Directml_and_ort_libraries_are_a_violation_unless_loaded_from_the_app_directory(string name, string dir)
    {
        var modules = Healthy().Where(m => m.Name != name).ToList();
        modules.Add(name == "DirectML.dll" ? DirectMl(dir) : M(name, dir));
        SelfCheckReport r = Run(modules);
        Assert.False(r.Passed);
        Assert.Contains(r.Violations, v => v.Contains(name, System.StringComparison.Ordinal) && v.Contains("外から読まれている", System.StringComparison.Ordinal));
    }

    [Fact]
    public void Windows_directml_in_system32_is_a_violation_for_both_the_place_and_the_version()
    {
        var modules = Healthy().Where(m => m.Name != "DirectML.dll").ToList();
        modules.Add(DirectMl(System32, WindowsDirectMl));

        SelfCheckReport r = Run(modules);

        Assert.False(r.Passed);
        Assert.Equal(2, r.Violations.Count);
        Assert.Contains(r.Violations, v => v.Contains("外から読まれている", System.StringComparison.Ordinal) && v.Contains(System32, System.StringComparison.Ordinal));
        Assert.Contains(r.Violations, v => v.Contains("版が同梱の版と違う", System.StringComparison.Ordinal) && v.Contains(WindowsDirectMl, System.StringComparison.Ordinal) && v.Contains("1.15.4", System.StringComparison.Ordinal));
    }

    [Fact]
    public void Directml_from_the_app_directory_with_another_version_is_a_version_violation_only()
    {
        // アプリのフォルダに別の版が置かれた(ビルドの版の取り違え)
        var modules = Healthy().Where(m => m.Name != "DirectML.dll").ToList();
        modules.Add(DirectMl(App, WindowsDirectMl));

        SelfCheckReport r = Run(modules);

        Assert.False(r.Passed);
        Assert.Contains("版が同梱の版と違う", Assert.Single(r.Violations));
    }

    [Fact]
    public void Directml_whose_version_cannot_be_read_is_a_violation()
    {
        var modules = Healthy().Where(m => m.Name != "DirectML.dll").ToList();
        modules.Add(DirectMl(App, version: null));

        SelfCheckReport r = Run(modules);

        Assert.False(r.Passed);
        Assert.Contains("版を読めない", Assert.Single(r.Violations));
    }

    [Fact]
    public void The_expected_directml_version_can_be_overridden_for_the_check()
    {
        var modules = Healthy().Where(m => m.Name != "DirectML.dll").ToList();
        modules.Add(DirectMl(App, WindowsDirectMl));
        Assert.True(NativeSelfCheck.Evaluate("1.24.4", modules, App, System32, expectedDirectMLVersion: "1.15.6").Passed);
    }

    [Theory]
    [InlineData("1.15.4+241025-1615.1.dml-1.15.fac7597", "1.15.4", true)]
    [InlineData("1.15.4", "1.15.4", true)]
    [InlineData("1.15.4.0", "1.15.4", true)]
    [InlineData("1.15.40", "1.15.4", false)]       // 数字の続きは、別の版
    [InlineData("1.15.6+260914-0959.1.os-germanium.2f9444f", "1.15.4", false)]
    [InlineData("1.15", "1.15.4", false)]
    [InlineData("11.15.4", "1.15.4", false)]
    [InlineData("", "1.15.4", false)]
    public void Directml_file_version_matches_only_the_exact_release(string fileVersion, string expected, bool match) =>
        Assert.Equal(match, NativeSelfCheck.DirectMLVersionMatches(fileVersion, expected));

    [Fact]
    public void The_bundled_directml_version_is_the_one_in_core_csproj_and_the_targets()
    {
        // 3 か所(自己検査の定数、Core.csproj の Microsoft.AI.DirectML、build/OhanamiDirectML.targets)の版が同じ
        string csproj = File.ReadAllText(Path.Combine(RepoPaths.Root, "src", "Ohanami.Core", "Ohanami.Core.csproj"));
        string targets = File.ReadAllText(Path.Combine(RepoPaths.Root, "build", "OhanamiDirectML.targets"));
        Assert.Contains($"Include=\"Microsoft.AI.DirectML\" Version=\"{NativeSelfCheck.ExpectedDirectMLVersion}\"", csproj, System.StringComparison.Ordinal);
        Assert.Contains($">{NativeSelfCheck.ExpectedDirectMLVersion}</OhanamiDirectMLVersion>", targets, System.StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 場所の比べ方

    [Fact]
    public void Module_in_a_subdirectory_of_the_app_directory_is_fine()
    {
        // 例: RuntimeIdentifier を付けずに runtimes\win-x64\native\ の下に ORT が入る場合
        var modules = Healthy().Where(m => !m.Name.StartsWith("onnxruntime", System.StringComparison.OrdinalIgnoreCase)).ToList();
        modules.Add(M("onnxruntime.dll", App + @"\runtimes\win-x64\native"));
        modules.Add(M("onnxruntime_providers_shared.dll", App + @"\runtimes\win-x64\native"));
        Assert.True(Run(modules).Passed);
    }

    [Fact]
    public void Directory_with_the_same_prefix_is_not_under_the_app_directory()
    {
        // C:\Apps\Ohanami2 は C:\Apps\Ohanami の配下ではない(前方一致の取り違えをしない)
        var modules = Healthy().Where(m => m.Name != "DirectML.dll").ToList();
        modules.Add(DirectMl(@"C:\Apps\Ohanami2"));
        SelfCheckReport r = Run(modules);
        Assert.False(r.Passed);
        Assert.Contains("DirectML.dll", Assert.Single(r.Violations));
    }

    [Fact]
    public void Comparison_ignores_case_and_trailing_separators()
    {
        var modules = Healthy().Select(m => NativeSelfCheck.IsEnforced(m.Name)
            ? new LoadedModule(m.Name, @"c:\apps\OHANAMI\" + m.Name, m.Version) : m).ToList();
        Assert.True(NativeSelfCheck.Evaluate("1.24.4", modules, @"C:\Apps\Ohanami\", System32).Passed);
    }

    // ---------------------------------------------------------------- ロードされているべき物

    [Theory]
    [InlineData("onnxruntime.dll")]
    [InlineData("DirectML.dll")]
    public void A_required_module_that_was_never_loaded_is_a_violation(string missing)
    {
        // DirectML.dll を同梱し忘れても、Windows の物が読まれて動く。読まれていなければ、環境が想定と違う
        var modules = Healthy().Where(m => !string.Equals(m.Name, missing, System.StringComparison.OrdinalIgnoreCase)).ToList();
        SelfCheckReport r = Run(modules);
        Assert.False(r.Passed);
        Assert.Contains(r.Violations, v => v.Contains("ロードされていない"));
    }

    [Fact]
    public void Several_violations_are_all_listed()
    {
        var modules = new List<LoadedModule> { DirectMl(@"D:\dml", WindowsDirectMl), M("onnxruntime.dll") };
        SelfCheckReport r = Run(modules);
        Assert.False(r.Passed);
        // DirectML.dll は場所と版の 2 つ
        Assert.Equal(2, r.Violations.Count);
        Assert.Contains(r.Violations, v => v.Contains("DirectML.dll") && v.Contains(@"D:\dml"));
    }

    [Theory]
    [InlineData("onnxruntime.dll", "onnxruntime.dll", true)]
    [InlineData("ONNXRUNTIME.DLL", "onnxruntime.dll", true)]
    [InlineData("onnxruntime_providers_shared.dll", "onnxruntime.dll", false)]
    [InlineData("onnxruntime_providers_shared.dll", "onnxruntime*.dll", true)]
    [InlineData("a.dll", "a*.dll", true)]
    [InlineData("a.dl", "a*.dll", false)]
    public void Pattern_matching(string name, string pattern, bool expected) =>
        Assert.Equal(expected, NativeSelfCheck.MatchesPattern(name, pattern));

    [Fact]
    public void Pattern_with_two_stars_is_rejected()
    {
        Assert.Throws<System.ArgumentException>(() => NativeSelfCheck.MatchesPattern("a", "a*b*c"));
    }

    [Fact]
    public void Null_or_blank_arguments_are_rejected()
    {
        Assert.Throws<System.ArgumentException>(() => NativeSelfCheck.Evaluate("", Healthy(), App, System32));
        Assert.Throws<System.ArgumentException>(() => NativeSelfCheck.Evaluate("1", Healthy(), "", System32));
        Assert.Throws<System.ArgumentException>(() => NativeSelfCheck.Evaluate("1", Healthy(), App, System32, expectedDirectMLVersion: ""));
        Assert.Throws<System.ArgumentNullException>(() => NativeSelfCheck.Evaluate("1", null!, App, System32));
    }

    [Fact]
    public void FindMissingFiles_is_empty_when_every_required_file_is_present_regardless_of_case()
    {
        var names = NativeSelfCheck.RequiredFiles.Select(n => n.ToUpperInvariant()).Concat(["Ohanami.Core.dll", "other.dll"]);
        Assert.Empty(NativeSelfCheck.FindMissingFiles(names));
    }

    [Fact]
    public void FindMissingFiles_names_each_missing_file()
    {
        var names = NativeSelfCheck.RequiredFiles.Where(n => n != "DirectML.dll" && n != "onnxruntime_providers_shared.dll");
        var missing = NativeSelfCheck.FindMissingFiles(names);
        Assert.Equal(["DirectML.dll", "onnxruntime_providers_shared.dll"], missing.OrderBy(n => n, System.StringComparer.Ordinal));
    }

    [Fact]
    public void Required_files_are_the_two_ort_dlls_and_directml_without_cuda_or_cudnn()
    {
        string[] files = NativeSelfCheck.RequiredFiles;
        Assert.Equal(files.Length, files.Distinct(System.StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(["onnxruntime.dll", "onnxruntime_providers_shared.dll", "DirectML.dll"], files);
        Assert.DoesNotContain(files, f => f.Contains("cu", System.StringComparison.OrdinalIgnoreCase));
    }
}
