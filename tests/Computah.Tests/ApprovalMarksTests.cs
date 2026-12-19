using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// While an approval card waits, its steps' targets are marked on screen with the card's numbers.
public class ApprovalMarksTests
{
    static HintTag Act(params (string k, string v)[] attrs)
    {
        var t = new HintTag { Name = "action" };
        foreach (var (k, v) in attrs) t.Attr[k] = v;
        return t;
    }

    [Fact]
    public void Steps_with_a_place_get_a_numbered_mark_and_the_steps_are_left_alone()
    {
        var acts = new List<HintTag>
        {
            Act(("type", "click"), ("element", "12")),
            Act(("type", "key"), ("keys", "ctrl+s")),
            Act(("type", "click"), ("x", "400"), ("y", "300"), ("image", "2")),
            Act(("type", "drag"), ("x1", "10"), ("y1", "20"), ("x2", "110"), ("y2", "20")),
            Act(("type", "wait"), ("ms", "500")),
            Act(("type", "type"), ("text", "hi")),
        };
        var marks = BubbleWindow.ApprovalMarks(acts);
        Assert.Equal(3, marks.Count);
        Assert.Equal(("box", "12", "Step 1"), (marks[0].Type, marks[0].Get("element"), marks[0].Label));
        Assert.Equal(("box", "386", "286", "Step 3", 2), (marks[1].Type, marks[1].Get("x"), marks[1].Get("y"), marks[1].Label, marks[1].Image));
        Assert.Equal(("underline", "110", "Step 4"), (marks[2].Type, marks[2].Get("x2"), marks[2].Label));
        Assert.Equal("400", acts[2].Get("x"));                     // copies: the step to run is unchanged
        Assert.Null(acts[0].Label);
    }

    [Fact]
    public void Held_marks_stay_until_the_overlay_closes()
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            try
            {
                var monitor = new System.Drawing.Rectangle(-30000, -30000, 800, 600);   // off every real screen
                var o = new HintOverlay(monitor) { Hold = true };
                o.Show();
                var m = new HintTag(); m.Attr["type"] = "box"; m.Attr["x"] = "100"; m.Attr["y"] = "100"; m.Attr["w"] = "40"; m.Attr["h"] = "40"; m.Attr["seconds"] = "2";
                o.Add(m, ScreenMap.Identity(monitor));
                var frame = new DispatcherFrame();
                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.6) };
                timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
                timer.Start();
                Dispatcher.PushFrame(frame);
                Assert.Equal(1, o.Count);   // past its 2 s: still there
                o.Close();
            }
            catch (Exception ex) { error = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start(); t.Join();
        if (error != null) throw new Exception(error.Message, error);
    }
}
