// SPDX-License-Identifier: MIT
//
// MCP's stdio transport, from the client's side. minihax starts the server as a child process
// and owns it: each message is one line of JSON on the server's standard input, and the server
// writes its own messages, one a line, to standard output. Standard error is the server's own
// log; minihax keeps its last few lines to explain a failure.
//
// On Windows, a command such as npx is a .cmd file, which a process cannot be started from
// directly. Run it through cmd instead: "command": "cmd", "args": ["/c", "npx", ...].

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;


// MCP STDIO TRANSPORT
// The connection to one MCP server that minihax runs as a child process.
//
public class McpStdioTransport: McpTransport {
    const int MaxStderr = 4000; // characters of the server's standard error kept

    readonly Process process;
    readonly StringBuilder stderr = new StringBuilder();

    // The lines the server writes, as a thread reads them. Reading a pipe cannot be given a
    // time limit, so the thread reads and Request waits on this, which can.
    readonly BlockingCollection<string> lines = new BlockingCollection<string>();


    // CONSTRUCTOR
    // Starts the server: runs "command" with "args", in the working directory, with "env"
    // added to minihax's own environment variables. Then starts the thread that reads its
    // output, and collects its standard error. Throws if the command cannot be found or
    // started.
    //
    public McpStdioTransport(string command, IReadOnlyList<string> args,
                             IReadOnlyDictionary<string, string> env) {
        var start = new ProcessStartInfo(command) {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // No byte order mark, which would come before the first message.
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Environment.CurrentDirectory,
        };
        foreach(string arg in args) {
            start.ArgumentList.Add(arg);
        }
        foreach(var (name, value) in env) {
            start.Environment[name] = value;
        }
        process = Process.Start(start);
        process.StandardInput.NewLine = "\n";
        process.StandardInput.AutoFlush = true;
        process.ErrorDataReceived += (sender, e) => KeepStderr(e.Data);
        process.BeginErrorReadLine();
        new Thread(ReadLines) { IsBackground = true, Name = "MCP " + command }.Start();
    }


    // READ LINES
    // Runs on its own thread: adds each line the server writes to lines, until the process
    // closes its output, then marks lines complete so Request knows the server has ended.
    //
    void ReadLines() {
        string line;
        while((line = process.StandardOutput.ReadLine()) != null) {
            lines.Add(line);
        }
        lines.CompleteAdding(); // the process has closed its output, so it has ended
    }


    // KEEP STDERR
    // Adds "line", one the server wrote to standard error, to the last MaxStderr characters
    // kept; null, which means the stream ended, is ignored.
    //
    void KeepStderr(string line) {
        if(line == null) {
            return;
        }
        lock(stderr) {
            stderr.Append(line).Append('\n');
            if(stderr.Length > MaxStderr) {
                stderr.Remove(0, stderr.Length - MaxStderr);
            }
        }
    }


    // STDERR NOTE
    // Returns what the server last wrote to standard error, as a sentence to add to an error
    // message, or "" if it wrote nothing.
    //
    string StderrNote() {
        lock(stderr) {
            string text = stderr.ToString().Trim();
            return text.Length == 0 ? "" : " It wrote to standard error:\n" + text;
        }
    }


    // REQUEST
    // Writes "request" to the server and reads its lines until the response to it. Other
    // messages go to "other". Returns the response. Throws if "timeout" passes first, or if
    // the server's process has ended.
    //
    public override JsonObject Request(JsonObject request, TimeSpan timeout,
                                       Action<JsonObject> other) {
        Send(request);
        var clock = Stopwatch.StartNew();
        while(true) {
            TimeSpan left = timeout - clock.Elapsed;
            if(left <= TimeSpan.Zero ||
               !lines.TryTake(out string line, (int)left.TotalMilliseconds)) {
                if(lines.IsCompleted) {
                    throw new InvalidOperationException(
                        "The server's process ended." + StderrNote());
                }
                throw new TimeoutException(
                    $"The server did not answer within {timeout.TotalSeconds:0} s.");
            }
            // Only messages belong on standard output, but a careless server may print
            // something else there too. Such a line is skipped.
            JsonObject message = Parse(line);
            if(message != null && IsResponseTo(message, request)) {
                return message;
            }
            if(message != null) {
                other(message);
            }
        }
    }


    // SEND
    // Writes "message" to the server's standard input as one line. Throws if the server's
    // process has ended.
    //
    public override void Send(JsonObject message) {
        try {
            process.StandardInput.WriteLine(message.ToJsonString());
        } catch(System.IO.IOException) {
            throw new InvalidOperationException("The server's process ended." + StderrNote());
        }
    }


    // DISPOSE
    // Closing standard input asks the server to stop. One that does not is ended, with any
    // processes it started, such as the node behind npx.
    //
    public override void Dispose() {
        try {
            process.StandardInput.Close();
            if(!process.WaitForExit(2000)) {
                process.Kill(entireProcessTree: true);
            }
        } catch(Exception ex) when(ex is InvalidOperationException ||
                                   ex is System.ComponentModel.Win32Exception ||
                                   ex is System.IO.IOException) {
            // It has already gone.
        }
        process.Dispose();
    }
}
