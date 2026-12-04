// SPDX-License-Identifier: MIT
//
// Reading server-sent events (SseDataReader.cs) by the standard's rules, not by how one server
// happens to lay them out, and turning a stream laid out unusually back into one response
// (CodexClient.SseToResponse).

using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using Xunit;


// SSE DATA READER TESTS
//
public class SseDataReaderTests {
    // READ DATA
    // Feeds "stream" to a new reader one line at a time, as StreamReader.ReadLine splits it.
    // Returns the data of each event, in order.
    //
    static List<string> ReadData(string stream) {
        var sseData = new SseDataReader();
        var found = new List<string>();
        var lines = new StringReader(stream);
        string line;
        while((line = lines.ReadLine()) != null) {
            string data = sseData.TakeLine(line);
            if(data != null) found.Add(data);
        }
        return found;
    }


    // The layout the Codex endpoint uses: a name, then one data line, then a blank line.
    [Fact]
    public void OneDataLine_IsTheEventsData() {
        Assert.Equal(new[] { "{\"a\":1}", "{\"b\":2}" },
                     ReadData("event: one\ndata: {\"a\":1}\n\nevent: two\ndata: {\"b\":2}\n\n"));
    }

    // Several data lines make one event, joined with line breaks.
    [Fact]
    public void DataLines_AreJoinedWithLineBreaks() {
        Assert.Equal(new[] { "{\"a\":\n1}" }, ReadData("data: {\"a\":\ndata: 1}\n\n"));
    }

    // The space after the colon may be left out, and only one is dropped.
    [Fact]
    public void OneSpaceAfterTheColon_IsDropped() {
        Assert.Equal(new[] { "x", " y" }, ReadData("data:x\n\ndata:  y\n\n"));
    }

    // Comments, other fields and blank lines with no event before them give nothing.
    [Fact]
    public void CommentsAndOtherFields_AreSkipped() {
        Assert.Equal(new[] { "x" },
                     ReadData(": keep-alive\n\n\nid: 7\nretry: 1000\nevent: e\ndata: x\n\n"));
    }

    // Each line ending the standard allows works.
    [Theory]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public void OtherLineEndings_Work(string ending) {
        Assert.Equal(new[] { "x", "y" },
                     ReadData($"data: x{ending}{ending}data: y{ending}{ending}"));
    }

    // An event that no blank line ends is dropped.
    [Fact]
    public void UnfinishedEvent_IsDropped() {
        Assert.Equal(new[] { "x" }, ReadData("data: x\n\ndata: y\n"));
    }

    // An empty data line still makes an event, with empty data.
    [Fact]
    public void EmptyData_IsAnEvent() {
        Assert.Equal(new[] { "" }, ReadData("data\n\n"));
    }

    // A reply laid out unusually, with CRLF line endings, a comment, data split over lines
    // and no space after "data:", gives the same response as the usual layout. Data that is
    // not a JSON object, such as "[DONE]", is skipped.
    [Fact]
    public void SseToResponse_ReadsAnUnusualLayout() {
        string stream =
            ": hello\r\n\r\n" +
            "event: response.output_item.done\r\n" +
            "data:{\"type\":\"response.output_item.done\",\r\n" +
            "data: \"item\":{\"type\":\"message\",\"id\":\"m1\"}}\r\n\r\n" +
            "data: {\"type\":\"response.completed\",\r\n" +
            "data:  \"response\":{\"status\":\"completed\"}}\r\n\r\n" +
            "data: [DONE]\r\n\r\n";

        JsonNode response = CodexClient.SseToResponse(stream);

        Assert.Equal("completed", (string)response["status"]);
        JsonNode item = Assert.Single(response["output"].AsArray());
        Assert.Equal("m1", (string)item["id"]);
    }
}
