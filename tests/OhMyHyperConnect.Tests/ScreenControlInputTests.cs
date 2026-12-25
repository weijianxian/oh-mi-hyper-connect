using OhMyHyperConnect.Core.Devices;
using OhMyHyperConnect.Transfer.Protocol;

namespace OhMyHyperConnect.Tests;

[TestClass]
public sealed class ScreenControlInputTests
{
    [TestMethod]
    public void AnchorFollowsTheVideoWhenLetterboxingAndResolutionChange()
    {
        Assert.IsNull(ScreenPoint.Map(99, 300, 400, 400, 1080, 2160, false));
        var point = ScreenPoint.Map(150, 300, 400, 400, 1080, 2160, false);
        Assert.IsNotNull(point);
        var x = point.Value.X / 1080.0;
        var y = point.Value.Y / 2160.0;
        var original = ScreenViewport.Fit(400, 400, 1080, 2160);
        var resized = ScreenViewport.Fit(300, 800, 720, 1440);
        Assert.IsNotNull(original);
        Assert.IsNotNull(resized);
        Assert.AreEqual((150.0, 300.0), original.Value.Project(x, y));
        Assert.AreEqual((75.0, 550.0), resized.Value.Project(x, y));
        Assert.IsNull(ScreenPoint.Map(75, 99, 300, 800, 720, 1440, false));
        Assert.IsNull(ScreenViewport.Fit(0, 400, 720, 1440));
        Assert.IsNull(ScreenViewport.Fit(400, double.NaN, 720, 1440));
    }

    [TestMethod]
    public void CompositionSendsOnlyTheFinalSelectionAndAllowsTheSameSelectionAgain()
    {
        var input = new ScreenTextComposition();
        for (var index = 0; index < 2; index++)
        {
            input.Begin();
            input.Changed();
            Assert.IsTrue(input.OwnsKeys);
            Assert.IsNull(input.Take("pin"));
            input.Changed();
            Assert.IsNull(input.Take("pinyin"));
            input.End();
            input.Changed();
            Assert.IsTrue(input.OwnsKeys);
            Assert.AreEqual(new ScreenInput.Text("拼音"), input.Take("拼音"));
            Assert.IsFalse(input.OwnsKeys);
            input.End();
            Assert.IsNull(input.Take("拼音"));
        }
    }

    [TestMethod]
    public void CancelDropsDraftsAndPendingCommits()
    {
        var input = new ScreenTextComposition();
        input.Begin();
        input.Changed();
        input.Cancel();
        input.End();
        Assert.IsNull(input.Take("cao"));
        input.Begin();
        input.End();
        Assert.IsNull(input.Take(""));
        Assert.IsFalse(input.OwnsKeys);
        input.Begin();
        input.End();
        input.Cancel();
        Assert.IsNull(input.Take("草"));
        input.Changed();
        Assert.AreEqual(new ScreenInput.Text("a"), input.Take("a"));
    }

    [TestMethod]
    public void PlainTextPreservesSpacesAndSurrogatePairsWithoutSendingControlKeys()
    {
        var input = new ScreenTextComposition();
        input.Changed();
        Assert.AreEqual(new ScreenInput.Text(" "), input.Take(" "));
        input.Changed();
        Assert.IsNull(input.Take("\uD83D"));
        input.Changed();
        Assert.AreEqual(new ScreenInput.Text("😀"), input.Take("😀"));
        input.Changed();
        Assert.IsNull(input.Take("\uDE00"));
        input.Changed();
        Assert.IsNull(input.Take("\r"));
        input.Changed();
        Assert.IsNull(input.Take(new string('a', ScreenInput.Text.MaxLength + 1)));
    }

    [TestMethod]
    [DataRow(120, false, false, ScreenPointerAction.ScrollUp, "030A000000082A18062818303F3801")]
    [DataRow(-120, false, false, ScreenPointerAction.ScrollDown, "030A000000082A18072818303F3801")]
    [DataRow(-120, true, false, ScreenPointerAction.ScrollLeft, "030A000000082A18082818303F3801")]
    [DataRow(120, true, false, ScreenPointerAction.ScrollRight, "030A000000082A18092818303F3801")]
    [DataRow(120, false, true, ScreenPointerAction.ScrollLeft, "030A000000082A18082818303F3801")]
    [DataRow(-120, false, true, ScreenPointerAction.ScrollRight, "030A000000082A18092818303F3801")]
    [DataRow(120, true, true, ScreenPointerAction.ScrollRight, "030A000000082A18092818303F3801")]
    public void OneDetentSendsOneUnitAtThePointer(int delta, bool horizontal, bool shift,
        ScreenPointerAction expected, string frame)
    {
        var (action, steps) = new ScreenWheel().Accumulate(delta, horizontal, shift);
        Assert.AreEqual(expected, action);
        Assert.AreEqual(1, steps);
        Assert.AreEqual(frame, Convert.ToHexString(XiaomiCastProtocol.Pointer(42, action, new ScreenPoint(24, 63))));
    }

    [TestMethod]
    public void SmoothWheelKeepsSignedRemaindersPerAxis()
    {
        var wheel = new ScreenWheel();
        Assert.AreEqual(0, wheel.Accumulate(90, false, false).Steps);
        Assert.AreEqual(0, wheel.Accumulate(-60, true, false).Steps);
        Assert.AreEqual(0, wheel.Accumulate(-30, false, false).Steps);
        Assert.AreEqual((ScreenPointerAction.ScrollLeft, 1), wheel.Accumulate(60, false, true));
        Assert.AreEqual((ScreenPointerAction.ScrollUp, 2), wheel.Accumulate(210, false, false));
        Assert.AreEqual((ScreenPointerAction.ScrollUp, 1), wheel.Accumulate(90, false, false));
    }

    [TestMethod]
    public void WheelBoundsBurstsAndDropsOldMotionOnReset()
    {
        var wheel = new ScreenWheel();
        Assert.AreEqual((ScreenPointerAction.ScrollDown, 8), wheel.Accumulate(-1230, false, false));
        Assert.AreEqual(0, wheel.Accumulate(-30, false, false).Steps);
        Assert.AreEqual((ScreenPointerAction.ScrollRight, 8), wheel.Accumulate(int.MinValue, false, true));
        wheel.Reset();
        Assert.AreEqual(0, wheel.Accumulate(-119, false, false).Steps);
        Assert.AreEqual(0, wheel.Accumulate(119, true, false).Steps);
        Assert.AreEqual((ScreenPointerAction.ScrollDown, 1), wheel.Accumulate(-1, false, false));
    }
}
