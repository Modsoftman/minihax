// SPDX-License-Identifier: MIT
//
// What every test needs: a temporary folder with a fake codex login in it, a fake server, and
// an agent wired to both, whose log entries are kept for the test to inspect. The folder is
// the working directory, and holds a known project: the same AGENTS.md every time. Its home/
// folder stands in for ~/.minihax ($MINIHAX_HOME), with one memory, the default preferences
// and no MCP servers, so no test depends on what the machine running it has.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using Xunit.Sdk;
using Xunit.v3;

// Some tests change the process's working directory, so tests run one at a time.
[assembly: Parallelization(Mode = ParallelMode.None)]

sealed class TestSetup : IDisposable
{
    public const string AccessToken = "test-access-token";
    public const string AccountId = "test-account-id";

    readonly string originalDirectory = Environment.CurrentDirectory;
    readonly string originalHome = Environment.GetEnvironmentVariable("MINIHAX_HOME");

    // A new folder for this test's files, and the working directory. Deleted on Dispose.
    public string Folder { get; } =
        Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "minihax-tests", Guid.NewGuid().ToString("N")))
        .FullName;

    public FakeCodexServer Server { get; } = new FakeCodexServer();

    // The log entries the agent reported, as (summary, detail).
    public List<(string Summary, string Detail)> Log { get; } = new();

    // minihax's own folder for this test, in place of ~/.minihax.
    public string Home => Path.Combine(Folder, "home");

    // Where the fake codex login is written.
    public string AuthPath => Path.Combine(Folder, "auth.json");

    // What the known project holds. With all of it, the system prompt has every part but MCP
    // Server Instructions, since home/mcp.json lists no servers; WriteMcpConfig adds one.
    public const string ProjectInstructions = "Answer as briefly as you can.";
    public const string MemoryName = "test-memory";

    // standardProject false leaves the folder empty but for the login and an mcp.json with no
    // servers, for a test about a project with no AGENTS.md or memories.
    public TestSetup(bool standardProject = true)
    {
        Environment.CurrentDirectory = Folder;
        Environment.SetEnvironmentVariable("MINIHAX_HOME", Home);
        // Without it the agent would write the default mcp.json and reach the real network.
        WriteMcpConfig(new JsonObject());
        if(standardProject) {
            WriteStandardProject();
        }
        File.WriteAllText(AuthPath, new JsonObject {
            ["tokens"] = new JsonObject {
                ["access_token"] = AccessToken,
                ["account_id"] = AccountId,
            },
        }.ToJsonString());
    }

    // AGENTS.md, and in Home one memory with its index line and preferences at every default
    // (an empty object, so each setting keeps the default the window gives it).
    void WriteStandardProject()
    {
        WriteFile("AGENTS.md", ProjectInstructions + "\n");
        string memories = Directory.CreateDirectory(
            Path.Combine(Home, "memories")).FullName;
        File.WriteAllText(Path.Combine(memories, MemoryName + ".md"),
            "---\nname: " + MemoryName + "\ndescription: A memory every test starts with\n" +
            "metadata:\n  type: project\n---\n\nThe tests start with this memory.\n");
        File.WriteAllText(Path.Combine(memories, "MEMORY.md"),
            $"- [Test memory]({MemoryName}.md) — a memory every test starts with\n");
        File.WriteAllText(Path.Combine(Home, "prefs.json"), "{}\n");
    }

    // Writes Home's mcp.json with these servers, given as its "mcpServers" object.
    public void WriteMcpConfig(JsonObject servers)
    {
        Directory.CreateDirectory(Home);
        File.WriteAllText(Path.Combine(Home, "mcp.json"),
                          new JsonObject { ["mcpServers"] = servers }.ToJsonString());
    }

    // An agent that talks to Server and records its log in Log.
    public Agent CreateAgent()
    {
        return new Agent((summary, detail) => Log.Add((summary, detail)), Server, AuthPath);
    }

    // Writes a file in Folder and returns its full path.
    public string WriteFile(string name, string contents)
    {
        string path = Path.Combine(Folder, name);
        File.WriteAllText(path, contents);
        return path;
    }

    public void Dispose()
    {
        Server.Dispose(); // stops it listening, if a smoke test started it
        Environment.CurrentDirectory = originalDirectory;
        Environment.SetEnvironmentVariable("MINIHAX_HOME", originalHome);
        try {
            Directory.Delete(Folder, recursive: true);
        } catch(IOException) {
            // A leftover temporary folder is harmless.
        }
    }
}
