// SPDX-License-Identifier: MIT


// MEMORY TOOL
// The base class of the three memory tools (Memories.cs). It adds nothing to Tool: it marks
// the tools that go with the Memory part of the system prompt, so that leaving that part out
// leaves them out too (SystemContext.Offers). Discovery skips it, because it is abstract.
//
public abstract class MemoryTool: Tool {
}
