// SPDX-License-Identifier: MIT
//
// Server-sent events (SSE): the standard way for a server to stream a reply over one HTTP
// response, as text events one after another. The model's endpoint streams every reply this
// way, and so may an MCP server. The format is part of the HTML Living Standard (WHATWG,
// "Server-sent events"); this reads it by the standard's rules, so it does not depend on how
// any one server happens to lay its events out:
//
//   event: response.output_text.delta      a field: its name, a colon, an optional space,
//   data: {"type":"response.output_tex     and its value
//   data: t.delta","delta":"Hi"}           several data lines are joined with line breaks
//   : keep-alive                           a line starting with a colon is a comment
//                                          a blank line ends the event
//
// Only the data matters to minihax. The event's name is in its JSON too, and the id and
// retry fields, which are for reconnecting, are not used.

using System.Text;


// SSE DATA READER
// Reads an event stream one line at a time and hands back each event's data, and nothing
// else of it, when the event ends. One reader is for one stream: it keeps the data of the
// event that is not finished yet. Lines are given without their line endings, as
// StreamReader.ReadLine returns them, which accepts all three endings the standard allows
// (\n, \r\n and \r). If the stream ends before a blank line ends the last event, that event
// is dropped, as the standard says.
//
public class SseDataReader {
    // An accumulator of the data of the event read so far, and whether it has a data line yet.
    // A data event can have an empty (0 length) value, which still counts.
    readonly StringBuilder data = new StringBuilder();
    bool hasData;


    // TAKE LINE
    // Reads "line", one line of the stream. Returns the event's data if the line is the blank
    // line that ends an event with data; otherwise null. An event without data lines, such as
    // one that is only a comment, gives nothing.
    //
    public string TakeLine(string line) {
        // A blank line (and only a blank line) ends the data event.
        if(line.Length == 0) {
            if(!hasData) return null;
            string eventData = data.ToString();
            data.Clear();
            hasData = false;
            return eventData;
        }

        // A comment.
        if(line[0] == ':') return null;

        // A field: its name up to the first colon, and its value after it, less one space if
        // the value starts with one. A line with no colon is a field with an empty value.
        int colon = line.IndexOf(':');
        string field = colon < 0 ? line : line.Substring(0, colon);
        string value = colon < 0 ? "" : line.Substring(colon + 1);
        if(value.StartsWith(' ')) value = value.Substring(1);

        if(field == "data") {
            if(hasData) data.Append('\n');
            data.Append(value);
            hasData = true;
        }
        return null;
    }
}
