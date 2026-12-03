// SPDX-License-Identifier: MIT
//
// How everything in the agent reports what it does. The front end that creates the Agent
// passes one in, and the agent hands it on to every part that logs. Each entry is a one-line
// summary and the full detail, which may be left out when there is none.

public delegate void Logger(string summary, string detail = null);
