// SPDX-License-Identifier: MIT

// /help: lists the commands.
public class HelpCommand : Command
{
    public override string Name => "/help";

    public override string Description => "show this list";

    public override CommandResult Run(Agent agent, string parameter)
    {
        return new CommandResult(Commands.HelpText);
    }
}
