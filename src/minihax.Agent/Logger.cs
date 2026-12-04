// SPDX-License-Identifier: MIT
//
// How everything in the agent reports what it does. The front end that creates the Agent
// passes one in, and the agent hands it on to every part that logs. Each entry is a one-line
// summary and the full detail, which may be left out when there is none.


// LOGGER
// Called with "summary", one line saying what happened, and "detail", the full text behind
// it, such as a request's JSON, or null when there is none. What it does with them is up to
// the front end: the window shows them in its log, the tests collect them.
//
public delegate void Logger(string summary, string detail = null);
