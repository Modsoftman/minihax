// SPDX-License-Identifier: MIT


// EXIT COMMAND
// /exit: asks the front end to quit, by setting Exit in its result. The agent does not quit
// itself, because only the front end knows how.
//
public class ExitCommand: Command {
    public override string Name => "/exit";

    public override string Description => "quit";

    public override CommandResult Run(Agent agent, string parameter) {
        return new CommandResult("Goodbye.", Exit: true);
    }
}
