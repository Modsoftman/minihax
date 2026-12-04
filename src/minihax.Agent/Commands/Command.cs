// SPDX-License-Identifier: MIT
//
// What every / command is: a name, a line for /help, and a Run method that does the work. To
// add a command, derive a class from Command in this library, with a public constructor that
// takes no parameters. Commands finds it by reflection, and /help lists it; nothing else needs
// to change.


// COMMAND RESULT
// What a command did, for the front end to show. Reply is the text to show the user. Cleared
// means the conversation was forgotten, so a front end that displays it should empty that
// display. Exit means the user asked to quit; quitting is the front end's job, because only
// it knows how (return from Main, close the window).
//
public record CommandResult(string Reply, bool Cleared = false, bool Exit = false);


// COMMAND
// One / command: the base class every command derives from. A command talks to minihax, not
// to the model, so it never becomes part of the conversation.
//
public abstract class Command: INamed {
    // What the user types, / included, such as "/clear".
    public abstract string Name { get; }

    // What the command does, in a few words, for its line in /help.
    public abstract string Description { get; }


    // RUN
    // Runs the command on "agent". "parameter" is everything typed after the name, or "" if
    // nothing was; a command that needs no parameter ignores it. Returns what the command did,
    // for the front end to show. A command turns a mistake by the user into a reply rather
    // than throwing.
    //
    public abstract CommandResult Run(Agent agent, string parameter);
}
