// SPDX-License-Identifier: MIT
//
// minihax: the smallest possible agentic coding harness, for teaching.
// Derived from hax, https://github.com/OleksandrChekhovskyi/hax. See LICENSE.
//
//   Agent.cs     the agent: system prompt, tools, context and the agent loop
//   MainForm.cs  the window: conversation, prompt box, internal log and context

using System;
using System.Windows.Forms;

// The entry point.
static class Program
{
    // Sets up WinForms and runs the main window until it is closed.
    [STAThread] // WinForms and WebView2 need a single-threaded-apartment UI thread
    static void Main()
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainForm());
    }
}
