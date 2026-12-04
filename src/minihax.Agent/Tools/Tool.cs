// SPDX-License-Identifier: MIT
//
// What every tool is. A tool has a name, a description and a schema for its arguments, which
// together are all the model knows about it, and a Run method that does the work. To add a
// tool, derive a class from Tool in this library, with a public constructor that takes no
// parameters. The Toolbox finds it by reflection; nothing else needs to change.

using System;
using System.Text.Json.Nodes;


// TOOL
// One tool the model can call. Subclasses say what the tool is and do the work in Run; this
// class turns that into the definition the model receives and the text it reads back.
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
