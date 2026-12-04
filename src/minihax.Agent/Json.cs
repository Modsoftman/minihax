// SPDX-License-Identifier: MIT
//
// How minihax writes JSON for humans to read. What is sent over the network is written the
// same way, so the log shows it exactly as sent.

using System.Text.Encodings.Web;
using System.Text.Json;


// JSON
// The one set of options minihax writes JSON with, optimized for human consumption.
// "Unsafe" below means that the text would be open to cross-site scripting if it were put
// into a web page without HTML encoding, which minihax never does, so it does not apply here.
//
public static class Json {
    // Indented, with "→" and quotes left unescaped, so logged JSON reads well.
    public static readonly JsonSerializerOptions Readable = new JsonSerializerOptions {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
