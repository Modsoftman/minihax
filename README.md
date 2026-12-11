# ![minihax logo: the agent loop on a hexagon](src/minihax.GUI/minihax.svg) minihax

A teaching program that shows how an agentic coding harness works inside. minihax is [hax](https://github.com/OleksandrChekhovskyi/hax) cut down to its agent loop, with a small Windows window around it so you can watch the loop work. It has one model endpoint (the Codex backend behind your ChatGPT account) and five read-only tools: `read`, `list`, `glob`, `grep` and `stat`, plus three tools that keep a memory between conversations: `save_memory`, `recall_memory` and `delete_memory`. It can also offer the model the tools of MCP servers listed in `~/.minihax/mcp.json`; the first run writes one that lists a time server, [time.now](https://time.now/mcp). It is deliberately not production software.

A big thank you to Oleksandr Chekhovskyi who wrote the original hax in C and inspired me to port this minimalist version to C#.NET and a Windows UI for educational purposes.

![minihax UI](system-test-gui.png)

## Set it up on Windows, step by step

If you have never built a .NET program before, follow these steps in order. They use **PowerShell**, which comes with Windows: press the **Windows** key, type `PowerShell`, and press **Enter**. Type or paste each command and press **Enter** after it.

You need:

- Windows 10 or 11.
- A ChatGPT account. minihax talks to the model through your ChatGPT login, so there is no API key to buy.

### 1. Install the tools

Windows includes `winget`, a command that installs programs. Run these three commands, one at a time. Each may ask you to agree to terms or to let it change your computer: answer yes.

```powershell
winget install --id Git.Git -e
```

```powershell
winget install --id Microsoft.DotNet.SDK.10 -e
```

```powershell
winget install --id Microsoft.EdgeWebView2Runtime -e
```

They install Git (to download the code), the .NET 10 SDK (to build it) and the WebView2 runtime (which draws parts of the window). Windows 11 already has WebView2, so winget may say it is already installed; that is fine.

**Close PowerShell and open a new one** so it can find the programs you just installed. Check that they work:

```powershell
git --version
```

```powershell
dotnet --version
```

The second should print a number starting with `10.`.

### 2. Sign in to ChatGPT

minihax has no login of its own. It reuses the one the ChatGPT app for Windows saves in `%USERPROFILE%\.codex\auth.json` when you sign in to it.

If you already use the ChatGPT app and are signed in, there is nothing to do: skip to step 3. Otherwise install it, open it, and sign in with your ChatGPT account. To install it, open the **Microsoft Store** app (press the **Windows** key, type `Store`, and press **Enter**), search for **ChatGPT**, and click **Get** on the one published by OpenAI. Or install the same app from PowerShell:

```powershell
winget install --id OpenAI.ChatGPT -e
```

### 3. Download minihax

Pick a folder for it (here, your Documents folder) and copy the code there:

```powershell
cd $HOME\Documents
```

```powershell
git clone https://github.com/Modsoftman/minihax.git
```

```powershell
cd minihax
```

### 4. Build it

```powershell
dotnet build
```

The first build downloads the libraries minihax uses, so it takes a minute. It should end with **Build succeeded**. To check that everything works, run the tests too (one of them sends a real request with your login):

```powershell
dotnet test
```

### 5. Run it

From the `minihax` folder:

```powershell
dotnet run --project src/minihax.GUI
```

The minihax window opens. The program it built is also at `src\minihax.GUI\bin\Debug\net10.0-windows\minihax.exe`, which you can double-click to start it without PowerShell. Next time, you only need step 5 (and `git pull` first, to get the latest code). To run it from VS Code instead, see [Explore it in VS Code](#explore-it-in-vs-code).

There is also a command-line version: run `dotnet run --project src/minihax.CLI` and type `/help`. It appends its log to `minihax.log` in the working directory. It takes `--model <id>`, `--effort <level>`, `--summary <setting>` and `--list-models`.

Set `MINIHAX_MODEL` to start with a model other than `gpt-6-luna`. When minihax says the login has expired, open the ChatGPT app to refresh it.

## Use it

Type a prompt at the bottom left. **Enter** sends it and **Ctrl+Enter** starts a new line. `/clear` forgets the conversation, and `/help` lists the other commands. The middle column logs each step of the agent loop. Click an entry to see its full detail, such as the exact request JSON or the raw response stream. The right column shows the context the model receives, colored by who wrote each part: you, minihax, or the model. Click an item there to see its JSON. **View** shows and hides those two columns.

The **Model** menu chooses the model, from the list the endpoint offers, and the model's reasoning effort and reasoning summary. The status bar at the bottom shows the current choices and the tokens used. The **Usage and Cost** panel estimates what the conversation would cost at API prices, which are kept in `src/minihax.Agent/pricing.json`. `/model`, `/models`, `/effort` and `/summary` do the same from the prompt box or the command line. Changing the model starts a new conversation. To compare models and settings, see [docs/reasoning.md](docs/reasoning.md).

## Read it as essays

Some of minihax's source files are written in the style of Donald Knuth's literate programming: each is meant to be read from top to bottom, as an explanation of what it does and why, with the code where the explanation needs it. You can tell one by its second line, `// STYLE: Literate`. Each is also set out (with some extra AI judgment) as an essay on a web page of its own, with diagrams. All the code is on the page, so reading the file or the page gives you the same story; the page adds pictures. [docs/literate-conventions.md](docs/literate-conventions.md) says how they are written.

[The literate index](https://modsoftman.github.io/minihax/docs/literate/index.html) lists them, folder by folder. Start with [Agent.cs](https://modsoftman.github.io/minihax/docs/literate/src/minihax.Agent/Agent.cs.html), the agent loop itself: the most important class to understand, and the one the others serve. Its page links to the pages of the files it uses, at the places it uses them.

## Explore it in VS Code

Visual Studio Code is a free editor. With it you can read the code, build and run minihax, and pause the agent loop partway through to see exactly what it sends and receives.

### Install VS Code and the C# extensions

```powershell
winget install --id Microsoft.VisualStudioCode -e
```

Close PowerShell and open a new one, go to the `minihax` folder, and open it in VS Code:

```powershell
cd $HOME\Documents\minihax
```

```powershell
code .
```

If VS Code asks whether you trust the authors of the files in this folder, choose **Yes**. It then offers to install the extensions this repository recommends, **C#** and **C# Dev Kit**: click **Install**. If you miss the offer, open the Extensions view (**Ctrl+Shift+X**), type `@recommended` in its search box, and install both from there.

### The `.vscode` folder

The repository has a `.vscode` folder holding three settings files. VS Code reads them when you open the `minihax` folder, so the extensions, build and debug steps below work with no setup of your own:

- `extensions.json`: the extensions to recommend, which is why VS Code offers C# and C# Dev Kit.
- `tasks.json`: two tasks, `build minihax` (runs `dotnet build`) and `test minihax` (runs `dotnet test`). They are what **Ctrl+Shift+B** and **Tasks: Run Test Task** run.
- `launch.json`: the two entries in **Run and Debug**, **Debug minihax GUI** and **Debug minihax CLI**. Each runs `build minihax` first, then starts the program it built, with the `minihax` folder as its working folder.

They only work if you open the `minihax` folder itself (as `code .` does above), not a folder above or inside it.

### Browse the code

The **Explorer** on the left (**Ctrl+Shift+E**) lists the files. The ones to start with:

- `src/minihax.Agent/Agent.cs`: the agent loop. Its comments are numbered 1 to 9, one for each step, and the same numbers start each line in the window's log.
- `src/minihax.Agent/CodexClient.cs`: how requests reach the model.
- `src/minihax.Agent/Tools/`: the eight tools the model can call.
- `src/minihax.Agent/Mcp/`: the MCP client, which adds MCP servers' tools to those.
- `src/minihax.GUI/MainForm.cs`: the window. It has no agent logic.

### Build it and run it

- **Build:** press **Ctrl+Shift+B**. That runs the `build minihax` task, and errors appear in the **Problems** panel (**Ctrl+Shift+M**).
- **Run:** open **Run and Debug** (**Ctrl+Shift+D**), pick **Debug minihax GUI** from the list at the top, and press **F5**. It builds first, then opens the minihax window. **Debug minihax CLI** runs the command-line version in VS Code's terminal instead.
- **Stop:** press **Shift+F5**, or close the window.
- **Test:** open the Command Palette (**Ctrl+Shift+P**) and run **Tasks: Run Test Task**.

### Step through the agent loop

The loop is the method `Ask` in `src/minihax.Agent/Agent.cs`. It runs once for each prompt you send. Inside it, a `for` loop sends a request to the model, runs any tools the model asks for, and goes round again until the model gives an answer with no tool calls, or until 20 requests have all asked for tools.

1. Open `Agent.cs` and press **Ctrl+F** to find `public string Ask`.
2. Set a breakpoint on its first line, `Stats.StartTurn();`. Click in the margin just left of the line number, or put the cursor on the line and press **F9**. A red dot appears.
3. Start **Debug minihax GUI** with **F5**, type a prompt such as `What files are in this folder?`, and press **Enter**.
4. VS Code stops on the breakpoint. Now:
   - **F10** runs the current line and stops at the next one (step over).
   - **F11** goes into the method the line calls (step into), and **Shift+F11** comes back out.
   - **F5** runs on to the next breakpoint.
5. Each step is a method of its own (`BuildRequest`, `Submit`, `RecordUsage`, `LogOutput`, `RunToolCalls`, `AppendOutputAndResults` and `FinalAnswer`), so press **F11** on its line to see inside. Watch the **Variables** panel on the left as you go. Point the mouse at a variable to see its value, and click the arrows to open JSON objects. Worth looking at:
   - `request` (in `BuildRequest`) and `requestBody` (in `Ask`): the exact JSON about to be sent (step 4);
   - `responseBody` (in `Submit`): the raw stream that came back, and `response` (in `Ask`): the response pieced together from it, with its `usage` and `reasoning` (step 5);
   - `name`, `arguments` and `result` (in `RunToolCall`): a tool call and what the tool returned (step 6);
   - `context`: the whole conversation so far, as a JSON tree you can open.

To skip straight to the interesting parts, these places in `Ask` and the methods it calls make good breakpoints too:

- `string responseBody = codex.Post(...)`, in `Submit`: just before each request goes out (step 4).
- `string result = toolbox.Execute(name, arguments);`, in `RunToolCall`: each tool call (step 6).
- `if(toolResults.Count == 0) break;`: where the loop decides whether to go round again (step 8).

While VS Code is paused, the minihax window is frozen too, because the debugger stops the whole program. After **F5** it catches up, and you can compare what you saw in the debugger with the log entries for the same step. To remove a breakpoint, click its red dot.

A few things worth knowing:

- A running copy of minihax, the window or the command line, locks its files in `bin\Debug`, so stop it before you build again.
- A breakpoint in `Ask` stops on the thread that runs the loop: a background thread in the window, the main thread in the command line.
- **Debug minihax CLI** runs in VS Code's terminal, where you type prompts and commands. It cannot use the **Debug Console**, which does not pass what you type to the program. Its log goes to `minihax.log` in the `minihax` folder.

## How it works

The documents, and when to read each:

- [docs/architecture.md](docs/architecture.md): how minihax works, the nine-step agent loop and how each step maps to hax. Read it first to understand the code.
- [docs/working-on-minihax.md](docs/working-on-minihax.md): building, debugging and the tests (`dotnet test`), and minihax's own rules. Read it before you change anything. One of the tests sends a real request with your ChatGPT login, so sign in to the ChatGPT app before running them.
- [docs/conventions.md](docs/conventions.md): how the code is written. Read it before you write code. It is not tied to minihax, so other projects can use it too.
- [docs/literate-conventions.md](docs/literate-conventions.md): how literate files (marked `// STYLE: Literate` under their license line) and their essay pages are written. Read it before you change one. Also not tied to minihax.
- [docs/reasoning.md](docs/reasoning.md): reasoning effort, reasoning items and their summaries, and token counts, with experiments to try. Read it when you want to see what a reasoning model does inside the loop.
- [AGENTS.md](AGENTS.md): the same list, for a coding agent working on minihax.

## Contributions
Pull requests are not currently being accepted. Bug reports and suggestions are welcome. See [CONTRIBUTING.md](CONTRIBUTING.md) for details.

## License

MIT. Copyright (c) 2026 David Penny. minihax is derived from hax, copyright (c) 2026 Oleksandr Chekhovskyi. See `LICENSE`.
