# Conventions

How code is written in this project. The project's own rules, such as which code goes in which project and which folders must follow the stricter rules below, are in its architecture document, [architecture.md](architecture.md), along with how it works and how to build, debug and test it. Follow both for every change.

## Principles

- Keep it small and readable. Clarity matters more than features. Don't add retries, abstractions or extra files unless the change needs them.
- Comments explain why, in plain sentences, for a reader learning the subject.
- When behavior changes, add or update a test, and update the architecture document. Update the README only if setup changes.

## C#

- `ImplicitUsings` and `Nullable` are disabled on purpose. Write explicit `using` lines and don't add nullable annotations.
- Types go in the global namespace, with no `namespace` line. In a small app that is not a library others build on, a namespace would only be one more thing between the reader and the code. `.editorconfig` turns off the warning (CA1050) about it.
- Every source file starts with an SPDX license line, such as `// SPDX-License-Identifier: MIT`. A literate file has `// STYLE: Literate` on the next line (see [Literate files](#literate-files)).
- Indent with 4 spaces.
- An opening brace goes on the same line as what it opens, whether a type, a method, a statement or an initializer, as in `void Clear() {`. `else`, `catch` and `finally` follow the closing brace: `} else {`.
- Write `if(`, `for(`, `foreach(`, `while(`, `using(` and `catch(` with no space before the parenthesis.
- When the body of an `if`, `for`, `foreach` or `while` is a single statement and the whole thing fits on one line (100 characters), write it on that line without braces, as in `if(x) return;` or `while(i < n) i++;`. A body on a line of its own takes braces, and so does an `if` with an `else`, and its `else`.
- A base class or interface follows the type's name with no space before the colon, as in `class Cache: IDisposable {`, and so does a constructor's call to `base(…)` or `this(…)`, as in `Reader(): this(path) {`.
- Line up like things in columns when there are several of them together: the types and names of a parameter list that runs over several lines, and the `=` of an initializer's keys.
- `case` labels line up with their `switch`.
- Test for null with `is null` and `is not null`, not `== null` and `!= null`. They read as words, and they always mean a null test, since a type cannot change what they do. The architecture document may limit this to some folders.

## Class and method comments

The architecture document says which folders must use a fuller comment above every class and every non-trivial method. Elsewhere this shape is welcome but not required.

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

Donald Knuth proposed literate programming in 1984: write a program as an explanation for people to read, and let the code appear where the explanation needs it, rather than as code for a computer with comments added. His WEB system used tools to pull the program and the typeset document out of one source. Here the source file stays the one source: the compiler reads it as it is, and a literate file is written to be read as an explanation too.

A file is literate when its second line, right under the license line, is:

```csharp
// SPDX-License-Identifier: MIT
// STYLE: Literate
```

A literate file follows the rest of this document, and also:

- It reads from top to bottom. The order of the file is the order of the story, not an order chosen for the compiler or by kind of member. Don't move a method, field or type without checking that the story still makes sense.
- It opens with an essay, after the copyright, that says what the file is for and the ideas a reader needs before the code.
- Each class comment gives an overview of what the class offers before its code begins, so the reader knows what is coming.
- Most fields and properties have a comment, unless they are entirely self-explanatory. Each `using` line says, in a comment at its end, what it is used for.
- Two blank lines go before each method's comment, so each method stands apart as its own section of the story. The exception is a comment right at the top of a class, just after its opening brace, which needs no blank lines above it.
- Comments are prose for a reader learning the subject, in whole sentences. They may say more than a comment elsewhere would, if that is what the reader needs to understand.
- When the code changes, change the explanation with it. A literate file whose essay or overviews no longer match its code is broken, even if it compiles and its tests pass.
- It has a literate document (below), and any change to the file changes the document in the same commit.

Mark a file literate only if it is written this way from start to finish. Other files need not follow these rules.

## Literate documents

Each literate file has a literate document: the file written out as an essay, in one self-contained HTML page in `docs/literate/`, named after the file with `.html` added: `Settings.cs` has `docs/literate/Settings.cs.html`. All literate documents are kept in that folder. It is written by hand (by a person or an agent), not generated by a tool, because the prose needs judgment. The architecture document lists the literate files and their documents.

### What the document holds

- **The code, all of it, in order.** Join the document's code boxes from top to bottom and you have the source file without its comment lines: nothing left out, nothing moved, nothing paraphrased. Comments at the end of a line of code stay in the code, so the code boxes are exactly the source lines that hold code. Only blank lines may differ, where removing a comment block left two together.
- **Prose in place of the comment blocks.** Start from the file's own comments, keep their wording where it is already good, and expand where a reader new to the subject needs more. Don't repeat what an end-of-line comment already says.
- **The file's order.** One section for the opening essay, then one for the `using` lines, the class and its overview, the fields (in groups, with a short heading each), and each method in turn. A long method may be split into several code boxes so the prose can talk about each part, but the parts stay in order. Each method's heading names it and states its point, as in "LoadSettings: a missing file is not an error", with the signature beneath it in monospace.
- **Diagrams where they explain.** One at the top that shows the file's central mechanism whole, and a few more where the prose describes a sequence, a structure or a quantity. Draw them as inline SVG with labels on the drawing and a caption under it; colours come from the page's CSS variables, so they work in light and dark. Mark example data as an example.
- **A header** with the title, a sentence saying what the page is and how its code relates to the file, and a note that it is kept in step with the file and that the code wins if they ever disagree. Under it, a row of links to the sections.
- **Numbers the source uses**, such as numbered steps, appear in the prose too, as small badges.

### How it looks

- One column. Prose in a serif reading face (Literata, from Google Fonts, with Georgia as fallback) at 17px, up to about 68 characters a line. Code in a monospace face (JetBrains Mono) in tinted boxes a little wider than the prose, scrolling sideways rather than wrapping.
- White ground and near-black ink, one accent colour for step badges, strings in code and arrows on the main diagram; grey for supporting text. A dark theme of the same design, through `light-dark()` colours.
- Light syntax highlighting done by a short script at load: keywords bold, strings in the accent, end-of-line comments grey and italic. The HTML itself holds the plain code, escaped, so that it can be checked.
- It reads well on a phone: no sideways scrolling of the page, and wide diagrams in their own scrolling box.

### How to write and check it

The code boxes are filled from the source by a short script, so that none is mistyped, and checked by another. Both are throwaway: write them in a scratch folder, not in the repository.

1. Write the page with an empty placeholder for each code box, naming the lines of the source file it holds: `<pre class="code" data-src="292-311"></pre>`. Choose the ranges so that together they cover the whole file, in order.
2. Fill the placeholders: for each range, take those lines of the source, drop the lines that hold only a comment, collapse runs of blank lines into one, trim blank lines from both ends, and escape `&` and `<`. Write `<pre class="code" data-lines="292-311"><code>…</code></pre>`, keeping the range in `data-lines`.
3. Check, separately: take every line of the source that is not blank and does not start with `//`; take every non-blank line of the code boxes, in order, unescaped; ignoring trailing spaces, the two lists must be identical. Show the result, and fix the page until they match.
4. Look at the page once, at a desktop width and a phone width.

### Keeping it in step

Any change to a literate file changes its document in the same commit: the prose that describes what changed, and the code boxes. To redo the code boxes, turn each `data-lines` box back into a `data-src` placeholder with the new line range, fill them again, and run the check.

## Files

- Lines in source files are at most 100 characters. `.vscode/settings.json` shows a guide there in VS Code.
- Markdown files are the exception: write each paragraph and each list item on one line, and let the editor or viewer wrap it, so it reflows when the window is resized. Code blocks, tables and diagrams keep their own lines.
- Lines end with LF, in the repository and on disk; `.gitattributes` makes Git keep them so. Files end with a newline and have no trailing spaces.
- Files are committed as mode 644, and build output (`bin/`, `obj/`) is not committed.

## Formatters

`.editorconfig` holds the C# and file rules above, so VS Code's formatter and `dotnet format whitespace` follow them. Two things no formatter does: it does not line things up in columns, and it puts back the space in `): base(` and `): this(`. Do those by hand, and after formatting, check that it has not undone them.
