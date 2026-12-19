using Assist;
using Xunit;

namespace Computah.Tests;

/// From the "control mouse and bring the real HTML" conversation: an action whose context carried a 2.5k-char script
/// was over the 2000-char limit for a tag, so it was printed in the chat instead of run.
public class LongTagTests
{
    [Fact]
    public void A_long_action_tag_streamed_in_pieces_is_still_a_tag()
    {
        var script = "(()=>{const P='a b'.split(' ');const f=x=>x>1?'<b>':'</b>';" + new string('x', 2600) + "})()";
        var reply = "Getting it.\n\n<action type=\"block\" task=\"run it in DevTools\" context=\"Script: " + script + "\"/>";
        var f = new HintFilter(); var found = new List<HintTag>(); var text = "";
        for (int i = 0; i < reply.Length; i += 37) text += f.Feed(reply.Substring(i, Math.Min(37, reply.Length - i)), found);
        text += f.Flush();
        Assert.Single(found);
        Assert.Equal("action", found[0].Name);
        Assert.Contains(new string('x', 2600), found[0].Get("context"));
        Assert.Equal("Getting it.", text.Trim());
    }
}
