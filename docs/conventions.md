# Conventions

How to write code for minihax. [architecture.md](architecture.md) explains how minihax works and how to build, debug and test it; this file is about how its code is written. Follow it for every change.

## Principles

- Keep it small and readable. minihax is for teaching, so clarity matters more than features. Don't add retries, abstractions or extra files unless the change is the point of the lesson.
- Agent logic goes in `minihax.Agent`, and UI code goes in `minihax.GUI`. Keep the library free of Windows-only packages, and keep it targeting plain `net10.0`.
- The loop's steps are numbered 1–9. The numbers in `Agent.cs` comments, the log summaries and architecture.md must stay in step.
- Comments explain why, in plain sentences, for a reader learning how agents work.
- When behavior changes, add or update a test, and update architecture.md. Update the README only if setup changes.

## C#

- `ImplicitUsings` and `Nullable` are disabled on purpose. Write explicit `using` lines and don't add nullable annotations.
- Types go in the global namespace, with no `namespace` line. minihax is one small app, not a library others build on, so a namespace would only be one more thing between the reader and the code. `.editorconfig` turns off the warning (CA1050) about it.
- Every source file starts with `// SPDX-License-Identifier: MIT`.
- Indent with 4 spaces.
- An opening brace goes on the same line as what it opens, whether a type, a method, a statement or an initializer, as in `void Clear() {`. `else`, `catch` and `finally` follow the closing brace: `} else {`.
- Write `if(`, `for(`, `foreach(`, `while(`, `using(` and `catch(` with no space before the parenthesis.
- When the body of an `if`, `for`, `foreach` or `while` is a single statement and the whole thing fits on one line (100 characters), write it on that line without braces, as in `if(x) return;` or `while(i < n) i++;`. A body on a line of its own takes braces, and so does an `if` with an `else`, and its `else`.
- A base class or interface follows the type's name with no space before the colon, as in `class Agent: IDisposable {`, and so does a constructor's call to `base(…)` or `this(…)`, as in `PriceList(): this(path) {`.
- Line up like things in columns when there are several of them together, as `Agent.cs` does: the types and names of a parameter list that runs over several lines, and the `=` of an initializer's keys.
- `case` labels line up with their `switch`.
- In `minihax.Agent`, test for null with `is null` and `is not null`, not `== null` and `!= null`. They read as words, and they always mean a null test, since a type cannot change what they do.

## Class and method comments

Every file in `src/minihax.Agent/` uses a fuller comment above every class and every non-trivial method. Elsewhere this shape is welcome but not required.

```csharp
    (two blank lines)
    // SUBMIT
    // 4. Send the request, and 5. receive the response. Sends "requestBody", the JSON that
    //    BuildRequest made, as request number "requestNumber" of this turn, and sets "seconds" to
    //    how long the reply took. Returns the response pieced together from the stream. Throws if
    //    the request cannot be sent or the response did not complete.
    //
    JsonNode Submit(string requestBody, int requestNumber, out double seconds) {
```

- Two blank lines go before the comment.
- The comment starts with the class's or method's name in capitals, its words separated by spaces, on a line of its own, as in `// SUBMIT` or `// BUILD SYSTEM PROMPT`.
- It ends with an empty `//` line of its own, which leads into the definition.
- It says what the class or method does and, where it is not obvious, why.

For a method, also:

- It names every parameter, `out` ones too, in double quotes, as in "requestBody", and says what it is for.
- If the method returns a value, it says what it returns.
- If the method can throw, it says so, and in what general conditions: not which exception, nor its message.

## Files

- Lines in source files are at most 100 characters. `.vscode/settings.json` shows a guide there in VS Code.
- Markdown files are the exception: write each paragraph and each list item on one line, and let the editor or viewer wrap it, so it reflows when the window is resized. Code blocks, tables and diagrams keep their own lines.
- Lines end with LF, in the repository and on disk; `.gitattributes` makes Git keep them so. Files end with a newline and have no trailing spaces.
- Files are committed as mode 644, and `bin/` and `obj/` are not committed.

## Formatters

`.editorconfig` holds the C# and file rules above, so VS Code's formatter and `dotnet format whitespace` follow them. Two things no formatter does: it does not line things up in columns, and it puts back the space in `): base(` and `): this(`. Do those by hand, and after formatting, check that it has not undone them.
