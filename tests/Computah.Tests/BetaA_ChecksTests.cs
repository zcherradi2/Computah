using Assist;
using Xunit;

namespace Computah.Tests;

/// Checks.Evaluate for every key, and Checks.RunAsync polling, timeouts and Esc (Reader replaced).
[Collection("checks reader")]
public class BetaA_ChecksTests
{
    static HintTag C(params (string, string)[] attrs)
    {
        var t = new HintTag { Name = "action" };
        t.Attr["type"] = "check";
        foreach (var (k, v) in attrs) t.Attr[k] = v;
        return t;
    }

    static readonly Checks.State Word = new("Report.docx - Word", "WINWORD", "Page 1 content", "Dear Sir",
        new List<(string, string)> { ("Save", "button"), ("Bold", "checkbox"), ("Recipient name", "field") }, p => p == @"C:\out\a.pdf", null);

    [Theory]
    [InlineData("window", "report.DOCX")]
    [InlineData("window", "  Word  ")]
    [InlineData("process", "winword")]
    [InlineData("process", "WINWORD.EXE")]
    [InlineData("element", "recipient")]
    [InlineData("element", "Report.docx")]     // the window title counts as present when no role is asked
    [InlineData("gone", "Save As")]
    [InlineData("focused", "page 1")]
    [InlineData("value", "dear")]
    [InlineData("file", @"C:\out\a.pdf")]
    public void Each_key_passes_when_it_holds(string key, string value) => Assert.True(Checks.Evaluate(C((key, value)), Word).Ok);

    [Theory]
    [InlineData("window", "Excel")]
    [InlineData("process", "excel")]
    [InlineData("element", "Print")]
    [InlineData("gone", "Bold")]
    [InlineData("gone", "Word")]                // still in the title
    [InlineData("focused", "Ribbon")]
    [InlineData("value", "Hello")]
    [InlineData("file", @"C:\out\b.pdf")]
    [InlineData("file", @"out\a.pdf")]          // relative: needs a full path
    [InlineData("clipboard", "x")]              // nothing on the clipboard
    public void Each_key_fails_when_it_does_not(string key, string value)
    {
        var (ok, why) = Checks.Evaluate(C((key, value)), Word);
        Assert.False(ok);
        Assert.NotEmpty(why);
    }

    [Theory]
    [InlineData("window")]
    [InlineData("process")]
    [InlineData("element")]
    [InlineData("gone")]
    [InlineData("focused")]
    [InlineData("value")]
    [InlineData("file")]
    [InlineData("clipboard")]
    public void An_empty_value_checks_nothing_and_fails(string key)
    {
        var (ok, why) = Checks.Evaluate(C((key, "  ")), Word);
        Assert.False(ok);
        Assert.Contains("checks nothing", why);
    }

    [Fact]
    public void A_role_needs_an_element_of_that_kind_and_the_title_no_longer_counts()
    {
        Assert.True(Checks.Evaluate(C(("element", "bold"), ("role", "check")), Word).Ok);
        Assert.False(Checks.Evaluate(C(("element", "Save"), ("role", "field")), Word).Ok);
        Assert.False(Checks.Evaluate(C(("element", "Report"), ("role", "button")), Word).Ok);
        Assert.False(Checks.Evaluate(C(("role", "button")), Word).Ok);                       // a role alone checks nothing
        Assert.False(Checks.Evaluate(C(("element", "Save"), ("role", "")), Word).Ok);        // an empty role is refused
    }

    [Fact]
    public void Every_failing_condition_is_reported_together()
    {
        var (ok, why) = Checks.Evaluate(C(("window", "Excel"), ("value", "Hi"), ("file", @"C:\nope.txt")), Word);
        Assert.False(ok);
        Assert.Contains("Excel", why);
        Assert.Contains("Dear Sir", why);
        Assert.Contains("nope.txt", why);
        Assert.Equal(2, why.Count(c => c == ';'));
    }

    [Fact]
    public void Long_values_are_shortened_in_the_report()
    {
        var s = Word with { FocusedValue = new string('z', 500) + "\nmore" };
        var (_, why) = Checks.Evaluate(C(("value", "nothing like it")), s);
        Assert.True(why.Length < 250, why);
    }

