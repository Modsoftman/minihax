// SPDX-License-Identifier: MIT
//
// Finding the tools and the / commands by reflection. Each tool and each command is a class
// of its own, and this creates one of each, so no list of them has to be kept anywhere:
// adding one means only writing its class.

using System;
using System.Collections.Generic;
using System.Linq;

// NAMED
// Something with a name that tells it apart from the others of its kind, as every tool and
// every command has. Discovery sorts by the name, and refuses two of a kind with the same one.
//
public interface INamed { string Name { get; } }


// NOT DISCOVERED ATTRIBUTE
// A C# attribute that marks a class that Discovery.CreateAll leaves alone.
// (Currently MCP tools require a non-empty constructor, they are constructed outside and
//  added onto the list later)
//
[AttributeUsage(AttributeTargets.Class)]
public sealed class NotDiscoveredAttribute: Attribute { }



// DISCOVERY
// Creates one instance of every class of a kind.
// Called for "/" command discovery and for Toolbox discovery.
//
public static class Discovery {
    // CREATE ALL
    // Finds every class in this library that derives from T and is not abstract, creates one
    // object of each, and returns them sorted by their self-reported name.
    //
    // Each class needs a public constructor without parameters. One without fails here, when
    // the agent starts, rather than when it is first used. Reflection promises no order, so
    // the results are sorted by name, which keeps every request and every /help list the same.
    // Two classes copied from one another can easily keep the same name, and nobody could
    // tell them apart, so that throws too. A class marked [NotDiscovered] is skipped: its
    // instances are made from data, as McpTool's are from what an MCP server says. So this
    // throws if a class cannot be created or two share a name.
    //
    public static List<T> CreateAll<T>() where T: INamed {
        List<T> all = typeof(T).Assembly.GetTypes()
            .Where(type => type.IsSubclassOf(typeof(T)) &&
                           !type.IsAbstract &&
                           !type.IsDefined(typeof(NotDiscoveredAttribute),false))
            .Select(type => (T)Activator.CreateInstance(type))
            .OrderBy(item => item.Name, StringComparer.Ordinal)
            .ToList();

        foreach(IGrouping<string, T> sameName in all.GroupBy(item => item.Name)) {
            if(sameName.Count() > 1) {
                throw new InvalidOperationException(
                    $"More than one {typeof(T).Name} is named '{sameName.Key}'.");
            }
        }

        return all;
    }
}
