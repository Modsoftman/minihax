// SPDX-License-Identifier: MIT
//
// Smoke tests: each one runs minihax the way a person would and checks that a prompt gets an
// answer. The agent loop tests (tests/minihax.Tests) check the details; these check that the
// pieces still work together.
//
// - The live test sends one real request to the Codex endpoint, using the codex login of
//   whoever runs it ($CODEX_HOME or ~/.codex/auth.json). It fails if there is no login or it
//   has expired: sign in to the ChatGPT app, or open it to refresh the login.
// - The command line and window tests run the built minihax-cli.exe and minihax.exe as
//   separate processes. MINIHAX_API_URL points them at a fake server on localhost, and
//   CODEX_HOME at a fake login, so they need no network and no account.
// - The system test runs minihax.exe against the real endpoint, in this repository, for two
//   turns with the default model and effort, and saves a picture of the window to system-test-gui.png.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows.Automation;
using Xunit;

public class SmokeTests
{
    readonly ITestOutputHelper output;

    public SmokeTests(ITestOutputHelper output)
    {
        this.output = output;
    }

    // The real endpoint, through the whole loop: the model has to call the read tool to find a
    // word it cannot guess, so this checks a tool call and its result going back as well as
    // the final answer.
    [Fact]
    public void Live_RealEndpoint_ReadsAFileAndAnswers()
    {
        using var t = new TestSetup();
        string codeWord = "minihax-" + Guid.NewGuid().ToString("N").Substring(0, 8);
        t.WriteFile("secret.txt", $"The code word is {codeWord}.\n");
        Environment.CurrentDirectory = t.Folder;
        // The test output shows each step. On an HTTP error it also shows the server's reply,
        // which the agent's exception only refers to.
        var agent = new Agent((summary, detail) => {
            output.WriteLine(summary);
            if(summary.StartsWith("5. HTTP") && !summary.StartsWith("5. HTTP 200")) {
                output.WriteLine(detail);
            }
        });

        // The real model catalog, as the front ends fetch it at startup. It sends nothing to a
        // model.
        Assert.NotEmpty(agent.DiscoverModels());

        string answer = agent.Ask(
            "Read secret.txt and reply with the code word it contains, and nothing else.");

        Assert.Contains(codeWord, answer);
    }

    // The real endpoint with a real MCP server, time.now, over Streamable HTTP. The model
    // cannot know the time, so it has to call the server's get_current_time tool, and Tokyo's
    // offset in the answer shows the tool's result reached it.
    [Fact]
    public void Live_RealMcpServer_ModelCallsItsTool()
    {
        using var t = new TestSetup();
        t.WriteMcpConfig(new JsonObject {
            ["time"] = new JsonObject { ["type"] = "http", ["url"] = "https://time.now/mcp" },
        });
        var summaries = new List<string>();
        var agent = new Agent((summary, detail) => {
            output.WriteLine(summary);
            summaries.Add(summary);
        });

        McpServer server = Assert.Single(agent.McpServers);
        Assert.True(server.Connected, server.Error);
        Assert.Contains(server.Tools, tool => tool.Name == "mcp__time__get_current_time");
        string answer = agent.Ask(
            "What is the UTC offset in Asia/Tokyo right now? Use the time tool, then reply " +
            "with only the offset it reports, such as -05:00.");
        agent.Dispose();

        Assert.Contains("+09:00", answer);
        Assert.Contains(summaries, summary => summary.StartsWith("MCP time: sent tools/call"));
    }

