// SPDX-License-Identifier: MIT
//
// The minihax window. It has four columns, each a white card on a grey background:
//
// - Conversation: each prompt in a box, then the answer rendered from Markdown. Below it is
//   the prompt box, which also takes the / commands in Commands.cs.
// - Internal log: the agent's log, each entry wrapped to the column's width. Click an entry to
//   see its full detail in Selected entry below it, such as the exact request JSON or the raw
//   server-sent events of a response. Selected entry also shows a context item you click, so
//   it is shown on its own when only the log is hidden, at the column's full height.
// - Context: everything the model receives, item by item, colored by who wrote it: the user,
//   the harness (minihax itself) or the model.
// - Usage and Cost above Request timeline. Usage and Cost tabulates the conversation's tokens
//   and what they would cost at API prices. The timeline tabulates each request's tokens and
//   cost, with a total for each turn, so you can watch the resent context grow and the prompt
//   cache take over.
//
// The View menu shows and hides the log, the selected entry, context, and usage with the
// timeline, and clears the log. The Model menu chooses the model, its reasoning effort and its
// reasoning summary, and shows the price list. The status bar at the bottom shows the settings
// with the token totals. None of the agent's logic is here; see Agent.cs.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows.Forms;
using Markdig;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

// The main window. It owns the Agent, runs each prompt on a background thread, and shows the
// answers, the agent's log and the agent's context.
class MainForm: Form {
    // The transcript is one HTML page, changed as the turn goes on. Answers are Markdown turned
    // into HTML by Markdig. DisableHtml() escapes any raw HTML the model writes rather than
    // letting it run in the page.
    static readonly MarkdownPipeline Pipeline =
        new MarkdownPipelineBuilder().UseAdvancedExtensions().DisableHtml().Build();

    // The menu's names for the reasoning settings. The values are what requests send.
    static readonly Dictionary<string, string> EffortNames = new Dictionary<string, string> {
        ["none"] = "None",
        ["minimal"] = "Minimal",
        ["low"] = "Low",
        ["medium"] = "Medium",
        ["high"] = "High",
        ["xhigh"] = "Extra High",
        ["max"] = "Maximum",
        ["ultra"] = "Ultra",
    };
    static readonly Dictionary<string, string> SummaryNames = new Dictionary<string, string> {
        ["auto"] = "Automatic",
        ["concise"] = "Concise",
        ["detailed"] = "Detailed",
    };

    // The window's colors. The three "who wrote it" colors are shared with the pages below:
    // blue for the user, amber for the harness, green for the model.
    static readonly Color Backdrop = Color.FromArgb(0xEE, 0xF0, 0xF3);
    static readonly Color CardBorder = Color.FromArgb(0xD9, 0xDD, 0xE3);
    static readonly Color Ink = Color.FromArgb(0x1F, 0x23, 0x28);
    static readonly Color Muted = Color.FromArgb(0x65, 0x6D, 0x76);
    static readonly Color Accent = Color.FromArgb(0x0F, 0x6C, 0xBD);
    static readonly Color AccentDisabled = Color.FromArgb(0x9D, 0xB9, 0xD6);
    static readonly Color Selection = Color.FromArgb(0xDC, 0xEB, 0xFA);

    // Shared by all the pages: fonts, and the user, harness and model colors.
    const string SharedStyle = """
        :root { --user: #2563eb; --user-bg: #eef4ff; --harness: #b45309;
                --harness-bg: #fff6e5; --model: #15803d; --model-bg: #ecf8ef; }
        body { font-family: "Segoe UI", sans-serif; font-size: 14px; color: #1f2328;
               margin: 0; padding: 16px 18px; line-height: 1.45; }
        pre, code { font-family: Consolas, monospace; font-size: 13px; }
        """;

    const string TranscriptStyle = """
        .prompt { border-left: 3px solid var(--user); background: var(--user-bg);
                  border-radius: 6px; padding: 8px 12px; margin: 18px 0 10px;
                  white-space: pre-wrap; }
        .answer { margin: 0 2px 18px; }
        .answer > :first-child { margin-top: 0; }
        .error { border-left: 3px solid #c62828; background: #fdecec; border-radius: 6px;
                 padding: 8px 12px; }
        #draft:empty, #live:empty { display: none; }
        .live { color: #656d76; font-style: italic; font-size: 13px; margin: 0 2px 18px; }
        .live .line { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
        .spinner { display: inline-block; width: 9px; height: 9px; margin-right: 7px;
                   vertical-align: -1px; border: 2px solid #d9dde3;
                   border-top-color: #656d76; border-radius: 50%;
                   animation: spin 0.8s linear infinite; }
        @keyframes spin { to { transform: rotate(360deg); } }
        .command { margin: 0 2px 18px; font-family: Consolas, monospace;
                   white-space: pre-wrap; }
        .empty { color: #656d76; margin-top: 18px; }
        pre { background: #f6f8fa; border: 1px solid #e3e6ea; border-radius: 6px;
              padding: 8px 10px; overflow-x: auto; }
        :not(pre) > code { background: #f0f2f5; border-radius: 4px; padding: 1px 4px; }
        table { border-collapse: collapse; }
        td, th { border: 1px solid #d9dde3; padding: 4px 8px; }
        """;

    const string ContextStyle = """
        body { font-size: 13px; padding: 12px 14px; }
        .legend { display: flex; gap: 14px; margin-bottom: 12px; color: #656d76; }
        .legend span::before { content: ""; display: inline-block; width: 10px;
                               height: 10px; border-radius: 2px; margin-right: 5px;
                               background: var(--c); }
        .item { border-left: 3px solid var(--c); background: var(--bg); border-radius: 6px;
                padding: 6px 10px; margin: 0 0 8px; }
        .user { --c: var(--user); --bg: var(--user-bg); }
        .harness { --c: var(--harness); --bg: var(--harness-bg); }
        .model { --c: var(--model); --bg: var(--model-bg); }
        .label { color: var(--c); font-weight: 600; font-size: 12px; }
        .label .index { color: #8b949e; font-weight: normal; margin-right: 4px; }
        .body { white-space: pre-wrap; word-break: break-word; margin-top: 2px;
                display: -webkit-box; -webkit-box-orient: vertical; -webkit-line-clamp: 3;
                overflow: hidden; }
        summary { cursor: pointer; }
        .parts { margin-top: 6px; }
        .parts .item { background: rgba(255, 255, 255, 0.65); margin-bottom: 6px; }
        .note { color: #656d76; font-style: italic; }
        .request { display: flex; align-items: center; gap: 8px; margin: 12px 0 6px;
                   color: #656d76; font-size: 11px; }
        .request::before, .request::after { content: ""; flex: 1;
                                            border-top: 1px dashed #c5cad1; }
        .response { display: flex; align-items: center; gap: 8px; margin: 8px 0 6px;
                    color: var(--model); font-size: 10px; font-style: italic; }
        .response::before, .response::after { content: ""; width: 16px;
                                              border-top: 2px dotted var(--model); }
        div.item[data-index] { cursor: pointer; }
        div.item[data-index]:hover { outline: 1px solid var(--c); }
        .sublabel { color: #656d76; font-size: 11px; font-weight: 600; }
        .summary { background: #fff; border: 1px dashed var(--model); border-radius: 4px;
                   padding: 4px 8px; margin: 4px 0; }
        .encrypted { font-size: 12px; color: #444; margin-top: 4px; }
        """;

    // The usage page. The cost bar's colors, one for each kind of token, are also the table's
    // legend; they stay apart for color-blind readers. Grey is output whose split is unknown.
    const string UsageStyle = """
        body { font-size: 11px; padding: 6px 10px; line-height: 1.3;
               font-variant-numeric: tabular-nums; }
        .headline { display: flex; justify-content: space-between; align-items: baseline;
                    flex-wrap: wrap; column-gap: 12px; font-weight: 600; }
        .headline b { font-size: 18px; }
        table { width: 100%; border-collapse: collapse; margin: 3px 0; }
        th, td { text-align: right; padding: 1px 0 1px 6px; white-space: nowrap;
                 border-top: 1px solid #e3e6ea; }
        th { color: #656d76; font-weight: normal; }
        th:first-child, td:first-child { text-align: left; padding-left: 0;
                                         white-space: normal; }
        tr.total td { font-weight: 600; }
        .stats { display: flex; justify-content: space-between; column-gap: 12px; }
        .note { color: #656d76; font-style: italic; }
        .warning { color: #b45309; }
        .bar { display: flex; gap: 2px; height: 14px; margin: 4px 0;
               border-radius: 0 4px 4px 0; overflow: hidden; }
        .bar i { flex-basis: 0; min-width: 2px; }
        .key { display: inline-block; width: 8px; height: 8px; border-radius: 2px;
               margin-right: 5px; }
        .ordinary { background: #2a78d6; }
        .cached { background: #eb6834; }
        .written { background: #1baf7a; }
        .other { background: #eda100; }
        .reasoning { background: #e87ba4; }
        .unsplit { background: #c3c2b7; }
        """;

    // The timeline page: the usage page's table style (UsageStyle is included before it),
    // with a heading that stays put while the rows scroll, and a total row heading each turn.
    const string TimelineStyle = """
        table { margin: 0; }
        th { position: sticky; top: 0; background: #fff; }
        tr.request { cursor: pointer; }
        tr.request:hover td { background: #f3f5f8; }
        tr.request td:first-child { color: #656d76; }
        td:first-child { white-space: nowrap; }
        tr.turn td { font-weight: 600; background: #f6f8fa; border-top: 2px solid #d9dde3; }
        """;

    // The monetary figures' name. minihax's only login is a ChatGPT subscription, which is
    // not billed by the token, so the figures are what the same tokens would cost through the
    // API, not charges.
    const string CostName = "Equivalent API Cost";

    // The width each column opens at, chosen so that a real conversation's figures fit with
    // little wrapping and no sideways scrolling. The pages' widths are in CSS pixels at zoom 1,
    // which WebView2 enlarges (see PageScale); the usage column's is the timeline's, the wider
    // of its two tables. The log's is in characters: most of its summaries fit on one line.
    // The conversation takes any width left over.
    const int ConversationPreferredWidth = 380;
    const int ContextPreferredWidth = 300;
    const int UsagePreferredWidth = 400;
    const int LogPreferredChars = 52;
    // The narrowest a splitter may drag any column, in pixels at 100% scale, so a column is
    // never lost and can always be dragged wider again.
    const int ColumnMinWidth = 80;
    const int BodyMargin = 10; // the backdrop showing left and right of the columns

    // The log's and the Selected entry box's font size, in points, before any zoom. Ctrl+wheel
    // zooms each of them on its own (see OnLogWheel), between these limits.
    const float LogFontSize = 9.5f;
    const float MinLogFontSize = 6, MaxLogFontSize = 28;
    static readonly Font BaseLogFont = new Font("Consolas", LogFontSize);

    readonly MenuStrip menu = new MenuStrip { Padding = new Padding(6, 3, 0, 3) };
    readonly ToolStripMenuItem logMenuItem = new ToolStripMenuItem("&Internal Log") {
        CheckOnClick = true,
        Checked = true,
        ShortcutKeys = Keys.Control | Keys.L,
    };
    // Selected Entry is greyed out while neither the log nor the context is shown, since it
    // has nothing to show. Its check says whether it will be shown when one returns.
    readonly ToolStripMenuItem entryMenuItem = new ToolStripMenuItem("&Selected Entry") {
        CheckOnClick = true,
        Checked = true,
        ShortcutKeys = Keys.Control | Keys.E,
    };
    // Usage and Cost and Request timeline are shown and hidden together, as the usage column.
    readonly ToolStripMenuItem usageMenuItem = new ToolStripMenuItem("&Usage") {
        CheckOnClick = true,
        Checked = true,
        ShortcutKeys = Keys.Control | Keys.U,
    };
    readonly ToolStripMenuItem contextMenuItem = new ToolStripMenuItem("&Context") {
        CheckOnClick = true,
        Checked = true,
        ShortcutKeys = Keys.Control | Keys.K,
    };
    readonly ToolStripMenuItem changeFolderItem = new ToolStripMenuItem("&Change Folder...") {
        ShortcutKeys = Keys.Control | Keys.O,
        Enabled = false,
    };
    readonly ToolStripMenuItem resetViewItem = new ToolStripMenuItem("&Reset");
    readonly ToolStripMenuItem clearLogItem = new ToolStripMenuItem("Cl&ear Internal Log") {
        ShortcutKeys = Keys.Control | Keys.Shift | Keys.L,
    };
    // The System Context menu: a check box for each part of what the harness sends with
    // every request (SystemContext.PartNames). Changing one clears the conversation first.
    readonly ToolStripMenuItem systemContextMenu =
        new ToolStripMenuItem("&System Context") { Enabled = false };
    // The Model menu. The three choice lists are filled in each time they open, from the
    // agent's current settings and model catalog, so they are never out of date.
    readonly ToolStripMenuItem modelMenu = new ToolStripMenuItem("&Model") { Enabled = false };
    readonly ToolStripMenuItem selectModelItem = new ToolStripMenuItem("Select &Model");
    readonly ToolStripMenuItem effortItem = new ToolStripMenuItem("Reasoning &Effort");
    readonly ToolStripMenuItem summaryItem = new ToolStripMenuItem("Reasoning &Summary");
    readonly ToolStripMenuItem verbosityItem = new ToolStripMenuItem("&Verbosity");
    readonly ToolStripMenuItem viewPricingItem = new ToolStripMenuItem("&View Model Pricing");
    readonly StatusStrip statusStrip = new StatusStrip { SizingGrip = false };
    readonly ToolStripStatusLabel statusLabel = new ToolStripStatusLabel {
        Spring = true,
        TextAlign = ContentAlignment.MiddleLeft,
    };

