# Reasoning models in the loop

Reasoning models think before they answer. This page explains what that thinking looks like
from the harness's side, what minihax can and cannot show you about it, and how to run
experiments with different models and settings. [architecture.md](architecture.md) has the
code-level details.

Everything here was checked against the endpoint minihax uses: the Codex backend behind a
ChatGPT login (`https://chatgpt.com/backend-api/codex`). It speaks the OpenAI Responses API,
but it is not the public API, it is not publicly documented, and what it accepts can differ
from what the public API documentation says.

## Finding the models

The public Models API (`GET https://api.openai.com/v1/models`) needs an API key, and minihax has
none: it borrows the codex CLI's ChatGPT login. Instead it asks the endpoint's own catalog,
`GET https://chatgpt.com/backend-api/codex/models?client_version=...`, which is what the codex
CLI does. The catalog only lists the models a client of the given version may use, so minihax
sends a recent version number.

The public Models API says nothing about what a model can do, but this catalog does: for each
model, which reasoning efforts it accepts and which it uses by default. That is why minihax
keeps no capability table of its own. A table typed in from documentation would describe the
public API, not this endpoint, and would go out of date. The catalog does not say which models
write reasoning summaries, so minihax offers every summary setting and lets the API refuse.

Use **Model > Select Model**, `/models` and `/model <id>`, or `--list-models` and `--model`.

## Reasoning effort

The `reasoning.effort` field of a request tells the model roughly how much to think before
answering. The values, from least to most, are `none`, `minimal`, `low`, `medium`, `high`,
`xhigh`, `max` and `ultra`. Each model accepts only some of them, and the catalog says which.
More effort usually means more reasoning tokens, more time, and better answers to hard
questions. On easy questions it may make no difference at all: a model asked a simple question
at high effort may still spend almost no tokens reasoning.

minihax starts at `medium`. **Model default** leaves the field out, so the model uses its own
default, which the catalog gives. Either way, the response says which effort was used, and
step 5 logs it apart from what was asked for:

```
5. Reasoning: asked for effort (left out), summary auto; the API reports effort medium, summary detailed
```

minihax never sends an effort the current model does not accept. If you change to a model that
does not accept the chosen effort, minihax leaves effort out and says so in the log and the
status bar. It does not pick a nearby effort for you.

## Reasoning items

A reasoning model's response has an extra kind of output item before its message or tool
calls:

```json
{
  "id": "rs_...",
  "type": "reasoning",
  "summary": [ { "type": "summary_text", "text": "**Calculating the total**" } ],
  "content": [],
  "encrypted_content": "gAAAAABrCfiP..."
}
```

- `encrypted_content` is the model's actual reasoning, encrypted. minihax asks for it with
  `"include": ["reasoning.encrypted_content"]`.
- `summary` is a readable summary of that reasoning, written by the server for people, when the
  request asks for one.
- `id` names the item in the server's storage, which minihax does not use.

The model does not always reason. A response to an easy question may have no reasoning item at
all, and report 0 reasoning tokens.

### Why the reasoning comes back encrypted

minihax sends `store: false`, so the server keeps nothing between requests. The whole
conversation lives in minihax's `context` and is sent again with every request. For the model
to remember what it was thinking, its reasoning has to be sent back too. But the server does
not hand out the raw reasoning text. So it hands it out encrypted: minihax can store it and
send it back, and only the server can read it. The harness carries the model's train of
thought without being able to read it.

### Reasoning across the loop

Step 7 puts each reasoning item into the context exactly as it came, with only its `id`
removed, and step 4 sends the whole context with every request. This matters most within one
turn. The model reasons, calls a tool, and stops. minihax runs the tool and sends the result
back. Because the reasoning item is in that request, the model carries on from where its
thinking left off, instead of working out again why it wanted the tool.

Reasoning items from earlier turns are sent back too, because minihax resends everything.
Whether the model uses them is up to the server. This endpoint's responses carry
`"context": "all_turns"` in their `reasoning` object, which suggests that it does, but the field
is not documented.

minihax has no setting to drop reasoning items, and changing the model needs a new
conversation, because one model cannot read another's encrypted reasoning.

### Reasoning versus reasoning summaries

The two are different things, and the context panel shows them apart:

| | Encrypted reasoning | Reasoning summary |
|---|---|---|
| What it is | the model's reasoning itself | a short description of it, written for people |
| Who can read it | only the server | anyone |
| Sent back to the model | yes, every request | it is part of the item, but it is not the reasoning |
| Asked for with | `include: ["reasoning.encrypted_content"]` | `reasoning.summary`: `auto`, `concise` or `detailed` |

