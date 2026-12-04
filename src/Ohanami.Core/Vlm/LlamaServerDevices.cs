using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Ohanami.Core.Gpu;
using Ohanami.Core.Native;

namespace Ohanami.Core.Vlm;

/// <summary><c>--list-devices</c> の 1 行(<c>Vulkan0: NVIDIA GeForce RTX 3070 (8017 MiB, 7240 MiB free)</c>)。</summary>
/// <param name="Id">llama-server のデバイス名(<c>Vulkan0</c>。<c>-dev</c> に渡す)。</param>
/// <param name="Description">GPU の名前(ドライバーが返す文字列。括弧を含むことがある)。</param>
/// <param name="Line">行そのもの(前後の空白を除いた形。記録とログ用)。</param>
internal sealed record LlamaDevice(string Id, string Description, long TotalMiB, long FreeMiB, string Line)
{
    /// <summary>ID が Vulkan のもの(<c>Vulkan0</c>、<c>Vulkan1</c>…)。</summary>
    public bool IsVulkan => LlamaServerDevices.VulkanId.IsMatch(Id);
}

/// <summary><see cref="LlamaServerDevices.Choose"/> が、選んだ GPU の名前を、llama-server のデバイスの 1 つに結びつけられたか。</summary>
internal enum LlamaDeviceMatch
{
    /// <summary>名前が一致するデバイスが、ちょうど 1 つあった(<c>-dev</c> で指す)。</summary>
    Exact,

    /// <summary>一致するデバイスが無かった(<c>-dev</c> なしで起動する)。</summary>
    None,

    /// <summary>一致するデバイスが 2 つ以上あった(<c>-dev</c> なしで起動する)。</summary>
    Ambiguous,
}

/// <summary>GPU の名前から決めた、llama-server に渡すデバイス。<paramref name="DeviceArg"/> は <c>-dev</c> の値(付けないなら null)。<paramref name="Lines"/> は <c>--list-devices</c> の行(<c>runs.runtime_json</c> に記録する)。</summary>
internal sealed record LlamaDeviceChoice(string? DeviceArg, LlamaDeviceMatch Match, IReadOnlyList<string> Lines);

/// <summary>
/// llama-server の GPU の一覧(<c>--list-devices</c>)を取り、選んだ GPU(<see cref="GpuInspection"/> の選択)の名前を、llama-server のデバイスに結びつける(ADR 0057)。
/// 起動のたびに(実行の頭と、異常のあとの起こし直しのたびに)取り直す。
/// <list type="bullet">
/// <item>Vulkan 以外のデバイスの行(<c>CUDA0</c> など)が 1 つでもあれば、古い版のファイルが残っているので失敗にする(<see cref="LlamaServerFailureKind.StaleBackendFiles"/>。数えない)。</item>
/// <item>Vulkan の行が無ければ <see cref="LlamaServerFailureKind.NoUsableGpu"/>(数える)。</item>
/// <item>名前の照合は、Vulkan の行の中だけで、前後の空白を除いた完全一致。ちょうど 1 つなら <c>-dev</c> で指す。0 個・2 個以上なら <c>-dev</c> なしで続ける(<c>-sm none</c> で 1 つの GPU だけを使う。実行の頭で決まらなかったときの扱い)。</item>
/// <item>起こし直しで、実行の頭では一意に決まっていた名前が決まらなくなったら <see cref="LlamaServerFailureKind.DeviceNameChanged"/>(数える。<c>runs</c> の行は頭で 1 回だけ書くので、別の GPU で続けると記録が嘘になる)。</item>
/// </list>
/// </summary>
internal static class LlamaServerDevices
{
    /// <summary>既定の待ち時間の上限。実機では約 0.5 秒。</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    internal static readonly Regex VulkanId = new(@"^Vulkan\d+$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex DeviceId = new(@"^[A-Za-z]+\d+$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // 行の終わりの「(総量 MiB, 空き MiB free)」で切る。名前(Description)は、括弧を含んでよい(AMD Radeon(TM) Graphics)
    private static readonly Regex Tail = new(@"\((\d+) MiB, (\d+) MiB free\)$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private const string Header = "Available devices:";
    private const string NoneLine = "(none)";

    /// <summary>
    /// <c>--list-devices</c> の標準出力を読む。先頭の <c>Available devices:</c> の行が無い・読めない行がある → <see cref="LlamaServerFailureKind.DeviceListFailed"/>
    /// (読めない行を黙って捨てると、デバイスを見落とす)。<c>(none)</c> は空の一覧。
    /// </summary>
    public static IReadOnlyList<LlamaDevice> Parse(string stdout)
    {
        ArgumentNullException.ThrowIfNull(stdout);
        var devices = new List<LlamaDevice>();
        bool header = false;
        foreach (string raw in stdout.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (line == Header) { header = true; continue; }
            if (line == NoneLine) continue;
            if (!header) throw ListFailed($"--list-devices の出力が、「{Header}」の行で始まっていない: {OneLine(stdout)}");

            Match tail = Tail.Match(line);
            int colon = line.IndexOf(": ", StringComparison.Ordinal);
            if (!tail.Success || colon <= 0 || colon >= tail.Index || !DeviceId.IsMatch(line.AsSpan(0, colon))
                || !long.TryParse(tail.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long total)
                || !long.TryParse(tail.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long free))
            {
                throw ListFailed($"--list-devices の行を読めない: {line}");
            }
            devices.Add(new LlamaDevice(line[..colon], line[(colon + 2)..tail.Index].Trim(), total, free, line));
        }
        if (!header) throw ListFailed($"--list-devices の出力が、「{Header}」の行で始まっていない: {OneLine(stdout)}");
        return devices;
    }

    /// <summary>
    /// 一覧と、選んだ GPU の名前から、起動に使うデバイスを決める。
    /// <paramref name="headMatch"/> は、実行の頭で決まった結果。null なら今が実行の頭。<see cref="LlamaDeviceMatch.Exact"/> だったのに、今は一意に決まらなければ
    /// <see cref="LlamaServerFailureKind.DeviceNameChanged"/>。頭で <see cref="LlamaDeviceMatch.Exact"/> でなかったときの起こし直しは、<c>-dev</c> を付けない(頭の起動と同じ形)。
    /// </summary>
    public static LlamaDeviceChoice Choose(IReadOnlyList<LlamaDevice> devices, string gpuName, LlamaDeviceMatch? headMatch)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentException.ThrowIfNullOrWhiteSpace(gpuName);
        string[] lines = [.. devices.Select(d => d.Line)];

        if (devices.FirstOrDefault(d => !d.IsVulkan) is { } stale)
        {
            throw new LlamaServerException(
                "アプリのファイルが古い版と混ざっています。アプリのフォルダを空にして、zip を展開し直してください (VLM の処理プログラムが、古い版のファイルを読み込みました)"
                + $"。GPU の一覧: {string.Join(" / ", lines)}(最初の Vulkan 以外の行: {stale.Line})",
                LlamaServerFailureKind.StaleBackendFiles);
        }
        if (devices.Count == 0)
            throw new LlamaServerException(NativeFailure.VlmGpuUnavailableMessage + "。GPU の一覧: (なし)", LlamaServerFailureKind.NoUsableGpu);

        string wanted = gpuName.Trim();
        List<LlamaDevice> matched = [.. devices.Where(d => string.Equals(d.Description.Trim(), wanted, StringComparison.OrdinalIgnoreCase))];
        LlamaDeviceMatch match = matched.Count switch { 1 => LlamaDeviceMatch.Exact, 0 => LlamaDeviceMatch.None, _ => LlamaDeviceMatch.Ambiguous };

        if (headMatch is null) return new LlamaDeviceChoice(match == LlamaDeviceMatch.Exact ? matched[0].Id : null, match, lines);

        if (headMatch == LlamaDeviceMatch.Exact)
        {
            if (match != LlamaDeviceMatch.Exact)
            {
                throw new LlamaServerException(
                    $"使っていた GPU が、GPU の一覧に見つかりません ({GpuSelectionMessages.ScreenName(wanted)}。{(match == LlamaDeviceMatch.None ? "一致なし" : "一致が複数")})"
                    + $"。GPU の一覧: {string.Join(" / ", lines)}",
                    LlamaServerFailureKind.DeviceNameChanged);
            }
            return new LlamaDeviceChoice(matched[0].Id, match, lines);
        }
        return new LlamaDeviceChoice(null, match, lines);
    }

