using System;
using System.Globalization;

namespace Ohanami.Core.Gpu;

/// <summary>
/// GPU を選べなかったときの、画面に出す文(ADR 0038・0047・0054)。画面は <c>UiText.Plain</c> を通すだけで、文を変えない。
/// 文の形は、0047 と同じ「<b>使えないものと、すべきことを先に。細部は、括弧の後ろに</b>」(画面は長い文を省略記号で切るので、切れても、すべきことが見えるように):
/// <code>{使えないもの}を使えません。{すべきこと} ({細部})</code>
/// DirectML を使えないとき・Vulkan を使えないときの文も、この形に合わせる(「{何}を使えません。{すべきこと} ({細部})」)。
/// 括弧の前の空白は半角 1 つ。細部の名前(HRESULT・MiB)は、調べる手がかりとして括弧の中に残す。
/// </summary>
internal static class GpuSelectionMessages
{
    /// <summary>画面の文に書く、VRAM の目安(README の「VRAM は 8GB 以上」と同じ言い方)。線の数字そのものは <see cref="GpuSelector.MinimumDedicatedMiB"/>。</summary>
    private const string VramGuide = "VRAM 8GB 以上";

    /// <summary>実体のある GPU が 1 つも無い(ソフトウェアのアダプターだけ)。</summary>
    public static string NoHardwareGpu() =>
        "GPU を使えません。GPU のドライバを確かめてください (Windows が見つけた GPU は、ソフトウェアで動くものだけでした)";

    /// <summary>内蔵 GPU しか無い。</summary>
    public static string OnlyIntegratedGpu() =>
        $"専用のメモリを持つ GPU を使えません。専用の GPU ({VramGuide}) を載せた PC で使ってください (見つかったのは内蔵 GPU だけでした)";

    /// <summary>
    /// いちばん大きい専用メモリが、線に届かない。止まるのは、VRAM を多く使う VLM の段(テキスト検索のインデックスを作る段)だけ。
    /// 特徴ベクトル検索は、この GPU でも動くので、細部に添える(使える物を言って、「全部が止まった」と読まれないようにする)。
    /// </summary>
    public static string BelowMinimumVram(string name, ulong dedicatedBytes, ulong minimumBytes) =>
        $"テキスト検索のインデックスを作れません。{VramGuide}の GPU を載せた PC で使ってください ({name}: 専用メモリ {Mib(dedicatedBytes)} MiB。下限 {Mib(minimumBytes)} MiB。特徴ベクトル検索は使えます)";

    /// <summary>規則に要る性質を、ドライバーが答えなかった(通さずに止める)。<paramref name="what"/> は、答えなかった性質の言い方。</summary>
    public static string PropertyUnanswered(string name, string what) =>
        $"GPU の種類を確かめられません。GPU のドライバを更新するか、入れ直してください ({Named(name)}ドライバが「{what}」に答えませんでした)";

    /// <summary>選んだ GPU が、Windows のグラフィックスの一覧(DirectML の番号の元)に見つからない。</summary>
    public static string NotFoundInGraphicsList(string name, string detail) =>
        $"使う GPU を特定できません。アプリを起動し直し、直らなければ GPU のドライバを入れ直してください ({Named(name)}{detail})";

    /// <summary>GPU の一覧を、Windows から読めなかった。<paramref name="detail"/> は、失敗した呼びと HRESULT。</summary>
    public static string EnumerationFailed(string detail) =>
        $"GPU の一覧を Windows から読めません。GPU のドライバを確かめ、Windows を更新してください ({detail})";

    private static string Named(string name) => name.Length > 0 ? name + ": " : "";

    private static string Mib(ulong bytes) => (bytes / 1048576UL).ToString(CultureInfo.InvariantCulture);
}
