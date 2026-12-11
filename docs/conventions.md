# Conventions

How code is written in a project that adopts these conventions. They are not tied to one project: a project keeps its own rules, such as which code goes in which project and which folders must follow the stricter rules below, in a document of its own, which its `AGENTS.md` names. Follow both for every change. [literate-conventions.md](literate-conventions.md) goes with this document, for files written in the literate style.

## Principles

- Keep it small and readable. Clarity matters more than features. Don't add abstractions or extra files unless the change needs them.
- Comments explain why, in plain sentences.
- When behavior changes, add or update a test, and update the documents that describe it. Update the README only if setup changes.

## C#

- `ImplicitUsings` and `Nullable` are disabled on purpose. Write explicit `using` lines and don't add nullable annotations.
- Types go in the global namespace, with no `namespace` line. In a small app that is not a library others build on, a namespace would only be one more thing between the reader and the code. `.editorconfig` turns off the warning (CA1050) about it.
- Every source file starts with an SPDX license line, such as `// SPDX-License-Identifier: MIT`. A literate file has `// STYLE: Literate` on the next line (see [Literate files](#literate-files) and [literate-conventions.md](literate-conventions.md)).
- Indent with 4 spaces.
- An opening brace goes on the same line as what it opens, whether a type, a method, a statement or an initializer, as in `void Clear() {`. `else`, `catch` and `finally` follow the closing brace: `} else {`.
- Write `if(`, `for(`, `foreach(`, `while(`, `using(` and `catch(` with no space before the parenthesis.
- When the body of an `if`, `for`, `foreach` or `while` is a single statement and the whole thing fits on one line (100 characters), write it on that line without braces, as in `if(x) return;` or `while(i < n) i++;`. A body on a line of its own takes braces, and so does an `if` with an `else`, and its `else`.
- A base class or interface follows the type's name with no space before the colon, as in `class Cache: IDisposable {`, and so does a constructor's call to `base(…)` or `this(…)`, as in `Reader(): this(path) {`.
- Line up like things in columns when there are several of them together: the types and names of a parameter list that runs over several lines, and the `=` of an initializer's keys.
- `case` labels line up with their `switch`.
- Test for null with `is null` and `is not null`, not `== null` and `!= null`. They read as words, and they always mean a null test, since a type cannot change what they do. The project's own rules may limit this to some folders.

## Class and method comments

The project's own rules say which folders must use a fuller comment above every class and every non-trivial method. Elsewhere this shape is welcome but not required.

```csharp
    (two blank lines)
    // LOAD SETTINGS
    // Reads the settings from "path", and sets "found" to whether the file was there. A missing
    // file is not an error: it gives the defaults, so a first run needs no setup. Returns the
    // settings. Throws if the file is there but cannot be read or parsed.
    //
    Settings LoadSettings(string path, out bool found) {
```

- Two blank lines go before the comment, except when it comes right after a class's opening brace.
- The comment starts with the class's or method's name in capitals, its words separated by spaces, on a line of its own, as in `// LOAD SETTINGS`.
- It ends with an empty `//` line of its own, which leads into the definition.
- It says what the class or method does and, where it is not obvious, why.

For a method, also:

- It names every parameter, `out` ones too, in double quotes, as in "path", and says what it is for.
- If the method returns a value, it says what it returns.
- If the method can throw, it says so, and in what general conditions: not which exception, nor its message.

## Literate files

A literate file is written to be read from top to bottom as an explanation, in the style of Donald Knuth's literate programming, and is also set out as an essay, with diagrams, on an HTML page of its own under `docs/literate/`. Whether a project has literate files, and which, is up to the project; its files' headers say which they are. A file is literate when its second line, right under the license line, is:

```csharp
// SPDX-License-Identifier: MIT
// STYLE: Literate
```

How a literate file is written, and how its document is written, laid out and kept in step, is in [literate-conventions.md](literate-conventions.md).

## Files

- Lines in source files are at most 100 characters. `.vscode/settings.json` shows a guide there in VS Code.
- Markdown files are the exception: write each paragraph and each list item on one line, and let the editor or viewer wrap it, so it reflows when the window is resized. Code blocks, tables and diagrams keep their own lines.
- Lines end with LF, in the repository and on disk; `.gitattributes` makes Git keep them so. Files end with a newline and have no trailing spaces.
- Files are committed as mode 644, and build output (`bin/`, `obj/`) is not committed.

## Formatters

`.editorconfig` holds the C# and file rules above, so VS Code's formatter and `dotnet format whitespace` follow them. Two things no formatter does: it does not line things up in columns, and it puts back the space in `): base(` and `): this(`. Do those by hand, and after formatting, check that it has not undone them.
