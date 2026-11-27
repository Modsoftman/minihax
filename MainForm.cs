// SPDX-License-Identifier: MIT
//
// The minihax window. The left side is the conversation: each prompt in a box, then the
// answer rendered from Markdown. Below it is the prompt box. The right side is the agent's
// internal log: click an entry to see its full detail, such as the exact request JSON or the
// raw server-sent events of a response.
//
// None of the agent's logic is here; see Agent.cs.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Markdig;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

class MainForm : Form
{
    // The transcript is one HTML page, rebuilt after each change. Answers are Markdown turned
    // into HTML by Markdig. DisableHtml() escapes any raw HTML the model writes rather than
    // letting it run in the page.
    static readonly MarkdownPipeline Pipeline =
        new MarkdownPipelineBuilder().UseAdvancedExtensions().DisableHtml().Build();

    const string PageStyle = """
        body { font-family: "Segoe UI", sans-serif; font-size: 14px; margin: 16px; color: #1f1f1f; }
        .prompt { border: 1px solid #b8c4d6; background: #eef3fa; border-radius: 6px;
                  padding: 8px 12px; margin: 20px 0 8px; white-space: pre-wrap; }
        .answer { margin: 0 4px 16px; }
        .error { border: 1px solid #d9a0a0; background: #fbeeee; border-radius: 6px; padding: 8px 12px; }
        .working { color: #777; font-style: italic; }
        pre { background: #f4f4f4; padding: 8px; overflow-x: auto; }
        code { font-family: Consolas, monospace; }
        table { border-collapse: collapse; }
        td, th { border: 1px solid #ccc; padding: 4px 8px; }
        """;