    // minihax-cli.exe: a prompt on standard input that needs a tool call, then /exit.
    [Fact]
    public void Cli_AnswersAPromptFromStandardInput()
    {
        using var t = new TestSetup();
        t.WriteFile("notes.txt", "first line\nsecond line\n");
        t.Server.Reply(Sse.Read("call_1", "notes.txt"))
                .Reply(Sse.Message("It has two lines."));
        ProcessStartInfo start = StartInfo("minihax.CLI", "net10.0", "minihax-cli.exe", t);
        start.RedirectStandardInput = true;
        start.RedirectStandardOutput = true;

        using Process cli = Process.Start(start);
        cli.StandardInput.Write("How many lines are in notes.txt?\n/exit\n");
        cli.StandardInput.Close();
        string stdout = cli.StandardOutput.ReadToEnd();
        Assert.True(cli.WaitForExit(60_000), "minihax-cli.exe did not exit.");
        output.WriteLine(stdout);

        Assert.Equal(0, cli.ExitCode);
        Assert.Contains("It has two lines.", stdout);
        // The fake login was used, and the tool ran in the CLI's working directory.
        Assert.Equal(2, t.Server.Requests.Count);
        Assert.Equal("Bearer " + TestSetup.AccessToken,
                     t.Server.Requests[0].Headers["Authorization"]);
        JsonNode toolResult = t.Server.Requests[1].Body["input"][2];
        Assert.Contains("second line", (string)toolResult["output"]);
        string log = File.ReadAllText(Path.Combine(t.Folder, "minihax.log"));
        Assert.Contains("6. Ran read", log);
        Assert.Contains("8-9. No tool calls", log);
        // The model list was fetched once, at startup, and the defaults were used.
        Assert.Single(t.Server.ModelRequests);
        Assert.Contains("Model gpt-6-luna", stdout);
    }

    // minihax-cli.exe --list-models prints the catalog and quits without asking a model; the
    // other options are refused if the model cannot use them.
    [Fact]
    public void Cli_ListsModels_AndRefusesAnEffortTheModelLacks()
    {
        using var t = new TestSetup();
        ProcessStartInfo start = StartInfo("minihax.CLI", "net10.0", "minihax-cli.exe", t);
        start.RedirectStandardOutput = true;
        start.ArgumentList.Add("--model");
        start.ArgumentList.Add("gpt-6-sol");
        start.ArgumentList.Add("--list-models");

        using Process cli = Process.Start(start);
        string stdout = cli.StandardOutput.ReadToEnd();
        Assert.True(cli.WaitForExit(60_000), "minihax-cli.exe did not exit.");
        output.WriteLine(stdout);

        Assert.Equal(0, cli.ExitCode);
        Assert.Contains("* gpt-6-sol", stdout);
        Assert.Contains("gpt-6-luna", stdout);
        Assert.Empty(t.Server.Requests);

        ProcessStartInfo refused = StartInfo("minihax.CLI", "net10.0", "minihax-cli.exe", t);
        refused.RedirectStandardOutput = true;
        refused.ArgumentList.Add("--effort");
        refused.ArgumentList.Add("ultra");
        using Process cli2 = Process.Start(refused);
        string stdout2 = cli2.StandardOutput.ReadToEnd();
        Assert.True(cli2.WaitForExit(60_000), "minihax-cli.exe did not exit.");

        Assert.Equal(2, cli2.ExitCode);
        Assert.Contains("not ultra", stdout2);
        Assert.Empty(t.Server.Requests);
    }

