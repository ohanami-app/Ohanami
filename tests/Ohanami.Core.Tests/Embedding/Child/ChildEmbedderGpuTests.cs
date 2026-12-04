using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Ohanami.Core.Embedding;
using Ohanami.Core.Embedding.Child;
using Ohanami.Core.Indexing;
using Ohanami.Core.Models;
using Ohanami.Core.Native;
using Ohanami.Core.Tests.Indexing;
using Xunit;

namespace Ohanami.Core.Tests.Embedding.Child;

/// <summary>
/// 子プロセスの実物(<c>Ohanami.Embedder.exe</c>。Category=Gpu。環境変数 OHANAMI_GPU_TESTS=1 のときだけ動く手元専用のテスト。実行の仕方は <see cref="GpuEncoderTests"/>)。
/// 確かめること:
/// <list type="bullet">
/// <item>子を通した埋め込み(<see cref="ChildEmbedder"/>)が、プロセスの中で動かした埋め込み(<see cref="Siglip2ImageEncoder"/>)と、1 ビットも違わない(同じ画像 34 枚、float の並びが完全に同じ)。</item>
/// <item>子が VRAM を使い(子の pid で読む)、子を止めると全部戻る(子の pid の分が 0)。親(このテストのプロセス)は、子が動いている間、DirectML を載せないので VRAM をほぼ使わない。</item>
/// <item>子の自己検査・選んだ GPU・設定が、あいさつで親に届く。</item>
/// </list>
/// 子とプロセスの中のエンコーダは、同時には作らない(VRAM を取り合わず、親の VRAM の読みに子の分が混ざらないように)。
/// </summary>
[Collection("Gpu")]
public sealed class ChildEmbedderGpuTests(ITestOutputHelper output)
{
    private const int SettleMs = 3000;
    private const long ChildMinMiB = 500;      // 子が使っている VRAM の下限(DirectML のセッションが GPU にある印)
    private const long ParentMaxMiB = 200;     // 子が動いている間の、親の VRAM の上限(DirectML を親が載せていない印)
    private const long ChildAfterStopMaxMiB = 0;

    private static bool Enabled => Environment.GetEnvironmentVariable("OHANAMI_GPU_TESTS") == "1";

    private static string ModelDirectory => Path.Combine(TestFiles.ModelsDir, ModelCatalog.DirectoryName);

    [Fact]
    [Trait("Category", "Gpu")]
    public async Task The_child_embeds_bit_identically_to_the_in_process_encoder_and_returns_its_vram_when_stopped()
    {
        Assert.SkipUnless(Enabled, "環境変数 OHANAMI_GPU_TESTS=1 が無い(GPU の手元専用のテスト)");
        string native = AppContext.BaseDirectory;
        Assert.True(File.Exists(Path.Combine(native, EmbedChildLaunch.ExeName)), $"{EmbedChildLaunch.ExeName} がテストの出力にない(プロジェクト参照が外れた?)");

        NativeRuntime.Configure(native);
        await ModelVerifier.VerifyImageSideAsync(ModelDirectory, ModelCatalog.Current, TestContext.Current.CancellationToken);

        List<string> names = EmbeddingTests.ImageNames();
        IImageDecoder decoder = new SkiaImageDecoder();
        var tensors = new List<float[]>();
        foreach (string name in names)
        {
            byte[] source = File.ReadAllBytes(TestFiles.TestData("images", EmbeddingTests.SourceFile(name)));
            tensors.Add(Siglip2ImagePreprocessor.Preprocess(source, decoder));
        }

        // ---- 子を通した埋め込み(L2 正規化は親の側)
        var log = new TestLog();
        var launch = ChildEmbedderFactory.LaunchFor(ModelDirectory, ModelCatalog.Current, native);
        var viaChild = new List<float[]>();
        int childPid;
        long childMiB, parentMiB;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        ChildEmbedder child = await ChildEmbedder.CreateAsync(launch, log, TestContext.Current.CancellationToken);
        try
        {
            output.WriteLine($"子の起動からあいさつまで: {sw.Elapsed.TotalSeconds:F2} s");
            childPid = child.ProcessId ?? throw new InvalidOperationException("子の pid が無い");
            Assert.NotNull(child.SelfCheck);
            Assert.True(child.SelfCheck!.Passed, string.Join(" / ", child.SelfCheck.Violations));
            Assert.NotNull(child.Gpu);
            Assert.Equal(1, child.ChildProtocol);
            output.WriteLine($"子 pid {childPid}。GPU: {child.Gpu}。ORT {child.SelfCheck.OrtVersion}");

            sw.Restart();
            for (int i = 0; i < tensors.Count; i++)
                viaChild.Add(await child.EmbedAsync(tensors[i], names[i], TestContext.Current.CancellationToken));
            output.WriteLine($"子で {tensors.Count} 枚: 1 枚あたり {sw.Elapsed.TotalMilliseconds / tensors.Count:F0} ms(パイプの往復を含む)");

            childMiB = GpuEncoderTests.UsedVramMiB(childPid);
            parentMiB = GpuEncoderTests.UsedVramMiB(Environment.ProcessId);
            output.WriteLine($"VRAM(専用+共有): 子 {childMiB} MiB、親 {parentMiB} MiB");
        }
        finally
        {
            sw.Restart();
            await child.StopAsync();
            child.Dispose();
            output.WriteLine($"子の停止: {sw.Elapsed.TotalMilliseconds:F0} ms");
        }
        Assert.True(childMiB > ChildMinMiB, $"子の VRAM が少ない({childMiB} MiB)。GPU を使っていない?");
        Assert.True(parentMiB <= ParentMaxMiB, $"子が動いている間の親の VRAM が多い({parentMiB} MiB)。親が DirectML を載せている?");

        await Task.Delay(SettleMs, TestContext.Current.CancellationToken);
        long childAfter = GpuEncoderTests.UsedVramMiB(childPid);
        output.WriteLine($"子を止めて {SettleMs / 1000} 秒後の、子の pid の VRAM: {childAfter} MiB");
        Assert.True(childAfter <= ChildAfterStopMaxMiB, $"子を止めたあとも、子の pid の VRAM が残っている: {childAfter} MiB");
        bool alive;
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(childPid);
            alive = !p.HasExited;
        }
        catch (ArgumentException)
        {
            alive = false;   // もういない
        }
        Assert.False(alive, "子を止めたあとも、子のプロセスが残っている");

        // ---- プロセスの中の埋め込みと、1 ビットも違わない
        using Siglip2ImageEncoder inProcess = Siglip2ImageEncoder.CreateGpuForTests(ModelDirectory, ModelCatalog.Current, native);
        int differing = 0;
        for (int i = 0; i < tensors.Count; i++)
        {
            float[] expected = inProcess.Embed(tensors[i]);
            float[] actual = viaChild[i];
            Assert.Equal(expected.Length, actual.Length);
            if (!BitIdentical(expected, actual))
            {
                differing++;
                output.WriteLine($"{names[i]}: 1 ビット以上違う(1−cos {1 - EmbeddingTests.Cosine(expected, actual):E3})");
            }
        }
        Assert.True(differing == 0, $"子の出力が、プロセスの中の出力と違う画像が {differing} / {tensors.Count} 枚");
        output.WriteLine($"{tensors.Count} 枚とも、子の出力とプロセスの中の出力が 1 ビットも違わない");
    }

    private static bool BitIdentical(float[] a, float[] b)
    {
        for (int i = 0; i < a.Length; i++)
            if (BitConverter.SingleToInt32Bits(a[i]) != BitConverter.SingleToInt32Bits(b[i])) return false;
        return true;
    }
}
