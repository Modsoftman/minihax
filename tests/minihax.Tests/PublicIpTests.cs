// SPDX-License-Identifier: MIT
//
// The public IP address in the Environment part (PublicIp.cs), found by asking a web service
// once when the agent starts. FakeCodexServer answers in place of the service.

using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using Xunit;

public class PublicIpTests
{
    // The address the service gives is in the Environment part, and the log says where it
    // came from.
    [Fact]
    public void Address_IsInTheEnvironmentPart()
    {
        using var t = new TestSetup();

        Agent agent = t.CreateAgent();

        PromptPart part =
            Assert.Single(agent.InstructionParts, p => p.Name == SystemContext.EnvironmentPart);
        Assert.Contains($"- Public IP address: {FakeCodexServer.PublicIpAddress}\n", part.Text);
        Assert.Contains(t.Log, entry => entry.Summary ==
            $"Public IP address: {FakeCodexServer.PublicIpAddress}, from {PublicIp.Url}");
    }

    // When the service cannot be asked, or does not answer with an address, the address is
    // "unknown" with the reason, and the agent starts anyway.
    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "", "503")]
    [InlineData(HttpStatusCode.OK, "<html>busy</html>", "not an IP address")]
    public void NoAddress_IsUnknown(HttpStatusCode status, string body, string reason)
    {
        var log = new List<string>();

        string address = PublicIp.Find((summary, detail) => log.Add(summary),
                                       new FixedReply(status, body));

        Assert.StartsWith("unknown (", address);
        Assert.Contains(reason, address);
        Assert.Contains(log, summary => summary.StartsWith("Public IP address unknown"));
    }

    class FixedReply(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request,
                                                    CancellationToken cancellationToken) =>
            new HttpResponseMessage(status) { Content = new StringContent(body) };

        protected override System.Threading.Tasks.Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            System.Threading.Tasks.Task.FromResult(Send(request, cancellationToken));
    }
}
