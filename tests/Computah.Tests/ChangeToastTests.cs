using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Assist;
using Xunit;

namespace Computah.Tests;

/// A canvas image's file change is a small notice, not the big card: one per file, a few at most, the diff on hover.
public class ChangeToastTests
{
    static void Sta(Action a)
    {
        Exception? error = null;
        var t = new Thread(() => { try { a(); } catch (Exception ex) { error = ex; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start(); t.Join();
        if (error != null) throw new Exception("on the STA thread: " + error, error);
    }

    static List<ChangeToast> Open() =>
        ((List<ChangeToast>)typeof(ChangeToast).GetField("Open", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!)
        .Where(t => !(bool)typeof(ChangeToast).GetField("closing", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(t)!).ToList();

    static void Pump()
    {
        var f = new System.Windows.Threading.DispatcherFrame();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => f.Continue = false);
        System.Windows.Threading.Dispatcher.PushFrame(f);
    }

    [Fact]
    public void One_notice_per_file_a_few_at_most_and_a_click_opens_every_edit_of_it()
    {
        Sta(() =>
        {
            var area = new Rect(-6000, -6000, 1400, 900);   // off screen
            var dir = @"C:\Users\x\AppData\Local\Computah\canvas-images\app_1234\Web\src\app\header";
            string before = string.Join("\n", Enumerable.Range(1, 40).Select(i => $"  line{i}: {i}px;"));
            var c1 = new FileChange(Path.Combine(dir, "header.component.scss"), before, before.Replace("line20: 20px", "line20: 340px"), "Edit", null, null, "Claude Code");
            var c2 = c1 with { Before = c1.After, After = c1.After!.Replace("line30: 30px", "line30: 31px") };
            IReadOnlyList<FileChange>? opened = null;
            ChangeToast.Show(c1, area, all => opened = all);
            ChangeToast.Show(c2, area, all => opened = all);
            Pump();
            var t = Assert.Single(Open());
            Assert.True(t.Left + t.ActualWidth <= area.Right && t.Top + t.ActualHeight <= area.Bottom, "in the lower right of the screen");
            Assert.True(t.Left > area.Right - 450 && t.Top > area.Bottom - 250, "in the lower right of the screen");

            // hover: the changed lines
            typeof(ChangeToast).GetMethod("ShowPeek", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(t, null);
            var peek = (Popup)typeof(ChangeToast).GetField("peek", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(t)!;
            var lines = ((StackPanel)((Border)peek.Child).Child).Children.OfType<TextBlock>().Select(x => x.Text).ToList();
            Assert.Contains(lines, l => l.Contains("+ ") && l.Contains("line20: 340px"));
            Assert.Contains(lines, l => l.Contains("− ") && l.Contains("line20: 20px"));
            Assert.Contains(lines, l => l.Contains("line31: 31px") || l.Contains("line30: 31px"));
            Assert.DoesNotContain(lines, l => l.Contains("line5:"));   // far from the change
            Save((Border)t.Content, "toast.png");
            Save((Border)peek.Child, "toast-peek.png");
            peek.IsOpen = false;

            // click: the card gets both edits, the notice goes
            ((Border)t.Content).RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
            Assert.Equal(2, opened!.Count);
            Assert.Empty(Open());

            // many files: four at most, stacked upward
            for (int i = 0; i < 6; i++)
                ChangeToast.Show(c1 with { Path = Path.Combine(dir, $"f{i}.html") }, area, _ => { });
            Pump();
            var shown = Open();
            Assert.Equal(4, shown.Count);
            for (int i = 1; i < shown.Count; i++) Assert.True(shown[i].Top > shown[i - 1].Top, "newest at the bottom");
            ChangeToast.CloseAll();
        });
    }

    static void Save(FrameworkElement e, string name)
    {
        var dir = Environment.GetEnvironmentVariable("CZ_SHOTS");
        if (string.IsNullOrEmpty(dir)) return;
        e.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        e.Arrange(new Rect(e.DesiredSize));
        var bmp = new RenderTargetBitmap((int)Math.Ceiling(e.DesiredSize.Width), (int)Math.Ceiling(e.DesiredSize.Height), 96, 96, PixelFormats.Pbgra32);
        bmp.Render(e);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var f = File.Create(Path.Combine(dir, name));
        enc.Save(f);
    }

    [Fact]
    public void A_canvas_images_marks_arent_shown_as_the_change()
    {
        Assert.Equal("<h1>Hello</h1>", ChangeToast.Plain("<h1 data-cz-src=\"index.html:3\">Hello</h1>"));
        Assert.Null(ChangeToast.Plain(null));
    }
}