    // Name sets each page's UI Automation id, which the smoke tests use to tell them apart.
    readonly WebView2 transcript = new WebView2 { Dock = DockStyle.Fill, Name = "transcript" };
    readonly WebView2 usageView = new WebView2 { Dock = DockStyle.Fill, Name = "usage" };
    readonly WebView2 contextView = new WebView2 { Dock = DockStyle.Fill, Name = "context" };
    readonly WebView2 timelineView = new WebView2 { Dock = DockStyle.Fill, Name = "timeline" };
    readonly TextBox promptBox = new TextBox {
        Dock = DockStyle.Fill,
        Multiline = true,
        ScrollBars = ScrollBars.Vertical,
        BorderStyle = BorderStyle.None,
        Font = new Font("Segoe UI", 11),
        PlaceholderText = "Ask about the code, or type /help",
    };
    // Send starts disabled, in its disabled color: until OnLoad has started the web views and
    // created the agent, there is nothing to send to. SetBusy enables it.
    readonly Button sendButton = new Button {
        Text = "Send",
        Enabled = false,
        Dock = DockStyle.Right,
        Width = 88,
        FlatStyle = FlatStyle.Flat,
        BackColor = AccentDisabled,
        ForeColor = Color.White,
        Font = new Font("Segoe UI Semibold", 10),
        Cursor = Cursors.Hand,
    };
    // The panel under the transcript that holds the prompt box and Send. ScaleInput sizes it
    // and them to the transcript's zoom.
    readonly Panel inputPanel = new Panel { Dock = DockStyle.Bottom, BackColor = Color.White };
    readonly Panel promptFrame = new Panel { Dock = DockStyle.Fill, BackColor = Color.White };
    readonly Panel sendGap = new Panel { Dock = DockStyle.Right }; // between the box and Send
    readonly ListBox logList = new ListBox {
        Dock = DockStyle.Fill,
        IntegralHeight = false,
        HorizontalScrollbar = true,
        BorderStyle = BorderStyle.None,
        DrawMode = DrawMode.OwnerDrawVariable, // entries wrap, so their heights differ
        Font = new Font("Consolas", LogFontSize),
    };
    readonly TextBox logDetail = new TextBox {
        Dock = DockStyle.Fill,
        Name = "selectedEntry", // UI Automation reports it as the automation id
        Multiline = true,
        ReadOnly = true,
        WordWrap = false,
        ScrollBars = ScrollBars.Both,
        MaxLength = int.MaxValue,
        BorderStyle = BorderStyle.None,
        BackColor = Color.White,
        Font = new Font("Consolas", LogFontSize),
    };

    // Four columns from three splits: sideSplit puts conversationSplit on the left and
    // rightSplit on the right. conversationSplit puts the log column (logSplit: the log above
    // the selected entry) on the right of the conversation. rightSplit puts the context on the left of the usage
    // column (usageSplit: usage above the timeline). Hiding a column or a panel collapses its
    // side of a split.
    readonly PreviewSplitContainer sideSplit = new PreviewSplitContainer { Dock = DockStyle.Fill };
    readonly SplitContainer rightSplit = new PreviewSplitContainer { Dock = DockStyle.Fill };
    readonly SplitContainer usageSplit = new PreviewSplitContainer {
        Dock = DockStyle.Fill,
        Orientation = Orientation.Horizontal,
    };
    readonly SplitContainer conversationSplit = new PreviewSplitContainer { Dock = DockStyle.Fill };
    readonly SplitContainer logSplit = new PreviewSplitContainer {
        Dock = DockStyle.Fill,
        Orientation = Orientation.Horizontal,
    };

    // logDetails[i] is the full detail of logList.Items[i].
    readonly List<string> logDetails = new List<string>();
    int logWrapWidth;   // the width the log entries were last wrapped to
    // What the Selected entry box shows before EntryText lays it out, and the width in
    // characters it was laid out for, so a resize or zoom can lay it out again.
    string entryText = "";
    int entryColumns;
    // When Selected entry shows part of the system prompt block, which: "instructions" for the
    // whole block, "tools", or a part's name. ShowContext shows it again as it now is, so a
    // part added or left out, or a new model, shows there at once. Null for anything else.
    string shownHarness;
    // Whether the system prompt block in the context panel is open. The page tells the window
    // each time it opens or closes, and the preferences keep it.
    bool systemPromptOpen;
    bool rewrappingLog; // true while RewrapLog adds the entries again
    readonly StringBuilder transcriptHtml = new StringBuilder();

    // While a turn runs: the transient area's lines since the last message, and the text of
    // the message being written, which draftTimer draws again when draftChanged.
    readonly List<string> liveLines = new List<string>();
    readonly StringBuilder draftText = new StringBuilder();
    readonly Timer draftTimer = new Timer { Interval = 50 };
    // After a message, the spinner waits this long before it comes back: the turn usually
    // ends a moment later, and a spinner that flashes up and goes again is a distraction.
    readonly Timer liveTimer = new Timer { Interval = 500 };
    bool draftChanged;
    Agent agent;
    bool busy;                 // true while a turn runs or the model list is being fetched
    string modelListNote = ""; // why there is no model list, for the status bar

    // The context as the panel last showed it, so a click on an item can show its JSON, and
    // where each item belongs, so the panel can be drawn again.
    JsonArray shownContext = new JsonArray();
    IReadOnlyList<Agent.ItemPlace> shownPlaces = new Agent.ItemPlace[0];

    // The requests as the timeline last showed them, so a click on one can describe it.
    IReadOnlyList<RequestStats> shownRequests = new RequestStats[0];

    // The preferences read from ~/.minihax/prefs.json when the window opened (see Prefs.cs),
    // and why they could not be read, for the log. OnFormClosing writes them back.
    readonly Prefs prefs;
    readonly string prefsError;

    // Builds the window's controls and wires up their events. The agent is created later, in
    // OnLoad, so that an error creating it can be shown in the window.
    public MainForm() {
        Text = $"minihax - {Environment.CurrentDirectory}";
        // The title bar and taskbar icon, embedded in the program (see the csproj).
        Icon = new Icon(typeof(MainForm).Assembly.GetManifestResourceStream("minihax.ico"));
        Font = new Font("Segoe UI", 9.75f);
        BackColor = Backdrop;
        ForeColor = Ink;

        // Docked controls are laid out from the last one added to the first, so each Fill
        // control is added before the controls docked around it.
        promptFrame.Controls.Add(promptBox);
        inputPanel.Controls.Add(Bordered(promptFrame));
        inputPanel.Controls.Add(sendGap);
        inputPanel.Controls.Add(sendButton);
        var conversation = new Panel { Dock = DockStyle.Fill };
        conversation.Controls.Add(transcript);
        conversation.Controls.Add(inputPanel);

        conversationSplit.Panel1.Controls.Add(Card("Conversation", conversation));
        logSplit.Panel1.Controls.Add(Card("Internal log", logList));
        logSplit.Panel2.Controls.Add(Card("Selected entry", logDetail));
        conversationSplit.Panel2.Controls.Add(logSplit);
        usageSplit.Panel1.Controls.Add(Card("Usage and Cost", usageView));
        usageSplit.Panel2.Controls.Add(Card("Request timeline", timelineView));
        rightSplit.Panel1.Controls.Add(Card("Context", contextView));
        rightSplit.Panel2.Controls.Add(usageSplit);
        sideSplit.Panel1.Controls.Add(conversationSplit);
        sideSplit.Panel2.Controls.Add(rightSplit);
        foreach(SplitContainer split in
                new[] { sideSplit, rightSplit, usageSplit, conversationSplit, logSplit }) {
            split.SplitterWidth = 8;
        }

        // The menu: File > Change Folder and Exit, and View with a check box for each part
        // that can be hidden, an item that resets zoom and column widths, and one that clears
        // the log.
        var exitItem = new ToolStripMenuItem("E&xit") { ShortcutKeyDisplayString = "Alt+F4" };
        exitItem.Click += (sender, e) => Close();
        changeFolderItem.Click += (sender, e) => ChangeFolder();
        menu.Items.Add(new ToolStripMenuItem("&File", null,
            changeFolderItem, new ToolStripSeparator(), exitItem));
        menu.Items.Add(new ToolStripMenuItem("&View", null,
            logMenuItem, entryMenuItem, contextMenuItem, usageMenuItem,
            new ToolStripSeparator(),
            resetViewItem, clearLogItem));
        resetViewItem.Click += (sender, e) => ResetView();
        clearLogItem.Click += (sender, e) => ClearLog();
        // A placeholder in each list, so it shows its arrow before it is first opened.
        foreach(ToolStripMenuItem list in
                new[] { selectModelItem, effortItem, summaryItem, verbosityItem }) {
            list.DropDownItems.Add("(none)");
        }
        modelMenu.DropDownItems.AddRange(new ToolStripItem[] {
            selectModelItem, effortItem, summaryItem, verbosityItem, new ToolStripSeparator(),
            viewPricingItem,
        });
        viewPricingItem.Click += (sender, e) => ViewPricing();
        foreach(string name in SystemContext.PartNames) {
            var item = new ToolStripMenuItem(name) { Checked = true };
            item.Click += (sender, e) => ChangeSystemContext(name, !item.Checked);
            systemContextMenu.DropDownItems.Add(item);
        }
        systemContextMenu.DropDownOpening += (sender, e) => {
            // Model guidance is greyed out for a model the catalog has no guidance for.
            foreach(ToolStripMenuItem item in systemContextMenu.DropDownItems) {
                item.Checked = agent.SystemContext.IsIncluded(item.Text);
                item.Enabled = agent.SystemContext.IsAvailable(item.Text);
            }
        };
        menu.Items.Add(modelMenu);
        menu.Items.Add(systemContextMenu);
        selectModelItem.DropDownOpening += (sender, e) => FillModelList();
        effortItem.DropDownOpening += (sender, e) => FillEffortList();
        summaryItem.DropDownOpening += (sender, e) => FillSummaryList();
        verbosityItem.DropDownOpening += (sender, e) => FillVerbosityList();
        statusStrip.Items.Add(statusLabel);
        statusStrip.BackColor = Backdrop;
        statusStrip.ForeColor = Muted;
        menu.Renderer = new ToolStripProfessionalRenderer(new MenuColors());
        menu.BackColor = Backdrop;

        var body = new Panel {
            Dock = DockStyle.Fill,
            Padding = new Padding(BodyMargin, 4, BodyMargin, 10),
        };
        body.Controls.Add(sideSplit);
        Controls.Add(body);
        Controls.Add(statusStrip);
        Controls.Add(menu);
        MainMenuStrip = menu;

        AcceptButton = sendButton; // Enter sends; Ctrl+Enter starts a new line
        sendButton.FlatAppearance.BorderSize = 0;
        sendButton.EnabledChanged += (sender, e) =>
            sendButton.BackColor = sendButton.Enabled ? Accent : AccentDisabled;
        sendButton.Click += OnSend;
        logList.MeasureItem += OnMeasureLogEntry;
        logList.DrawItem += OnDrawLogEntry;
        // A log hidden since the window opened has no window handle yet. When it is shown, the
        // handle is made and the entries are added to it one by one, and the list box can be
        // resized while that happens. Wrapping again then would empty the list under it, so
        // the wrap waits until the list box is ready.
        logList.Resize += (sender, e) => {
            if(IsHandleCreated) {
                BeginInvoke(new Action(RewrapLog));
            } else {
                RewrapLog(); // the window is still being built, so nothing is being added
            }
        };
        logList.SelectedIndexChanged += OnLogSelected;
        logList.MouseWheel += OnLogWheel;
        logDetail.MouseWheel += OnLogWheel;
        logDetail.Resize += (sender, e) => ShowEntry(entryText, false);
        logDetail.FontChanged += (sender, e) => ShowEntry(entryText, false);
        logMenuItem.CheckedChanged += (sender, e) => ShowLogColumn();
        entryMenuItem.CheckedChanged += (sender, e) => ShowLogColumn();
        usageMenuItem.CheckedChanged += (sender, e) => ShowSidePanels();
        contextMenuItem.CheckedChanged += (sender, e) => ShowSidePanels();
        DpiChanged += (sender, e) => {
            SetColumnMinimums();
            ScaleInput();
        };
        // The prompt box and Send zoom with the transcript: Ctrl+wheel over the page zooms it
        // (WebView2 raises ZoomFactorChanged), and Ctrl+wheel over them zooms it too.
        transcript.ZoomFactorChanged += (sender, e) => ScaleInput();
        promptBox.MouseWheel += OnInputWheel;
        sendButton.MouseWheel += OnInputWheel;
        inputPanel.MouseWheel += OnInputWheel;
        sideSplit.DragLimits = SideSplitLimits;
        sideSplit.Drop = DropSideSplit;
        Load += OnLoad;

        systemDpi = DeviceDpi; // before the handle exists, the main display's
        ScaleInput(); // FontScale needs systemDpi
        prefs = Prefs.Load(out prefsError);
        systemPromptOpen = prefs.View.SystemPromptOpen;
        ApplyViewPrefs();
    }

