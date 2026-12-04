// SPDX-License-Identifier: MIT
//
// How minihax writes JSON for people to read: in the log, the context panel and the Selected
// entry box. What is sent over the network is written the same way, so the log shows it
// exactly as sent.

using System.Text.Encodings.Web;
using System.Text.Json;


// JSON
// The one set of options minihax writes JSON with, so the log, the window and the network
// all see the same text.
//
public static class Json {
    // Indented, with "→" and quotes left unescaped, so logged JSON reads well.
    public static readonly JsonSerializerOptions Readable = new JsonSerializerOptions {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
