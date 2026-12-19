using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace Assist;

/// The first ten minutes. After the first-run agent picker: a coach card by the floating button ("go to any app, press
/// Alt+A"). For the person's first few messages (Settings.OnboardingTurns, set to 3 on a first run only): starter
/// chips that fit the app in front (one click sends), and instructions that keep the answer short and make it point at
/// something on their real screen, the thing no chat window can do.
static class FirstLook
{
    public const int Turns = 3;

    // ---------- the tour: a practice page in the person's own browser ----------

    /// The practice page's title (tour/practice.html): its browser window's title starts with it.
    public const string PracticeTitle = "Computah practice page";

    public static bool IsPractice(string? windowTitle) => windowTitle?.Contains(PracticeTitle, StringComparison.OrdinalIgnoreCase) == true;

    /// Writes the practice page to %LOCALAPPDATA%\Computah\tour and opens it in the default browser. A page of the
    /// person's own browser, not a Computah window: Computah's own windows are left out of its screenshots and never
    /// clicked, so the agent couldn't see or fix anything there.
    public static string? OpenPractice()
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Computah", "tour");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "practice.html");
            using (var res = typeof(FirstLook).Assembly.GetManifestResourceStream("practice.html")!)
            using (var f = File.Create(file)) res.CopyTo(f);
            Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
            Paths.Log("tour: practice page opened");
            return file;
        }
        catch (Exception ex) { Paths.Log("tour: " + ex.Message); return null; }
    }

    /// Opens the practice page with the coach card that says what to do on it.
    public static void StartTour(Rect? near)
    {
        if (OpenPractice() == null) { ShowCoach(near); return; }
        ShowCoach(near, "Your practice page is open",
            "It's in your browser. Keep it in front and press Alt+A: Computah sees the page and can point at things on it, or fix them for you.",
            TimeSpan.FromMinutes(4));
    }

    /// Three one-click starters for the app in front (the practice page has its own, one per step).
    public static IReadOnlyList<string> Starters(string processName, string? windowTitle = null)
    {
        if (IsPractice(windowTitle))
            return new[] { "Find the mistake on this page and point at it", "Fix the total for me", "What else can you do?" };
        var p = (processName ?? "").ToLowerInvariant();
        if (p is "msedge" or "chrome" or "firefox" or "brave" or "opera" or "vivaldi" or "arc")
            return new[] { "Summarise this page and point at what matters", "What should I click next here?", "Explain the hardest part of this page simply" };
        if (p is "excel")
            return new[] { "Explain the formula in the selected cell", "What's odd or wrong in this sheet?", "How do I chart this data?" };
        if (p is "winword" or "powerpnt" or "onenote" or "notion" or "obsidian")
            return new[] { "Improve what I've written here", "Summarise this in 3 bullets", "Point at what's unclear" };
        if (p is "code" or "devenv" or "rider64" or "idea64" or "pycharm64" or "cursor" or "windsurf" or "zed")
            return new[] { "Explain this code and point at the important line", "Is there a bug on screen?", "What does this error mean?" };
        if (p is "outlook" or "olk" or "thunderbird" or "slack" or "teams" or "ms-teams" or "discord" or "whatsapp" or "telegram")
            return new[] { "Summarise this conversation", "Draft a reply (don't send it)", "What's being asked of me here?" };
        if (p is "explorer")
            return new[] { "What's in this folder, in plain words?", "Which of these files can I safely delete?", "Point at the biggest files" };
        return new[] { "What am I looking at? Show me the 3 things worth knowing", "What should I click next here?", "Explain this screen simply" };
    }

    /// Added to the instructions while onboarding turns are left ("" afterwards).
    public static string PromptFor(int turnsLeft, string name, bool firstTurn) => turnsLeft <= 0 ? "" :
        "\n\nFIRST LOOK: this is one of the person's first messages to Computah. Answer in at most 3 short sentences, and " +
        "show, don't only tell: include at least one point or box hint on their real screen, aimed with element=\"N\" from " +
        "the element list." + (firstTurn && name.Length > 0 ? $" Greet them once by name ({name})." : "");

    // ---------- the coach card ----------

    static Window? coach;

    /// Shows the coach card next to the floating button (or the bottom-right corner) for up to 2 minutes.
    public static void ShowCoach(Rect? near, string title = "Try it now",
        string body = "Go to any app you're working in, then press Alt+A.\nComputah sees what you see and can point at things on your screen.",
        TimeSpan? stay = null)
    {
        Close();
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = title, Foreground = Brushes.White, FontSize = 14, FontWeight = FontWeights.SemiBold });
        text.Children.Add(new TextBlock
        {
            Text = body,
            Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xCC, 0xD6)), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0),
        });
        coach = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true, ShowInTaskbar = false,
            ShowActivated = false, Width = 320, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            Content = new Border
            {
                Child = text, Padding = new Thickness(14, 10, 14, 12), Margin = new Thickness(10), CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x1C, 0x1E, 0x28)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x5C, 0xE1, 0xFF)), BorderThickness = new Thickness(1.5),
                Effect = new DropShadowEffect { Color = Color.FromRgb(0x5C, 0xE1, 0xFF), BlurRadius = 18, ShadowDepth = 0, Opacity = 0.6 },
            },
        };
        coach.SourceInitialized += (_, _) => Native.MakeNoActivate(new WindowInteropHelper(coach).Handle);
        coach.MouseLeftButtonUp += (_, _) => Close();
        var area = SystemParameters.WorkArea;
        coach.Left = near is { } r ? Math.Max(area.Left, r.Left - 330) : area.Right - 340;
        coach.Top = near is { } r2 ? Math.Max(area.Top, r2.Top - 20) : area.Bottom - 160;
        coach.Show();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = stay ?? TimeSpan.FromMinutes(2) };
        timer.Tick += (_, _) => { timer.Stop(); Close(); };
        timer.Start();
    }

    public static void Close() { coach?.Close(); coach = null; }
}
