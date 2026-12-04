// SPDX-License-Identifier: MIT
//
// Finds this machine's public IP address: the one the internet sees, which the Environment
// part of the system prompt gives the model.
//
// Windows cannot say what it is. Behind a router, which is almost everyone, the network
// adapters have only local addresses such as 192.168.0.100, and the router's address is
// known only to the router. So minihax asks a web service, which answers with the address
// the request came from, as plain text. It is asked once, when the agent starts.

using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;


// PUBLIC IP
// Asks a web service for this machine's public IP address.
//
public static class PublicIp {
    // Answers a GET with the caller's address and nothing else. It is free and needs no key.
    public const string Url = "https://api.ipify.org";

    // Short, because the agent waits for this before it can start.
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);


    // FIND
    // Asks Url for the address and logs what it found to "log". Tests pass "httpHandler",
    // which answers in place of the network; otherwise it is null. Returns the address, or
    // "unknown" with the reason, for example when offline. The address is only a detail for
    // the model, so a failure is logged and returned rather than thrown.
    //
    public static string Find(Logger log, HttpMessageHandler httpHandler) {
        try {
            using var http = httpHandler is null ? new HttpClient()
                                                 : new HttpClient(httpHandler, false);
            http.Timeout = Timeout;
            using var request = new HttpRequestMessage(HttpMethod.Get, Url);
            using HttpResponseMessage response = http.Send(request);
            response.EnsureSuccessStatusCode();
            string text = response.Content.ReadAsStringAsync().Result.Trim();
            if(!IPAddress.TryParse(text, out IPAddress address)) {
                throw new FormatException($"the reply was not an IP address: {text}");
            }
            log($"Public IP address: {address}, from {Url}");
            return address.ToString();
        } catch(Exception e) when(e is HttpRequestException || e is TaskCanceledException ||
                                  e is FormatException || e is AggregateException) {
            string reason = e is TaskCanceledException
                ? $"no answer within {Timeout.TotalSeconds:N0} s" : e.Message;
            log($"Public IP address unknown: {Url} could not be asked ({reason})");
            return $"unknown ({reason})";
        }
    }
}
