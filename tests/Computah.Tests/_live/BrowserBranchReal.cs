using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Assist;
using Xunit;

namespace Computah.Tests;

/// The Computah browser's chat for real (Claude Code, Sonnet): Alt on a part of a page, a question about the page that
/// needs the browser tool (the heading isn't in the message), answered by a branch of the session forked from its
/// trunk; the session's chat never asked. The pointer and keys are the page's (DevTools input). COMPUTAH_LIVE=1,
/// CZ_REAL_TURN=1. Costs real model calls.
public class BrowserBranchReal
{
    [Fact]
    public async Task The_browsers_chat_is_a_branch_that_uses_the_browser_tool()
    {
        if (Environment.GetEnvironmentVariable("COMPUTAH_LIVE") != "1" || Environment.GetEnvironmentVariable("CZ_REAL_TURN") != "1") return;
        var st = Settings.Load(); st.Agent = "claude"; st.Models["claude"] = "sonnet"; st.Save();
        var port = new Random().Next(42000, 48000);
        var server = new HttpListener(); server.Prefixes.Add($"http://127.0.0.1:{port}/"); server.Start();
        _ = Task.Run(async () =>
        {
            while (server.IsListening)
            {
                HttpListenerContext c; try { c = await server.GetContextAsync(); } catch { return; }
                var b = Encoding.UTF8.GetBytes("<!doctype html><meta charset='utf-8'><title>Shop</title><body style='margin:0'>" +
                                               "<h1 style='margin:40px'>Lampes Oslo</h1><p class='price' style='margin:40px;width:200px'>Prix : 42 €</p></body>");
                c.Response.ContentType = "text/html; charset=utf-8"; await c.Response.OutputStream.WriteAsync(b); c.Response.Close();
            }
        });
        var ready = new TaskCompletionSource<Dispatcher>();
        var t = new Thread(() => { ready.SetResult(Dispatcher.CurrentDispatcher); Dispatcher.Run(); }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA); t.Start();
        var ui = await ready.Task;
        BrowserWindow.Ui = ui; BrowserWindow.OffScreen = true;
        var session = SessionContext.For("browser" + Guid.NewGuid().ToString("N")[..8], "Browser test (live)");
        var branch = BrowserBranch.ForChosen(session.Id, session.Title)!;
        var replies = new List<string>();
        BrowserWindow.ChatSend = async (context, text, images, reply) =>
        {
            var r = await branch.Ask(context + "\n\nThe user, in the Computah browser: " + text, images);
            lock (replies) replies.Add(r ?? "(no answer)");
            reply(r ?? "(no answer)");
        };
        try
        {
            Assert.NotNull(branch);
            var p = await BrowserWindow.OpenForAgent($"127.0.0.1:{port}/", true);
            var r0 = await p.Eval("const r = document.querySelector('.price').getBoundingClientRect(); return [Math.round(r.left + r.width / 2), Math.round(r.top + r.height / 2)]");
            await p.Cdp("Input.dispatchMouseEvent", new { type = "mouseMoved", x = (int)r0![0]!, y = (int)r0![1]! });
            await p.Cdp("Input.dispatchKeyEvent", new { type = "rawKeyDown", key = "Alt", code = "AltLeft", windowsVirtualKeyCode = 18, modifiers = 1 });
            await p.Cdp("Input.dispatchKeyEvent", new { type = "keyUp", key = "Alt", code = "AltLeft", windowsVirtualKeyCode = 18, modifiers = 0 });
            CanvasChat? chat = null;
            for (var i = 0; i < 40 && (chat = await ui.InvokeAsync(() => BrowserWindow.Current!.Chat)) == null; i++) await Task.Delay(100);
            Assert.NotNull(chat);
            await ui.InvokeAsync(() => chat!.SendNow("Quel est le titre principal de cette page, et le prix montré ici ? Réponds sur une ligne : titre — prix."));
            for (var i = 0; i < 1200 && replies.Count == 0; i++) await Task.Delay(250);
            var answer = await ui.InvokeAsync(() => chat!.ReplyText);
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "browser-branch.txt"),
                              $"reply: {answer}\nbranch: {branch.BranchDir}\nfirst call from cache: {branch.FirstCacheRead}\n");
            Assert.Contains("Oslo", answer);     // the heading: only on the page (the browser tool)
            Assert.Contains("42", answer);       // the price: the part pointed at
            Assert.True(branch.FirstCacheRead > 25_000, $"its start from the cache ({branch.FirstCacheRead})");
            Assert.True(branch.BranchDir != null && File.Exists(Path.Combine(branch.BranchDir, "transcript.md")), "it's listed as running, its transcript there");
            Assert.Contains("mcp__computah__browser", File.ReadAllText(Path.Combine(branch.BranchDir!, "transcript.md")));
            await branch.Merge("the test ended");
            Assert.Contains("the Computah browser", File.ReadAllText(session.IndexPath));
        }
        finally
        {
            BrowserWindow.ChatSend = null;
            await ui.InvokeAsync(() => { BrowserWindow.Current?.Close(); });
            BrowserWindow.Ui = null; BrowserWindow.OffScreen = false;
            await ui.InvokeAsync(() => Dispatcher.CurrentDispatcher.InvokeShutdown());
            server.Stop();
        }
    }
}
