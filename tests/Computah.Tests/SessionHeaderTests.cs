using Assist;
using Xunit;

namespace Computah.Tests;

/// The bubble's header: a session's size is kept with it (a reopened bubble shows it at once, not "after the next reply").
[Collection("session store")]
public class SessionHeaderTests
{
    [Fact]
    public void Context_size_survives_a_reload()
    {
        var store = SessionStore.Load();
        var rec = store.Create("claude");
        rec.History.Add(new Turn(true, "hi", null));
        rec.ContextTokens = 48_213;
        store.Save();
        Assert.Equal(48_213, SessionStore.Load().Sessions.Single(s => s.Id == rec.Id).ContextTokens);

        rec.ContextTokens = 0;   // compacted: not known again until the next request
        store.Save();
        Assert.Equal(0, SessionStore.Load().Sessions.Single(s => s.Id == rec.Id).ContextTokens);
        store.Remove(rec);
        store.Save();
    }
}
