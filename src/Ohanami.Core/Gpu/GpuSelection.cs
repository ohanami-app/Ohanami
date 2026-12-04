using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Ohanami.Core.Gpu;

/// <summary>GPU を選べなかった理由(呼ぶ側が、文の出し方や段ごとの扱いを分けるための印)。</summary>
public enum GpuSelectionFailure
{
    /// <summary>失敗していない(選べた)。</summary>
    None = 0,

    /// <summary>実体のある GPU が無い(ソフトウェアのアダプターだけ)。</summary>
    NoHardwareGpu,

    /// <summary>内蔵 GPU しか無い。</summary>
    OnlyIntegratedGpu,

    /// <summary>いちばん大きい専用メモリが、線に届かない。</summary>
    BelowMinimumVram,

    /// <summary>規則に要る性質(実体があるか・内蔵か・専用メモリ)を、ドライバーが答えなかった。</summary>
    PropertyUnanswered,

    /// <summary>選んだ GPU が、DXGI の一覧に見つからない(DirectML の device_id を決められない)。</summary>
    NotFoundInGraphicsList,

    /// <summary>DXGI・DXCore の呼びが失敗した、または DLL が無い。</summary>
    EnumerationFailed,
}

/// <summary>
/// プロセスをまたいで GPU を指す印(LUID と名前)。device_id は、セッションを作るプロセスが、これから自分で引く
/// (<see cref="GpuSelector.ResolveDeviceId"/>)。device_id そのものは、渡さない: 番号は DXGI の並び(Windows のグラフィックスの設定でも
/// 変わりうる)で決まるので、プロセスごとに引く方が、選んだ GPU とずれない。
/// </summary>
/// <param name="Luid">アダプターの LUID(64 ビット。上位 32 ビットが High、下位が Low)。同じ起動のあいだ、アダプターごとに変わらない。</param>
/// <param name="Name">DXGI が返す名前(<c>DXGI_ADAPTER_DESC1.Description</c>)。LUID が別の GPU を指していないことの確かめに使う。</param>
public sealed record GpuIdentity(long Luid, string Name)
{
    /// <summary>LUID の文字列(<c>00000000-00010C90</c>: 上位 32 ビットと下位 32 ビットを 16 進で)。コマンドラインやログに書く形。</summary>
    public string LuidText => FormatLuid(Luid);

    public static string FormatLuid(long luid) =>
        string.Create(CultureInfo.InvariantCulture, $"{(uint)(luid >> 32):X8}-{(uint)luid:X8}");

    /// <summary><see cref="FormatLuid"/> の形の文字列を LUID に戻す。形が違えば false。</summary>
    public static bool TryParseLuid(string? text, out long luid)
    {
        luid = 0;
        if (text is null || text.Length != 17 || text[8] != '-') return false;
        if (!uint.TryParse(text.AsSpan(0, 8), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint high)) return false;
        if (!uint.TryParse(text.AsSpan(9, 8), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint low)) return false;
        luid = ((long)(int)high << 32) | low;
        return true;
    }
}

/// <summary>選んだ GPU。</summary>
/// <param name="Name">DXGI が返す名前。</param>
/// <param name="Luid">LUID。</param>
/// <param name="DxgiIndex">DXGI(EnumAdapters1)の番号。DirectML の device_id と同じ。この選んだプロセスの中でだけ意味がある(別のプロセスには <see cref="GpuIdentity"/> を渡す)。</param>
/// <param name="DedicatedBytes">専用メモリ(DXCore の DedicatedAdapterMemory)。</param>
/// <param name="DriverVersion">ドライバーの版(a.b.c.d)。ドライバーが答えなければ null。</param>
public sealed record SelectedGpu(string Name, long Luid, int DxgiIndex, ulong DedicatedBytes, string? DriverVersion)
{
    public GpuIdentity Identity => new(Luid, Name);

    public override string ToString() =>
        $"{Name} (LUID {GpuIdentity.FormatLuid(Luid)}、{(DxgiIndex == Embedding.Child.GpuJson.NoDxgiIndex ? "" : $"DXGI #{DxgiIndex}、")}専用メモリ {DedicatedBytes / 1048576UL} MiB、ドライバー {DriverVersion ?? "(答えなかった)"})";
}

/// <summary>
/// GPU を選んだ結果。選べたときは <see cref="Gpu"/>、選べなかったときは <see cref="Failure"/> と、画面に出す文 <see cref="Message"/>
/// (<see cref="GpuSelectionMessages"/>)。<see cref="Error"/> は、呼びの失敗(<see cref="GpuSelectionFailure.EnumerationFailed"/>)の元の例外で、ログ用。
/// </summary>
public sealed record GpuSelection(SelectedGpu? Gpu, GpuSelectionFailure Failure, string Message, Exception? Error = null)
{
    public bool Succeeded => Gpu is not null;

    internal static GpuSelection Fail(GpuSelectionFailure failure, string message, Exception? error = null) => new(null, failure, message, error);
}

