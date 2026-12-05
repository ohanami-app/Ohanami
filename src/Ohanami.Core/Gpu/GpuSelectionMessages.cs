using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Ohanami.Core.Gpu;

/// <summary>
/// GPU を選べなかったときの、画面に出す文(ADR 0038・0047・0054)。画面は <c>UiText.Plain</c> を通すだけで、文を変えない。
/// 文の形は、0047 と同じ「<b>使えないものと、すべきことを先に。細部は、括弧の後ろに</b>」(画面は長い文を省略記号で切るので、切れても、すべきことが見えるように):
/// <code>{使えないもの}を使えません。{すべきこと} ({細部})</code>
/// DirectML を使えないとき・Vulkan を使えないときの文も、この形に合わせる(「{何}を使えません。{すべきこと} ({細部})」)。
/// 「無い」ことを言う文は、「{何}が見つかりません。{すべきこと} ({細部})」と言う(先頭の文が「ません」で終わる形は同じ)。
/// 内蔵でない GPU(別のカードとして付いているもの)は「別付けの GPU」と呼ぶ。「専用の GPU」とは言わない(「専用」は、VRAM の専用メモリを指す)。
/// 括弧の前の空白は半角 1 つ。細部の名前(HRESULT・MiB)は、調べる手がかりとして括弧の中に残す。
/// </summary>
internal static class GpuSelectionMessages
{
    /// <summary>画面の文に書く、VRAM の目安(README の「VRAM は 8GB 以上」と同じ言い方)。線の数字そのものは <see cref="GpuSelector.MinimumDedicatedMiB"/>。</summary>
    private const string VramGuide = "VRAM 8GB 以上";

    /// <summary>実体のある GPU が 1 つも無い(ソフトウェアのアダプターだけ)。</summary>
    public static string NoHardwareGpu() =>
        "GPU を使えません。GPU のドライバが入っているか確かめてください (Windows が見つけたのは、GPU の代わりに CPU で画面を描く仕組みだけでした)";

    /// <summary>内蔵 GPU しか無い。</summary>
    public static string OnlyIntegratedGpu() =>
        $"内蔵でない別付けの GPU が見つかりません。別付けの GPU ({VramGuide}) を載せた PC で使ってください。載せている場合は、その GPU のドライバが入っているか確かめてください (見つかったのは内蔵 GPU だけでした)";

    /// <summary>
    /// いちばん大きい専用メモリが、線に届かない。止まるのは、VRAM を多く使う VLM の段(テキスト検索のインデックスを作る段)だけ。
    /// 特徴ベクトルを作る段がこの GPU で動くかは測っていないので、文では言わない(動くとも、動かないとも)。
    /// </summary>
    public static string BelowMinimumVram(string name, ulong dedicatedBytes, ulong minimumBytes) =>
        $"テキスト検索のインデックスを作れません。{VramGuide}の GPU を載せた PC で使ってください ({Named(name)}専用メモリ {Mib(dedicatedBytes)} MiB。下限 {Mib(minimumBytes)} MiB)";

    /// <summary>規則に要る性質を、ドライバーが答えなかった(通さずに止める)。<paramref name="what"/> は、答えなかった性質の言い方。</summary>
    public static string PropertyUnanswered(string name, string what) =>
        $"GPU の種類を確かめられません。GPU のドライバを更新するか、入れ直してください ({Named(name)}ドライバが「{what}」に答えませんでした)";

    /// <summary>選んだ GPU が、Windows のグラフィックスの一覧(DirectML の番号の元)に見つからない。</summary>
    public static string NotFoundInGraphicsList(string name, string detail) =>
        $"使う GPU を特定できません。アプリを起動し直し、直らなければ GPU のドライバを入れ直してください ({Named(name)}{detail})";

    /// <summary>GPU の一覧を、Windows から読めなかった。<paramref name="detail"/> は、失敗した呼びと HRESULT。</summary>
    public static string EnumerationFailed(string detail) =>
        $"GPU の一覧を Windows から読めません。GPU のドライバを確かめ、Windows を更新してください ({detail})";

    private static string Named(string name) => ScreenName(name) is { Length: > 0 } n ? n + ": " : "";

    private static readonly Regex TrademarkMark = new(@"\((?:R|TM|C)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// 画面の文に入れる、GPU の名前。名前は DXGI が返す文字列で、<c>AMD Radeon(TM) Graphics</c> のように、括弧を含むものがある。
    /// 画面は、半角の「(」の前に空白を入れ(<c>UiText.Plain</c>。ADR 0038)、細部の括弧の中に括弧が入れ子になるので、
    /// 商標の印 <c>(R)</c>・<c>(TM)</c>・<c>(C)</c> を空白に替えて(重なった空白は 1 つにする)、残った括弧は角括弧にする。ログの行には、DXGI が返した名前のまま書く。
    /// </summary>
    public static string ScreenName(string name)
    {
        // 印は空白に置き換える(印の後ろに空白が無い名前でも、語がつながらない)。重なった空白は、すぐ下で 1 つにする
        string s = TrademarkMark.Replace(name, " ").Replace('(', '[').Replace(')', ']');
        return Regex.Replace(s, @"\s+", " ", RegexOptions.CultureInvariant).Trim();
    }

    private static string Mib(ulong bytes) => (bytes / 1048576UL).ToString(CultureInfo.InvariantCulture);
}