    [Fact]
    public void Describe_names_every_condition()
    {
        var d = Checks.Describe(C(("window", "A"), ("process", "b"), ("element", "c"), ("role", "button"), ("gone", "d"), ("focused", "e"), ("value", "f"), ("file", "g"), ("clipboard", "h")));
        foreach (var part in new[] { "window \"A\"", "app b", "button \"c\" present", "\"d\" gone", "focus on \"e\"", "contains \"f\"", "file g", "clipboard contains \"h\"" })
            Assert.Contains(part, d);
        Assert.Equal("check (nothing to check)", Checks.Describe(C()));
    }

    static async Task<(bool Ok, string Why, long Ms)> Run(HintTag a, Func<HintTag, Task<Checks.State>> reader, Action<EscWatch>? during = null)
    {
        var old = Checks.Reader;
        Checks.ResetInflight();
        Checks.Reader = reader;
        try
        {
            using var esc = new EscWatch();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var run = Checks.RunAsync(a, esc);
            during?.Invoke(esc);
            var (ok, why) = await run.WaitAsync(TimeSpan.FromSeconds(20));
            return (ok, why, sw.ElapsedMilliseconds);
        }
        finally { Checks.Reader = old; Checks.ResetInflight(); }
    }

    [Fact]
    public async Task A_condition_that_comes_true_later_passes_on_a_later_poll()
    {
        int reads = 0;
        var (ok, _, ms) = await Run(C(("window", "Save As")), _ => Task.FromResult(++reads < 3 ? Word : Word with { Title = "Save As" }));
        Assert.True(ok);
        Assert.True(reads >= 3);
        Assert.InRange(ms, 400, 2500);
    }

    [Fact]
    public async Task A_condition_that_holds_at_once_returns_at_once()
    {
        var (ok, _, ms) = await Run(C(("window", "Word")), _ => Task.FromResult(Word));
        Assert.True(ok);
        Assert.True(ms < 200, $"{ms} ms");
    }

    [Theory]
    [InlineData("50", 200)]        // clamped up to 200 ms
    [InlineData("abc", 3000)]      // the default
    [InlineData("-1", 200)]
    public async Task Timeouts_are_clamped(string timeout, int expected)
    {
        var (ok, why, ms) = await Run(C(("window", "Excel"), ("timeout", timeout)), _ => Task.FromResult(Word));
        Assert.False(ok);
        Assert.Contains("Excel", why);
        Assert.InRange(ms, expected - 50, expected + 800);
    }

    [Fact]
    public async Task A_reader_that_never_answers_fails_at_the_timeout_and_says_so()
    {
        var never = new TaskCompletionSource<Checks.State>();
        var (ok, why, ms) = await Run(C(("window", "Word"), ("timeout", "400")), _ => never.Task);
        Assert.False(ok);
        Assert.Contains("isn't responding", why);
        Assert.InRange(ms, 350, 1500);
    }

    [Fact]
    public async Task A_reader_that_stops_answering_after_a_failed_read_reports_that_read()
    {
        int reads = 0;
        var never = new TaskCompletionSource<Checks.State>();
        var (ok, why, _) = await Run(C(("window", "Save As"), ("timeout", "1000")), _ => ++reads == 1 ? Task.FromResult(Word) : never.Task);
        Assert.False(ok);
        Assert.Contains("Report.docx", why);    // what was last seen, not "isn't responding"
    }

    [Fact]
    public async Task Esc_stops_a_polling_check_at_once()
    {
        var (ok, why, ms) = await Run(C(("window", "Excel"), ("timeout", "15000")), _ => Task.FromResult(Word),
            esc => _ = Task.Run(async () => { await Task.Delay(300); esc.Stop(); }));
        Assert.False(ok);
        Assert.Equal("you pressed Esc", why);
        Assert.True(ms < 2000, $"{ms} ms");
    }

    [Fact]
    public async Task A_second_check_waits_on_the_stuck_read_instead_of_starting_another()
    {
        int started = 0;
        var never = new TaskCompletionSource<Checks.State>();
        var old = Checks.Reader;
        Checks.ResetInflight();
        Checks.Reader = _ => { Interlocked.Increment(ref started); return never.Task; };
        try
        {
            using var esc = new EscWatch();
            await Checks.RunAsync(C(("window", "a"), ("timeout", "200")), esc);
            await Checks.RunAsync(C(("window", "b"), ("timeout", "200")), esc);
            Assert.Equal(1, started);
        }
        finally { never.TrySetResult(Word); Checks.Reader = old; Checks.ResetInflight(); }
    }
}
