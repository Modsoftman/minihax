// SPDX-License-Identifier: MIT
//
// How JSON-RPC messages reach an MCP server and come back. MCP defines two ways, and minihax
// has a class for each:
//
// - McpHttpTransport, "Streamable HTTP": each message is POSTed to the server's URL. The
//   reply to a request is either one JSON object or a stream of server-sent events that
//   ends with it.
// - McpStdioTransport: minihax starts the server as a process and writes each message to its
//   standard input as one line of JSON. The server writes its messages to standard output
//   the same way.
//
// Everything above this, the handshake and the tool calls, is the same for both (McpServer).

using System;
using System.Text.Json.Nodes;


// MCP TRANSPORT
// The base class of the two transports: what McpServer needs from a connection, whichever
// way its messages travel.
//
public abstract class McpTransport: IDisposable {


    // REQUEST
    // Sends "request" and waits for its response: the message with the same id. A server may
    // send other messages first, such as a progress notification or a ping of its own, and
    // each of those goes to "other". Returns the response. Throws if no response comes within
    // "timeout", or if the connection fails.
    //
    public abstract JsonObject Request(JsonObject request, TimeSpan timeout,
                                       Action<JsonObject> other);


    // SEND
    // Sends "message", one that gets no reply: a notification, or the answer to a server's
    // request. Throws if the connection fails.
    //
    public abstract void Send(JsonObject message);


    // DISPOSE
    // Closes the connection, and for a process, ends it.
    //
    public abstract void Dispose();


    // IS RESPONSE TO
    // Returns true if "message" is the response to "request": it has the same id, and no
    // method, since a message with a method is a request or notification from the server.
    //
    protected static bool IsResponseTo(JsonObject message, JsonObject request) {
        return message["method"] == null && JsonNode.DeepEquals(message["id"], request["id"]);
    }


    // PARSE
    // Returns "text", one message read from the server, as a JSON object, or null if it is not
    // one. A server's stray output should not break the connection, so this does not throw.
    //
    protected static JsonObject Parse(string text) {
        try {
            return JsonNode.Parse(text) as JsonObject;
        } catch(System.Text.Json.JsonException) {
            return null;
        }
    }
}
