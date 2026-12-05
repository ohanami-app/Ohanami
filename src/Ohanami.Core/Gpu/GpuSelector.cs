using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Ohanami.Core.Gpu;

/// <summary><see cref="GpuSelector.Inspect"/> の結果: 選んだ結果と、ログに 1 行ずつ書くアダプターの一覧。</summary>
public sealed record GpuInspection(GpuSelection Selection, IReadOnlyList<string> AdapterLines);

/// <summary>
/// 使う GPU を選ぶ入口(ADR 0054)。DirectML の GPU は、アプリが選ぶ: ハードウェア → 内蔵でない → 専用 VRAM が最大 → 同点は DXGI(EnumAdapters1)の番号が小さい方。
/// DirectML の既定の device_id(0)は、Windows のグラフィックスの設定や、並びの癖で、狙った GPU と限らないため。
/// GPU に負荷は掛けない(アダプターの性質を読むだけで、デバイスは作らない)。
/// 子プロセスで DirectML を動かす場合の分担: 選ぶのは 1 か所(親でも、選ぶだけの子でもよい)で、渡すのは <see cref="GpuIdentity"/>(LUID と名前)だけ。
/// device_id は、セッションを作るプロセスが <see cref="ResolveDeviceId"/> で自分で引く。
/// </summary>
public static class GpuSelector
{
    /// <summary>
    /// 専用メモリの線(MiB)。これより小さい GPU は、<see cref="GpuSelectionFailure.BelowMinimumVram"/> を返す。
    /// 8GB 級を通し(この PC の RTX 3070 の 8GB は、Windows の読みで 8017 MiB)、6GB 級を止める数字で、7 GiB。根拠は ADR 0054。
    /// この線で止めるのは VLM の段(テキスト検索のインデックスを作る段)だけ。特徴ベクトルを作る段・検索は、線を使わずに選ぶ
    /// (<see cref="NoMinimum"/> を渡す)。内蔵 GPU しか無いときは、線に関わらず、どの段も止まる。
    /// </summary>
    public const ulong MinimumDedicatedMiB = 7168;

    /// <summary><see cref="MinimumDedicatedMiB"/> をバイトで。</summary>
    public const ulong MinimumDedicatedBytes = MinimumDedicatedMiB * 1048576UL;

    /// <summary>VRAM の線を使わずに選ぶ(特徴ベクトルを作る段の呼び出し用)。実体でない・内蔵だけの GPU は、これでも止まる。</summary>
    public const ulong NoMinimum = 0;

    /// <summary>
    /// GPU の一覧を読み、規則で 1 つ選ぶ。読めなかった・選べなかったときも例外にせず、理由と画面に出す文を返す。
    /// 線は必ず渡す(段ごとに <see cref="MinimumDedicatedBytes"/> か <see cref="NoMinimum"/>)。既定を持たせると、特徴ベクトルを作る段が
    /// 書き忘れたときに、6GB 級の GPU まで止まる。
    /// </summary>
    public static GpuSelection Select(ulong minimumDedicatedBytes) => Inspect(minimumDedicatedBytes).Selection;

    /// <summary>
    /// 選ぶのと、ログ用のアダプターの一覧を、1 回の読みで作る(ジョブの頭に、1 回呼ぶ想定)。
    /// 一覧は、読めなかったときも、その旨の 1 行を返す(例外にしない)。
    /// </summary>
    public static GpuInspection Inspect(ulong minimumDedicatedBytes) =>
        Inspect(minimumDedicatedBytes, () => DxCoreReader.List(DxCoreReader.AttributeD3D12Graphics), DxgiReader.List);

    /// <summary>読む関数を差し替えられる入口(テストが、失敗を注入する)。</summary>
    internal static GpuInspection Inspect(ulong minimumDedicatedBytes, Func<List<DxCoreAdapter>> readDxCore, Func<List<DxgiAdapter>> readDxgi)
    {
        List<DxCoreAdapter> dxcore;
        List<DxgiAdapter> dxgi;
        try
        {
            dxcore = readDxCore();
            dxgi = readDxgi();
        }
        catch (GpuEnumerationException e)
        {
            string detail = EnumerationDetail(e);
            return new GpuInspection(
                GpuSelection.Fail(GpuSelectionFailure.EnumerationFailed, GpuSelectionMessages.EnumerationFailed(detail), e),
                [$"GPU の一覧を読めなかった: {e.Message}"]);
        }
        return new GpuInspection(GpuSelectionRule.Select(dxcore, dxgi, minimumDedicatedBytes), GpuAdapterLog.Describe(dxcore, dxgi));
    }