    // Shows the parts of the window, sets the log's zoom and puts the window on its display as
    // the preferences say. The window is sized in OnLoad (SizeWindow), the pages' zoom waits for
    // WebView2 and the model's settings for the agent.
    void ApplyViewPrefs() {
        ViewPrefs view = prefs.View;
        // Each change runs ShowLogColumn or ShowSidePanels, which leave the window's size alone
        // until the columns have been placed.
        logMenuItem.Checked = view.InternalLog;
        entryMenuItem.Checked = view.SelectedEntry;
        contextMenuItem.Checked = view.Context;
        usageMenuItem.Checked = view.Usage;
        if(view.InternalLogFontSize > 0) {
            logList.Font = new Font(BaseLogFont.FontFamily,
                Math.Clamp(view.InternalLogFontSize, MinLogFontSize, MaxLogFontSize));
        }
        if(view.SelectedEntryFontSize > 0) {
            logDetail.Font = new Font(BaseLogFont.FontFamily,
                Math.Clamp(view.SelectedEntryFontSize, MinLogFontSize, MaxLogFontSize));
        }
        columnsWereShown = ColumnsShown();

        // It opens on the display it was on when it closed, if that display is still there, or
        // else on the one with the mouse. Only its top left corner is placed here, so that its
        // handle is created on that display and DeviceDpi is that display's. Until then
        // DeviceDpi is the main display's, so the sizes, which depend on it, wait for OnLoad.
        Screen saved = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == view.Screen);
        startScreen = saved ?? Screen.FromPoint(Cursor.Position);
        Rectangle area = startScreen.WorkingArea;
        StartPosition = FormStartPosition.Manual;
        Location = saved == null ? area.Location : new Point(
            area.Left + Math.Clamp(view.WindowLeft, 0, Math.Max(0, area.Width - Width)),
            area.Top + Math.Clamp(view.WindowTop, 0, Math.Max(0, area.Height - Height)));
    }

    // The display ApplyViewPrefs put the window on.
    Screen startScreen;

    // WinForms turns a font's points into pixels at the main display's scale, so on a display
    // of another scale it changes the log's fonts' point sizes to keep them the same size on
    // the screen. The log's sizes are kept in the main display's points, so they mean the same
    // on every display: a font's Size divided by FontScale.
    int systemDpi;
    float FontScale => (float)DeviceDpi / systemDpi;
    float LogFontPoints(Control control) => (float)Math.Round(control.Font.Size / FontScale, 1);
    void SetLogFontPoints(Control control, float points) =>
        control.Font = new Font(BaseLogFont.FontFamily, points * FontScale);

    // Sizes the window as the preferences say, for the display it is now on, and moves it in
    // as far as need be to be all on that display. With no saved place, it is centred there.
    // Run by OnLoad, before the window first appears; OnLoad maximizes it, if it was, once the
    // columns are placed.
    void SizeWindow() {
        ViewPrefs view = prefs.View;
        int[] saved = { view.ConversationWidth, view.LogWidth, view.ContextWidth, view.UsageWidth };
        for(int i = 0; i < saved.Length; i++) {
            columnWidths[i] = Math.Max(0, saved[i]) * DeviceDpi / 96;
        }
        bool[] shown = ColumnsShown();

        // With saved widths, the window is as wide as the columns shown. Without, it is wide
        // enough for every column at its preferred width, and at least 1600 pixels at 100%
        // scale. Either way it is no wider than the screen, and no taller than nine tenths.
        Rectangle screen = startScreen.WorkingArea;
        int[] width = StartColumnWidths();
        int columns = Enumerable.Range(0, 4).Where(i => shown[i]).Sum(i => width[i])
                      + (shown.Count(s => s) - 1) * sideSplit.SplitterWidth;
        int windowWidth = columnWidths.Any(w => w > 0)
            ? Math.Min(columns + Chrome, screen.Width)
            : StartWidth(columns, screen);
        int height = view.WindowHeight > 0 ? view.WindowHeight : 950;
        Size = new Size(windowWidth, Math.Min(screen.Height * 9 / 10, height * DeviceDpi / 96));
        Location = view.Screen == startScreen.DeviceName
            ? new Point(Math.Clamp(Left, screen.Left, Math.Max(screen.Left, screen.Right - Width)),
                        Math.Clamp(Top, screen.Top, Math.Max(screen.Top, screen.Bottom - Height)))
            : new Point(screen.Left + (screen.Width - Width) / 2,
                        screen.Top + (screen.Height - Height) / 2);
    }

    // The width each column starts at: the saved one, or else its preferred width.
    int[] StartColumnWidths() {
        int[] min = ColumnMinimums();
        int[] preferred = PreferredColumnWidths();
        return Enumerable.Range(0, 4)
            .Select(i => columnWidths[i] > 0 ? Math.Max(columnWidths[i], min[i]) : preferred[i])
            .ToArray();
    }

    // Writes the preferences as the window now is, so it opens the same way next time.
    protected override void OnFormClosing(FormClosingEventArgs e) {
        base.OnFormClosing(e);
        if(e.Cancel) {
            return;
        }
        agent?.Dispose(); // ends any MCP servers the agent started
        RememberColumnWidths();
        ViewPrefs view = prefs.View;
        view.InternalLog = logMenuItem.Checked;
        view.SelectedEntry = entryMenuItem.Checked;
        view.Context = contextMenuItem.Checked;
        view.Usage = usageMenuItem.Checked;
        view.SystemPromptOpen = systemPromptOpen;
        view.ConversationZoom = transcript.ZoomFactor;
        view.ContextZoom = contextView.ZoomFactor;
        view.UsageZoom = usageView.ZoomFactor;
        view.TimelineZoom = timelineView.ZoomFactor;
        view.InternalLogFontSize = LogFontPoints(logList);
        view.SelectedEntryFontSize = LogFontPoints(logDetail);
        // Maximizing scales the columns and the log's height in proportion, so a maximized
        // window saves them scaled back to the size it restores to. It then opens at that size,
        // is maximized again, and restores to it.
        bool maximized = WindowState == FormWindowState.Maximized;
        Rectangle bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        bool[] shown = ColumnsShown();
        int gaps = (shown.Count(c => c) - 1) * sideSplit.SplitterWidth;
        double across = maximized
            ? (double)(bounds.Width - Chrome - gaps) / (Width - Chrome - gaps) : 1;
        double down = maximized ? (double)bounds.Height / Height : 1;
        int[] widths = Enumerable.Range(0, 4)
            .Select(i => (int)(columnWidths[i] * (shown[i] ? across : 1)) * 96 / DeviceDpi)
            .ToArray();
        view.ConversationWidth = widths[0];
        view.LogWidth = widths[1];
        view.ContextWidth = widths[2];
        view.UsageWidth = widths[3];
        if(logMenuItem.Checked && EntryShown) {
            view.LogHeight = (int)(logSplit.SplitterDistance * down) * 96 / DeviceDpi;
        }
        view.Maximized = maximized;
        view.WindowHeight = bounds.Height * 96 / DeviceDpi;
        Screen screen = Screen.FromRectangle(bounds);
        view.Screen = screen.DeviceName;
        view.WindowLeft = bounds.Left - screen.WorkingArea.Left;
        view.WindowTop = bounds.Top - screen.WorkingArea.Top;
        if(agent != null) {
            // A setting at minihax's default is saved as null, so that it follows the default
            // if a later minihax changes it.
            ModelSettings settings = agent.Settings;
            prefs.Model.Model = settings.Model == settings.DefaultModel ? null : settings.Model;
            prefs.Model.Effort = settings.Effort == null ? "model"
                               : settings.Effort == ModelSettings.DefaultEffort ? null
                               : settings.Effort;
            prefs.Model.Summary = settings.Summary == null ? "off"
                                : settings.Summary == ModelSettings.DefaultSummary ? null
                                : settings.Summary;
            prefs.Model.Verbosity = settings.Verbosity == null ? "api"
                                  : settings.Verbosity == ModelSettings.DefaultVerbosity ? null
                                  : settings.Verbosity;
            prefs.SystemContext.Omitted =
                SystemContext.PartNames.Where(name => !agent.SystemContext.IsIncluded(name)).ToArray();
        }
        prefs.Save(); // the window is closing, so a file that cannot be written is left be
    }

    // Includes or leaves out each part of the system context as the preferences say, before
    // there is a conversation and after the model is set, since Model guidance comes from the
    // catalog's entry for it. Model guidance is included only if it is not in the omitted
    // list and Fixed guidance is, so a file written before there was Model guidance keeps
    // Fixed guidance. If the model has no guidance, Fixed guidance is used instead. A name the
    // agent does not know is logged and skipped.
    void ApplySystemContextPrefs() {
        string[] omitted = prefs.SystemContext.Omitted ?? new string[0];
        foreach(string name in omitted.Where(name => !SystemContext.PartNames.Contains(name))) {
            Log($"Preferences: there is no system context part called {name}.");
        }
        bool fixedGuidance = !omitted.Contains(SystemContext.FixedGuidance);
        if(!fixedGuidance && !omitted.Contains(SystemContext.ModelGuidance)) {
            try {
                agent.IncludePart(SystemContext.ModelGuidance, true);
            } catch(InvalidOperationException ex) {
                Log($"Preferences: Model guidance not included: {ex.Message}");
                fixedGuidance = true;
            }
        }
        if(!agent.SystemContext.IsIncluded(SystemContext.ModelGuidance)) {
            agent.IncludePart(SystemContext.FixedGuidance, fixedGuidance);
        }
        foreach(string name in SystemContext.PartNames.Where(name => name != SystemContext.FixedGuidance &&
                                                             name != SystemContext.ModelGuidance)) {
            agent.IncludePart(name, !omitted.Contains(name));
        }
        ShowContext(shownContext, shownPlaces);
    }

    // Sets the model and its reasoning settings as the preferences say, once the agent has
    // the model catalog, which says which efforts the model accepts. A setting the agent
    // refuses is logged, and it and the ones after it stay at minihax's defaults.
    void ApplyModelPrefs() {
        ModelPrefs model = prefs.Model;
        if(model.Model == null && model.Effort == null && model.Summary == null &&
           model.Verbosity == null) {
            return;
        }
        try {
            if(model.Model != null) {
                agent.SetModel(model.Model);
            }
            if(model.Effort != null) {
                agent.Settings.SetEffort(model.Effort == "model" ? null : model.Effort);
            }
            if(model.Summary != null) {
                agent.Settings.SetSummary(model.Summary == "off" ? null : model.Summary);
            }
            if(model.Verbosity != null) {
                agent.Settings.SetVerbosity(model.Verbosity == "api" ? null : model.Verbosity);
            }
        } catch(ArgumentException ex) {
            Log($"Preferences: {ex.Message}");
        }
        Log($"Preferences: {agent.Settings.Model}, {agent.Settings.Requested}", Prefs.FilePath);
        ShowContext(shownContext, shownPlaces); // the system prompt names the model
        UpdateStatus();
    }

    // A saved page zoom, within the range WebView2's own Ctrl+wheel zoom keeps to.
    static double PageZoom(double zoom) => zoom > 0 ? Math.Clamp(zoom, 0.25, 5) : 1;

    // The window's width for columns this wide in all: wide enough for them, and at least 1600
    // pixels at 100% scale, but no more than nine tenths of the screen.
    int StartWidth(int columns, Rectangle screen) =>
        Math.Min(screen.Width * 9 / 10, Math.Max(columns + Chrome, 1600 * DeviceDpi / 96));

    // How much WebView2 enlarges a page: by the display's scale, and also by the Windows
    // "Text size" setting, which WinForms leaves out.
    double PageScale {
        get {
            int textSize = Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Accessibility", "TextScaleFactor", null)
                as int? ?? 100; // a percentage, absent until the setting is first changed
            return DeviceDpi / 96.0 * textSize / 100;
        }
    }

    // The window's width that is not columns or splitters: its frame and the margins.
    int Chrome => Width - ClientSize.Width + 2 * BodyMargin;

    // The width each column opens at on this display, in pixels: conversation, log, context
    // and usage, each with its card's border. If nine tenths of the screen cannot hold them
    // all, they shrink in proportion.
    int[] PreferredColumnWidths() {
        const int border = 2;
        double page = PageScale;
        int[] widths = {
            (int)(ConversationPreferredWidth * page) + border,
            // Measured in the log's unzoomed font, so zooming the log does not widen the
            // window. See LogIndent and LogLineWidth.
            8 + MeasureLogText("00:00:00  ", BaseLogFont) +
                MeasureLogText(new string('0', LogPreferredChars), BaseLogFont) + 8 +
                SystemInformation.VerticalScrollBarWidth + border,
            (int)(ContextPreferredWidth * page) + border,
            (int)(UsagePreferredWidth * page) + border,
        };
        int room = Screen.FromControl(this).WorkingArea.Width * 9 / 10
                   - 3 * sideSplit.SplitterWidth - Chrome;
        int total = widths.Sum();
        if(total > room) {
            widths = widths.Select(width => width * room / total).ToArray();
        }
        return widths;
    }

    // The narrowest a splitter may drag each column on this display, in pixels. The same for
    // every column, and well below its preferred width.
    int[] ColumnMinimums() {
        int min = ColumnMinWidth * DeviceDpi / 96;
        return new[] { min, min, min, min };
    }

    // Gives each split the minimum widths of the columns it holds, and the window the sum of
    // the columns shown. Hidden columns need no room, so this runs again whenever one is shown
    // or hidden. The window grows first, so the splits have room for their new minimums.
    void SetColumnMinimums() {
        int[] min = ColumnMinimums();
        int gap = sideSplit.SplitterWidth;
        bool usageColumn = usageMenuItem.Checked;
        int left = LogColumnShown ? min[0] + gap + min[1] : min[0];
        int right = contextMenuItem.Checked && usageColumn ? min[2] + gap + min[3]
                  : contextMenuItem.Checked ? min[2]
                  : usageColumn ? min[3]
                  : 0;
        int columns = right > 0 ? left + gap + right : left;
        MinimumSize = new Size(columns + Chrome, 0);
        sideSplit.Panel1MinSize = left;
        sideSplit.Panel2MinSize = right;
        conversationSplit.Panel1MinSize = min[0];
        conversationSplit.Panel2MinSize = LogColumnShown ? min[1] : 0;
        rightSplit.Panel1MinSize = contextMenuItem.Checked ? min[2] : 0;
        rightSplit.Panel2MinSize = usageColumn ? min[3] : 0;
    }

    // Selected entry shows the detail of a log entry or a context item you click, so it is
    // shown when it is checked and the log or the context is.
    bool EntryShown =>
        entryMenuItem.Checked && (logMenuItem.Checked || contextMenuItem.Checked);

    // The log column holds the log above the selected entry, and goes when both are off.
    bool LogColumnShown => logMenuItem.Checked || EntryShown;

    // Shows the log and the selected entry as the View menu says. While neither the log nor
    // the context is shown, Selected Entry is greyed out and keeps its check, which says
    // whether it will be shown when one returns. With the log off, the selected entry has the
    // column's full height.
    void ShowLogColumn() {
        RememberColumnWidths();
        ShowLogPanels();
        SetColumnMinimums();
        FitWindowToColumns();
    }

    void ShowLogPanels() {
        entryMenuItem.Enabled = logMenuItem.Checked || contextMenuItem.Checked;
        conversationSplit.Panel2Collapsed = !LogColumnShown;
        ShowBoth(logSplit, logMenuItem.Checked, EntryShown);
    }

    // Shows the context and the usage column as the View menu says. A SplitContainer cannot
    // collapse both of its panels, so when both sides of a split are off, the split itself
    // goes, from the split that holds it.
    void ShowSidePanels() {
        RememberColumnWidths();
        bool context = contextMenuItem.Checked;
        bool usageColumn = usageMenuItem.Checked;
        sideSplit.Panel2Collapsed = !context && !usageColumn;
        ShowBoth(rightSplit, context, usageColumn);
        ShowLogPanels(); // the selected entry depends on the context too
        SetColumnMinimums();
        FitWindowToColumns();
    }

    // Which columns are shown: conversation, log, context and usage.
    bool[] ColumnsShown() =>
        new[] { true, LogColumnShown, contextMenuItem.Checked, usageMenuItem.Checked };

    // The width of each column, kept while it is hidden so it comes back at that width, and
    // which columns were shown when the widths were last read. A column never shown yet has
    // width 0, and comes back at its preferred width.
    readonly int[] columnWidths = new int[4];
    bool[] columnsWereShown = { true, true, true, true };

    // Reads the widths of the columns that were shown, before a View change hides any.
    void RememberColumnWidths() {
        if(!columnsPlaced) {
            return;
        }
        int[] now = {
            conversationSplit.Panel1.Width, conversationSplit.Panel2.Width,
            rightSplit.Panel1.Width, rightSplit.Panel2.Width,
        };
        for(int i = 0; i < now.Length; i++) {
            if(columnsWereShown[i]) {
                columnWidths[i] = now[i];
            }
        }
    }

    // Set by OnLoad once the splitters have their first positions.
    bool columnsPlaced;

    // Hiding a column narrows the window by that column, and showing one widens it, so the
    // other columns keep their widths. The left edge stays where it is and the right edge
    // moves. A maximized window keeps its size, and the columns share the change. The window
    // grows no wider than the screen; past that the conversation gives up the room.
    void FitWindowToColumns() {
        bool[] shown = ColumnsShown();
        if(!columnsPlaced || shown.SequenceEqual(columnsWereShown)) {
            return;
        }
        columnsWereShown = shown;
        if(WindowState != FormWindowState.Normal) {
            return;
        }
        int[] min = ColumnMinimums();
        int[] preferred = PreferredColumnWidths();
        int[] width = new int[4];
        int columns = 0;
        for(int i = 0; i < width.Length; i++) {
            if(shown[i]) {
                width[i] = columnWidths[i] > 0 ? Math.Max(columnWidths[i], min[i]) : preferred[i];
                columns += width[i];
            }
        }
        columns += (shown.Count(s => s) - 1) * sideSplit.SplitterWidth;
        Width = Math.Min(columns + Chrome, Screen.FromControl(this).WorkingArea.Width);
        PlaceColumns(width, shown);
    }

    // Puts the splitters so each column shown on the right of a split has its width, and the
    // conversation has the rest.
    void PlaceColumns(int[] width, bool[] shown) {
        int gap = sideSplit.SplitterWidth;
        int right = shown[2] && shown[3] ? width[2] + gap + width[3]
                  : shown[2] ? width[2]
                  : shown[3] ? width[3]
                  : 0;
        if(right > 0) {
            PlaceSplitter(sideSplit, sideSplit.Width - gap - right);
        }
        if(shown[2] && shown[3]) {
            PlaceSplitter(rightSplit, width[2]);
        }
        if(shown[1]) {
            PlaceSplitter(conversationSplit, conversationSplit.Width - gap - width[1]);
        }
    }

    // The splitter between the left and right columns moves only the two columns beside it: the
    // log (or the conversation, with the log hidden) and the context (or the usage column). The
    // columns further out keep their widths, so it stops where a column beside it reaches its
    // minimum.
    (int Least, int Most) SideSplitLimits() {
        int gap = sideSplit.SplitterWidth;
        int least = LogColumnShown
            ? conversationSplit.SplitterDistance + gap + conversationSplit.Panel2MinSize
            : sideSplit.Panel1MinSize;
        int right = contextMenuItem.Checked && usageMenuItem.Checked
            ? rightSplit.Panel1MinSize + gap + rightSplit.Panel2.Width
            : sideSplit.Panel2MinSize;
        return (least, sideSplit.Width - gap - right);
    }

    void DropSideSplit(int distance) {
        int conversation = conversationSplit.SplitterDistance;
        int usage = rightSplit.Panel2.Width;
        sideSplit.SplitterDistance = distance;
        if(LogColumnShown) {
            PlaceSplitter(conversationSplit, conversation);
        }
        if(contextMenuItem.Checked && usageMenuItem.Checked) {
            PlaceSplitter(rightSplit, rightSplit.Width - rightSplit.SplitterWidth - usage);
        }
    }

    // View > Reset: puts every panel's zoom back to 1 and every column, shown or hidden, back
    // to its preferred width, without showing or hiding any. The window takes the width it
    // starts at for the columns shown, and the conversation has whatever is left over. A
    // maximized window keeps its size.
    void ResetView() {
        foreach(WebView2 view in new[] { transcript, usageView, contextView, timelineView }) {
            view.ZoomFactor = 1;
        }
        ScaleInput(); // setting ZoomFactor raises no ZoomFactorChanged
        SetLogFontPoints(logDetail, LogFontSize);
        if(LogFontPoints(logList) != LogFontSize) {
            SetLogFontPoints(logList, LogFontSize);
            logWrapWidth = 0; // RewrapLog only wraps again when it sees a change
            RewrapLog();
        }

        int[] preferred = PreferredColumnWidths();
        preferred.CopyTo(columnWidths, 0);
        bool[] shown = ColumnsShown();
        columnsWereShown = shown;
        if(WindowState == FormWindowState.Normal) {
            int columns = Enumerable.Range(0, 4).Where(i => shown[i]).Sum(i => preferred[i])
                          + (shown.Count(c => c) - 1) * sideSplit.SplitterWidth;
            Width = StartWidth(columns, Screen.FromControl(this).WorkingArea);
        }
        PlaceColumns(preferred, shown);
    }

    // Moves a splitter, kept within its panels' minimums.
    static void PlaceSplitter(SplitContainer split, int distance) {
        int most = split.Width - split.SplitterWidth - split.Panel2MinSize;
        split.SplitterDistance = Math.Max(split.Panel1MinSize, Math.Min(distance, most));
    }

    // Shows the panels of a split that are wanted. With neither wanted it changes nothing,
    // because the split holding this one hides it.
    static void ShowBoth(SplitContainer split, bool first, bool second) {
        if(first && second) {
            split.Panel1Collapsed = false;
            split.Panel2Collapsed = false;
        } else if(first) {
            split.Panel2Collapsed = true; // which shows panel 1 if it was collapsed
        } else if(second) {
            split.Panel1Collapsed = true;
        }
    }

    // A white card with a thin border and a heading, holding one control.
    static Control Card(string title, Control content) {
        var heading = new Label {
            Text = title,
            Dock = DockStyle.Top,
            Height = 34,
            Padding = new Padding(10, 0, 0, 0),
            TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font("Segoe UI Semibold", 10),
            ForeColor = Muted,
        };
        var rule = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = CardBorder };
        var inside = new Panel { Dock = DockStyle.Fill, BackColor = Color.White };
        inside.Controls.Add(content);
        inside.Controls.Add(rule);
        inside.Controls.Add(heading);
        return Bordered(inside);
    }

    // Wraps a control in a one-pixel border. WinForms panels have no border color of their
    // own, so the border is a panel of that color showing around the control.
    static Control Bordered(Control content) {
        var border = new Panel {
            Dock = DockStyle.Fill,
            BackColor = CardBorder,
            Padding = new Padding(1),
        };
        border.Controls.Add(content);
        return border;
    }

    // Dragging the window's right edge widens the last column shown, and dragging its left edge
    // widens the first. Any other resize, such as maximizing, scales all the columns. Windows
    // sends WM_SIZING during the drag, saying which edge moves, and WM_EXITSIZEMOVE when it ends.
    protected override void WndProc(ref Message m) {
        const int WM_SIZING = 0x0214, WM_EXITSIZEMOVE = 0x0232;
        const int WMSZ_LEFT = 1, WMSZ_RIGHT = 2, WMSZ_TOPLEFT = 4, WMSZ_TOPRIGHT = 5,
                  WMSZ_BOTTOMLEFT = 7, WMSZ_BOTTOMRIGHT = 8;
        if(m.Msg == WM_SIZING) {
            int edge = (int)m.WParam;
            if(edge == WMSZ_LEFT || edge == WMSZ_TOPLEFT || edge == WMSZ_BOTTOMLEFT) {
                FixColumns(FixedPanel.Panel2);
            } else if(edge == WMSZ_RIGHT || edge == WMSZ_TOPRIGHT || edge == WMSZ_BOTTOMRIGHT) {
                FixColumns(FixedPanel.Panel1);
            }
        } else if(m.Msg == WM_EXITSIZEMOVE) {
            FixColumns(FixedPanel.None);
        }
        base.WndProc(ref m);
    }

    // Sets which side of each column split keeps its width when the window is resized. The
    // splits are nested, so fixing every Panel1 sends the change to the rightmost column shown,
    // and fixing every Panel2 sends it to the conversation.
    void FixColumns(FixedPanel fixedPanel) {
        foreach(SplitContainer split in new[] { sideSplit, conversationSplit, rightSplit }) {
            if(split.FixedPanel == fixedPanel) {
                continue;
            }
            split.FixedPanel = fixedPanel;
            if(fixedPanel == FixedPanel.None) {
                // With no fixed panel, a split keeps the ratio from when its splitter was last
                // moved, which is from before the drag. Setting the same distance again is
                // ignored, so it moves the splitter a pixel and back to take the new ratio.
                int distance = split.SplitterDistance;
                split.SplitterDistance = distance > split.Panel1MinSize ? distance - 1 : distance + 1;
                split.SplitterDistance = distance;
            }
        }
    }

    // Runs once the window has its real size. Sets the splitter positions, starts WebView2 and
    // creates the agent. If the agent cannot be created, shows why and disables Send.
    async void OnLoad(object sender, EventArgs e) {
        SizeWindow();
        // The log, context and usage columns start at their preferred widths, and the
        // conversation has the rest.
        SetColumnMinimums();
        PlaceColumns(StartColumnWidths(), ColumnsShown());
        logSplit.SplitterDistance = prefs.View.LogHeight > 0
            ? Math.Min(prefs.View.LogHeight * DeviceDpi / 96, logSplit.Height * 9 / 10)
            : logSplit.Height / 2;
        // The columns and the log's height were saved at the size the window restores to, so
        // they are placed at that size, and maximizing then scales them all in proportion.
        if(prefs.View.Maximized) {
            WindowState = FormWindowState.Maximized;
        }
        columnsPlaced = true;
        // Usage and cost starts at the height of its empty page: one line of 11px text, 1.3
        // lines high, with 6px of padding above and below, 26.3 CSS pixels. It is set here, before the window first
        // appears, so that nothing jumps when the page loads. WebView2 scales a page by the
        // display's scale and also by the Windows "Text size" setting, which WinForms leaves
        // out, so both are applied. It keeps its height when the window is resized, so the
        // timeline gets the rest.
        SetUsageHeight((int)Math.Ceiling(26.3 * PageScale));
        usageSplit.FixedPanel = FixedPanel.Panel1;
        promptBox.Focus();

        // WebView2 needs a folder for its browser data. By default it uses one next to the
        // running executable, which is C:\Program Files\dotnet when the app is started as
        // `dotnet minihax.dll` (as the VS Code debugger does), and that folder is not writable.
        string webViewData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "minihax", "WebView2");
        var webViewEnvironment =
            await CoreWebView2Environment.CreateAsync(userDataFolder: webViewData);
        await transcript.EnsureCoreWebView2Async(webViewEnvironment);
        await usageView.EnsureCoreWebView2Async(webViewEnvironment);
        await contextView.EnsureCoreWebView2Async(webViewEnvironment);
        await timelineView.EnsureCoreWebView2Async(webViewEnvironment);
        transcript.ZoomFactor = PageZoom(prefs.View.ConversationZoom);
        ScaleInput();
        usageView.ZoomFactor = PageZoom(prefs.View.UsageZoom);
        contextView.ZoomFactor = PageZoom(prefs.View.ContextZoom);
        timelineView.ZoomFactor = PageZoom(prefs.View.TimelineZoom);
        transcript.CoreWebView2.NavigationStarting += OnNavigationStarting;
        usageView.CoreWebView2.NavigationStarting += OnNavigationStarting;
        contextView.CoreWebView2.NavigationStarting += OnNavigationStarting;
        timelineView.CoreWebView2.NavigationStarting += OnNavigationStarting;
        usageView.CoreWebView2.WebMessageReceived += FitUsagePanel;
        contextView.CoreWebView2.WebMessageReceived += OnContextItemClicked;
        timelineView.CoreWebView2.WebMessageReceived += OnTimelineRequestClicked;
        draftTimer.Tick += (sender, e) => ShowDraft();
        liveTimer.Tick += (sender, e) => ShowLive(true);
        await LoadTranscriptPage();
        await LoadUsagePage();
        await LoadContextPage();
        await LoadTimelinePage();
        ShowUsage(new RequestStats[0]);
        ShowTimeline(new RequestStats[0]);
        if(prefsError != null) {
            Log(prefsError);
        }
        try {
            // Steps 1 and 2: system prompt and tools. The agent fetches the model catalog and
            // connects to its MCP servers first, which can take seconds, so it is created on a
            // background thread.
            statusLabel.Text = "Starting the agent, its MCP servers and the model list...";
            agent = await Task.Run(() => new Agent(Log));
            agent.ContextChanged = OnContextChanged;
            agent.StreamEvent = OnStreamEvent;
            if(agent.Stats.Prices.Error != null) {
                Log(agent.Stats.Prices.Error); // costs will show as unknown
            }
            ShowContext(new JsonArray(), new Agent.ItemPlace[0]);
        } catch(Exception ex) {
            ShowError(ex);
            sendButton.Enabled = false;
            statusLabel.Text = "No agent: see the transcript";
        }
        ShowTranscript();
        if(agent != null) {
            // Without the catalog minihax still works, with only the default efforts, so a
            // failure to fetch it as the agent started is in the log and the status bar, not
            // the transcript.
            modelListNote = agent.Settings.AvailableModels == null
                ? "no model list (see the log)" : "";
            ApplyModelPrefs();
            ApplySystemContextPrefs(); // after the model, whose guidance it may use
            SetBusy(false); // the agent is ready: enable Send and the menus, update the status
        }
    }

    // While a turn runs, or the catalog is fetched, nothing may be sent and no setting may
    // change. Settings changed between turns apply from the next request.
    void SetBusy(bool isBusy) {
        busy = isBusy;
        sendButton.Enabled = !busy && agent != null;
        modelMenu.Enabled = !busy && agent != null;
        systemContextMenu.Enabled = !busy && agent != null;
        changeFolderItem.Enabled = !busy && agent != null;
        UpdateStatus();
    }

    // The status bar: the settings the next request will use, and the token totals the API
    // reported for the last turn and for the whole conversation.
    void UpdateStatus() {
        if(agent == null) {
            return;
        }
        ModelSettings settings = agent.Settings;
        string model = settings.Model == settings.DefaultModel
            ? $"{settings.Model} (minihax default)"
            : settings.Model;
        string effort = settings.Effort == null ? "model default"
                      : settings.Effort == ModelSettings.DefaultEffort
                      ? $"{settings.Effort} (minihax default)"
                      : settings.Effort;
        if(settings.EffortNote != null) {
            effort += $" ({settings.EffortNote})";
        }
        var parts = new List<string> {
            $"Model: {model}",
            $"Effort: {effort}",
            $"Summary: {settings.Summary ?? "off"}",
            $"Verbosity: {settings.Verbosity ?? "API default"}",
            $"Last turn: {Tokens(agent.Stats.Turn)}",
            $"Conversation: {Tokens(agent.Stats.Conversation)}",
        };
        if(modelListNote.Length > 0) {
            parts.Add(modelListNote);
        }
        if(busy) {
            parts.Insert(0, "Working");
        }
        statusLabel.Text = string.Join("   ·   ", parts);
    }

    // The total tokens the API reported for these requests, for the status bar.
    static string Tokens(IReadOnlyList<RequestStats> requests) {
        return requests.Count == 0
            ? "no requests"
            : $"{RequestStats.TotalTokens(requests)} tokens";
    }

    // Select Model: minihax's default first, then each model the catalog lists, then those it
    // hides, whose tooltips say why. A model chosen with /model that the catalog does not
    // have at all is shown last. The current model is checked.
    void FillModelList() {
        ModelSettings settings = agent.Settings;
        ToolStripItemCollection items = selectModelItem.DropDownItems;
        items.Clear();
        AddChoice(items, $"minihax default ({settings.DefaultModel})",
                  settings.Model == settings.DefaultModel, true,
                  () => ChangeModel(settings.DefaultModel));
        items.Add(new ToolStripSeparator());
        if(settings.AvailableModels == null) {
            items.Add(new ToolStripMenuItem("(no model list: see the log)") {
                Enabled = false,
            });
        } else {
            AddModelChoices(items, settings.AvailableModels.Where(model => model.Listed));
            List<ModelInfo> hidden = settings.AvailableModels.Where(model => !model.Listed)
                                                             .ToList();
            if(hidden.Count > 0) {
                items.Add(new ToolStripSeparator());
                AddModelChoices(items, hidden);
            }
        }
        bool inCatalog = settings.AvailableModels?.Any(m => m.Id == settings.Model) == true;
        if(settings.Model != settings.DefaultModel && !inCatalog) {
            items.Add(new ToolStripSeparator());
            AddChoice(items, $"{settings.Model} (not in the catalog)", true, true, () => { });
        }
    }

    // Adds a choice for each of "models" to the Select Model list, labeled by id, with the
    // model's description as its tooltip. A hidden model's tooltip also says why it is hidden.
    void AddModelChoices(ToolStripItemCollection items, IEnumerable<ModelInfo> models) {
        ModelSettings settings = agent.Settings;
        foreach(ModelInfo model in models) {
            ToolStripMenuItem item = AddChoice(items, model.Id,
                settings.Model == model.Id && model.Id != settings.DefaultModel, true,
                () => ChangeModel(model.Id));
            item.ToolTipText = model.Listed
                ? model.Description
                : $"{model.Description}\n\nHidden by the catalog: {HiddenReason(model)}".Trim();
        }
    }

    // Why the catalog hides "model", as far as it says: the note about its replacement if
    // there is one, or the name of the replacement. A model hidden for another reason, such
    // as one the codex CLI uses itself, comes with no explanation.
    static string HiddenReason(ModelInfo model) {
        if(model.UpgradeNote != null) {
            return model.UpgradeNote;
        }
        return model.UpgradeTo != null
            ? $"it is being replaced by {model.UpgradeTo}."
            : "it gives no reason.";
    }

    // Reasoning Effort: minihax's default and the model's own default first, then every
    // effort value, enabled only if the current model accepts it.
    void FillEffortList() {
        ModelSettings settings = agent.Settings;
        ToolStripItemCollection items = effortItem.DropDownItems;
        items.Clear();
        AddChoice(items, $"minihax default ({EffortNames[ModelSettings.DefaultEffort]})",
                  settings.Effort == ModelSettings.DefaultEffort,
                  settings.IsEffortAllowed(ModelSettings.DefaultEffort),
                  () => ChangeEffort(ModelSettings.DefaultEffort));
        AddChoice(items, "Model default (left out of requests)", settings.Effort == null, true,
                  () => ChangeEffort(null));
        items.Add(new ToolStripSeparator());
        foreach(string effort in ModelSettings.EffortValues) {
            AddChoice(items, $"{EffortNames[effort]} ({effort})",
                      settings.Effort == effort && effort != ModelSettings.DefaultEffort,
                      settings.IsEffortAllowed(effort), () => ChangeEffort(effort));
        }
        if(settings.ModelInfo == null) {
            items.Add(new ToolStripSeparator());
            items.Add(new ToolStripMenuItem(
                $"(the model list does not describe {settings.Model}, so only the defaults)") {
                Enabled = false,
            });
        }
    }

    // Reasoning Summary: off, or one of the three settings. The catalog does not say which
    // models write summaries, so all of them are offered.
    void FillSummaryList() {
        ModelSettings settings = agent.Settings;
        ToolStripItemCollection items = summaryItem.DropDownItems;
        items.Clear();
        AddChoice(items, "Disabled (left out of requests)", settings.Summary == null, true,
                  () => ChangeSummary(null));
        foreach(string summary in ModelSettings.SummaryValues) {
            string name = $"{SummaryNames[summary]} ({summary})" +
                          (summary == ModelSettings.DefaultSummary ? ", minihax default" : "");
            AddChoice(items, name, settings.Summary == summary, true, () => ChangeSummary(summary));
        }
    }

    // Verbosity: the API's default, or one of the three settings. The catalog does not say
    // which models accept which, so all of them are offered. It sets how long the final
    // answers are, not how hard the model thinks.
    void FillVerbosityList() {
        ModelSettings settings = agent.Settings;
        ToolStripItemCollection items = verbosityItem.DropDownItems;
        items.Clear();
        AddChoice(items, "API default (left out of requests)", settings.Verbosity == null, true,
                  () => ChangeVerbosity(null));
        items.Add(new ToolStripSeparator());
        foreach(string verbosity in ModelSettings.VerbosityValues) {
            string name = char.ToUpperInvariant(verbosity[0]) + verbosity.Substring(1) +
                          (verbosity == ModelSettings.DefaultVerbosity ? " (minihax default)" : "");
            AddChoice(items, name, settings.Verbosity == verbosity, true,
                      () => ChangeVerbosity(verbosity));
        }
    }

    // One item of a choice list. WinForms menus have no radio buttons, so the chosen item is
    // checked, and each list checks only one item.
    static ToolStripMenuItem AddChoice(ToolStripItemCollection items, string text, bool chosen,
                                       bool enabled, Action choose) {
        var item = new ToolStripMenuItem(text) { Checked = chosen, Enabled = enabled };
        item.Click += (sender, e) => choose();
        items.Add(item);
        return item;
    }

    // Puts a part of the system context in every request, or leaves it out. What is sent must
    // stay the same for a whole conversation (see Agent.IncludePart), so this clears the
    // conversation first, as /clear does, and says so in the transcript.
    void ChangeSystemContext(string name, bool included) {
        bool cleared = agent.HasConversation;
        if(cleared) {
            agent.Clear();
            transcriptHtml.Clear(); // the internal log is kept
        }
        bool otherGuidance = agent.SystemContext.IsIncluded(SystemContext.FixedGuidance) ||
                             agent.SystemContext.IsIncluded(SystemContext.ModelGuidance);
        agent.IncludePart(name, included);
        // Including one guidance part leaves the other out.
        string other = name == SystemContext.FixedGuidance ? SystemContext.ModelGuidance
                     : name == SystemContext.ModelGuidance ? SystemContext.FixedGuidance : null;
        string reply = $"System context: {name} {(included ? "included" : "omitted")}." +
                       (included && other != null && otherGuidance ? $" {other} omitted." : "") +
                       (cleared ? " Conversation cleared." : "");
        transcriptHtml.Append($"<div class=\"command\">{WebUtility.HtmlEncode(reply)}</div>");
        ShowTranscript();
        ShowContext(shownContext, shownPlaces);
        UpdateStatus();
    }

    // Changes the working directory, which relative tool paths resolve against, with the
    // standard Windows folder picker. The system prompt gives the working directory and holds
    // its ./AGENTS.md, and must stay the same for a whole conversation, so this starts a new
    // one, as /clear does: step 1 then builds the prompt for the new folder. A conversation
    // in progress is cleared only if you agree. MCP servers already started keep the folder
    // they started in.
    void ChangeFolder() {
        using var picker = new FolderBrowserDialog {
            Description = "Choose the folder minihax works in",
            UseDescriptionForTitle = true,
            InitialDirectory = Environment.CurrentDirectory,
            SelectedPath = Environment.CurrentDirectory,
        };
        if(picker.ShowDialog(this) != DialogResult.OK ||
           string.Equals(picker.SelectedPath, Environment.CurrentDirectory,
                         StringComparison.OrdinalIgnoreCase)) {
            return;
        }
        if(agent.HasConversation) {
            DialogResult answer = MessageBox.Show(this,
                $"Changing the folder to {picker.SelectedPath} starts a new conversation, " +
                "since the system prompt names the folder and holds its AGENTS.md.\n\n" +
                "Clear the conversation and change the folder?",
                "Change folder", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
            if(answer != DialogResult.OK) {
                return;
            }
        }
        try {
            Environment.CurrentDirectory = picker.SelectedPath;
        } catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException) {
            ShowError(ex);
            ShowTranscript();
            return;
        }
        Text = $"minihax - {Environment.CurrentDirectory}";
        Log($"Working directory: {Environment.CurrentDirectory}");
        agent.Clear(); // step 1 again, for the new folder
        transcriptHtml.Clear();
        string note = $"Folder: {Environment.CurrentDirectory}. New conversation.";
        transcriptHtml.Append($"<div class=\"command\">{WebUtility.HtmlEncode(note)}</div>");
        ShowTranscript();
        ShowContext(shownContext, shownPlaces);
        UpdateStatus();
    }

    // Switches model. A new model needs a new conversation (see Agent.SetModel). If there is
    // no conversation yet, there is nothing to lose, so it just switches. Otherwise it asks
    // first, and clears the conversation only if you agree.
    void ChangeModel(string id) {
        ModelSettings settings = agent.Settings;
        if(id == settings.Model) {
            return;
        }
        if(agent.HasConversation) {
            DialogResult answer = MessageBox.Show(this,
                $"Changing the model to {id} starts a new conversation: the reasoning in this " +
                $"one was written by {settings.Model}, and another model cannot read it.\n\n" +
                "Clear the conversation and change the model?",
                "Change model", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
            if(answer != DialogResult.OK) {
                return;
            }
            agent.Clear();
            transcriptHtml.Clear();
        }
        try {
            agent.SetModel(id);
            transcriptHtml.Append(
                $"<div class=\"command\">{WebUtility.HtmlEncode($"Model: {id}")}</div>");
        } catch(ArgumentException ex) {
            ShowError(ex);
        }
        ShowTranscript();
        ShowContext(shownContext, shownPlaces); // the system prompt names the model
        UpdateStatus();
    }

    void ChangeEffort(string effort) {
        try {
            agent.Settings.SetEffort(effort);
        } catch(ArgumentException ex) {
            ShowError(ex);
            ShowTranscript();
        }
        UpdateStatus();
    }

    void ChangeSummary(string summary) {
        agent.Settings.SetSummary(summary);
        UpdateStatus();
    }

    void ChangeVerbosity(string verbosity) {
        agent.Settings.SetVerbosity(verbosity);
        UpdateStatus();
    }

    // Model > View Model Pricing: the prices now loaded, in a window of their own.
    void ViewPricing() {
        using var window = new Form {
            Text = "Model pricing",
            Size = new Size(Width / 2, Height * 3 / 4),
            StartPosition = FormStartPosition.CenterParent,
            ShowInTaskbar = false,
            Font = Font,
        };
        var text = new TextBox {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            BackColor = Color.White,
            Font = logDetail.Font,
            Text = agent.Stats.Prices.Describe().ReplaceLineEndings("\r\n"),
        };
        text.Select(0, 0); // otherwise it opens with everything selected
        window.Controls.Add(text);
        window.ShowDialog(this);
    }

    // Send: runs a / command at once and shows its reply. Otherwise puts the prompt in the
    // transcript, runs the agent loop on a background thread, then shows the answer or the
    // error. Send is disabled while the loop runs.
    async void OnSend(object sender, EventArgs e) {
        string prompt = promptBox.Text.Trim();
        if(prompt.Length == 0) {
            return;
        }
        promptBox.Clear();

        // Text that starts with / is a command for minihax, not a prompt (see Commands.cs).
        // Commands run at once, so they need no background thread.
        CommandResult command = Commands.Run(agent, prompt);
        if(command != null) {
            if(command.Exit) {
                Close();
                return;
            }
            if(command.Cleared) {
                transcriptHtml.Clear(); // the internal log is kept
            }
            transcriptHtml.Append($"<div class=\"prompt\">{WebUtility.HtmlEncode(prompt)}</div>");
            transcriptHtml.Append(
                $"<div class=\"command\">{WebUtility.HtmlEncode(command.Reply)}</div>");
            ShowTranscript();
            // /model and the other setting commands change what the status bar and the
            // context panel show.
            ShowContext(shownContext, shownPlaces);
            UpdateStatus();
            return;
        }

        SetBusy(true);
        transcriptHtml.Append($"<div class=\"prompt\">{WebUtility.HtmlEncode(prompt)}</div>");
        ShowTranscript();
        ShowLive(true);

        try {
            // The agent loop blocks while it waits for the model, so it runs on a background
            // thread. Meanwhile the window stays responsive, the log keeps filling in, and
            // OnStreamEvent shows the model's messages as they are written. Each message was
            // added to the transcript as it finished, so the answer Ask returns is there
            // already: the loop's BeginInvoke calls all come before this await's continuation.
            await Task.Run(() => agent.Ask(prompt));
        } catch(Exception ex) {
            ShowError(ex);
        }

        // The turn is over: the transient area and any half-written message go.
        EndDraft();
        liveLines.Clear();
        ShowLive(false);
        ShowTranscript();
        SetBusy(false);
        promptBox.Focus();
    }

    // Logs an exception in full and adds its message to the transcript in an error box. The
    // caller shows the transcript afterwards.
    void ShowError(Exception ex) {
        Log($"Error: {ex.Message}", ex.ToString());
        transcriptHtml.Append($"<div class=\"error\">{WebUtility.HtmlEncode(ex.Message)}</div>");
    }

    // Called by the agent, usually from its background thread. Controls may only be used
    // on the UI thread, so the call hops over to it first.
    void Log(string summary, string detail = null) {
        if(InvokeRequired) {
            BeginInvoke(new Action(() => Log(summary, detail)));
            return;
        }
        string entry = $"{DateTime.Now:HH:mm:ss}  {summary}";
        logDetails.Add(detail);
        logList.Items.Add(entry); // OnMeasureLogEntry wraps it
        logList.TopIndex = logList.Items.Count - 1;
    }

    // How log entries are measured and drawn. NoPadding makes a measured width exactly what
    // is drawn, so the wrapped lines fit.
    const TextFormatFlags LogTextFlags =
        TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;

    // Where a log entry's summary starts, after the margin and the time. The lines it wraps
    // onto start here too, so they line up under the first one rather than under the time.
    int LogIndent => 8 + MeasureLogText("00:00:00  ");

    // How wide a summary's lines may be: the list less the indent, a right margin and room
    // for the vertical scroll bar. It uses the list's whole width, not the part inside the
    // scroll bar, so that the scroll bar coming and going does not wrap everything again.
    int LogLineWidth =>
        Math.Max(1, logList.Width - SystemInformation.VerticalScrollBarWidth - LogIndent - 8);

    int MeasureLogText(string text, Font font = null) {
        return TextRenderer.MeasureText(text, font ?? logList.Font, Size.Empty, LogTextFlags)
                           .Width;
    }

    // Splits a summary into lines no wider than width, breaking only between words. A word
    // too wide for a line of its own is kept whole, and the sideways scroll bar reaches it.
    List<string> WrapLogText(string text, int width) {
        var lines = new List<string>();
        string line = null;
        foreach(string word in text.Split(' ')) {
            string longer = line == null ? word : $"{line} {word}";
            if(line != null && MeasureLogText(longer) > width) {
                lines.Add(line);
                line = word;
            } else {
                line = longer;
            }
        }
        lines.Add(line);
        return lines;
    }

    // Gives a log entry the height of its wrapped lines. If one of its words is too wide for
    // the column, the sideways scroll range is widened to reach it.
    void OnMeasureLogEntry(object sender, MeasureItemEventArgs e) {
        string summary = ((string)logList.Items[e.Index]).Substring(10);
        List<string> lines = WrapLogText(summary, LogLineWidth);
        // A list box entry can be at most 255 pixels high, so a very long one is cut off.
        e.ItemHeight = Math.Min(255, lines.Count * logList.Font.Height + 6);
        int width = LogIndent + lines.Max(line => MeasureLogText(line)) + 8;
        logList.HorizontalExtent = Math.Max(logList.HorizontalExtent, width);
    }

    // Draws one log entry: the time in grey, then the summary on as many lines as it needs,
    // on a highlight if selected.
    void OnDrawLogEntry(object sender, DrawItemEventArgs e) {
        if(e.Index < 0) {
            return;
        }
        bool selected = (e.State & DrawItemState.Selected) != 0;
        using(var background = new SolidBrush(selected ? Selection : Color.White)) {
            e.Graphics.FillRectangle(background, e.Bounds);
        }
        string entry = (string)logList.Items[e.Index];
        int top = e.Bounds.Y + 3;
        TextRenderer.DrawText(e.Graphics, entry.Substring(0, 8), logList.Font,
                              new Point(e.Bounds.X + 8, top), Muted, LogTextFlags);
        foreach(string line in WrapLogText(entry.Substring(10), LogLineWidth)) {
            if(top + logList.Font.Height > e.Bounds.Bottom) {
                break; // the rest of an entry taller than 255 pixels
            }
            TextRenderer.DrawText(e.Graphics, line, logList.Font,
                                  new Point(e.Bounds.X + LogIndent, top), Ink, LogTextFlags);
            top += logList.Font.Height;
        }
    }

    // Wraps the log entries again when the column's width changes. A list box measures an
    // entry only when it is added, so the entries are taken out and added again.
    void RewrapLog() {
        if(LogLineWidth == logWrapWidth) {
            return;
        }
        logWrapWidth = LogLineWidth;
        int selected = logList.SelectedIndex;
        var entries = new object[logList.Items.Count];
        logList.Items.CopyTo(entries, 0);
        rewrappingLog = true;
        logList.BeginUpdate();
        logList.Items.Clear();
        logList.HorizontalExtent = 0;
        logList.Items.AddRange(entries);
        logList.SelectedIndex = selected;
        if(selected < 0) {
            logList.TopIndex = logList.Items.Count - 1;
        }
        logList.EndUpdate();
        rewrappingLog = false;
    }

    // Ctrl+wheel over the log or the Selected entry box makes its text bigger or smaller, a
    // point a notch, as the web views do on their own. Each zooms by itself. Without Ctrl the
    // wheel scrolls as usual. A larger font wraps the log differently, so it is wrapped again.
    void OnLogWheel(object sender, MouseEventArgs e) {
        if((ModifierKeys & Keys.Control) == 0 || e.Delta == 0) {
            return;
        }
        if(e is HandledMouseEventArgs handled) {
            handled.Handled = true; // zoom, don't also scroll
        }
        var control = (Control)sender;
        float points = LogFontPoints(control);
        float size = Math.Clamp(points + Math.Sign(e.Delta), MinLogFontSize, MaxLogFontSize);
        if(size == points) {
            return;
        }
        SetLogFontPoints(control, size);
        if(control == logList) {
            logWrapWidth = 0; // RewrapLog only wraps again when it sees a change
            RewrapLog();
        }
    }

    // The zoom steps WebView2 takes on Ctrl+wheel, so the prompt box zooms the transcript by
    // the same steps as the page does.
    static readonly double[] ZoomSteps =
        { 0.25, 0.33, 0.5, 0.67, 0.75, 0.8, 0.9, 1, 1.1, 1.25, 1.5, 1.75, 2, 2.5, 3, 4, 5 };

    // Ctrl+wheel over the prompt box or Send zooms the transcript a step a notch, as Ctrl+wheel
    // over the page does, and the prompt box and Send follow it (ScaleInput).
    void OnInputWheel(object sender, MouseEventArgs e) {
        if((ModifierKeys & Keys.Control) == 0 || e.Delta == 0) {
            return;
        }
        if(e is HandledMouseEventArgs handled) {
            handled.Handled = true; // zoom, don't also scroll
        }
        double zoom = transcript.ZoomFactor;
        double next = e.Delta > 0
            ? ZoomSteps.FirstOrDefault(step => step > zoom + 0.001, ZoomSteps[^1])
            : ZoomSteps.LastOrDefault(step => step < zoom - 0.001, ZoomSteps[0]);
        transcript.ZoomFactor = next;
        ScaleInput(); // setting ZoomFactor raises no ZoomFactorChanged
    }

    // Sizes the prompt box, Send and the panel that holds them to the transcript's zoom, so
    // they grow and shrink with the conversation. At zoom 1 they have the sizes they were
    // designed at. Fonts are in the main display's points (see FontScale).
    void ScaleInput() {
        float zoom = (float)PageZoom(transcript.ZoomFactor);
        int Scaled(int pixels) => (int)Math.Round(pixels * zoom);
        inputPanel.SuspendLayout();
        promptBox.Font = new Font("Segoe UI", 11 * zoom * FontScale);
        sendButton.Font = new Font("Segoe UI Semibold", 10 * zoom * FontScale);
        sendButton.Width = Scaled(88);
        sendGap.Width = Scaled(10);
        promptFrame.Padding = new Padding(Scaled(10), Scaled(8), Scaled(6), Scaled(8));
        inputPanel.Padding = new Padding(Scaled(12), 0, Scaled(12), Scaled(12));
        inputPanel.Height = Scaled(96);
        inputPanel.ResumeLayout();
    }

    // View > Clear Internal Log: empties the log and the Selected entry box. Only the window's
    // copy of the log goes; the agent and its context are unchanged.
    void ClearLog() {
        logList.Items.Clear();
        logDetails.Clear();
        logList.HorizontalExtent = 0;
        ShowEntry("");
    }

    // Shows the full detail of the log entry just selected.
    void OnLogSelected(object sender, EventArgs e) {
        if(rewrappingLog) {
            return; // the same entry is selected again, or none, as before
        }
        int i = logList.SelectedIndex;
        string detail = i < 0 ? "" : logDetails[i] ?? "(no more detail for this entry)";
        ShowEntry(detail);
    }

    // How many characters fit on a line of the Selected entry box. Its font is monospaced.
    int EntryColumns() {
        double charWidth = TextRenderer.MeasureText(new string('0', 10), logDetail.Font,
                                                    Size.Empty, LogTextFlags).Width / 10.0;
        return (int)((logDetail.ClientSize.Width - 8) / charWidth);
    }

    // Shows text in the Selected entry box, laid out to read well at its width (EntryText.cs).
    // The log file keeps the exact text. After a resize or zoom, again is false, and the text
    // is laid out again only if the width in characters changed.
    void ShowEntry(string text, bool again = true) {
        int columns = EntryColumns();
        if(!again && columns == entryColumns) {
            return;
        }
        entryText = text;
        entryColumns = columns;
        if(again) {
            shownHarness = null; // OnContextItemClicked sets it after, for the harness
        }
        // A TextBox needs Windows line endings.
        logDetail.Text = EntryText.Format(text, columns).ReplaceLineEndings("\r\n");
    }

    // The transcript page is loaded once, like the panels below, and changed with messages,
    // so a message can grow a few words at a time without the page reloading, flickering and
    // losing its scroll position. It has three parts: what is finished (#done, a copy of
    // transcriptHtml), the message the model is writing (#draft) and the transient area
    // (#live). Each message names an op: "set" replaces #done, "append" adds to it, and
    // "draft" and "live" replace those parts. The page follows the bottom if the reader was
    // there.
    Task LoadTranscriptPage() {
        return LoadPage(transcript, TranscriptStyle,
            "<div id=\"done\"></div><div id=\"draft\" class=\"answer\"></div>" +
            "<div id=\"live\" class=\"live\"></div><script>" +
            "window.chrome.webview.addEventListener('message', e => {" +
            " const atBottom = window.innerHeight + window.scrollY >=" +
            "  document.body.scrollHeight - 40;" +
            " const part = document.getElementById(" +
            "  e.data.op === 'set' || e.data.op === 'append' ? 'done' : e.data.op);" +
            " if(e.data.op === 'append') { part.insertAdjacentHTML('beforeend', e.data.html); }" +
            " else { part.innerHTML = e.data.html; }" +
            " if(atBottom || e.data.op === 'set') {" +
            "  window.scrollTo(0, document.body.scrollHeight); } });" +
            "</script>");
    }

    // Sends one change to the transcript page (see LoadTranscriptPage).
    void PostTranscript(string op, string html) {
        transcript.CoreWebView2.PostWebMessageAsJson(
            new JsonObject { ["op"] = op, ["html"] = html }.ToJsonString());
    }

    // Shows the whole of transcriptHtml, or a hint if there is nothing yet.
    void ShowTranscript() {
        PostTranscript("set", transcriptHtml.Length > 0
            ? transcriptHtml.ToString()
            : "<div class=\"empty\">Ask a question about the code in the working folder.</div>");
    }

    // Called by the agent with each event of the model's reply as it arrives, from the
    // thread running the loop. Hops to the UI thread, like Log.
    void OnStreamEvent(JsonNode streamEvent) {
        BeginInvoke(new Action(() => ShowStreamEvent(streamEvent)));
    }

    // Shows what an event says the model is doing. Only three kinds matter here, and every
    // other event is ignored. While the model thinks and asks for tools, the transient area
    // gets a line for each reasoning summary and tool call. Text deltas build up the message
    // being written, which replaces the transient area. When a message is done it joins the
    // transcript, and the transient area comes back below it, empty, in case the turn goes on.
    void ShowStreamEvent(JsonNode streamEvent) {
        string type = (string)streamEvent["type"];
        JsonNode item = streamEvent["item"];
        if(type == "response.output_text.delta") {
            if(draftText.Length == 0) {
                ShowLive(false);
                draftTimer.Start();
            }
            draftText.Append((string)streamEvent["delta"]);
            draftChanged = true;
            return;
        }
        if(type != "response.output_item.done") {
            return;
        }
        switch((string)item["type"]) {
        case "reasoning":
            AddLiveLine(ModelSettings.ReasoningSummary(item));
            break;
        case "function_call":
            AddLiveLine(Toolbox.Summarize((string)item["name"], (string)item["arguments"]));
            break;
        case "message":
            // The done item holds the whole text, so it is shown in place of the deltas.
            var text = new StringBuilder();
            foreach(JsonNode part in item["content"].AsArray()) {
                if((string)part["type"] == "output_text") {
                    text.Append((string)part["text"]).Append('\n');
                }
            }
            EndDraft();
            string html = $"<div class=\"answer\">{Markdown.ToHtml(text.ToString(), Pipeline)}</div>";
            transcriptHtml.Append(html);
            PostTranscript("append", html);
            liveLines.Clear();
            ShowLive(false);
            liveTimer.Start(); // the spinner comes back only if the turn goes on a while
            break;
        }
    }

    // Adds a line to the transient area: the first paragraph of a reasoning summary, without
    // its bold markers, or a tool call. The area shows each on one line, cut off at the edge.
    void AddLiveLine(string text) {
        string line = text.Split("\n\n")[0].Replace("**", "").Trim();
        if(line.Length == 0) {
            return;
        }
        liveLines.Add(line);
        if(draftText.Length == 0) {
            ShowLive(true);
        }
    }

    // Shows the transient area, its lines and the spinner, or hides it. Either way, a spinner
    // waiting to come back after a message is no longer needed.
    void ShowLive(bool show) {
        liveTimer.Stop();
        var html = new StringBuilder();
        if(show) {
            foreach(string line in liveLines) {
                html.Append($"<div class=\"line\">{WebUtility.HtmlEncode(line)}</div>");
            }
            html.Append("<div><span class=\"spinner\"></span>minihaxing…</div>");
        }
        PostTranscript("live", html.ToString());
    }

    // Draws the message being written again, if more of it has arrived. Markdown is turned
    // into HTML all over again each time, so this runs on a timer rather than at every delta.
    void ShowDraft() {
        if(!draftChanged) {
            return;
        }
        draftChanged = false;
        PostTranscript("draft", Markdown.ToHtml(draftText.ToString(), Pipeline));
    }

    // Forgets the message being written and empties its part of the page.
    void EndDraft() {
        draftTimer.Stop();
        draftText.Clear();
        draftChanged = false;
        PostTranscript("draft", "");
    }

    // The usage, context and timeline pages are each loaded once. Later updates replace their contents
    // with a web message instead of reloading them, because NavigateToString refuses pages
    // over 2 MB and a long context, full of file contents, can be bigger than that.
    static Task LoadPage(WebView2 view, string style, string body) {
        var loaded = new TaskCompletionSource();
        view.CoreWebView2.NavigationCompleted += (sender, e) => loaded.TrySetResult();
        view.NavigateToString(
            "<!doctype html><html><head><meta charset=\"utf-8\">" +
            $"<style>{SharedStyle}{style}</style></head><body>{body}</body></html>");
        return loaded.Task;
    }

    // The usage page shows what it is sent, and reports its height, in screen pixels, each
    // time that changes, as when new numbers arrive or a narrow column wraps them. The page
    // keeps room for its scrollbar: otherwise dragging the panel shorter than the page brings
    // the scrollbar in, which narrows the page, which reports its height, which moves the
    // splitter straight back.
    Task LoadUsagePage() {
        return LoadPage(usageView, UsageStyle + "html { scrollbar-gutter: stable; }",
            "<div id=\"usage\"><div class=\"note\">No requests yet.</div></div><script>" +
            "window.chrome.webview.addEventListener('message', e => {" +
            " document.getElementById('usage').innerHTML = e.data; });" +
            "new ResizeObserver(() => window.chrome.webview.postMessage(String(Math.ceil(" +
            " document.body.getBoundingClientRect().height * window.devicePixelRatio))))" +
            ".observe(document.body);" +
            "</script>");
    }

    // Makes the usage panel just tall enough for a page of this height, in screen
    // pixels, but never more than two thirds of the column.
    void SetUsageHeight(int pageHeight) {
        // The card's heading and border take the rest of the panel's height.
        int card = usageSplit.Panel1.Height - usageView.Height;
        usageSplit.SplitterDistance = Math.Min(pageHeight + card, usageSplit.Height * 2 / 3);
    }

    // Fits the usage panel to the height its page reports.
    void FitUsagePanel(object sender, CoreWebView2WebMessageReceivedEventArgs e) {
        if(!int.TryParse(e.TryGetWebMessageAsString(), out int height) || height <= 0) {
            return;
        }
        SetUsageHeight(height);
    }

    // The context page scrolls to the newest item, and reports clicks: a click anywhere on an
    // item shows it in Selected entry, which is where an item's full text is read. Each update
    // replaces every item, so the page keeps the system prompt block open or closed as the
    // reader left it, and tells the window, which saves it in the preferences. A block with
    // 0 parts cannot open, so the page keeps the state for when parts come back.
    Task LoadContextPage() {
        return LoadPage(contextView, ContextStyle,
            "<div class=\"legend\"><span class=\"user\">User</span>" +
            "<span class=\"harness\">Harness</span><span class=\"model\">Model</span></div>" +
            "<div id=\"items\"></div><script>" +
            $"let promptOpen = {(prefs.View.SystemPromptOpen ? "true" : "false")};" +
            "const promptBlock = () =>" +
            " document.querySelector('details[data-index=instructions]');" +
            "window.chrome.webview.addEventListener('message', e => {" +
            " document.getElementById('items').innerHTML = e.data;" +
            " const after = promptBlock(); if(after) { after.open = promptOpen; }" +
            " window.scrollTo(0, document.body.scrollHeight); });" +
            "document.addEventListener('toggle', e => {" +
            " if(e.target === promptBlock()) { promptOpen = e.target.open;" +
            "  window.chrome.webview.postMessage(promptOpen ? 'open' : 'closed'); } }, true);" +
            "document.addEventListener('click', e => {" +
            " const item = e.target.closest('[data-index]');" +
            " if(item) { window.chrome.webview.postMessage(item.dataset.index); } });" +
            "</script>");
    }

    // Called by the agent with a copy of its context each time the context changes, from the
    // thread running the loop. Hops to the UI thread, like Log. The usage figures are copied
    // here, on the loop's thread, before it can add to them: step 7 comes after step 5 has
    // counted the request.
    void OnContextChanged(JsonArray context, IReadOnlyList<Agent.ItemPlace> places) {
        IReadOnlyList<RequestStats> conversation = agent.Stats.Conversation;
        BeginInvoke(new Action(() => {
            ShowUsage(conversation);
            ShowTimeline(conversation);
            ShowContext(context, places);
        }));
    }

    // Shows the conversation's tokens and cost so far.
    void ShowUsage(IReadOnlyList<RequestStats> conversation) {
        string html = conversation.Count == 0
            ? "<div class=\"note\">No requests yet.</div>"
            : UsageTable(conversation);
        usageView.CoreWebView2.PostWebMessageAsString(html);
    }

    // The total cost, a bar dividing it by kind of token, a row for each kind, then what the cache saved, reasoning's
    // share and the number of requests. The figures are added up in Cost.cs. A figure that
    // leaves something out is marked, so it is never taken for the whole.
    static string UsageTable(IReadOnlyList<RequestStats> requests) {
        CostSummary summary = CostSummary.Of(requests);
        bool complete = summary.PricedRequests == summary.Requests;
        bool nothingPriced = !complete && summary.Cost == 0;
        string total = complete ? Money(summary.Cost)
                     : nothingPriced ? "unknown"
                     : $"at least {Money(summary.Cost)}";

        var html = new StringBuilder(
            $"<div class=\"headline\"><span>{CostName}</span><b>{total}</b></div>");
        if(!complete) {
            html.Append("<div class=\"warning\">Incomplete: usage or pricing is missing for " +
                        $"{summary.Requests - summary.PricedRequests} of " +
                        $"{Plural(summary.Requests, "request")}. * marks a partial figure.</div>");
        }
        var kinds = new[] {
            (TokenCategory.OrdinaryInput, "Ordinary input", "ordinary"),
            (TokenCategory.CachedInput, "Cached input", "cached"),
            // Estimated: the endpoint reports 0, so Usage.cs infers them from later reads.
            (TokenCategory.CacheWrite, "Cache writes (est.)", "written"),
            (TokenCategory.NonReasoningOutput, "Non-reasoning output", "other"),
            (TokenCategory.ReasoningOutput, "Reasoning output", "reasoning"),
            (TokenCategory.UnsplitOutput, "Output, split not reported", "unsplit"),
        };
        html.Append(CostBar(summary, kinds));
        html.Append("<table><tr><th>Token category</th><th>Tokens</th>" +
                    "<th>USD / 1M</th><th>Cost (USD)</th></tr>");
        foreach((TokenCategory category, string name, string color) in kinds) {
            CategoryTotal row = summary.Categories[category];
            if(category == TokenCategory.UnsplitOutput && row.Tokens == 0) {
                continue;
            }
            string tokens = Partial($"{row.Tokens:N0}", row.TokensComplete, row.Tokens > 0);
            string cost = Partial(Money(row.Cost), row.CostComplete, row.Cost > 0);
            html.Append($"<tr><td><i class=\"key {color}\"></i>{name}</td><td>{tokens}</td>" +
                        $"<td>{RateCell(row)}</td><td>{cost}</td></tr>");
        }
        // The total tokens are the API's input and output counts, which hold all the rows.
        List<long> counts = requests
            .SelectMany(r => new[] { r.Usage.Input, r.Usage.Output })
            .Where(count => count != null).Select(count => count.Value).ToList();
        string allTokens = Partial($"{counts.Sum():N0}", counts.Count == 2 * requests.Count,
                                   counts.Count > 0);
        html.Append($"<tr class=\"total\"><td>Total</td><td>{allTokens}</td><td></td>" +
                    $"<td>{Partial(Money(summary.Cost), complete, !nothingPriced)}</td>" +
                    "</tr></table>");

        string savings = summary.SavingsRequests == 0 ? "unknown"
            : Money(summary.CacheSavings) +
              From(summary.SavingsRequests, summary.Requests);
        string share = summary.ReasoningShare == null ? "n/a"
            : (summary.ReasoningShare.Value * 100).ToString("0.0", CultureInfo.InvariantCulture) +
              "%" + From(summary.ShareRequests, summary.Requests);
        int calls = requests.Sum(request => request.ToolCalls);
        html.Append(
            Stat("Net prompt cache savings", savings) +
            Stat("Reasoning share of output cost", share) +
            Stat("API invocations", $"{summary.Requests}") +
            $"<div class=\"note\">{requests.Sum(request => request.Seconds):0.0} s · " +
            $"{Plural(calls, "tool call")} · an estimate from pricing.json, not a bill</div>");
        return html.ToString();
    }

    // A stacked bar across the whole width, shared among the kinds of token in proportion to
    // their cost. It divides only the cost that is known, and there is none to draw if that is
    // nothing. Pointing at a segment names it.
    static string CostBar(CostSummary summary,
                          (TokenCategory Category, string Name, string Color)[] kinds) {
        if(summary.Cost == 0) {
            return "";
        }
        var segments = new StringBuilder();
        foreach((TokenCategory category, string name, string color) in kinds) {
            decimal cost = summary.Categories[category].Cost;
            if(cost > 0) {
                // Shares of 1000, because a flex-grow total under 1 would not fill the bar.
                string share = (cost / summary.Cost * 1000).ToString(CultureInfo.InvariantCulture);
                string percent = (cost / summary.Cost * 100)
                    .ToString("0.0", CultureInfo.InvariantCulture);
                segments.Append($"<i class=\"{color}\" style=\"flex-grow:{share}\" " +
                                $"title=\"{name}: {Money(cost)} ({percent}%)\"></i>");
            }
        }
        return $"<div class=\"bar\">{segments}</div>";
    }

    // US dollars to six decimal places, because one request may cost far less than a cent.
    // A negative amount, as when cache writes cost more than reads saved, has a minus sign.
    static string Money(decimal amount) {
        string sign = amount < 0 ? "−" : "";
        return sign + "$" + Math.Abs(amount).ToString("N6", CultureInfo.InvariantCulture);
    }

    // A sum as the table shows it: as it is if nothing is missing, with * if it covers only
    // part, and "unknown" if there is nothing to show for it.
    static string Partial(string sum, bool complete, bool any) {
        return complete ? sum : any ? $"{sum}*" : "unknown";
    }

    // The rate that applied, or the average weighted by tokens if there were several.
    static string RateCell(CategoryTotal row) {
        if(row.Rates.Count == 0) {
            return "unknown";
        }
        if(row.Rates.Count == 1) {
            return PriceList.Rate(row.Rates[0]);
        }
        return row.AverageRate == null
            ? "several"
            : $"<span title=\"Several rates applied; this is their average, weighted by " +
              $"tokens\">avg {PriceList.Rate(Math.Round(row.AverageRate.Value, 4))}</span>";
    }

    static string From(int covered, int requests) {
        return covered == requests ? "" : $" (from {covered} of {requests} requests)";
    }

    static string Stat(string name, string value) {
        return $"<div class=\"stats\"><span>{name}</span><span>{value}</span></div>";
    }

    static string Plural(int count, string noun) {
        return $"{count} {noun}{(count == 1 ? "" : "s")}";
    }

    // A click on an input item in the context panel shows that item's JSON in the Selected
    // entry box, exactly as minihax keeps it and sends it.
    // A click on the system prompt, one of its parts or the tool definitions shows that text,
    // as step 1 or 2 built it.
    void OnContextItemClicked(object sender, CoreWebView2WebMessageReceivedEventArgs e) {
        string key = e.TryGetWebMessageAsString();
        if(key == "open" || key == "closed") {
            systemPromptOpen = key == "open"; // the system prompt block was opened or closed
            return;
        }
        string harness = HarnessEntry(key);
        if(harness != null) {
            logList.ClearSelected();
            ShowEntry(harness);
            // A part is remembered by name, since its number changes as parts come and go.
            shownHarness = key.StartsWith("part")
                ? agent.InstructionParts[int.Parse(key.Substring(4))].Name
                : key;
            return;
        }
        if(!int.TryParse(key, out int i) || i < 0 || i >= shownContext.Count) {
            return;
        }
        logList.ClearSelected();
        ShowEntry(shownContext[i].ToJsonString(Json.Readable));
    }

    // Shows the part of the system prompt block that Selected entry shows, if it shows one,
    // as it is now. A part left out shows as nothing, and returns if the part does.
    void RefreshHarnessEntry() {
        if(shownHarness == null) {
            return;
        }
        string key = shownHarness;
        PromptPart part = agent.InstructionParts.FirstOrDefault(p => p.Name == key);
        string text = part != null ? part.Text : HarnessEntry(key) ?? "";
        if(text != entryText) {
            ShowEntry(text);
        }
        shownHarness = key;
    }

    // The Selected entry text for a block above the input items, or null if key names none.
    string HarnessEntry(string key) {
        if(key == "instructions") {
            // The whole block: the instructions as sent, then the tools sent beside them.
            var sent = new List<string>();
            if(agent.InstructionParts.Count > 0) {
                sent.Add(agent.Instructions);
            }
            if(agent.SendsTools) {
                sent.Add(agent.ToolDefinitions);
            }
            return string.Join("\n\n", sent);
        }
        if(key == "tools" && agent.SendsTools) {
            return agent.ToolDefinitions;
        }
        if(key != null && key.StartsWith("part") &&
           int.TryParse(key.Substring(4), out int i) && i >= 0 &&
           i < agent.InstructionParts.Count) {
            return agent.InstructionParts[i].Text;
        }
        return null;
    }

    // The timeline page replaces its table with what it is sent. It scrolls to the newest
    // request, and reports clicks on a request by its index in the conversation.
    Task LoadTimelinePage() {
        return LoadPage(timelineView, UsageStyle + TimelineStyle,
            "<div id=\"rows\"></div><script>" +
            "window.chrome.webview.addEventListener('message', e => {" +
            " document.getElementById('rows').innerHTML = e.data;" +
            " window.scrollTo(0, document.body.scrollHeight); });" +
            "document.addEventListener('click', e => {" +
            " const row = e.target.closest('[data-index]');" +
            " if(row) { window.chrome.webview.postMessage(row.dataset.index); } });" +
            "</script>");
    }

    // Shows each request of the conversation, grouped by turn.
    void ShowTimeline(IReadOnlyList<RequestStats> conversation) {
        shownRequests = conversation;
        string html = conversation.Count == 0
            ? "<div class=\"note\">No requests yet.</div>"
            : TimelineHtml(conversation);
        timelineView.CoreWebView2.PostWebMessageAsString(html);
    }

    // The token columns of the timeline, in the usage table's order: each one's heading, its
    // full name for the heading's tooltip, and how to read its count from a request's usage.
    // Ordinary input and non-reasoning output are worked out by subtraction, so they are
    // null, "n/a", if a count they come from was not reported.
    static readonly (string Heading, string Name, Func<Usage, long?> Count)[] TimelineColumns = {
        ("Input", "Ordinary input", u => u.Input - u.Cached - u.CacheWrite),
        ("Cached", "Cached input", u => u.Cached),
        ("Written", "Cache writes (est.)", u => u.CacheWrite),
        ("Output", "Non-reasoning output", u => u.NonReasoning),
        ("Reasoning", "Reasoning output", u => u.Reasoning),
    };

    // One table, in a section for each turn: first a row that adds up the turn's requests so
    // far, then a row per request, giving its tokens by category, its tool calls and its cost.
    // The page is sent again after each request, so a running turn's total grows as its
    // requests come in. Requests are numbered through the whole conversation. Every request is
    // sent the whole context again, so the input grows from row to row; from the second
    // request on, most of it should be cached.
    static string TimelineHtml(IReadOnlyList<RequestStats> requests) {
        var html = new StringBuilder("<table><tr><th>#</th>");
        foreach((string heading, string name, _) in TimelineColumns) {
            html.Append($"<th title=\"{name}\">{heading}</th>");
        }
        html.Append("<th title=\"Tool calls the response asked for\">Tools</th>" +
                    "<th>Cost (USD)</th></tr>");
        int i = 0;
        foreach(IGrouping<int, RequestStats> turn in requests.GroupBy(r => r.Turn)) {
            html.Append(TurnRow(turn.Key, turn.ToList()));
            foreach(RequestStats request in turn) {
                string title = WebUtility.HtmlEncode(RequestStats.Describe(new[] { request }));
                html.Append($"<tr class=\"request\" data-index=\"{i}\" title=\"{title}\">" +
                            $"<td>{i + 1}</td>");
                foreach((_, _, Func<Usage, long?> count) in TimelineColumns) {
                    long? tokens = count(request.Usage);
                    html.Append($"<td>{(tokens == null ? "n/a" : $"{tokens:N0}")}</td>");
                }
                html.Append($"<td>{request.ToolCalls}</td>" +
                            $"<td>{CostCell(new[] { request })}</td></tr>");
                i++;
            }
        }
        return html.Append("</table>").ToString();
    }

    // The row that adds up one turn's requests. A sum that leaves out a count the API did not
    // report ends in *, as in the usage table.
    static string TurnRow(int turn, IReadOnlyList<RequestStats> requests) {
        var html = new StringBuilder($"<tr class=\"turn\"><td>Turn {turn}</td>");
        foreach((_, _, Func<Usage, long?> count) in TimelineColumns) {
            List<long> known = requests.Select(r => count(r.Usage)).Where(c => c != null)
                                       .Select(c => c.Value).ToList();
            html.Append($"<td>{Partial($"{known.Sum():N0}", known.Count == requests.Count,
                                       known.Count > 0)}</td>");
        }
        return html.Append($"<td>{requests.Sum(r => r.ToolCalls)}</td>" +
                           $"<td>{CostCell(requests)}</td></tr>").ToString();
    }

    // What these requests cost, marked as the usage panel marks a partial figure. A charge
    // with no tokens costs nothing even when its rate is unknown, so it does not count as
    // something to show: with no rate known at all, as for a model the price list lacks, the
    // cost is "unknown", not "$0.000000*".
    static string CostCell(IReadOnlyList<RequestStats> requests) {
        List<Charge> charges = requests.SelectMany(r => r.Cost?.Charges ?? new Charge[0])
                                       .ToList();
        decimal known = charges.Where(c => c.Cost != null).Sum(c => c.Cost.Value);
        bool complete = requests.All(r => r.Cost != null && r.Cost.Complete);
        return Partial(Money(known), complete, charges.Any(c => c.Rate != null));
    }

    // A click on a request in the timeline shows its figures, and each charge of its cost, in
    // the Selected entry box.
    void OnTimelineRequestClicked(object sender, CoreWebView2WebMessageReceivedEventArgs e) {
        if(!int.TryParse(e.TryGetWebMessageAsString(), out int i) || i < 0 ||
           i >= shownRequests.Count) {
            return;
        }
        logList.ClearSelected();
        RequestStats request = shownRequests[i];
        var text = new StringBuilder(
            $"{RequestStats.Describe(new[] { request })}\n\n" +
            $"{CostName}: {CostCell(new[] { request })}\n");
        foreach(Charge charge in request.Cost?.Charges ?? new Charge[0]) {
            string tokens = charge.Tokens == null ? "n/a" : $"{charge.Tokens:N0}";
            string rate = charge.Rate == null ? "unknown" : PriceList.Rate(charge.Rate.Value);
            string cost = charge.Cost == null ? "unknown" : Money(charge.Cost.Value);
            text.Append($"  {charge.Category}: {tokens} tokens at {rate} per 1M = {cost}\n");
        }
        ShowEntry(text.ToString());
    }

    // Shows what the model receives on each request: the system prompt and tools, which the
    // harness sends every time, then each item of the context in order, colored by who wrote
    // it. The page shows the raw text of each item, not Markdown, because that is what the
    // model sees.
    void ShowContext(JsonArray context, IReadOnlyList<Agent.ItemPlace> places) {
        shownContext = context;
        shownPlaces = places;
        RefreshHarnessEntry();
        // The items are grouped by request: a line naming the request, then what it sent,
        // then another line and what it returned. The system prompt and tools go in with
        // every request, but are shown once, as the first input to the first request.
        var first = new Agent.ItemPlace(1, 1);
        var html = new StringBuilder(RequestLine(first));
        html.Append(InstructionsDetails(first));
        if(context.Count == 0) {
            html.Append("<div class=\"note\">The context is empty. A prompt adds the first " +
                        "item.</div>");
        }
        Agent.ItemPlace previous = first;
        bool returning = false;
        for(int i = 0; i < context.Count; i++) {
            if(places[i].Request != previous.Request) {
                html.Append(RequestLine(places[i]));
                returning = false;
            }
            if(Returned(context[i]) && !returning) {
                html.Append($"<div class=\"response\">Turn {places[i].Turn} · " +
                            $"Response {places[i].Request}</div>");
                returning = true;
            }
            html.Append(ContextItem(context, i, places[i]));
            previous = places[i];
        }
        contextView.CoreWebView2.PostWebMessageAsString(html.ToString());
    }

    // The line that starts a request's group in the context panel.
    static string RequestLine(Agent.ItemPlace place) {
        return $"<div class=\"request\">Turn {place.Turn} · Request {place.Request}</div>";
    }

    // True for an item the model returned, false for one minihax sends it: a prompt or a
    // tool result.
    static bool Returned(JsonNode item) {
        string type = (string)item["type"];
        return type != "function_call_output" &&
               !(type == "message" && (string)item["role"] == "user");
    }

    // An item's place with an arrow for its direction: →[turn,request] for an input to that
    // request, [turn,request]→ for an output from it.
    static string PlaceLabel(Agent.ItemPlace place, bool returned) {
        string numbers = $"[{place.Turn},{place.Request}]";
        return $"<span class=\"index\">{(returned ? numbers + "→" : "→" + numbers)}</span>";
    }

    // One context item as HTML: where it belongs, as →[turn,request] for an item that
    // request sent (a prompt or tool result) or [turn,request]→ for one it returned (the
    // model's), numbered as the request timeline numbers them; then who wrote it and what
    // type it is, then a short preview. The full
    // text is in Selected entry, a click away, so a tool call or result shows only its label:
    // a save_memory call holds a whole memory, and a read result a whole file. Ids are left
    // out, as they mean nothing to a reader; a tool result is labelled with the call it
    // answers instead.
    static string ContextItem(JsonArray context, int index, Agent.ItemPlace place) {
        JsonNode item = context[index];
        string type = (string)item["type"];
        string role = (string)item["role"];
        string who, label, text;
        string bodyHtml = null;
        if(type == "message" && role == "user") {
            (who, label, text) = ("user", "User · message", MessageText(item["content"]));
        } else if(type == "message") {
            (who, label, text) = ("model", $"Model · message ({role})",
                                  MessageText(item["content"]));
        } else if(type == "reasoning") {
            (who, label, text) = ("model", "Model · reasoning", "");
            bodyHtml = ReasoningBody(item);
        } else if(type == "function_call") {
            (who, label, text) = ("model", "Model · tool call · " +
                Toolbox.Summarize((string)item["name"], (string)item["arguments"]), null);
        } else if(type == "function_call_output") {
            (who, label, text) = ("harness", ToolResultLabel(context, item), null);
        } else {
            (who, label, text) = ("harness", type, item.ToJsonString());
        }
        if(bodyHtml == null && text != null) {
            bodyHtml = $"<div class=\"body\">{WebUtility.HtmlEncode(text)}</div>";
        }
        return $"<div class=\"item {who}\" data-index=\"{index}\"><div class=\"label\">" +
               PlaceLabel(place, Returned(item)) +
               $"{WebUtility.HtmlEncode(label)}</div>{bodyHtml}</div>";
    }

    // A tool result's label: a summary of the call it answers, found by their shared call_id.
    static string ToolResultLabel(JsonArray context, JsonNode result) {
        string callId = (string)result["call_id"];
        JsonNode call = context.FirstOrDefault(item =>
            (string)item["type"] == "function_call" && (string)item["call_id"] == callId);
        return call == null
            ? "Harness · tool result"
            : "Harness · result of " +
              Toolbox.Summarize((string)call["name"], (string)call["arguments"]);
    }

    // A reasoning item has two very different parts, shown apart. The summary is readable
    // text the server wrote about the reasoning, for people. The encrypted content is the
    // reasoning itself, which only the server can decrypt, and which minihax sends back
    // unchanged so the model keeps its train of thought (see "include" in Agent.Ask).
    static string ReasoningBody(JsonNode item) {
        string summary = ModelSettings.ReasoningSummary(item);
        string encrypted = (string)item["encrypted_content"] ?? "";
        string summaryHtml = summary.Length > 0
            ? $"<div class=\"body\">{WebUtility.HtmlEncode(summary)}</div>"
            : "<div class=\"note\">None</div>";
        return $"<div class=\"summary\"><div class=\"sublabel\">Summary:</div>{summaryHtml}" +
               "</div><div class=\"encrypted\"><span class=\"sublabel\">Encrypted reasoning:" +
               $"</span> {encrypted.Length:N0} chars sent back unchanged</div>";
    }

    // A message's text. A user message holds a string; a model message holds a list of parts.
    static string MessageText(JsonNode content) {
        if(content is JsonValue) {
            return (string)content;
        }
        var text = new StringBuilder();
        foreach(JsonNode part in content.AsArray()) {
            text.Append((string)part["text"]);
        }
        return text.ToString();
    }

    // The system prompt as a collapsed block that opens onto a list of the parts step 1
    // joined to make it, each labelled with where its text came from, then the tool
    // definitions step 2 made. The tools are sent beside the instructions, not in them, but
    // the harness sends both with every request, so they are listed together. The texts are
    // shown in Selected entry: a click on a part shows that part, and a click elsewhere in
    // the block shows the whole prompt, joined exactly as each request sends it, then the
    // tool definitions. Its label starts with place, as an input to that request. It lists
    // only the parts the System Context menu includes; with none, the block is still shown,
    // saying 0 parts, but has nothing to open.
    string InstructionsDetails(Agent.ItemPlace place) {
        var parts = new StringBuilder();
        for(int i = 0; i < agent.InstructionParts.Count; i++) {
            PromptPart part = agent.InstructionParts[i];
            parts.Append(PartRow($"part{i}", $"Part {i + 1} · {part.Name} · from " +
                                 $"{part.Source} · {part.Text.Length:N0} chars"));
        }
        if(agent.SystemContext.IsIncluded(SystemContext.ProjectContext) &&
           !agent.InstructionParts.Any(part => part.Name == SystemContext.ProjectContext)) {
            parts.Append("<div class=\"note\">No Project Context part: the working directory " +
                         "has no AGENTS.md.</div>");
        }
        int count = agent.InstructionParts.Count;
        if(agent.SendsTools) {
            count++;
            parts.Append(PartRow("tools", $"Part {count} · Tool definitions · sent as tools, " +
                                 "beside the instructions · " +
                                 $"{agent.ToolDefinitions.Length:N0} chars"));
        }
        if(count == 0) {
            return "<div class=\"item harness\"><div class=\"label\">" +
                   PlaceLabel(place, false) + "Harness · system prompt · 0 parts</div></div>";
        }
        return "<details class=\"item harness\" data-index=\"instructions\">" +
               "<summary class=\"label\">" + PlaceLabel(place, false) +
               $"Harness · system prompt · {count} parts</summary>" +
               $"<div class=\"parts\">{parts}</div></details>";
    }

    // One part of the system prompt block: a label that shows the part in Selected entry
    // when clicked. The key tells OnContextItemClicked which part it is.
    static string PartRow(string key, string label) {
        return $"<div class=\"item harness\" data-index=\"{key}\">" +
               $"<div class=\"label\">{WebUtility.HtmlEncode(label)}</div></div>";
    }

    // A link clicked in an answer opens in the default browser instead of replacing the page.
    void OnNavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e) {
        if(e.Uri.StartsWith("http://") || e.Uri.StartsWith("https://")) {
            e.Cancel = true;
            Process.Start(new ProcessStartInfo(e.Uri) { UseShellExecute = true });
        }
    }

    // A SplitContainer whose splitter drags cleanly. While the splitter is dragged, a bar
    // shows where it will go, and the panels are resized once, when the mouse is let go.
    //
    // A plain SplitContainer works the same way, but it draws its bar on itself, underneath
    // the controls in its panels, so the WebView2 pages hide most of it. Resizing the panels
    // at every mouse move instead is no better: the WebView2 pages are drawn by another
    // process and cannot keep up, so the window smears and flickers. Here the bar is a small
    // see-through window of its own, which floats above everything and costs nothing to move.
    // A plain SplitContainer also takes the focus when clicked and then draws its splitter
    // hatched, so this one cannot be selected.
    class PreviewSplitContainer: SplitContainer {
        int grip = -1;  // where on the splitter the mouse took hold, or -1 when not dragging
        int target;     // where the splitter goes if the mouse is let go now
        readonly PreviewBar bar = new PreviewBar();

        // Where the splitter may be dragged, and what letting it go does. By default the
        // limits are this split's panels' minimums, and letting go just moves the splitter.
        public Func<(int Least, int Most)> DragLimits;
        public Action<int> Drop;

        public PreviewSplitContainer() {
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
        }

        // A press on the splitter starts a drag. The base class is not told, so it never
        // starts its own.
        protected override void OnMouseDown(MouseEventArgs e) {
            if(e.Button != MouseButtons.Left || !SplitterRectangle.Contains(e.Location)) {
                base.OnMouseDown(e);
                return;
            }
            grip = Along(e) - SplitterDistance;
            target = SplitterDistance;
            Capture = true;
        }

        // While dragging, moves the bar with the mouse, keeping each panel at least its
        // minimum size. Otherwise the base class sets the cursor over the splitter.
        protected override void OnMouseMove(MouseEventArgs e) {
            if(grip < 0) {
                base.OnMouseMove(e);
                return;
            }
            int length = Orientation == Orientation.Vertical ? Width : Height;
            (int least, int most) = DragLimits?.Invoke()
                                    ?? (Panel1MinSize, length - Panel2MinSize - SplitterWidth);
            target = Math.Clamp(Along(e) - grip, least, Math.Max(least, most));
            Rectangle where = Orientation == Orientation.Vertical
                ? new Rectangle(target, 0, SplitterWidth, Height)
                : new Rectangle(0, target, Width, SplitterWidth);
            bar.Bounds = RectangleToScreen(where);
            if(!bar.Visible) {
                bar.Show(FindForm()); // owned by the window, so it stays in front of it
            }
        }

        // Letting go moves the splitter to where the bar is.
        protected override void OnMouseUp(MouseEventArgs e) {
            if(grip < 0) {
                base.OnMouseUp(e);
                return;
            }
            int distance = target;
            Capture = false; // ends the drag, in OnMouseCaptureChanged
            if(Drop != null) {
                Drop(distance);
            } else {
                SplitterDistance = distance;
            }
        }

        // The drag ends whenever the mouse is released to another window. If that happens
        // in the middle of one, as when Alt+Tab switches away, the splitter stays where it was.
        protected override void OnMouseCaptureChanged(EventArgs e) {
            grip = -1;
            bar.Hide();
            base.OnMouseCaptureChanged(e);
        }

        // The mouse position along the direction the splitter moves.
        int Along(MouseEventArgs e) {
            return Orientation == Orientation.Vertical ? e.X : e.Y;
        }
    }

    // The bar a PreviewSplitContainer shows while its splitter is dragged: a borderless,
    // half-transparent window in the accent color. It never takes the focus or the mouse,
    // so the drag carries on underneath it.
    class PreviewBar: Form {
        public PreviewBar() {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Accent;
            Opacity = 0.5;
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams {
            get {
                const int WS_EX_TRANSPARENT = 0x20; // clicks pass through
                const int WS_EX_TOOLWINDOW = 0x80;  // not in Alt+Tab
                const int WS_EX_NOACTIVATE = 0x08000000;
                CreateParams parameters = base.CreateParams;
                parameters.ExStyle |= WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return parameters;
            }
        }
    }

    // Flat menu colors in place of the default gradients.
    class MenuColors: ProfessionalColorTable {
        public override Color MenuStripGradientBegin => Backdrop;
        public override Color MenuStripGradientEnd => Backdrop;
        public override Color MenuItemSelected => Selection;
        public override Color MenuItemSelectedGradientBegin => Selection;
        public override Color MenuItemSelectedGradientEnd => Selection;
        public override Color MenuItemPressedGradientBegin => Color.White;
        public override Color MenuItemPressedGradientEnd => Color.White;
        public override Color MenuItemBorder => CardBorder;
        public override Color MenuBorder => CardBorder;
        public override Color ToolStripDropDownBackground => Color.White;
        public override Color ImageMarginGradientBegin => Color.White;
        public override Color ImageMarginGradientMiddle => Color.White;
        public override Color ImageMarginGradientEnd => Color.White;
        public override Color CheckBackground => Selection;
        public override Color CheckSelectedBackground => Selection;
        public override Color CheckPressedBackground => Selection;
    }
}
