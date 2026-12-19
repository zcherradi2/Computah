using System;
using System.Drawing;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using WF = System.Windows.Forms;

namespace Assist;

/// Tray → Telegram → Set bot token: paste the token (or BotFather's whole message), it's checked with Telegram
/// (getMe) before it's saved. Cancel never changes anything; Remove is the only way to delete the token.
static class TelegramSetup
{
    /// The token inside whatever was pasted ("123456789:AA…"), or null.
    internal static string? Extract(string pasted)
    {
        // also inside an API URL (".../bot123:AA.../getMe"), whose "bot" prefix isn't part of the token
        var m = Regex.Match(pasted ?? "", @"(?<![A-Za-z0-9])(?:bot)?(\d{5,15}:[A-Za-z0-9_-]{30,})(?![A-Za-z0-9_-])");
        return m.Success ? m.Groups[1].Value : null;
    }

    /// Asks Telegram who this token belongs to: (bot username, null) or (null, error).
    public static async Task<(string? Bot, string? Error)> CheckAsync(string token)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            using var res = await http.GetAsync($"https://api.telegram.org/bot{token}/getMe");
            var body = await res.Content.ReadAsStringAsync();
            if (!res.IsSuccessStatusCode)
                return (null, (int)res.StatusCode is 401 or 404 ? "Telegram doesn't accept this token. Copy it again from @BotFather (/mybots → your bot → API Token)."
                                                                : $"Telegram answered {(int)res.StatusCode}.");
            using var doc = JsonDocument.Parse(body);
            return ("@" + doc.RootElement.GetProperty("result").GetProperty("username").GetString(), null);
        }
        catch (Exception ex) { return (null, "Couldn't reach Telegram: " + ex.Message); }
    }

    /// Shows the dialog. Returns true when the token was saved or removed (the bridge should restart).
    public static bool Show()
    {
        var current = TelegramBridge.Token();
        using var form = new WF.Form
        {
            Text = "Computah: Telegram bot", FormBorderStyle = WF.FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
            StartPosition = WF.FormStartPosition.CenterScreen, ClientSize = new Size(520, 210), TopMost = true, ShowInTaskbar = true,
            Font = new Font("Segoe UI", 9.5f),
        };
        var help = new WF.Label
        {
            Text = "1. In Telegram, message @BotFather, send /newbot and follow the steps.\n" +
                   "2. Paste the token here (pasting BotFather's whole message works too).\n" +
                   "3. Add the bot to a group and send /link there.",
            Location = new Point(14, 12), Size = new Size(492, 60),
        };
        var box = new WF.TextBox { Location = new Point(14, 78), Size = new Size(492, 26), Text = current ?? "" };
        var status = new WF.Label { Location = new Point(14, 110), Size = new Size(492, 40), ForeColor = Color.DimGray,
                                    Text = current != null ? "A token is saved. Paste a new one to replace it." : "" };
        var save = new WF.Button { Text = "Check and save", Location = new Point(236, 162), Size = new Size(130, 32) };
        var remove = new WF.Button { Text = "Remove", Location = new Point(14, 162), Size = new Size(90, 32), Enabled = current != null };
        var cancel = new WF.Button { Text = "Cancel", Location = new Point(376, 162), Size = new Size(130, 32), DialogResult = WF.DialogResult.Cancel };
        form.Controls.AddRange(new WF.Control[] { help, box, status, save, remove, cancel });
        form.AcceptButton = save;
        form.CancelButton = cancel;

        bool changed = false;
        save.Click += async (_, _) =>
        {
            var token = Extract(box.Text);
            if (token == null) { status.ForeColor = Color.Firebrick; status.Text = "That doesn't look like a bot token (it looks like 123456789:AAH…)."; return; }
            save.Enabled = false;
            status.ForeColor = Color.DimGray; status.Text = "Checking with Telegram…";
            var (bot, error) = await CheckAsync(token);
            save.Enabled = true;
            if (bot == null) { status.ForeColor = Color.Firebrick; status.Text = error; return; }
            TelegramBridge.SaveToken(token);
            changed = true;
            WF.MessageBox.Show(form, $"Connected to {bot}.\n\nNow add {bot} to a Telegram group, then use the tray menu: Telegram → Link a group… for the code to send there.",
                               "Computah: Telegram", WF.MessageBoxButtons.OK, WF.MessageBoxIcon.Information);
            form.Close();
        };
        remove.Click += (_, _) =>
        {
            if (WF.MessageBox.Show(form, "Remove the bot token? Computah stops talking to Telegram.", "Computah: Telegram",
                                   WF.MessageBoxButtons.YesNo, WF.MessageBoxIcon.Question) != WF.DialogResult.Yes) return;
            TelegramBridge.SaveToken(null);
            changed = true;
            form.Close();
        };
        form.ShowDialog();
        return changed;
    }
}