    /// <summary>
    /// <c>--list-devices</c> を実行して、標準出力から一覧を読む。起動できない・<paramref name="timeout"/> までに終わらない・終了コードが 0 でない・読めない →
    /// <see cref="LlamaServerException"/>(<see cref="LlamaServerFailureKind.DeviceListFailed"/>。DLL が読めない終了コードだけ <see cref="LlamaServerFailureKind.FilesMissing"/>)。
    /// <paramref name="ct"/> が切れたら、プロセスを止めて <see cref="OperationCanceledException"/>。
    /// </summary>
    public static async Task<IReadOnlyList<LlamaDevice>> ListAsync(string exePath, IReadOnlyDictionary<string, string>? environment, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exePath);
        string exe = Path.GetFullPath(exePath);
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("--list-devices");
        if (environment is not null)
        {
            foreach (KeyValuePair<string, string> kv in environment) psi.Environment[kv.Key] = kv.Value;
        }

        Process process;
        try
        {
            process = Process.Start(psi) ?? throw ListFailed("--list-devices を起動できなかった(Process.Start が null)");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new LlamaServerException($"--list-devices を起動できなかった: {exe}: {e.Message}", e, LlamaServerFailureKind.DeviceListFailed);
        }
        using (process)
        {
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            Task<string> stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { /* もう終わっている */ }
                ct.ThrowIfCancellationRequested();
                throw ListFailed($"--list-devices が {timeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} 秒以内に終わらなかった。プロセスを止めた");
            }
            string output = await stdout.ConfigureAwait(false);
            string errors = await stderr.ConfigureAwait(false);
            if (process.ExitCode == NativeFailure.StatusDllNotFound)
            {
                throw new LlamaServerException(
                    NativeFailure.LlamaServerFilesMissingMessage(NativeFailure.StatusDllNotFound, NativeFailure.MissingFiles(Path.GetDirectoryName(exe))), LlamaServerFailureKind.FilesMissing);
            }
            if (process.ExitCode != 0)
                throw ListFailed($"--list-devices が異常に終わった(終了コード {NativeFailure.ExitCodeText(process.ExitCode)})。標準エラー: {OneLine(errors)}");
            return Parse(output);
        }
    }

    private static LlamaServerException ListFailed(string detail) =>
        new("VLM の処理プログラムが、GPU の一覧を返せませんでした (" + detail + ")", LlamaServerFailureKind.DeviceListFailed);

    private static string OneLine(string text)
    {
        string t = text.Trim().Replace("\r", "", StringComparison.Ordinal).Replace("\n", " | ", StringComparison.Ordinal);
        return t.Length == 0 ? "(空)" : t.Length > 400 ? t[..400] + "…" : t;
    }
}