    readonly WebView2 transcript = new WebView2 { Dock = DockStyle.Fill };
    readonly TextBox promptBox = new TextBox {
        Dock = DockStyle.Fill,
        Multiline = true,
        ScrollBars = ScrollBars.Vertical,
        Font = new Font("Segoe UI", 11),
    };
    readonly Button sendButton = new Button { Text = "Send", Dock = DockStyle.Right, Width = 90 };
    readonly Button clearButton = new Button { Text = "Clear", Dock = DockStyle.Right, Width = 90 };
    readonly ListBox logList = new ListBox {
        Dock = DockStyle.Fill,
        IntegralHeight = false,
        HorizontalScrollbar = true,
        Font = new Font("Consolas", 9),
    };
    readonly TextBox logDetail = new TextBox {
        Dock = DockStyle.Fill,
        Multiline = true,
        ReadOnly = true,
        WordWrap = false,
        ScrollBars = ScrollBars.Both,
        MaxLength = int.MaxValue,
        Font = new Font("Consolas", 9),
    };
    readonly SplitContainer mainSplit = new SplitContainer { Dock = DockStyle.Fill };
    readonly SplitContainer logSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };

    readonly List<string> logDetails = new List<string>(); // logDetails[i] belongs to logList.Items[i]
    readonly StringBuilder transcriptHtml = new StringBuilder();
    Agent agent;

    public MainForm()
    {
        Text = $"minihax - {Environment.CurrentDirectory}";
        Size = new Size(1400, 850);

        // Docked controls are laid out from the last one added to the first, so each Fill
        // control is added before the controls docked around it.
        var inputPanel = new Panel { Dock = DockStyle.Bottom, Height = 90, Padding = new Padding(6) };
        inputPanel.Controls.Add(promptBox);
        inputPanel.Controls.Add(clearButton);
        inputPanel.Controls.Add(sendButton);
        mainSplit.Panel1.Controls.Add(transcript);
        mainSplit.Panel1.Controls.Add(inputPanel);

        logSplit.Panel1.Controls.Add(logList);
        logSplit.Panel1.Controls.Add(new Label { Text = "Internal log", Dock = DockStyle.Top, Height = 20 });
        logSplit.Panel2.Controls.Add(logDetail);
        logSplit.Panel2.Controls.Add(new Label { Text = "Selected entry", Dock = DockStyle.Top, Height = 20 });
        mainSplit.Panel2.Controls.Add(logSplit);
        Controls.Add(mainSplit);

        AcceptButton = sendButton; // Enter sends; Ctrl+Enter starts a new line
        sendButton.Click += OnSend;
        clearButton.Click += OnClear;
        logList.SelectedIndexChanged += OnLogSelected;
        Load += OnLoad;
    }

    async void OnLoad(object sender, EventArgs e)
    {
        mainSplit.SplitterDistance = ClientSize.Width * 3 / 5;
        logSplit.SplitterDistance = ClientSize.Height / 2;
        promptBox.Focus();

        // WebView2 needs a folder for its browser data. By default it uses one next to the
        // running executable, which is C:\Program Files\dotnet when the app is started as
        // `dotnet minihax.dll` (as the VS Code debugger does), and that folder is not writable.
        string webViewData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "minihax", "WebView2");
        var webViewEnvironment = await CoreWebView2Environment.CreateAsync(userDataFolder: webViewData);
        await transcript.EnsureCoreWebView2Async(webViewEnvironment);
        transcript.CoreWebView2.NavigationStarting += OnNavigationStarting;
        try {
            agent = new Agent(Log); // steps 1 and 2: system prompt and tools
        } catch(Exception ex) {
            Log($"Error: {ex.Message}", ex.ToString());
            transcriptHtml.Append($"<div class=\"error\">{WebUtility.HtmlEncode(ex.Message)}</div>");
            sendButton.Enabled = false;
        }
        ShowTranscript("");
    }

    async void OnSend(object sender, EventArgs e)
    {
        string prompt = promptBox.Text.Trim();
        if(prompt.Length == 0) {
            return;
        }
        promptBox.Clear();
        sendButton.Enabled = false;
        clearButton.Enabled = false;
        transcriptHtml.Append($"<div class=\"prompt\">{WebUtility.HtmlEncode(prompt)}</div>");
        ShowTranscript("<div class=\"working\">Working...</div>");

        try {
            // The agent loop blocks while it waits for the model, so it runs on a background
            // thread. Meanwhile the window stays responsive and the log keeps filling in.
            string answer = await Task.Run(() => agent.Ask(prompt));
            transcriptHtml.Append($"<div class=\"answer\">{Markdown.ToHtml(answer, Pipeline)}</div>");
        } catch(Exception ex) {
            Log($"Error: {ex.Message}", ex.ToString());
            transcriptHtml.Append($"<div class=\"error\">{WebUtility.HtmlEncode(ex.Message)}</div>");
        }

        ShowTranscript("");
        sendButton.Enabled = true;
        clearButton.Enabled = true;
        promptBox.Focus();
    }

    void OnClear(object sender, EventArgs e)
    {
        agent?.Clear();
        transcriptHtml.Clear();
        ShowTranscript("");
    }

    // Called by the agent, usually from its background thread. Controls may only be used
    // on the UI thread, so the call hops over to it first.
    void Log(string summary, string detail)
    {
        if(InvokeRequired) {
            BeginInvoke(new Action(() => Log(summary, detail)));
            return;
        }
        logDetails.Add(detail);
        logList.Items.Add($"{DateTime.Now:HH:mm:ss}  {summary}");
        logList.TopIndex = logList.Items.Count - 1;
    }

    void OnLogSelected(object sender, EventArgs e)
    {
        int i = logList.SelectedIndex;
        string detail = i < 0 ? "" : logDetails[i] ?? "(no more detail for this entry)";
        logDetail.Text = detail.ReplaceLineEndings("\r\n"); // a TextBox needs Windows line endings
    }

    void ShowTranscript(string extra)
    {
        transcript.NavigateToString(
            $"<!doctype html><html><head><meta charset=\"utf-8\"><style>{PageStyle}</style></head>" +
            $"<body>{transcriptHtml}{extra}<script>window.scrollTo(0, document.body.scrollHeight);</script></body></html>");
    }

    // A link clicked in an answer opens in the default browser instead of replacing the transcript.
    void OnNavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if(e.Uri.StartsWith("http://") || e.Uri.StartsWith("https://")) {
            e.Cancel = true;
            Process.Start(new ProcessStartInfo(e.Uri) { UseShellExecute = true });
        }
    }
}