    // minihax.exe: type a prompt, press Send, and see the answer in the transcript and the
    // steps in the internal log. UI Automation drives the window as a screen reader would.
    [Fact]
    public void Gui_SendsAPromptAndShowsTheAnswer()
    {
        using var t = new TestSetup();
        JsonObject usage = Sse.Usage(900, 0, 40, 30);
        usage["input_tokens_details"]["cache_write_tokens"] = 0; // as the endpoint reports
        t.Server.ReplyWith(new JsonObject { ["usage"] = usage },
                           Sse.Reasoning("SECRET", "Deciding how to greet."),
                           Sse.Message("Hello from the fake server."));
        using Process gui =
            Process.Start(StartInfo("minihax.GUI", "net10.0-windows", "minihax.exe", t));
        try {
            AutomationElement window = WaitFor("the window", () => {
                gui.Refresh();
                return gui.MainWindowHandle == IntPtr.Zero
                    ? null
                    : AutomationElement.FromHandle(gui.MainWindowHandle);
            });
            // The agent is created once WebView2 has started. Until then Send has no agent.
            // Then the window fetches the model list, and Send waits for that too.
            WaitFor("the agent", () => LogEntry(window, "2. Tools defined"));
            WaitFor("the model list", () => LogEntry(window, "in the catalog"));
            WaitFor("Send", () => SendButton(window).Current.IsEnabled ? window : null);

            Send(window, "Say hello");
            WaitFor("the final answer in the log", () => LogEntry(window, "8-9. No tool calls"));
            WaitFor("the answer in the transcript",
                    () => TranscriptText(window, "Hello from the fake server."));
            RecordedRequest request = Assert.Single(t.Server.Requests);
            Assert.Equal("Say hello", (string)request.Body["input"][0]["content"]);
            // The context panel shows what the model received and what it sent back.
            WaitFor("the answer in the context panel",
                    () => PageText(window, "context", "Hello from the fake server."));
            Assert.NotNull(PageText(window, "context", "Say hello"));
            // A reasoning item shows its readable summary apart from its encrypted content.
            Assert.NotNull(PageText(window, "context", "Deciding how to greet."));
            Assert.NotNull(PageText(window, "context", "Encrypted reasoning:"));
            Assert.NotNull(LogEntry(window, "5. Usage: this request"));
            // The usage panel tabulates the same figures, and the timeline groups the requests
            // by turn. View > Usage hides and shows them together.
            WaitFor("the usage table", () => PageText(window, "usage", "Reasoning output"));
            Assert.NotNull(PageText(window, "usage", "Equivalent API Cost"));
            WaitFor("the timeline", () => PageText(window, "timeline", "Turn 1"));
            ChooseMenuItem(window, "View", "Usage");
            WaitFor("the usage panel to hide",
                    () => PageText(window, "usage", "Reasoning output") == null ? window : null);
            WaitFor("the timeline to hide",
                    () => PageText(window, "timeline", "Turn 1") == null ? window : null);
            Assert.NotNull(PageText(window, "context", "Say hello"));
            ChooseMenuItem(window, "View", "Usage");
            WaitFor("the usage panel to return",
                    () => PageText(window, "usage", "Reasoning output"));
            WaitFor("the timeline to return", () => PageText(window, "timeline", "Turn 1"));
            // Selected entry has a View menu item of its own. With the log off it stays, for the
            // context's items. With the context off too it goes, and its menu item is greyed out
            // until the context returns, but stays checked to say it will be shown then.
            Assert.NotNull(SelectedEntry(window));
            ChooseMenuItem(window, "View", "Selected Entry");
            WaitFor("the selected entry to hide",
                    () => SelectedEntry(window) == null ? window : null);
            Assert.NotNull(LogEntry(window, "2. Tools defined"));
            ChooseMenuItem(window, "View", "Selected Entry");
            WaitFor("the selected entry to return", () => SelectedEntry(window));
            ChooseMenuItem(window, "View", "Internal Log");
            WaitFor("the log to hide",
                    () => LogEntry(window, "2. Tools defined") == null ? window : null);
            Assert.NotNull(SelectedEntry(window));
            ChooseMenuItem(window, "View", "Context");
            WaitFor("the selected entry to go with the context",
                    () => SelectedEntry(window) == null ? window : null);
            Assert.Equal((false, true), MenuItemState(window, "View", "Selected Entry"));
            ChooseMenuItem(window, "View", "Context");
            WaitFor("the selected entry to come back with the context",
                    () => SelectedEntry(window));
            Assert.Equal((true, true), MenuItemState(window, "View", "Selected Entry"));
            ChooseMenuItem(window, "View", "Internal Log");
            WaitFor("the log to return", () => LogEntry(window, "2. Tools defined"));

            // /clear is a command, so minihax answers it without asking the model, and the
            // transcript starts again.
            Send(window, "/clear");
            WaitFor("/clear's reply", () => TranscriptText(window, "Conversation cleared."));
            Assert.NotNull(LogEntry(window, "Context cleared"));
            Assert.Null(TranscriptText(window, "Hello from the fake server."));
            WaitFor("the empty context", () => PageText(window, "context",
                "The context is empty. A prompt adds the first item."));
            Assert.Null(PageText(window, "context", "Say hello"));
            WaitFor("the empty usage", () => PageText(window, "usage", "No requests yet."));
            WaitFor("the empty timeline",
                    () => PageText(window, "timeline", "No requests yet."));
            Assert.Single(t.Server.Requests);

            // View > Clear Internal Log empties the log, and later entries still arrive.
            ChooseMenuItem(window, "View", "Clear Internal Log");
            WaitFor("the log to empty",
                    () => LogEntry(window, "Context cleared") == null ? window : null);
            Send(window, "/clear");
            WaitFor("the next entry", () => LogEntry(window, "Context cleared"));
            Assert.Null(LogEntry(window, "2. Tools defined"));
        } finally {
            // Close the window as a person would, so WebView2 shuts down cleanly.
            gui.CloseMainWindow();
            if(!gui.WaitForExit(10_000)) {
                gui.Kill(entireProcessTree: true);
            }
        }
    }

