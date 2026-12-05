using System;
using Ohanami.Core.Native;
using Xunit;

namespace Ohanami.App.Tests;

/// <summary>
/// フォルダを選ぶダイアログのあとの立て直しの記録(<see cref="FolderPicker.AfterDialog"/>)。ダイアログ自身は開かない(利用者の画面に窓が出る。ShellBoundaryGuardTests)。
/// 本物の立て直しが、外れた旗を立てることは、Core のテスト(<c>WindowsErrorReportingTests</c>)が見る。
/// </summary>
public sealed class FolderPickerTests
{
    [Fact]
    public void A_flag_that_was_still_set_leaves_no_log()
    {
        var log = new TestLog();

        FolderPicker.AfterDialog(log, () => new ErrorModeReapplied(WasCleared: false, IsSet: true, Before: 2, After: 2));

        Assert.Empty(log.Messages);
    }

    [Fact]
    public void A_flag_that_was_cleared_and_set_again_is_logged_as_information_with_the_before_and_after_values()
    {
        var log = new TestLog();

        FolderPicker.AfterDialog(log, () => new ErrorModeReapplied(WasCleared: true, IsSet: true, Before: 1, After: 3));

        Assert.Equal(
            ["INFO フォルダを選ぶダイアログのあとに、Windows のエラー報告を止める旗が外れていた。立て直した(前 0x00000001 → 後 0x00000003)"],
            log.Messages);
    }

    [Fact]
    public void A_flag_that_could_not_be_set_again_is_a_warning_and_not_an_exception()
    {
        var log = new TestLog();

        FolderPicker.AfterDialog(log, () => new ErrorModeReapplied(WasCleared: true, IsSet: false, Before: 1, After: 1));

        Assert.Equal(
            ["WARN フォルダを選ぶダイアログのあとに、Windows のエラー報告を止める旗が外れていて、立て直せなかった(前 0x00000001 → 後 0x00000001)"],
            log.Messages);
    }
}
