// SPDX-License-Identifier: MIT
//
// What every test needs: a temporary folder with a fake codex login in it, a fake server, and
// an agent wired to both, whose log entries are kept for the test to inspect.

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

    // A new, empty folder for this test's files. Deleted on Dispose.
    public string Folder { get; } =
        Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "minihax-tests", Guid.NewGuid().ToString("N")))
        .FullName;

    public FakeCodexServer Server { get; } = new FakeCodexServer();

    // The log entries the agent reported, as (summary, detail).
    public List<(string Summary, string Detail)> Log { get; } = new();

    // Where the fake codex login is written.
    public string AuthPath => Path.Combine(Folder, "auth.json");

    public TestSetup()
    {
        File.WriteAllText(AuthPath, new JsonObject {
            ["tokens"] = new JsonObject {
                ["access_token"] = AccessToken,
                ["account_id"] = AccountId,
            },
        }.ToJsonString());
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
        try {
            Directory.Delete(Folder, recursive: true);
        } catch(IOException) {
            // A leftover temporary folder is harmless.
        }
    }
}