    // minihax.exe against the real endpoint, in the repository's own folder, as a person
    // would use it: the default model and effort, and two turns about this code. It checks only that
    // each turn ends with an answer, since a real model's words cannot be predicted. At the
    // end, pass or fail, a picture of the window is saved to system-test-gui.png in the top
    // folder (.gitignore lists it), so you can see how the columns hold a real conversation.
    // Like the live test it needs a current codex login and the network, and it uses more of
    // your ChatGPT plan. To run the other tests without it: --filter "Category!=System".
    [Fact]
    [Trait("Category", "System")]
    public void System_Gui_TwoTurnsAboutThisApp()
    {
        var start = new ProcessStartInfo(
            BuiltApp("minihax.GUI", "net10.0-windows", "minihax.exe")) {
            WorkingDirectory = RepoRoot(),
            UseShellExecute = false,
        };
        // The real endpoint, whatever the shell running the tests has set.
        start.Environment.Remove("MINIHAX_API_URL");
        // The window reads its preferences from ~/.minihax and writes them there when it
        // closes, the model and effort included. The test needs the defaults (a hidden log
        // would hide the steps it waits for), so it gives minihax an empty home of its own,
        // where it writes the default mcp.json, and leaves yours alone.
        string home = Path.Combine(Path.GetTempPath(), "minihax-tests",
                                   "home-" + Guid.NewGuid().ToString("N"));
        start.Environment["MINIHAX_HOME"] = home;
        using Process gui = Process.Start(start);
        try {
            AutomationElement window = WaitFor("the window", () => {
                gui.Refresh();
                return gui.MainWindowHandle == IntPtr.Zero
                    ? null
                    : AutomationElement.FromHandle(gui.MainWindowHandle);
            });
            WaitFor("the agent", () => LogEntry(window, "2. Tools defined"));
            WaitFor("the model list", () => LogEntry(window, "in the catalog"));
            WaitFor("Send", () => SendButton(window).Current.IsEnabled ? window : null);

            // A turn can read many files and think for minutes.
            TimeSpan turn = TimeSpan.FromMinutes(15);
            Send(window, "Tell me about this app.");
            WaitFor("the first answer",
                    () => LogEntries(window, "8-9. No tool calls") == 1 ? window : null, turn);
            WaitFor("Send after the first turn",
                    () => SendButton(window).Current.IsEnabled ? window : null);
            Send(window, "What are the implications of adding an edit tool?");
            WaitFor("the second answer",
                    () => LogEntries(window, "8-9. No tool calls") == 2 ? window : null, turn);
            WaitFor("Send after the second turn",
                    () => SendButton(window).Current.IsEnabled ? window : null);
            WaitFor("the second turn in the timeline",
                    () => PageText(window, "timeline", "Turn 2"));

            // Select the log entry for the second answer, so the picture's Selected entry box
            // shows the model's answer in full rather than nothing.
            SelectLastLogEntry(window, "8-9. No tool calls");
            WaitFor("the answer in Selected entry", () => {
                AutomationElement entry = SelectedEntry(window);
                string text = entry == null ? "" :
                    ((ValuePattern)entry.GetCurrentPattern(ValuePattern.Pattern)).Current.Value;
                return text.Length > 0 ? entry : null;
            });
        } finally {
            gui.Refresh();
            if(!gui.HasExited && gui.MainWindowHandle != IntPtr.Zero) {
                string picture = Path.Combine(RepoRoot(), "system-test-gui.png");
                try {
                    SaveScreenshot(gui.MainWindowHandle, picture);
                    output.WriteLine($"Window saved to {picture}");
                } catch(Exception e) {
                    // A missing picture should not hide the test's own result.
                    output.WriteLine($"Could not save the window to {picture}: {e.Message}");
                }
            }
            // Close the window as a person would, so WebView2 shuts down cleanly.
            gui.CloseMainWindow();
            if(!gui.WaitForExit(10_000)) {
                gui.Kill(entireProcessTree: true);
            }
            try {
                Directory.Delete(home, recursive: true);
            } catch(IOException) {
                // A leftover temporary folder is harmless.
            }
        }
    }

