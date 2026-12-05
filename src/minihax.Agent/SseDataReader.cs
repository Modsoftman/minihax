// SPDX-License-Identifier: MIT
// STYLE: Literate
//
// minihax: a small agentic coding harness, for teaching.
// Copyright (c) 2026 David Penny.
//
// This file reads server-sent events, and it is meant to be read from top to bottom.
//
// Server-sent events (SSE) are the standard way for a server to stream a reply over one HTTP
// response, as text events one after another. A model may take minutes to write its answer,
// and nobody wants to stare at nothing for that long, so the model's endpoint streams every
// reply this way: each event says a little more about the answer as it is being written. An
// MCP server may answer this way too.
//
// The format is part of the HTML Living Standard (WHATWG, "Server-sent events"). It is
// plain text, a line at a time. An event is a run of lines, each one a field, and a blank line
// ends it. For example, here is one event:
//
//   event: response.output_text.delta
//   data: {"type":"response.output_text.delta",
//   data: "delta":"Hi"}
//   : keep-alive
//   (a blank line)
//
// A field is its name, a colon, an optional space, and its value: the first three lines are
// fields. Several data lines in one event are joined with line breaks, so this event's data is
// a JSON object with a line break in the middle, which JSON does not mind. A line starting
// with a colon is a comment. And the blank line ends the event.
//
// Only the data matters to minihax. The event's name is in its JSON too, and the id and
// retry fields, which are for reconnecting, are not used. So this file hands back each
// event's data, and nothing else of it.
//
// Why follow the standard so carefully, when the model's endpoint happens to put each event's
// data on one line? Because nothing promises that it always will, and other servers lay their
// events out in other ways. A reader that follows the standard's rules does not depend on how
// any one server happens to lay its events out: a reply may use any of the three line endings,
// split an event's data over several data lines, leave out the space after "data:", or send
// comments to keep the connection open, and the data comes out the same.
//
// This file does not read from the network. Its caller does, a line at a time, and gives each
// line to the reader here. CodexClient.Post and SseToResponse use it for the model's replies
// [see CodexClient.cs], and McpHttpTransport for an MCP server's.


using System.Text;  // StringBuilder, for the data of the event being read


// SSE DATA READER
// Reads an event stream one line at a time and hands back each event's data, and nothing
// else of it, when the event ends. It offers one method:
//
//   TakeLine(line)           Reads one line of the stream. Returns the event's data when the
//                            line ends an event that has some; otherwise null.
//
// One reader is for one stream: it keeps the data of the event that is not finished yet.
// Lines are given without their line endings, as StreamReader.ReadLine returns them, which
// accepts all three endings the standard allows (\n, \r\n and \r). If the stream ends before
// a blank line ends the last event, that event is dropped, as the standard says.
//
public class SseDataReader {
    // An accumulator of the data of the event read so far, and whether it has a data line yet.
    // A data line can have an empty (0 length) value, which still counts, so an empty
    // accumulator alone cannot say whether there was a data line.
    readonly StringBuilder data = new StringBuilder();
    bool hasData;


    // TAKE LINE
    // Reads "line", one line of the stream. Returns the event's data if the line is the blank
    // line that ends an event with data; otherwise null. An event without data lines, such as
    // one that is only a comment, gives nothing.
    //
    public string TakeLine(string line) {
        // A blank line (and only a blank line) ends the data event. The data is handed back,
        // and the reader is made ready for the next event.
        if(line.Length == 0) {
            if(!hasData) return null;
            string eventData = data.ToString();
            data.Clear();
            hasData = false;
            return eventData;
        }

        // A comment. Servers send these to keep a quiet connection from being closed.
        if(line[0] == ':') return null;

        // A field: its name up to the first colon, and its value after it, less one space if
        // the value starts with one. A line with no colon is a field with an empty value.
        int colon = line.IndexOf(':');
        string field = colon < 0 ? line : line.Substring(0, colon);
        string value = colon < 0 ? "" : line.Substring(colon + 1);
        if(value.StartsWith(' ')) value = value.Substring(1);

        // Of all the fields, only data is kept. A second data line in the same event is
        // joined to the first with a line break, as the standard says. Every other field
        // (event, id, retry, or one the standard does not know) is ignored.
        if(field == "data") {
            if(hasData) data.Append('\n');
            data.Append(value);
            hasData = true;
        }
        return null;
    }
}
