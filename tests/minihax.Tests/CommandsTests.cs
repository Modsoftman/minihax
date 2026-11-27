// SPDX-License-Identifier: MIT
//
// Tests for the / commands (Commands.cs), which the window and the command line share. A
// command is answered by minihax itself, so none of them sends a request to the model.

using System.Linq;
using System.Text.Json.Nodes;
using Xunit;

public class CommandsTests
{
    // Commands finds every Command class by reflection, in name order, and builds /help from
    // their names and descriptions.
    [Fact]
    public void EveryCommandClass_IsFound_AndListedInHelp()
    {
        Assert.Equal(new[] { "/clear", "/effort", "/exit", "/help", "/model", "/models",
                             "/summary" },
                     Commands.All.Select(command => command.Name));
        Assert.Equal("Type a prompt and press Enter to send it. Commands:\n" +
                     "  /clear    forget the conversation\n" +
                     "  /effort   show or set the reasoning effort: /effort <level>, default, " +
                     "model\n" +
                     "  /exit     quit\n" +
                     "  /help     show this list\n" +
                     "  /model    show or set the model: /model <id>, /model default\n" +
                     "  /models   list the endpoint's models: /models refresh\n" +
                     "  /summary  show or set the reasoning summary: /summary auto, concise, " +
                     "detailed, off",
                     Commands.HelpText);
    }

    // Text that does not start with / is a prompt, and Run leaves it for agent.Ask(). A / later
    // on, even at the start of a later line, does not make it a command.
    [Theory]
    [InlineData("What does Agent.cs do?")]
    [InlineData("Explain this:\n/clear")]
    [InlineData("clear /clear")]
    public void Prompt_IsNotACommand(string text)
    {
        using var t = new TestSetup();

        Assert.Null(Commands.Run(t.CreateAgent(), text));
        Assert.DoesNotContain(t.Log, entry => entry.Summary == "Context cleared");
    }

    // The name is the first word. The white space after it is skipped, and everything that
    // follows, on the same line or later ones, is one parameter string.
    [Theory]
    [InlineData("/clear", "/clear", "")]
    [InlineData("/clear please", "/clear", "please")]
    [InlineData("/clear   two  spaces", "/clear", "two  spaces")]
    [InlineData("/model\tgpt-x", "/model", "gpt-x")]
    [InlineData("/note\nfirst line\n  second line", "/note", "first line\n  second line")]
    [InlineData("/note\r\n\r\nafter a blank line", "/note", "after a blank line")]
    [InlineData("/", "/", "")]
    [InlineData("/ clear", "/", "clear")]
    public void Split_GivesTheNameAndOneParameterString(string text, string expectedName,
                                                        string expectedParameter)
    {
        Commands.Split(text, out string name, out string parameter);

        Assert.Equal(expectedName, name);
        Assert.Equal(expectedParameter, parameter);
    }

    // Invoke is the one entry point for every command. Today's commands accept a parameter
    // string and ignore it.
    [Theory]
    [InlineData("/help", "")]
    [InlineData("/help", "anything at all")]
    [InlineData("/exit", "now\nplease")]
    public void Invoke_RunsTheNamedCommand_IgnoringItsParameter(string name, string parameter)
    {
        using var t = new TestSetup();
        Agent agent = t.CreateAgent();

        CommandResult result = Commands.Invoke(agent, name, parameter);

        Assert.Equal(Commands.Run(agent, name), result);
    }

    [Fact]
    public void Invoke_WithAnUnknownName_PointsToHelp()
    {
        using var t = new TestSetup();

        CommandResult result = Commands.Invoke(t.CreateAgent(), "/quit", "now");

        Assert.Equal("Unknown command. Type /help.", result.Reply);
    }

    // Run, end to end: the text after the command does not change what the command does.
    [Theory]
    [InlineData("/help me", "help")]
    [InlineData("/clear please", "clear")]
    [InlineData("/clear\tnow", "clear")]
    [InlineData("/clear\nthis is\nignored", "clear")]
    [InlineData("/clear\r\nignored", "clear")]
    [InlineData("/exit now please", "exit")]
    public void TextAfterTheCommand_IsIgnored(string text, string expected)
    {
        using var t = new TestSetup();

        CommandResult result = Commands.Run(t.CreateAgent(), text);

        string ran = result.Exit ? "exit" : result.Cleared ? "clear"
                   : result.Reply == Commands.HelpText ? "help" : "unknown";
        Assert.Equal(expected, ran);
        Assert.Empty(t.Server.Requests);
    }

    [Fact]
    public void Help_ListsTheCommands()
    {
        using var t = new TestSetup();

        CommandResult result = Commands.Run(t.CreateAgent(), "/help");

        Assert.Equal(Commands.HelpText, result.Reply);
        Assert.Contains("/clear", result.Reply);
        Assert.Contains("/exit", result.Reply);
        Assert.False(result.Cleared);
        Assert.False(result.Exit);
        Assert.Empty(t.Server.Requests);
    }

    // /clear empties the agent's context, so the next prompt is sent on its own.
    [Fact]
    public void Clear_ForgetsTheConversation()
    {
        using var t = new TestSetup();
        t.Server.Reply(Sse.Message("Blue."))
                .Reply(Sse.Message("I don't know."));
        Agent agent = t.CreateAgent();
        agent.Ask("Favourite colour?");

        CommandResult result = Commands.Run(agent, "/clear");
        agent.Ask("What did I ask?");

        Assert.True(result.Cleared);
        Assert.False(result.Exit);
        Assert.Contains(t.Log, entry => entry.Summary == "Context cleared");
        JsonNode only = Assert.Single(t.Server.Requests[1].Body["input"].AsArray());
        Assert.Equal("What did I ask?", (string)only["content"]);
    }

    // /exit only reports that the user wants to quit. The front end does the quitting.
    [Fact]
    public void Exit_AsksTheFrontEndToQuit()
    {
        using var t = new TestSetup();

        CommandResult result = Commands.Run(t.CreateAgent(), "/exit");

        Assert.True(result.Exit);
        Assert.False(result.Cleared);
        Assert.Empty(t.Server.Requests);
    }

    // Any other text that starts with / is a mistyped command, not a prompt, so it does not
    // reach the model.
    [Theory]
    [InlineData("/quit")]
    [InlineData("/clearnow")]
    [InlineData("/ clear")]
    [InlineData("/")]
    public void UnknownCommand_PointsToHelp(string line)
    {
        using var t = new TestSetup();
        Agent agent = t.CreateAgent();

        CommandResult result = Commands.Run(agent, line);

        Assert.Equal("Unknown command. Type /help.", result.Reply);
        Assert.False(result.Cleared);
        Assert.False(result.Exit);
        Assert.Empty(t.Server.Requests);
        Assert.DoesNotContain(t.Log, entry => entry.Summary == "Context cleared");
    }
}
