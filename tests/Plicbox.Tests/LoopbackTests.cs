using System.Net;
using System.Net.Sockets;
using Plicbox.Auth;

namespace Plicbox.Tests;

/// <summary>The loopback port a browser sign-in comes back to: only this sign-in's answer counts, and its tab waits for its page.</summary>
public sealed class LoopbackTests
{
    [Fact]
    public async Task Only_this_sign_ins_answer_is_taken_and_its_tab_gets_the_page_afterwards()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var waiting = Loopback.WaitAsync(listener, "/authorize/", "S1", timeout.Token);

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/favicon.ico", timeout.Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/authorize/?code=old&state=OTHER", timeout.Token)).StatusCode);

        var tab = http.GetAsync("/authorize/?code=a%2Fb&state=S1", timeout.Token);
        var (client, query) = await waiting;
        Assert.Equal("a/b", query["code"]);
        Assert.False(tab.IsCompleted); // nothing sent yet: the page depends on how the sign-in ends
        using (client) await Loopback.RespondAsync(client.GetStream(), HttpStatusCode.OK, "<p>next</p>", timeout.Token);
        Assert.Equal("<p>next</p>", await (await tab).Content.ReadAsStringAsync(timeout.Token));
    }
}