A summary is not a transcript. It can be a single heading, like `**Calculating the total**`
above. It may say less than the model thought, or be missing even when there was reasoning.
Never read it as the exact steps the model took. With `auto`, the server picks the kind of
summary; this endpoint reported `detailed`.

## Counting tokens

Each response reports its token usage. Two of the counts are parts of others:

```
input_tokens            everything the model read this request
  cached_tokens           the part served from the prompt cache
output_tokens           everything the model wrote this request
  reasoning_tokens        the part spent on reasoning
total_tokens            input_tokens + output_tokens
```

So cached tokens are not extra input, and reasoning tokens are not extra output. minihax
subtracts to get the other parts, uncached input and non-reasoning output, and labels them as
its own figures:

```
5. Usage: this request
    API input: 847 (cached 0)
    API output: 40 (reasoning 32)
    API total: 887
    minihax uncached input: 847
    minihax non-reasoning output: 8
    Time: 3.4 s
    Tool calls: 0
```

The log line names only what the figures are for; select it to see them in **Selected
entry**, followed by the usage object as the API sent it.

Here the model wrote 40 tokens, but 32 of them were reasoning you never see. Only 8 were the
answer.

Some things to know when reading the counts:

- **Reasoning can count more than once.** It counts as output when the model writes it. After
  that it is part of every later request's input, so it can count again there. Compare the
  input of two requests in one turn to see how much it adds.
- **The cache is why resending is affordable.** Each request starts with the same instructions,
  tools and earlier context as the one before. The server recognizes that prefix and serves it
  from its cache, so later requests in a turn can show many cached tokens. To help it, every
  request of a conversation carries the same `prompt_cache_key`. A short prefix (OpenAI
  documents a minimum of 1,024 tokens) is not cached at all.
- **Encrypted length is not a token count.** In the example above, 32 reasoning tokens came back
  as 2,892 characters of encrypted content. Don't estimate one from the other.
- **Missing is not zero.** If the API leaves a count out, minihax shows `n/a`, and a total says
  how many requests it covers: `2,270 from 2 of 3 requests`.

The **Usage and Cost** panel prices these tokens. Reasoning tokens are billed at the output rate,
so the panel's **Reasoning output** row and **Reasoning share of output cost** show what thinking
costs; higher effort usually raises both. Cached input is billed at a lower rate, and on newer
models writing the cache costs more than ordinary input, so **Net prompt cache savings** can be
negative in a short conversation. The figures are estimates, not a bill: see "Cost" in
[architecture.md](architecture.md).

Step 9 logs the totals for the turn and for the conversation. The status bar and the command
line's prompt show their total tokens.

## Running experiments

The aim is to change one thing at a time and compare what the log reports.

### In the window

1. Open minihax in a folder whose code you know, so you can judge the answers.
2. Choose the model, effort and summary in the **Model** menu. The status bar shows them.
3. Ask your question. When the answer comes, select the `9. Usage: this turn` entry in the internal log to see its figures in
   **Selected entry**,
   and look at the reasoning items in the context panel.
4. Type `/clear`, change one setting, and ask the same question again.

Click a `4.` entry to see the exact request, or a `5. Response` entry to see the whole
response, with `usage` and `reasoning`, as indented JSON.

### From the command line

The command line takes the same settings as options, so a script can run the same question
several ways. Each run starts a fresh conversation. In PowerShell, from the repository root:

```powershell
foreach($effort in 'low', 'medium', 'high') { 'Which file runs the agent loop, and how does it stop?' | dotnet run --project src/minihax.CLI -- --effort $effort }
```

```powershell
Select-String -Path minihax.log -Pattern '4\. Request 1:|9\. Usage: this turn' -Context 0,7
```

`--model`, `--summary` and `--list-models` work the same way.

### Things to try

- **Effort on one model.** Ask the same question at `low`, `medium` and `high`. Compare reasoning
  tokens, the number of requests and tool calls, the time, and whether the answer gets better.
- **Easy versus hard questions.** At high effort, ask something trivial, then something that
  needs several files. See how much the reasoning tokens change.
- **Model default.** Choose **Model default** and see which effort the API reports for each
  model.
- **Summaries.** Run one question with `concise`, then `detailed`, then `off`. Compare the
  summaries with what the model actually did: its tool calls and its answer.
- **Caching.** In one turn with several tool calls, watch the cached tokens grow from one request
  to the next.
- **Models.** Ask one question of two models at the same effort.

### Making a fair comparison

- Models are not deterministic. Run each setting several times before drawing conclusions.
- Keep the question, the folder and its `AGENTS.md` the same, and start each run with a new
  conversation.
- A repeated run may find the prompt cache warm, so compare uncached input as well as total
  input.
- Every request counts against your ChatGPT plan's usage limits, and higher efforts use more.
