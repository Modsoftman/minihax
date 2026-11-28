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
`minihax.log` in the working directory. It takes `--model <id>`, `--effort <level>`,
`--summary <setting>` and `--list-models`. Set `MINIHAX_MODEL` to start with a model other than
`gpt-6-luna`. When minihax says the login has expired, run `codex` to refresh it.

## Use it

Type a prompt at the bottom left. **Enter** sends it and **Ctrl+Enter** starts a new line.
`/clear` forgets the conversation, and `/help` lists the other commands. The middle column logs
each step of the agent loop. Click an entry to see its full detail, such as the exact request
JSON or the raw response stream. The right column shows the context the model receives, colored
by who wrote each part: you, minihax, or the model. Click an item there to see its JSON.
**View** shows and hides those two columns.

The **Model** menu chooses the model, from the list the endpoint offers, and the model's
reasoning effort and reasoning summary. The status bar at the bottom shows the current choices
and the tokens used. The **Usage and Cost** panel estimates what the conversation would cost at
API prices, which are kept in `src/minihax.Agent/pricing.json`. `/model`, `/models`, `/effort` and `/summary` do the same from the prompt
box or the command line. Changing the model starts a new conversation. To compare models and
settings, see [docs/reasoning.md](docs/reasoning.md).

## How it works

See [docs/architecture.md](docs/architecture.md). It covers the nine-step agent loop, how each
step maps to hax, debugging, and the tests (`dotnet test`).
[docs/reasoning.md](docs/reasoning.md) explains reasoning effort, reasoning items and their
summaries, and token counts, with experiments to try. One of the tests sends a real
request with your codex login, so run `codex login` before running them.

## License

MIT. minihax is derived from hax, copyright (c) 2026 Oleksandr Chekhovskyi. See `LICENSE`.
