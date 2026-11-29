// SPDX-License-Identifier: MIT
//
// Tests for the / commands (Commands.cs), which the window and the command line share. A
// command is answered by minihax itself, so none of them sends a request to the model. What
// each command does is tested where it matters: /clear in AgentLoopTests, the model and
// reasoning commands in ModelsTests, /exit by the smoke tests.

using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

public class CommandsTests
{
    // Commands finds every Command class by reflection, in name order, and /help lists them.
    [Fact]
    public void EveryCommandClass_IsFound_AndListedInHelp()
    {
        using var t = new TestSetup();

        CommandResult result = Commands.Run(t.CreateAgent(), "/help");

        Assert.Equal(new[] { "/clear", "/effort", "/exit", "/help", "/mcp", "/model",
                             "/models", "/summary" },
                     Commands.All.Select(command => command.Name));
        Assert.Equal(Commands.HelpText, result.Reply);
        Assert.All(Commands.All, command =>
            Assert.Matches($@"(?m)^  {command.Name} +{Regex.Escape(command.Description)}$",
                           result.Reply));
        Assert.False(result.Cleared);
        Assert.False(result.Exit);
        Assert.Empty(t.Server.Requests);
    }

    // Text that does not start with / is a prompt, and Run leaves it for agent.Ask(). A / later
    // on, even at the start of a later line, does not make it a command.
    [Theory]
    [InlineData("What does Agent.cs do?")]
    [InlineData("Explain this:\n/clear")]
    public void Prompt_IsNotACommand(string text)
    {
        using var t = new TestSetup();

        Assert.Null(Commands.Run(t.CreateAgent(), text));
        Assert.DoesNotContain(t.Log, entry => entry.Summary == "Context cleared");
    }

    // Any other text that starts with / is a mistyped command, not a prompt, so it does not
    // reach the model.
    [Theory]
    [InlineData("/quit")]
    [InlineData("/ clear")]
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
