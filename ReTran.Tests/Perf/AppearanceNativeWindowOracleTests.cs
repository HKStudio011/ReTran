using System.Drawing;
using System.Drawing.Imaging;
using Color = System.Drawing.Color;

namespace ReTran.Tests.Perf;

public sealed class AppearanceNativeWindowOracleTests
{
    [Fact]
    public void PresentationAlphaMask_UsesBothBackgroundsAndRejectsOutsideChanges()
    {
        using var expected = new Bitmap(2, 1, PixelFormat.Format32bppArgb);
        expected.SetPixel(0, 0, Color.FromArgb(0, 0, 0, 0));
        expected.SetPixel(1, 0, Color.FromArgb(255, 20, 30, 40));
        byte[] emptyBlack = [0, 0, 0, 255, 0, 0, 0, 255];
        byte[] styleBlack = [0, 0, 0, 255, 40, 30, 20, 255];
        byte[] emptyWhite = [255, 255, 255, 255, 255, 255, 255, 255];
        byte[] styleWhite = [255, 255, 255, 255, 240, 230, 220, 255];

        bool passed = AppearanceVerificationHarness.EvaluatePresentationAlphaMask(
            expected, emptyBlack, styleBlack, emptyWhite, styleWhite,
            out long outsideChanges, out long missingChanges);
        Assert.True(passed);
        Assert.Equal(0, outsideChanges);
        Assert.Equal(0, missingChanges);

        styleBlack[1] = 1;
        passed = AppearanceVerificationHarness.EvaluatePresentationAlphaMask(
            expected, emptyBlack, styleBlack, emptyWhite, styleWhite,
            out outsideChanges, out missingChanges);
        Assert.False(passed);
        Assert.Equal(1, outsideChanges);
        Assert.Equal(0, missingChanges);
    }
}