    // minihax.exe: /exit closes the window instead of going to the model.
    [Fact]
    public void Gui_ExitCommandClosesTheWindow()
    {
        using var t = new TestSetup();
        using Process gui =
            Process.Start(StartInfo("minihax.GUI", "net10.0-windows", "minihax.exe", t));
        try {
            AutomationElement window = WaitFor("the window", () => {
                gui.Refresh();
                return gui.MainWindowHandle == IntPtr.Zero
                    ? null
                    : AutomationElement.FromHandle(gui.MainWindowHandle);
            });
            WaitFor("the agent", () => LogEntry(window, "2. Tools defined"));
            WaitFor("Send", () => SendButton(window).Current.IsEnabled ? window : null);

            Send(window, "/exit");

            Assert.True(gui.WaitForExit(30_000), "minihax.exe did not exit.");
            Assert.Equal(0, gui.ExitCode);
            Assert.Empty(t.Server.Requests);
        } finally {
            if(!gui.HasExited) {
                gui.Kill(entireProcessTree: true);
            }
        }
    }

    // minihax.exe: the window opens as ~/.minihax/prefs.json says, and writes the file back
    // as it is when it closes.
    [Fact]
    public void Gui_OpensAndClosesWithItsPreferences()
    {
        using var t = new TestSetup();
        string prefsPath = Path.Combine(t.Home, "prefs.json");
        Directory.CreateDirectory(Path.GetDirectoryName(prefsPath));
        File.WriteAllText(prefsPath, """
            {
              "view": { "context": false, "internalLogFontSize": 12, "systemPromptOpen": true },
              "model": { "model": "gpt-6-sol", "effort": "ultra", "summary": "off" },
              "systemContext": { "omitted": [ "Environment" ] }
            }
            """);
        using Process gui =
            Process.Start(StartInfo("minihax.GUI", "net10.0-windows", "minihax.exe", t));
        try {
            AutomationElement window = WaitFor("the window", () => {
                gui.Refresh();
                return gui.MainWindowHandle == IntPtr.Zero
                    ? null
                    : AutomationElement.FromHandle(gui.MainWindowHandle);
            });
            // The model's settings wait for the model list, since it says which efforts the
            // model accepts; gpt-6-sol accepts ultra and the default model does not.
            WaitFor("the model in the status bar", () => StatusText(window, "Model: gpt-6-sol"));
            Assert.NotNull(StatusText(window, "Effort: ultra"));
            Assert.NotNull(StatusText(window, "Summary: off"));
            Assert.NotNull(LogEntry(window, "Preferences: gpt-6-sol"));
            Assert.Equal((true, false), MenuItemState(window, "View", "Context"));
            WaitFor("the usage page", () => PageText(window, "usage", "No requests yet."));
            Assert.Null(PageText(window, "context",
                "The context is empty. A prompt adds the first item."));

            ChooseMenuItem(window, "View", "Context");
            WaitFor("the context to show", () => PageText(window, "context",
                "The context is empty. A prompt adds the first item."));
            // Environment was left out: its menu item is unchecked, and the agent says so.
            Assert.Equal((true, false), MenuItemState(window, "System Context", "Environment"));
            Assert.NotNull(LogEntry(window, "part omitted: Environment"));
            ChooseMenuItem(window, "View", "Usage");
            WaitFor("the usage panel to hide",
                    () => PageText(window, "usage", "No requests yet.") == null ? window : null);
            gui.CloseMainWindow();
            Assert.True(gui.WaitForExit(30_000), "minihax.exe did not exit.");
        } finally {
            if(!gui.HasExited) {
                gui.Kill(entireProcessTree: true);
            }
        }

        JsonNode prefs = JsonNode.Parse(File.ReadAllText(prefsPath));
        output.WriteLine(prefs.ToJsonString());
        Assert.True((bool)prefs["view"]["context"]);
        Assert.False((bool)prefs["view"]["usage"]);
        Assert.True((bool)prefs["view"]["internalLog"]);
        Assert.Equal(12, (float)prefs["view"]["internalLogFontSize"]);
        Assert.True((int)prefs["view"]["contextWidth"] > 0);
        // Where the window was: with no place saved, it opened centred on a display.
        Assert.StartsWith(@"\\.\DISPLAY", (string)prefs["view"]["screen"]);
        Assert.True((int)prefs["view"]["windowLeft"] >= 0 && (int)prefs["view"]["windowTop"] >= 0);
        Assert.Equal("gpt-6-sol", (string)prefs["model"]["model"]);
        Assert.Equal("ultra", (string)prefs["model"]["effort"]);
        Assert.Equal("off", (string)prefs["model"]["summary"]);
        Assert.True((bool)prefs["view"]["systemPromptOpen"]);
        Assert.Equal(new[] { "Model guidance", "Environment" },
                     prefs["systemContext"]["omitted"].AsArray().Select(name => (string)name));
        Assert.Empty(t.Server.Requests);
    }

