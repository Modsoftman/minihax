// SPDX-License-Identifier: MIT


// CLEAR COMMAND
// /clear: forgets the conversation, so the next prompt starts a new one. The tools and the
// settings stay, and the system prompt is built again (Agent.Clear).
//
public class ClearCommand: Command {
    public override string Name => "/clear";

    public override string Description => "forget the conversation";

    public override CommandResult Run(Agent agent, string parameter) {
        agent.Clear();
        return new CommandResult("Conversation cleared.", Cleared: true);
    }
}
