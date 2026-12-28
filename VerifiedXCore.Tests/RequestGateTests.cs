using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using VerifiedXCore.Data;
using VerifiedXCore.Models;
using VerifiedXCore.Services;
using Xunit;

namespace VerifiedXCore.Tests
{
    /// <summary>
    /// On the way out the node's servers take no more requests, and those under way are answered before the first store
    /// closes. The requests come over real connections, to servers with the gate the node's own have.
    /// </summary>
    [Collection("DbContextSequential")]
    public class RequestGateTests : IAsyncLifetime
    {
        public class HeldHub : Hub
        {
            public async Task<string> Held() { Began.Set(); await Go.Task; return Answer(); }
            public string Now() => "now";
        }

        private static ManualResetEventSlim Began = new();
        private static TaskCompletionSource Go = new();
        private static volatile bool StoresClosing;

        private readonly string? _priorPath = Globals.CustomPath;
        private readonly bool _priorTimers = Globals.StopAllTimers;
        private readonly TimeSpan _priorLimit = NodeShutdown.Limit, _priorPatience = NodeShutdown.RequestPatience;
        private readonly Action<int> _priorEnd = NodeShutdown.EndProcess;
        private readonly TaskCompletionSource<int> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"request_gate_{Guid.NewGuid():N}") + Path.DirectorySeparatorChar;
        private readonly List<IWebHost> _hosts = new();
        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };
        private string _api = "", _peers = "", _hubs = "";
        private volatile bool _streamEnded;

        private static string Answer() => StoresClosing ? "after the stores began to close" : "in time";

        public async Task InitializeAsync()
        {
            Directory.CreateDirectory(_root);
            Globals.CustomPath = _root;
            DbContext.Initialize();
            NodeShutdown.ResetForTests();
            (Began, Go, StoresClosing) = (new(), new(TaskCreationOptions.RunContinuationsAsynchronously), false);
            NodeShutdown.EndProcess = code => _ended.TrySetResult(code);
            NodeShutdown.BeforeStoresCloseForTests = () => StoresClosing = true;
            Assert.True(await Settings.RecordStartAsync());

            RequestDelegate routes = async context =>
            {
                switch (context.Request.Path.Value)
                {
                    case "/held": Began.Set(); await Go.Task; await context.Response.WriteAsync(Answer()); break;
                    case "/body": Began.Set(); await context.Request.Body.CopyToAsync(Stream.Null); break;
                    case "/explorer/api/stream":
                        var explorer = new VerifiedXCore.Controllers.ExplorerController
                        {
                            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = context }
                        };
                        try { await explorer.Stream(context.RequestAborted); }
                        finally { _streamEnded = true; }
                        break;
                    case "/exit": await NodeShutdown.ExitAsync(99, "a request"); break;
                    default: await context.Response.WriteAsync("now"); break;
                }
            };
            _api = await Serve(app => { app.UseRequestGate(RequestGate.Side.Api); app.Run(routes); });
            _peers = await Serve(app => { app.UseRequestGate(RequestGate.Side.Peers); app.Run(routes); });
            _hubs = await Serve(app => { app.UseRequestGateForHubs(); app.UseRouting(); app.UseEndpoints(e => e.MapHub<HeldHub>("/hub")); });
        }

        private async Task<string> Serve(Action<IApplicationBuilder> app)
        {
            var host = new WebHostBuilder().UseKestrel(o => o.Listen(IPAddress.Loopback, 0))
                .ConfigureServices(s => { s.AddRouting(); s.AddSignalR(o => { o.AddFilter<RequestGate.HubCalls>(); o.MaximumParallelInvocationsPerClient = 200; }); }).Configure(app).Build();
            await host.StartAsync();
            _hosts.Add(host);
            return host.ServerFeatures.Get<IServerAddressesFeature>()!.Addresses.First();
        }

        public async Task DisposeAsync()
        {
            Go.TrySetResult();
            if (NodeShutdown.Begun) await Task.WhenAny(_ended.Task, Task.Delay(TimeSpan.FromSeconds(60)));   // before the seams are put back
            foreach (var host in _hosts)
            {
                try { await host.StopAsync(TimeSpan.FromSeconds(1)); }
                catch (OperationCanceledException ex) { System.Diagnostics.Debug.WriteLine(ex); }
                finally { host.Dispose(); }
            }
            _http.Dispose();
            NodeShutdown.BeforeStoresCloseForTests = null;
            (NodeShutdown.EndProcess, NodeShutdown.Limit, NodeShutdown.RequestPatience) = (_priorEnd, _priorLimit, _priorPatience);
            NodeShutdown.ResetForTests();
            Globals.StopAllTimers = _priorTimers;
            try { DbContext.CloseDB(); }
            finally
            {
                Globals.CustomPath = _priorPath;
                if (Directory.Exists(_root)) Directory.Delete(_root, true);
            }
        }

        private static async Task<HubConnection> Connect(string url)
        {
            var connection = new HubConnectionBuilder().WithUrl(url + "/hub").Build();
            await connection.StartAsync();
            return connection;
        }

        [Theory]
        [InlineData("API")]
        [InlineData("peers")]
        [InlineData("hub")]
        public async Task ARequestUnderWay_IsAnsweredBeforeTheStoresClose_AndANewOneIsRefused(string side)
        {
            await using var hub = await Connect(_hubs);
            var url = side == "API" ? _api : _peers;
            var held = side == "hub" ? hub.InvokeAsync<string>("Held") : _http.GetStringAsync(url + "/held");
            Assert.True(Began.Wait(10_000));

            var leaving = NodeShutdown.ExitAsync(0, "test");
            Assert.True(SpinWait.SpinUntil(() => NodeShutdown.Stopping, 10_000));
            foreach (var server in new[] { _api, _peers })
            {
                var refused = await _http.GetAsync(server + "/other");
                Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
                Assert.True(refused.Headers.Contains(RequestGate.ClosingHeader));
            }
            Assert.Contains("closing", (await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync<string>("Now"))).Message);
            await Assert.ThrowsAnyAsync<Exception>(() => Connect(_hubs));
            await Task.Delay(300);
            Assert.False(StoresClosing);

            Go.SetResult();
            Assert.Equal("in time", await held);
            await leaving;
            Assert.Equal(0, await _ended.Task);
            Assert.True(await NodeShutdown.CloseAsync("asked again"));       // it was a clean one
        }

        [Fact]
        public async Task AnOpenExplorerStreamDoesNotDelayShutdownOrReleaseAnotherRequest()
        {
            var held = _http.GetStringAsync(_api + "/held");
            Assert.True(Began.Wait(10_000));
            Assert.Equal(1, RequestGate.CountUnderWay);

            var url = _api + "/explorer/api/stream";
            using var stream = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            stream.EnsureSuccessStatusCode();
            Assert.Equal("text/event-stream", stream.Content.Headers.ContentType?.MediaType);
            using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync());
            Assert.Equal("data: {\"type\":\"ping\"}", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.False(_streamEnded);
            Assert.Equal(1, RequestGate.CountUnderWay); // only the held request

            var leaving = NodeShutdown.ExitAsync(0, "test");
            Assert.True(SpinWait.SpinUntil(() => NodeShutdown.Stopping, 10_000));
            using var refused = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.True(refused.Headers.Contains(RequestGate.ClosingHeader));
            Assert.False(StoresClosing);
            Go.SetResult();
            Assert.Equal("in time", await held);
            await leaving;
            Assert.True(await NodeShutdown.CloseAsync("asked again"));
        }

        [Fact]
        public async Task TheRequestThatAsksForTheExit_IsNotWaitedFor()
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try { await _http.GetAsync(_api + "/exit"); } catch (HttpRequestException ex) { System.Diagnostics.Debug.WriteLine(ex); }
            Assert.Equal(99, await _ended.Task);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), $"it took {clock.Elapsed}");
            Assert.True(await NodeShutdown.CloseAsync("asked again"));
        }

        /// <summary>Whoever sends a body a byte at a time does not hold up the node, or cost it its clean shutdown.</summary>
        [Fact]
        public async Task ASenderThatNeverFinishes_IsCutOff_AndTheShutdownIsClean()
        {
            NodeShutdown.RequestPatience = TimeSpan.FromMilliseconds(500);
            var target = new Uri(_peers);
            using var client = new System.Net.Sockets.TcpClient();
            await client.ConnectAsync(target.Host, target.Port);
            await client.GetStream().WriteAsync(System.Text.Encoding.ASCII.GetBytes("POST /body HTTP/1.1\r\nHost: x\r\nContent-Length: 1000\r\n\r\nabc"));
            Assert.True(Began.Wait(10_000));
            await NodeShutdown.ExitAsync(0, "test");
            Assert.True(await NodeShutdown.CloseAsync("asked again"));
        }

        [Fact]
        public async Task ARequestThatDoesNotEndInTime_LeavesTheMarkUnset()
        {
            NodeShutdown.RequestPatience = TimeSpan.FromMilliseconds(200);
            NodeShutdown.Limit = TimeSpan.FromSeconds(1);
            var held = _http.GetStringAsync(_peers + "/held");
            Assert.True(Began.Wait(10_000));
            await NodeShutdown.ExitAsync(0, "test");
            Assert.False(await NodeShutdown.CloseAsync("asked again"));
            Go.SetResult();
            await Assert.ThrowsAnyAsync<Exception>(() => held);                // no answer is given for what may not be saved
        }

        /// <summary>Every server of the node has the gate, and every hub its filter.</summary>
        [Fact]
        [Trait("Category", "CodeRules")]
        public void EveryServerHasTheGate()
        {
            var root = AppContext.BaseDirectory;
            while (!Directory.Exists(Path.Combine(root, "VerifiedXCore", "Services"))) root = Path.GetDirectoryName(root)!;
            var sources = Directory.GetFiles(Path.Combine(root, "VerifiedXCore"), "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
                .Select(f => (Name: Path.GetFileName(f), Text: File.ReadAllText(f))).ToList();
            var servers = sources.Where(f => f.Text.Contains("app.UseRouting()")).ToList();
            Assert.Equal(new[] { "ArbiterStartup.cs", "BeaconStartup.cs", "FrostStartup.cs", "Startup.cs", "StartupP2P.cs", "StartupP2PCaster.cs", "StartupP2PValidator.cs" }, servers.Select(f => f.Name).OrderBy(x => x, StringComparer.Ordinal));
            Assert.All(servers, f => Assert.True(f.Text.IndexOf("app.UseRequestGate", StringComparison.Ordinal) is > 0 and var at && at < f.Text.IndexOf("app.UseRouting()", StringComparison.Ordinal), f.Name));
            Assert.All(sources.Where(f => f.Text.Contains(".AddSignalR(")), f => Assert.Contains("AddFilter<RequestGate.HubCalls>()", f.Text));
        }
    }
}
