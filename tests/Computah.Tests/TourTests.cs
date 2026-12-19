using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Assist;
using Xunit;

namespace Computah.Tests;

/// The first-run tour: the practice page (tour/practice.html, embedded) and what Computah does when it's in front.
public class TourTests
{
    static string Page()
    {
        using var s = typeof(FirstLook).Assembly.GetManifestResourceStream("practice.html");
        Assert.NotNull(s);
        return new StreamReader(s!).ReadToEnd();
    }

    [Fact]
    public void The_practice_page_ships_inside_Computah_and_its_title_is_the_one_Computah_recognises()
    {
        var html = Page();
        var title = Regex.Match(html, "<title>(.*?)</title>").Groups[1].Value;
        Assert.Equal(FirstLook.PracticeTitle, title);
        // how the browser shows it: "<page title> - Personal - Microsoft Edge", "<page title> - Google Chrome"…
        Assert.True(FirstLook.IsPractice(title + " - Personal - Microsoft​ Edge"));
        Assert.True(FirstLook.IsPractice("computah PRACTICE page — Mozilla Firefox"));
        Assert.False(FirstLook.IsPractice("Computah browser"));
        Assert.False(FirstLook.IsPractice(null));
    }

    [Fact]
    public void The_mistake_on_the_page_is_real_and_the_page_checks_for_the_right_total()
    {
        var html = Page();
        var amounts = Regex.Matches(html, "<td class=\"n\">(\\d+)</td><td class=\"n\">([\\d.]+)</td><td class=\"n\">([\\d.]+)</td>")
            .Select(m => (q: int.Parse(m.Groups[1].Value), p: decimal.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture),
                          a: decimal.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture))).ToList();
        Assert.Equal(3, amounts.Count);
        Assert.All(amounts, r => Assert.Equal(r.q * r.p, r.a));   // the rows are right…
        var sum = amounts.Sum(r => r.a);
        Assert.Equal(84.80m, sum);
        Assert.Contains("id=\"total\" aria-label=\"Total\" value=\"87.80\"", html);   // …the total isn't
        Assert.Contains("- 84.8) < 0.001", html);                                     // and fixing it is noticed
        Assert.Contains("84.80, not 87.80", html);
    }

    [Fact]
    public void On_the_practice_page_the_chips_match_the_steps_and_elsewhere_they_fit_the_app()
    {
        var tour = FirstLook.Starters("msedge", "Computah practice page - Personal - Microsoft Edge");
        Assert.Equal("Find the mistake on this page and point at it", tour[0]);
        Assert.Equal("Fix the total for me", tour[1]);
        var html = Page();
        Assert.Contains("“Find the mistake on this page and point at it.”", html);
        Assert.Contains("“Fix the total for me.”", html);
        Assert.Contains("Summarise this page", FirstLook.Starters("msedge", "Some news - Microsoft Edge")[0]);
        Assert.Contains("formula", FirstLook.Starters("EXCEL", null)[0]);
    }

    [Fact]
    public void The_welcome_card_offers_the_three_control_settings_and_recommends_asking_first()
    {
        Assert.Equal(new[] { "ask", "off", "on" }, WelcomeWindow.Choices.Select(c => c.Value));
        Assert.Contains("Recommended", WelcomeWindow.Choices[0].Detail);
        Assert.Contains("Esc", WelcomeWindow.Choices.Single(c => c.Value == "on").Detail);
    }

    [Fact]
    public void What_the_page_says_about_the_tray_matches_the_tray_menu()
    {
        var html = Page();
        var app = File.ReadAllText(Path.Combine(Paths.Root, "src", "App.cs"));
        foreach (var item in new[] { "Computah browser", "Canvases", "New canvas", "Telegram", "Take the tour", "Mouse && keyboard control" })
            Assert.Contains($"\"{item}\"", app);
        Assert.Contains("tray icon → Take the tour", html);
        Assert.Contains("Mouse &amp; keyboard control", html);
    }
}
