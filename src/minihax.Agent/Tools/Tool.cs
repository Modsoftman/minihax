// SPDX-License-Identifier: MIT
// STYLE: Literate
//
// minihax: a small agentic coding harness, for teaching.
// Copyright (c) 2026 David Penny.
//
// This file says what a tool is, and it is meant to be read from top to bottom.
//
// A model can only write text. It cannot open a file, search a folder or run a program. A tool
// is how a harness lets it do those things anyway. With every request, the harness tells the
// model which tools there are and what each one takes. The model can answer with a call, in
// place of prose or as well as it: a tool's name, and its arguments as JSON text. The harness
// runs the tool, and sends back what it returned, as text, in the next request. The model
// never runs anything itself [see Agent.cs].
//
// So a tool has two sides. To the model it is only a definition: a name, a description and a
// JSON schema for its arguments. Those three are all the model knows about it, so the
// description has to say what comes back and where the limits are, as documentation would
// for a person. To the harness it is a method that takes the arguments and returns text.
//
// This file is the base class that joins the two sides. A tool derives from it, gives its name,
// its description and the schema of its arguments, and does its work in Run. The class turns
// those into the definition a request sends, and turns whatever Run does, failing included,
// into text the model can read. ReadTool, which reads a file, is a whole example
// [see ReadTool.cs].
//
// To add a tool, derive a class from Tool in this library, with a public constructor that
// takes no parameters. The Toolbox finds it by reflection; nothing else needs to change
// [see Toolbox.cs].

using System;                  // Exception, and ArgumentException for a missing argument
using System.Text.Json.Nodes;  // JsonObject and JsonNode: the definition, and the arguments


// TOOL
// One tool the model can call. Subclasses say what the tool is and do the work in Run; this
// class turns that into the definition the model receives and the text it reads back.
//
// A subclass gives:
//   Name                   the name the model calls the tool by
//   Description            what the tool does, for the model
//   ParametersJson         the JSON schema of its arguments
//   Run(args)              the work, which returns the text the model sees
//
// And this class offers:
//   Definition()           the tool's definition, as a request sends it
//   Execute(json)          runs one call from the model, and never throws
//   Required(args, name)   for subclasses: a string argument the model must pass
//
public abstract class Tool: INamed {
    // The name the model calls the tool by.
    public abstract string Name { get; }

    // What the tool does, for the model. It is all the model knows about the tool, so it says
    // what comes back and where the limits are.
    public abstract string Description { get; }

    // A JSON schema for the tool's arguments: an object with one property per parameter.
    protected abstract string ParametersJson { get; }


    // RUN
    // Does the work, with "args", the arguments the model passed, as a JSON object. Returns
    // the text the model sees. Throwing is fine, for any mistake in the arguments or failure
    // of the work: Execute turns the exception into an error message.
    //
    protected abstract string Run(JsonObject args);


    // DEFINITION
    // Returns the tool's definition exactly as a request sends it: step 2 logs it, and step 4
    // sends it. "strict": false keeps optional parameters optional: in strict mode the API
    // makes every parameter required. Throws only if the subclass's ParametersJson is not JSON.
    //
    public JsonObject Definition() {
        return new JsonObject {
            ["type"] = "function",
            ["name"] = Name,
            ["description"] = Description,
            ["strict"] = false,
            ["parameters"] = JsonNode.Parse(ParametersJson),
        };
    }


    // EXECUTE
    // 6. Runs the tool on "argumentsJson", the arguments of the model's call as JSON text.
    //    Returns the text the model sees. Errors are returned as text, not thrown: the model
    //    reads them and can try something else, and the loop goes on.
    //
    public string Execute(string argumentsJson) {
        try {
            return Run(JsonNode.Parse(argumentsJson).AsObject());
        } catch(Exception e) {
            return $"error: {e.Message}";
        }
    }


    // REQUIRED
    // Returns the string argument called "name" in "args", one the model must pass. Throws if
    // it is missing, with a message the model can act on.
    //
    protected static string Required(JsonObject args, string name) {
        return (string)args[name] ??
            throw new ArgumentException($"missing '{name}' argument");
    }
}
