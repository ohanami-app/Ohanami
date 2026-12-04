using System;
using System.IO;
using Ohanami.Core.Native;
using Ohanami.Core.Tests.Indexing;
using Xunit;

namespace Ohanami.Core.Tests.Native;

/// <summary>
/// NativeRuntime の失敗系(プロセス全体の検索パスを変える成功系は、他のテストに影響するのでここでは呼ばない。
/// 成功系の確認は、GPU のテストと実機の起動で行う。ADR 0015)。
/// </summary>
public sealed class NativeRuntimeTests
{
    [Fact]
    public void Configure_rejects_a_missing_directory()
    {
        string missing = Path.Combine(Path.GetTempPath(), "ohanami-no-such-dir-" + Guid.NewGuid().ToString("N"));
        var e = Assert.Throws<NativeRuntimeException>(() => NativeRuntime.Configure(missing));
        Assert.Contains(missing, e.Message);
    }

    [Fact]
    public void Configure_rejects_blank_paths()
    {
        Assert.Throws<ArgumentException>(() => NativeRuntime.Configure(""));
        Assert.Throws<ArgumentException>(() => NativeRuntime.Configure("  "));
    }

    [Fact]
    public void Search_flags_are_application_dir_user_dirs_and_system32_only()
    {
        // LOAD_LIBRARY_SEARCH_APPLICATION_DIR(0x200) | USER_DIRS(0x400) | SYSTEM32(0x800)。DEFAULT_DIRS(0x1000)や PATH 相当は含めない
        Assert.Equal(0xE00u, NativeRuntime.SearchFlags);
    }

    [Fact]
    public void Captured_modules_include_this_test_process_core_assembly_dll()
    {
        var modules = NativeRuntime.CaptureLoadedModules();
        Assert.NotEmpty(modules);
        Assert.Contains(modules, m => string.Equals(m.Name, "Ohanami.Core.dll", StringComparison.OrdinalIgnoreCase));
        Assert.All(modules, m => Assert.True(Path.IsPathRooted(m.Path), m.Path));
    }

    [Fact]
    public void VerifyRequiredFiles_passes_when_all_files_exist_and_lists_missing_ones_otherwise()
    {
        using var dir = new Ohanami.Core.Tests.Data.TempDirectory();
        PlaceRequiredFiles(dir, bundledDirectMl: true);
        NativeRuntime.VerifyRequiredFiles(dir.Path); // 例外にならない(同梱の DirectML.dll は、期待する版)

        File.Delete(dir.File("DirectML.dll"));
        File.Delete(dir.File("onnxruntime_providers_shared.dll"));
        var log = new TestLog();
        var e = Assert.Throws<NativeRuntimeException>(() => NativeRuntime.VerifyRequiredFiles(dir.Path, log));
        Assert.Equal(NativeFailureKind.FilesMissing, e.Kind);
        Assert.Contains("DirectML.dll", e.Message);
        Assert.Contains("onnxruntime_providers_shared.dll", e.Message);
        Assert.DoesNotContain("onnxruntime.dll", e.Message);
        // 画面に出る文は利用者向け: すべきこと(zip の展開し直し)を言い、完全なパスは含めない。パスは、ログにだけ書く
        Assert.StartsWith("アプリのファイルが足りないか、壊れています。zip を展開し直してください", e.Message);
        Assert.DoesNotContain(dir.Path, e.Message);
        Assert.Contains(log.Messages, m => m.Contains(dir.Path, StringComparison.OrdinalIgnoreCase) && m.Contains("onnxruntime_providers_shared.dll"));
    }

    /// <summary>必要な DLL を一式置く。DirectML.dll は、同梱のもの(テストの出力の隣。期待する版)か、読めない中身(1 バイト)。</summary>
    private static void PlaceRequiredFiles(Ohanami.Core.Tests.Data.TempDirectory dir, bool bundledDirectMl)
    {
        foreach (string name in NativeSelfCheck.RequiredFiles)
        {
            if (name == NativeSelfCheck.DirectMLFileName && bundledDirectMl)
                File.Copy(Path.Combine(AppContext.BaseDirectory, name), dir.File(name));
            else
                File.WriteAllBytes(dir.File(name), [0]);
        }
    }

