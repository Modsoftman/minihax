# minihax

A teaching program that shows how an agentic coding harness works inside. minihax is
[hax](https://github.com/OleksandrChekhovskyi/hax) cut down to its agent loop, with a small
Windows window around it so you can watch the loop work. It has one model endpoint (the Codex
backend behind your ChatGPT account) and five read-only tools: `read`, `list`, `glob`, `grep`
and `stat`. It is deliberately not production software.

## Run it

You need Windows with the .NET 10 SDK and the WebView2 runtime (included with Windows 11 and
Edge). You also need a ChatGPT login saved by the codex CLI: run `codex login` once. No API key
is involved.

```
dotnet run --project src/minihax.GUI
```

Or open the folder in VS Code, pick **Debug minihax GUI** in Run and Debug, and press **F5**.
For the command line instead, run `dotnet run --project src/minihax.CLI` (or pick **Debug
minihax CLI**, which runs in the integrated terminal) and type `/help`. It appends its log to
`minihax.log` in the working directory. Set `MINIHAX_MODEL` to use a model other than
`gpt-6-luna`. When minihax says the login has expired, run `codex` to refresh it.

## Use it

Type a prompt at the bottom left. **Enter** sends it and **Ctrl+Enter** starts a new line.
`/clear` forgets the conversation, and `/help` lists the other commands. The middle column logs
each step of the agent loop. Click an entry to see its full detail, such as the exact request
JSON or the raw response stream. The right column shows the context the model receives, colored
by who wrote each part: you, minihax, or the model. **View** shows and hides those two columns.

## How it works

See [docs/architecture.md](docs/architecture.md). It covers the nine-step agent loop, how each
step maps to hax, debugging, and the tests (`dotnet test`). One of the tests sends a real
request with your codex login, so run `codex login` before running them.

## License

MIT. minihax is derived from hax, copyright (c) 2026 Oleksandr Chekhovskyi. See `LICENSE`.
