// SPDX-License-Identifier: MIT
//
// Finding the tools and the / commands by reflection. Each tool and each command is a class
// of its own, and this creates one of each, so no list of them has to be kept anywhere:
// adding one means only writing its class.

using System;
using System.Collections.Generic;
using System.Linq;


// DISCOVERY
// Creates one instance of every class of a kind.
//
public static class Discovery {


    // CREATE ALL
    // Finds every class in this library that derives from T and is not abstract, creates one
    // of each, and returns them sorted by name. "nameOf" says what a T's name is.
    //
    // Each class needs a public constructor without parameters. One without fails here, when
    // the agent starts, rather than when it is first used. Reflection promises no order, so
    // the results are sorted by name, which keeps every request and every /help list the same.
    // Two classes copied from one another can easily keep the same name, and nobody could
    // tell them apart, so that throws too. A class marked [NotDiscovered] is skipped: its
    // instances are made from data, as McpTool's are from what an MCP server says. So this
    // throws if a class cannot be created or two share a name.
    //
    public static List<T> CreateAll<T>(Func<T, string> nameOf) {
        List<T> all = typeof(T).Assembly.GetTypes()
            .Where(type => type.IsSubclassOf(typeof(T)) && !type.IsAbstract &&
                           !type.IsDefined(typeof(NotDiscoveredAttribute), false))
            .Select(type => (T)Activator.CreateInstance(type))
            .OrderBy(nameOf, StringComparer.Ordinal)
            .ToList();
        foreach(IGrouping<string, T> sameName in all.GroupBy(nameOf)) {
            if(sameName.Count() > 1) {
                throw new InvalidOperationException(
                    $"More than one {typeof(T).Name} is named '{sameName.Key}'.");
            }
        }
        return all;
    }
}


// NOT DISCOVERED ATTRIBUTE
// Marks a class that Discovery.CreateAll leaves alone, because it cannot be made without
// arguments. Whoever has those arguments makes its instances.
//
[AttributeUsage(AttributeTargets.Class)]
public sealed class NotDiscoveredAttribute: Attribute {
}
