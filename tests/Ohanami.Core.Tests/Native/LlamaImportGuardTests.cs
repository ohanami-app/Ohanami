using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Ohanami.Core.Vlm;
using Ohanami.Core.Tests.Data;
using Xunit;

namespace Ohanami.Core.Tests;

/// <summary>
/// 同梱する llama.cpp(Vulkan 版)の DLL と exe が、通信の DLL を読み込む形になっていないことの見張り(ADR 0053)。
/// 通信の DLL(winhttp・wininet・ws2_32・wsock32・urlmon・webio・crypt32)を、静的なインポート表にも、遅延読み込みのインポート表にも持たない。
/// <b>例外は 2 つ</b>: <c>llama-server-impl.dll</c> と <c>llama-common.dll</c> だけは、<c>ws2_32</c> と <c>crypt32</c> を読んでよい。
/// 同梱のビルド(b12110)で、この 2 つが ws2_32 を読むことを、実物のインポート表で確かめた(読む理由は、llama.cpp のソースでは見ていない。
/// 製品は llama-server を <c>--host 127.0.0.1</c> でしか起動しない)。
/// 例外のファイルが、<c>winhttp</c> などほかの通信の DLL を読み始めたら、落ちる。ビルドを上げたら、ここで落ちた DLL を確かめる(読み込む形が増えたことを知るため)。
/// 見張れない範囲: <c>LoadLibrary("名前")</c> で実行中に読む DLL、DLL が読む別の DLL の中身(OS の DLL は見ない)。
/// 見る物が無い(<c>runtime/</c> に llama.cpp を取っていない)ときは、飛ばす(<c>tools/runtime/Get-Runtime.ps1</c> で取ってから)。
/// </summary>
public sealed class LlamaImportGuardTests
{
    /// <summary>通信を担う DLL(拡張子なし・小文字)。</summary>
    private static readonly string[] NetworkDlls = ["winhttp", "wininet", "ws2_32", "wsock32", "urlmon", "webio", "crypt32"];

    /// <summary>通信の DLL のうち、特定のファイルだけが読んでよい物。</summary>
    private static readonly Dictionary<string, string[]> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        ["llama-server-impl.dll"] = ["ws2_32", "crypt32"],
        ["llama-common.dll"] = ["ws2_32", "crypt32"],
    };

    internal static List<string> Violations(IEnumerable<string> files)
    {
        var violations = new List<string>();
        foreach (string file in files)
        {
            string name = Path.GetFileName(file);
            string[] allowed = Allowed.TryGetValue(name, out string[]? a) ? a : [];
            PeImports.Result imports = PeImports.Read(file);
            foreach ((IReadOnlyList<string> list, string kind) in new[] { (imports.Static, "静的なインポート"), (imports.Delayed, "遅延読み込みのインポート") })
            {
                foreach (string dll in list)
                {
                    string bare = Path.GetFileNameWithoutExtension(dll).ToLowerInvariant();
                    if (NetworkDlls.Contains(bare, StringComparer.Ordinal) && !allowed.Contains(bare, StringComparer.Ordinal))
                        violations.Add($"{name}: {bare}.dll({kind})");
                }
            }
        }
        return violations;
    }

    private static string LlamaDirectory
    {
        get
        {
            string runtime = Environment.GetEnvironmentVariable("OHANAMI_RUNTIME_DIR") is { Length: > 0 } d ? d : Path.Combine(RepoPaths.Root, "runtime");
            return Path.Combine(runtime, "llama.cpp", VlmOptions.RuntimeBuildDirectoryName);
        }
    }

    private static List<string> BundledFiles()
    {
        string dir = LlamaDirectory;
        Assert.SkipUnless(File.Exists(Path.Combine(dir, "llama-server.exe")), $"llama.cpp を取っていない({dir})。tools/runtime/Get-Runtime.ps1 で取る");
        List<string> files = [.. Directory.GetFiles(dir, "*.dll"), Path.Combine(dir, "llama-server.exe")];
        Assert.Contains(files, f => Path.GetFileName(f) == "llama-server-impl.dll");
        Assert.Contains(files, f => Path.GetFileName(f) == "ggml-vulkan.dll");
        return files;
    }

    [Fact]
    public void Only_llama_server_impl_and_llama_common_import_the_socket_and_certificate_dlls()
    {
        List<string> violations = Violations(BundledFiles());

        Assert.True(violations.Count == 0,
            "同梱の llama.cpp が、通信の DLL を、許した範囲を超えて読み込む形になっている(約束: ネットワークに出るのは、モデルのファイルを取るときだけ)。ビルドの種類を確かめる(ADR 0053):\n"
            + string.Join("\n", violations));
    }

    [Fact]
    public void The_two_exception_files_really_import_them_so_the_exception_is_not_stale()
    {
        // 例外の一覧が、実物と離れたまま残らない(読まなくなったら、例外を消す)。読み取りが何も読めないまま通ることも防ぐ
        List<string> files = BundledFiles();
        foreach (string name in Allowed.Keys)
        {
            PeImports.Result imports = PeImports.Read(files.Single(f => Path.GetFileName(f) == name));
            string[] all = [.. imports.All.Select(n => Path.GetFileNameWithoutExtension(n).ToLowerInvariant())];
            Assert.Contains("ws2_32", all);
        }
        Assert.Contains("kernel32.dll", PeImports.Read(files.Single(f => Path.GetFileName(f) == "llama-server.exe")).Static.Select(n => n.ToLowerInvariant()));
    }

    [Fact]
    public void The_guard_allows_the_exceptions_only_for_the_two_files_and_only_for_the_two_dlls()
    {
        using var dir = new TempDirectory();
        string impl = dir.File("llama-server-impl.dll"), other = dir.File("ggml-vulkan.dll"), implWinHttp = dir.File("llama-common.dll"), delay = dir.File("llama.dll");
        File.WriteAllBytes(impl, TinyPe.WithStaticImport("WS2_32.dll"));                // 例外のファイルが ws2_32 を読む: 許す
        File.WriteAllBytes(other, TinyPe.WithStaticImport("CRYPT32.dll"));              // ほかのファイルが crypt32 を読む: 落とす
        File.WriteAllBytes(implWinHttp, TinyPe.WithStaticImport("winhttp.dll"));        // 例外のファイルでも、winhttp は落とす
        File.WriteAllBytes(delay, TinyPe.WithDelayImport("wininet.dll"));               // 遅延読み込みも見る

        Assert.Empty(Violations([impl]));
        Assert.Equal(["ggml-vulkan.dll: crypt32.dll(静的なインポート)"], Violations([other]));
        Assert.Equal(["llama-common.dll: winhttp.dll(静的なインポート)"], Violations([implWinHttp]));
        Assert.Equal(["llama.dll: wininet.dll(遅延読み込みのインポート)"], Violations([delay]));
    }
}
