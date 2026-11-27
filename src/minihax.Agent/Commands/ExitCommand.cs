// SPDX-License-Identifier: MIT

// /exit: asks the front end to quit. Only the front end knows how.
public class ExitCommand : Command
{
    public override string Name => "/exit";

    public override string Description => "quit";

    public override CommandResult Run(Agent agent, string parameter)
    {
        return new CommandResult("Goodbye.", Exit: true);
    }
}