    // Types text into the window's prompt box and presses Send. The prompt box is the only
    // text box that can be typed in; the log detail box is read-only.
    static void Send(AutomationElement window, string text)
    {
        AutomationElement promptBox = window
            .FindAll(TreeScope.Descendants,
                     new PropertyCondition(AutomationElement.ControlTypeProperty,
                                           ControlType.Edit))
            .Cast<AutomationElement>()
            .Single(edit => edit.TryGetCurrentPattern(ValuePattern.Pattern, out object value)
                            && !((ValuePattern)value).Current.IsReadOnly);
        ((ValuePattern)promptBox.GetCurrentPattern(ValuePattern.Pattern)).SetValue(text);
        AutomationElement send = SendButton(window);
        ((InvokePattern)send.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
    }

    // Opens one of the window's menus, and any submenus on the way, and chooses the last item
    // named, as clicks would: ChooseMenuItem(window, "View", "Usage").
    static void ChooseMenuItem(AutomationElement window, params string[] path)
    {
        InMenu(window, path, (item, menu) =>
            ((InvokePattern)item.GetCurrentPattern(InvokePattern.Pattern)).Invoke());
    }

    // Whether a menu's item is enabled and checked. Opens the menu to look, then closes it.
    static (bool Enabled, bool Checked) MenuItemState(AutomationElement window, string menu,
                                                      string name)
    {
        (bool, bool) state = default;
        InMenu(window, new[] { menu, name }, (item, open) => {
            // WinForms gives an item the Toggle pattern only if it is checked or checks itself
            // on a click. The System Context items do neither, so one left out has none.
            bool isChecked = item.TryGetCurrentPattern(TogglePattern.Pattern, out object toggle)
                && ((TogglePattern)toggle).Current.ToggleState == ToggleState.On;
            state = (item.Current.IsEnabled, isChecked);
            ((ExpandCollapsePattern)open.GetCurrentPattern(ExpandCollapsePattern.Pattern))
                .Collapse();
        });
        return state;
    }

    // Opens the menus on the path and does something with its last item and the menu holding
    // it. A WinForms menu closes when another window is clicked, as it is when you use the
    // computer while the tests run, and its items then leave the UI Automation tree. So if an
    // item cannot be found or used, this opens the whole path again, a few times at most.
    static void InMenu(AutomationElement window, string[] path,
                       Action<AutomationElement, AutomationElement> use)
    {
        for(int attempt = 1; ; attempt++) {
            try {
                AutomationElement parent = window;
                for(int i = 0; i < path.Length - 1; i++) {
                    parent = FindMenuItem(parent, path[i]);
                    var menu = (ExpandCollapsePattern)parent.GetCurrentPattern(
                        ExpandCollapsePattern.Pattern);
                    menu.Expand();
                }
                use(FindMenuItem(parent, path[^1]), parent);
                return;
            } catch(Exception e) when(attempt < 5 && e is TimeoutException
                                      or ElementNotAvailableException
                                      or InvalidOperationException) {
                // The menu closed under us: open it again.
            }
        }
    }

    // A menu item within a menu (or the window), waiting a few seconds for it to appear.
    static AutomationElement FindMenuItem(AutomationElement within, string name)
    {
        return WaitFor(name, () => within.FindFirst(TreeScope.Descendants,
            new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem),
                new PropertyCondition(AutomationElement.NameProperty, name))),
            TimeSpan.FromSeconds(5));
    }

    // The status bar's text, if it contains this, or null.
    static AutomationElement StatusText(AutomationElement window, string text)
    {
        return window
            .FindAll(TreeScope.Descendants, new PropertyCondition(
                AutomationElement.ControlTypeProperty, ControlType.Text))
            .Cast<AutomationElement>()
            .FirstOrDefault(label => label.Current.Name.Contains(text));
    }

    // The Send button. It is disabled while a turn runs or the model list is being fetched.
    static AutomationElement SendButton(AutomationElement window)
    {
        return window.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.NameProperty, "Send")));
    }

    // The piece of the transcript whose whole text is this, or null if there is none.
    static AutomationElement TranscriptText(AutomationElement window, string text)
    {
        return PageText(window, "transcript", text);
    }

    // The piece of one of the window's pages, such as "transcript" or "context", whose whole text is
    // this, or null if there is none. WebView2 exposes a page's text to UI Automation, and the
    // window names each page's control so that its automation id tells them apart.
    static AutomationElement PageText(AutomationElement window, string page, string text)
    {
        AutomationElement view = window.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, page));
        return view?.FindFirst(TreeScope.Descendants,
                               new PropertyCondition(AutomationElement.NameProperty, text));
    }

    // How to start one of the built apps against the fake server and the fake login, in the
    // test's folder. The app is a separate process, so the fake server listens on localhost.
    static ProcessStartInfo StartInfo(string project, string targetFramework, string exeName,
                                      TestSetup t)
    {
        var start = new ProcessStartInfo(BuiltApp(project, targetFramework, exeName)) {
            WorkingDirectory = t.Folder,
            UseShellExecute = false,
        };
        start.Environment["MINIHAX_API_URL"] = t.Server.Listen();
        start.Environment["CODEX_HOME"] = t.Folder; // TestSetup wrote auth.json there
        start.Environment["MINIHAX_HOME"] = t.Home; // and memories, prefs and mcp.json here
        return start;
    }

    // The path of an app built by the same configuration (Debug or Release) as these tests.
    // The project file references the apps, so building the tests builds them too.
    static string BuiltApp(string project, string targetFramework, string exeName)
    {
        string configuration = typeof(SmokeTests).Assembly
            .GetCustomAttribute<AssemblyConfigurationAttribute>().Configuration;
        string path = Path.Combine(RepoRoot(), "src", project, "bin", configuration,
                                   targetFramework, exeName);
        Assert.True(File.Exists(path), $"{path} has not been built.");
        return path;
    }

    // The top folder of the repository: the one holding minihax.slnx, above the test's
    // bin folder.
    static string RepoRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while(!File.Exists(Path.Combine(root.FullName, "minihax.slnx"))) {
            root = root.Parent;
        }
        return root.FullName;
    }

    // Saves a picture of a window, as it is drawn now, to a PNG file. PrintWindow asks the
    // window to draw itself, so the picture is right even if another window covers it, and
    // PW_RENDERFULLCONTENT includes WebView2's page, which is drawn by the GPU.
    static void SaveScreenshot(IntPtr window, string path)
    {
        // This process declares no DPI awareness, so Windows would report the window's size
        // scaled down to 96 DPI and the picture would be cut off on a scaled display. Asking
        // for per-monitor awareness on this thread gets the size in real pixels.
        IntPtr previous = SetThreadDpiAwarenessContext(DpiAwarenessPerMonitorV2);
        try {
            // The window's rectangle includes an invisible border that Windows uses for
            // resizing and that PrintWindow draws black. The visible frame, from the desktop
            // window manager, is what gets saved.
            GetWindowRect(window, out Rect bounds);
            DwmGetWindowAttribute(window, DwmExtendedFrameBounds, out Rect visible,
                                  Marshal.SizeOf<Rect>());
            using var whole = new Bitmap(bounds.Right - bounds.Left, bounds.Bottom - bounds.Top);
            using(Graphics graphics = Graphics.FromImage(whole)) {
                IntPtr dc = graphics.GetHdc();
                bool drawn = PrintWindow(window, dc, PrintWindowRenderFullContent);
                graphics.ReleaseHdc(dc);
                if(!drawn) {
                    throw new InvalidOperationException("PrintWindow failed.");
                }
            }
            var frame = new Rectangle(visible.Left - bounds.Left, visible.Top - bounds.Top,
                                      visible.Right - visible.Left, visible.Bottom - visible.Top);
            using Bitmap picture = whole.Clone(frame, whole.PixelFormat);
            picture.Save(path, ImageFormat.Png);
        } finally {
            SetThreadDpiAwarenessContext(previous);
        }
    }

    // The Windows calls SaveScreenshot needs. .NET has no wrapper for them.
    const uint PrintWindowRenderFullContent = 2; // PW_RENDERFULLCONTENT
    const int DwmExtendedFrameBounds = 9;        // DWMWA_EXTENDED_FRAME_BOUNDS
    static readonly IntPtr DpiAwarenessPerMonitorV2 = new IntPtr(-4);

    struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("user32.dll")]
    static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);

    [DllImport("user32.dll")]
    static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

    [DllImport("dwmapi.dll")]
    static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out Rect value,
                                            int size);

    // The window's internal log entry whose text contains this, or null if there is none yet.
    static AutomationElement LogEntry(AutomationElement window, string text)
    {
        AutomationElement logList = window.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.List),
            new PropertyCondition(AutomationElement.FrameworkIdProperty, "WinForm")));
        return logList?
            .FindAll(TreeScope.Children, Condition.TrueCondition)
            .Cast<AutomationElement>()
            .FirstOrDefault(entry => entry.Current.Name.Contains(text));
    }

    // Selects the last internal log entry whose text contains this, as a click would, and
    // scrolls it into view, so the Selected entry box shows its detail.
    static void SelectLastLogEntry(AutomationElement window, string text)
    {
        AutomationElement logList = window.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.List),
            new PropertyCondition(AutomationElement.FrameworkIdProperty, "WinForm")));
        AutomationElement entry = logList
            .FindAll(TreeScope.Children, Condition.TrueCondition)
            .Cast<AutomationElement>()
            .Last(item => item.Current.Name.Contains(text));
        if(entry.TryGetCurrentPattern(ScrollItemPattern.Pattern, out object scroll)) {
            ((ScrollItemPattern)scroll).ScrollIntoView();
        }
        ((SelectionItemPattern)entry.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
    }

    // The window's Selected entry box, or null if it is hidden.
    static AutomationElement SelectedEntry(AutomationElement window)
    {
        return window.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "selectedEntry"));
    }

    // How many of the window's internal log entries contain this.
    static int LogEntries(AutomationElement window, string text)
    {
        AutomationElement logList = window.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.List),
            new PropertyCondition(AutomationElement.FrameworkIdProperty, "WinForm")));
        return logList == null ? 0 : logList
            .FindAll(TreeScope.Children, Condition.TrueCondition)
            .Cast<AutomationElement>()
            .Count(entry => entry.Current.Name.Contains(text));
    }

    // Polls until find returns something, for up to a minute unless a limit is given.
    static T WaitFor<T>(string what, Func<T> find, TimeSpan? limit = null) where T : class
    {
        var clock = Stopwatch.StartNew();
        while(clock.Elapsed < (limit ?? TimeSpan.FromMinutes(1))) {
            T found = find();
            if(found != null) {
                return found;
            }
            Thread.Sleep(200);
        }
        throw new TimeoutException($"Gave up waiting for {what}.");
    }
}
