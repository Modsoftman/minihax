// Light syntax highlighting for the code boxes of the literate documents
// (docs/literate-conventions.md): keywords bold, strings in the accent, end-of-line comments grey.
// Also opens the [see Other.cs] links in the text, and links to other sites, in a new tab, so
// the reader keeps their place.
for (const a of document.querySelectorAll("a[href]"))
  if (a.classList.contains("xref") || (/^https?:/.test(a.href) && a.host !== location.host)) {
    a.target = "_blank"; a.rel = "noopener";
  }
{
  const kw = new Set("using public private static readonly const class record new return if else for foreach in while break continue throw var void string int long bool double out null true false is not this get set switch".split(" "));
  const esc = t => t.replace(/&/g,"&amp;").replace(/</g,"&lt;");
  const strEnd = (s, i) => {
    const interp = s[i] === "$";
    let j = interp ? i + 2 : i + 1, depth = 0;
    while (j < s.length && s[j] !== "\n") {
      const c = s[j];
      if (c === "\\" && depth === 0) { j += 2; continue; }
      if (interp && c === "{") depth++;
      else if (interp && c === "}") depth--;
      else if (c === '"' && depth > 0) { j = strEnd(s, j) ; continue; }
      else if (c === '"') return j + 1;
      j++;
    }
    return j;
  };
  const word = /[A-Za-z_]/, wordc = /[A-Za-z0-9_]/;
  for (const pre of document.querySelectorAll("pre.code code")) {
    const s = pre.textContent;
    let out = "", i = 0;
    while (i < s.length) {
      const c = s[i];
      if (c === "/" && s[i + 1] === "/") {
        let e = s.indexOf("\n", i); if (e < 0) e = s.length;
        out += '<span class="c">' + esc(s.slice(i, e)) + "</span>"; i = e;
      } else if (c === '"' || (c === "$" && s[i + 1] === '"')) {
        const e = strEnd(s, i);
        out += '<span class="s">' + esc(s.slice(i, e)) + "</span>"; i = e;
      } else if (c === "'" && s[i + 2] === "'" ) {
        out += '<span class="s">' + esc(s.slice(i, i + 3)) + "</span>"; i += 3;
      } else if (c === "'" && s[i + 1] === "\\" && s[i + 3] === "'") {
        out += '<span class="s">' + esc(s.slice(i, i + 4)) + "</span>"; i += 4;
      } else if (word.test(c)) {
        let e = i + 1; while (e < s.length && wordc.test(s[e])) e++;
        const w = s.slice(i, e);
        out += kw.has(w) ? '<span class="k">' + w + "</span>" : w; i = e;
      } else { out += esc(c); i++; }
    }
    pre.innerHTML = out;
  }
}