    [Fact]
    public void VerifyRequiredFiles_stops_before_ort_when_the_placed_directml_is_the_windows_one_with_another_version()
    {
        // Windows の System32 の DirectML.dll(版は Windows の更新で変わる。同梱と同じ版のときは、このテストの対象外)を置いたとき、
        // ORT を呼ぶ前に、利用者向けの文で止まる(置かないまま ORT を呼ぶと、セッションの初期化が HRESULT 80070715 で落ちる)
        string system = Path.Combine(Environment.SystemDirectory, "DirectML.dll");
        Assert.SkipUnless(File.Exists(system), "System32 に DirectML.dll が無い");
        string? version = System.Diagnostics.FileVersionInfo.GetVersionInfo(system).FileVersion;
        Assert.SkipWhen(NativeSelfCheck.PlacedDirectMLVersionIsExpected(version), "System32 の DirectML.dll が、同梱と同じ版");

        using var dir = new Ohanami.Core.Tests.Data.TempDirectory();
        PlaceRequiredFiles(dir, bundledDirectMl: false);
        File.Copy(system, dir.File("DirectML.dll"), overwrite: true);
        var log = new TestLog();
        var e = Assert.Throws<NativeRuntimeException>(() => NativeRuntime.VerifyRequiredFiles(dir.Path, log));
        Assert.Equal(NativeFailureKind.FilesMissing, e.Kind);
        Assert.Contains($"DirectML.dll の版が違います: {version}", e.Message);
        Assert.Contains($"必要な版: {NativeSelfCheck.ExpectedDirectMLVersion}", e.Message);
        Assert.StartsWith("アプリのファイルが足りないか、壊れています。zip を展開し直してください", e.Message);
        Assert.DoesNotContain(dir.Path, e.Message);
        Assert.DoesNotContain("OnnxRuntime", e.Message);
        Assert.Contains(log.Messages, m => m.Contains(dir.Path, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void VerifyRequiredFiles_stops_when_the_placed_directml_version_cannot_be_read()
    {
        using var dir = new Ohanami.Core.Tests.Data.TempDirectory();
        PlaceRequiredFiles(dir, bundledDirectMl: false);   // DirectML.dll は 1 バイト(版が読めない)
        var e = Assert.Throws<NativeRuntimeException>(() => NativeRuntime.VerifyRequiredFiles(dir.Path));
        Assert.Equal(NativeFailureKind.FilesMissing, e.Kind);
        Assert.Contains("DirectML.dll の版を読めませんでした", e.Message);
        Assert.DoesNotContain(dir.Path, e.Message);
    }

    [Theory]
    [InlineData("1.15.4+241025-1615.1.dml-1.15.fac7597", true)]
    [InlineData("1.15.4", true)]
    [InlineData("1.15.40", false)]       // 数字の続きは、別の版
    [InlineData("1.15.6+260914-0959.1.os-germanium.2f9444f", false)]
    [InlineData("", false)]
    [InlineData(null, false)]            // 版を読めない
    public void The_placed_directml_version_is_checked_against_the_bundled_one(string? fileVersion, bool expected) =>
        Assert.Equal(expected, NativeSelfCheck.PlacedDirectMLVersionIsExpected(fileVersion));

    [Fact]
    public void VerifyRequiredFiles_does_not_look_in_subdirectories_or_path()
    {
        // アプリのディレクトリに平らに無ければ、サブディレクトリにあっても足りない扱い(PATH も見ない)
        using var dir = new Ohanami.Core.Tests.Data.TempDirectory();
        Directory.CreateDirectory(dir.File("sub"));
        foreach (string name in NativeSelfCheck.RequiredFiles) File.WriteAllBytes(dir.File("sub/" + name), [0]);
        var e = Assert.Throws<NativeRuntimeException>(() => NativeRuntime.VerifyRequiredFiles(dir.Path));
        Assert.Contains("DirectML.dll", e.Message);
    }

    [Fact]
    public void VerifyRequiredFiles_rejects_a_missing_directory()
    {
        Assert.Throws<NativeRuntimeException>(() => NativeRuntime.VerifyRequiredFiles(Path.Combine(Path.GetTempPath(), "ohanami-no-such-" + Guid.NewGuid().ToString("N"))));
    }
}