    private static string EnumerationDetail(GpuEnumerationException e) =>
        e.FailedHresult is { } hr ? $"{e.Stage} が失敗しました。HRESULT 0x{hr:X8}" : $"{e.Stage} を呼べませんでした";

    /// <summary>
    /// 別のプロセスが選んだ GPU(<see cref="GpuIdentity"/>)の DirectML の device_id を、このプロセスの DXGI の一覧から引く。
    /// LUID が一覧に無い・名前が違うときは、別の GPU を黙って使わずに、失敗を返す。
    /// </summary>
    public static GpuDeviceResolution ResolveDeviceId(GpuIdentity wanted) => ResolveDeviceId(wanted, DxgiReader.List);

    /// <summary>読む関数を差し替えられる入口(テストが、失敗を注入する)。</summary>
    internal static GpuDeviceResolution ResolveDeviceId(GpuIdentity wanted, Func<List<DxgiAdapter>> readDxgi)
    {
        ArgumentNullException.ThrowIfNull(wanted);
        try
        {
            return GpuDeviceLookup.Resolve(wanted, readDxgi());
        }
        catch (GpuEnumerationException e)
        {
            return new GpuDeviceResolution(-1, GpuSelectionMessages.EnumerationFailed(EnumerationDetail(e)), e);
        }
    }
}

/// <summary>
/// ログ用に、アダプターの一覧を 1 行ずつの文にする(別付けの Radeon では確かめずに出すので、利用者の PC の事実が、ログに戻ってくる道になる)。
/// 中身: DXGI の番号、名前、内蔵か、専用メモリ、ドライバーの版、LUID、ドライバーが答えなかった性質。
/// DXGI にあって DXCore の一覧(D3D12 のグラフィックス)に無いものと、その逆も、1 行ずつ出す。
/// </summary>
internal static class GpuAdapterLog
{
    public static IReadOnlyList<string> Describe(IReadOnlyList<DxCoreAdapter> dxcore, IReadOnlyList<DxgiAdapter> dxgi)
    {
        ArgumentNullException.ThrowIfNull(dxcore);
        ArgumentNullException.ThrowIfNull(dxgi);
        var lines = new List<string>();
        foreach (DxgiAdapter d in dxgi)
        {
            DxCoreAdapter? c = dxcore.FirstOrDefault(x => x.Luid == d.Luid);
            if (c is null)
            {
                lines.Add($"GPU DXGI #{d.Index}: {d.Name.Trim()} | DXCore の一覧(D3D12 のグラフィックス)に無い | DXGI の専用メモリ {Mib(d.DedicatedBytes)} | LUID {GpuIdentity.FormatLuid(d.Luid)}");
                continue;
            }
            lines.Add($"GPU DXGI #{d.Index}: {d.Name.Trim()} | {Line(c)}");
        }
        foreach (DxCoreAdapter c in dxcore.Where(c => dxgi.All(d => d.Luid != c.Luid)))
            lines.Add($"GPU DXCore のみ: {c.Name} | DXGI の一覧に無い | {Line(c)}");
        if (lines.Count == 0) lines.Add("GPU は 1 つも見つからなかった");
        return lines;
    }

    private static string Line(DxCoreAdapter c) =>
        $"実体: {YesNo(c.IsHardware)} | 内蔵: {YesNo(c.IsIntegrated)} | 専用メモリ {(c.DedicatedBytes is { } m ? Mib(m) : "(答えなかった)")} | " +
        $"ドライバー {(c.DriverVersion is { } v ? DxCoreReader.FormatDriverVersion(v) : "(答えなかった)")} | LUID {GpuIdentity.FormatLuid(c.Luid)} | " +
        $"答えなかった性質: {(c.Unanswered.Count == 0 ? "なし" : string.Join("、", c.Unanswered))}";

    private static string YesNo(bool? b) => b is { } v ? (v ? "はい" : "いいえ") : "(答えなかった)";

    private static string Mib(ulong bytes) => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1048576UL} MiB");
}
