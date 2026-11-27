// SPDX-License-Identifier: MIT

// /clear: forgets the conversation. The system prompt and tools stay.
public class ClearCommand : Command
{
    public override string Name => "/clear";

    public override string Description => "forget the conversation";

    public override CommandResult Run(Agent agent, string parameter)
    {
        agent.Clear();
        return new CommandResult("Conversation cleared.", Cleared: true);
    }
}