/// <summary>
/// 選ぶ規則(COM に触れない純粋な関数。合成したアダプターで試す)。
/// 実体のある(IsHardware)ものだけ残し、内蔵(IsIntegrated)を外し、専用メモリがいちばん大きいものを取る(同じ大きさなら、DXGI の番号が小さい方)。
/// 取ったものの LUID を DXGI の列挙と突き合わせて、番号を付ける。性質が読めない・条件に合うものが無いときは、
/// 黙って別のものを選ばずに、理由つきで止める(AGENTS.md「想定外は大声で落とす」)。
/// </summary>
internal static class GpuSelectionRule
{
    public static GpuSelection Select(IReadOnlyList<DxCoreAdapter> dxcore, IReadOnlyList<DxgiAdapter> dxgi, ulong minDedicatedBytes)
    {
        ArgumentNullException.ThrowIfNull(dxcore);
        ArgumentNullException.ThrowIfNull(dxgi);

        // 1. 実体のあるもの。実体かどうかを答えないアダプターが 1 つでもあれば、どれが実体か決められないので止める
        if (dxcore.FirstOrDefault(a => a.IsHardware is null) is { } noHardwareAnswer)
            return Unanswered(noHardwareAnswer, "実体があるか");
        var hardware = dxcore.Where(a => a.IsHardware == true).ToList();
        if (hardware.Count == 0)
            return GpuSelection.Fail(GpuSelectionFailure.NoHardwareGpu, GpuSelectionMessages.NoHardwareGpu());

        // 2. 内蔵でないもの。内蔵かどうかを答えないものは、「内蔵でない」と読み違えて通さずに、止める
        if (hardware.FirstOrDefault(a => a.IsIntegrated is null) is { } noIntegratedAnswer)
            return Unanswered(noIntegratedAnswer, "内蔵か");
        var discrete = hardware.Where(a => a.IsIntegrated == false).ToList();
        if (discrete.Count == 0)
            return GpuSelection.Fail(GpuSelectionFailure.OnlyIntegratedGpu, GpuSelectionMessages.OnlyIntegratedGpu());

        // 3. 専用メモリがいちばん大きいもの。メモリの量を答えないものは、0 と読まずに、止める
        if (discrete.FirstOrDefault(a => a.DedicatedBytes is null) is { } noMemoryAnswer)
            return Unanswered(noMemoryAnswer, "専用メモリ");
        DxgiAdapter? InDxgi(DxCoreAdapter a) => dxgi.FirstOrDefault(d => d.Luid == a.Luid);
        var best = discrete
            .Select(a => (Adapter: a, Dedicated: a.DedicatedBytes ?? 0UL, Dxgi: InDxgi(a)))
            .OrderByDescending(x => x.Dedicated)
            .ThenBy(x => x.Dxgi?.Index ?? int.MaxValue)
            .First();

        string bestName = best.Dxgi?.Name ?? best.Adapter.Name;
        if (best.Dedicated < minDedicatedBytes)
            return GpuSelection.Fail(GpuSelectionFailure.BelowMinimumVram, GpuSelectionMessages.BelowMinimumVram(bestName, best.Dedicated, minDedicatedBytes));

        // 4. DXGI の番号(DirectML の device_id の元)。LUID が DXGI に無ければ、番号を決められない
        if (best.Dxgi is not { } found)
            return GpuSelection.Fail(GpuSelectionFailure.NotFoundInGraphicsList,
                GpuSelectionMessages.NotFoundInGraphicsList(bestName, $"LUID {GpuIdentity.FormatLuid(best.Adapter.Luid)} が、Windows のグラフィックスの一覧に見つかりませんでした"));

        string? driver = best.Adapter.DriverVersion is { } v ? DxCoreReader.FormatDriverVersion(v) : null;
        return new GpuSelection(new SelectedGpu(found.Name, found.Luid, found.Index, best.Dedicated, driver), GpuSelectionFailure.None, "");
    }

    private static GpuSelection Unanswered(DxCoreAdapter adapter, string what) =>
        GpuSelection.Fail(GpuSelectionFailure.PropertyUnanswered, GpuSelectionMessages.PropertyUnanswered(adapter.Name, what));
}

/// <summary><see cref="GpuSelector.ResolveDeviceId"/> の結果。</summary>
/// <param name="DeviceId">DirectML の device_id(DXGI の番号)。引けなかったときは -1。</param>
public sealed record GpuDeviceResolution(int DeviceId, string Message, Exception? Error = null)
{
    public bool Succeeded => DeviceId >= 0;
}

/// <summary>LUID と名前から、DXGI の番号(device_id)を引く(COM に触れない純粋な関数)。</summary>
internal static class GpuDeviceLookup
{
    public static GpuDeviceResolution Resolve(GpuIdentity wanted, IReadOnlyList<DxgiAdapter> dxgi)
    {
        ArgumentNullException.ThrowIfNull(wanted);
        ArgumentNullException.ThrowIfNull(dxgi);
        DxgiAdapter? byLuid = dxgi.FirstOrDefault(d => d.Luid == wanted.Luid);
        if (byLuid is null)
            return new GpuDeviceResolution(-1, GpuSelectionMessages.NotFoundInGraphicsList(wanted.Name,
                $"LUID {wanted.LuidText} が、Windows のグラフィックスの一覧に見つかりませんでした"));
        // LUID は、同じ起動のあいだ変わらないが、ドライバーの入れ直しなどで付け替わることがある。別の GPU を指していたら、黙って使わずに止める
        if (!string.Equals(byLuid.Name.Trim(), wanted.Name.Trim(), StringComparison.OrdinalIgnoreCase))
            return new GpuDeviceResolution(-1, GpuSelectionMessages.NotFoundInGraphicsList(wanted.Name,
                $"LUID {wanted.LuidText} の GPU の名前が違いました。今は「{GpuSelectionMessages.ScreenName(byLuid.Name)}」です"));
        return new GpuDeviceResolution(byLuid.Index, "");
    }
}
